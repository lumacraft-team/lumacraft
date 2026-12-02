import { common } from '@kit.AbilityKit';
import { dataSharePredicates } from '@kit.ArkData';
import { BusinessError, Callback, deviceInfo } from '@kit.BasicServicesKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { connection } from '@kit.NetworkKit';
import { Logger } from './Logger';
import { SyncDiscovery } from './SyncDiscovery';
import { SyncHttpClient } from './SyncHttpClient';
import { SyncStore } from './SyncStore';
import {
  filenameFromUri,
  isValidIpv4,
  isValidPairingCode,
  isValidPort,
  sanitizeUploadFilename,
  SyncAuthError,
  SyncConnectionOutcome,
  SyncConnectionState,
  SyncEndpoint,
  SyncException,
  SyncFailure,
  SyncNetworkError,
  SyncPingInfo,
  SyncProgress,
  SyncProtocolError,
  SyncRunOutcome
} from './SyncProtocol';

const AUTO_BATCH_LIMIT: number = 10;
const AUTO_DEBOUNCE_MS: number = 3000;
const AUTO_MIN_INTERVAL_MS: number = 30000;
const AUTO_INITIAL_DELAY_MS: number = 1500;
const MAX_MANUAL_BATCH: number = 50;

/**
 * 手机 ↔ 电脑同步编排器。
 *
 * 负责：
 * - 已配对时优先用保存的 IP/端口 + token 重连；失败后 UDP 发现同一台电脑并更新地址，
 *   不要求重新配对；
 * - 手动同步：逐张上传并回调进度；
 * - 自动同步：注册系统相册变更监听，按 DATE_ADDED 水位 + 已同步 URI 过滤，
 *   应用进程存活期间在后台逐张上传；进程被冻结/杀死后不会上传，重新打开应用会补传。
 *
 * 全局并发上限 1：手动与自动同步不会同时写电脑。
 * 进程内单例，供 SyncPage / MeTab 共享；不持有页面引用，token 不写日志。
 */
export class PhotoSyncManager {
  private static instance: PhotoSyncManager | null = null;

  private readonly context: common.UIAbilityContext;
  private readonly store: SyncStore = new SyncStore();
  private readonly client: SyncHttpClient = new SyncHttpClient();
  private readonly discovery: SyncDiscovery = new SyncDiscovery();
  private initialized: boolean = false;
  private initPromise: Promise<void> | null = null;
  private syncing: boolean = false;

  private started: boolean = false;
  private observerRegistered: boolean = false;
  private autoHelper: photoAccessHelper.PhotoAccessHelper | null = null;
  private autoCallback: Callback<photoAccessHelper.ChangeData> | null = null;
  private autoTimer: number = -1;
  private lastAutoAttemptMs: number = 0;
  private autoStatus: string = '';
  private statusListener: ((text: string) => void) | null = null;

  private constructor(context: common.UIAbilityContext) {
    this.context = context;
  }

  static get(context: common.UIAbilityContext): PhotoSyncManager {
    if (PhotoSyncManager.instance === null) {
      PhotoSyncManager.instance = new PhotoSyncManager(context);
    }
    return PhotoSyncManager.instance;
  }

  init(): Promise<void> {
    if (this.initialized) {
      return Promise.resolve();
    }
    if (this.initPromise !== null) {
      return this.initPromise;
    }
    this.initPromise = this.loadStore();
    return this.initPromise;
  }

  private async loadStore(): Promise<void> {
    try {
      await this.store.load(this.context);
      this.initialized = true;
    } catch (err) {
      this.initPromise = null;
      const error = err as BusinessError;
      Logger.warn(`同步设置加载失败: ${error.message}`);
      throw new Error('同步设置加载失败，请重启应用后重试');
    }
  }

  // ---------------------------------------------------------------------
  // 对 UI 暴露的状态
  // ---------------------------------------------------------------------

  isPaired(): boolean {
    return this.store.isPaired();
  }

  isAutoSyncEnabled(): boolean {
    return this.store.autoSyncEnabled;
  }

  isSyncing(): boolean {
    return this.syncing;
  }

  needsRepair(): boolean {
    return this.store.needsRepair;
  }

  savedEndpoint(): SyncEndpoint | null {
    return this.store.savedEndpoint();
  }

  lastSyncAtMs(): number {
    return this.store.lastSyncAtMs;
  }

  /** 最近一次自动同步状态文案；页面可通过 setStatusListener 订阅更新。 */
  autoStatusText(): string {
    return this.autoStatus;
  }

  setStatusListener(listener: ((text: string) => void) | null): void {
    this.statusListener = listener;
  }

  // ---------------------------------------------------------------------
  // 发现 / 连接 / 配对
  // ---------------------------------------------------------------------

  /** 扫描局域网中的电脑；无 Wi-Fi/以太网时给出明确提示。 */
  async discover(): Promise<SyncEndpoint[]> {
    await this.init();
    await this.ensureLocalNetwork();
    return this.discovery.discover();
  }

  /** 手动输入 IP 时先 ping 一次，拿到电脑名后再进入配对流程。 */
  async probe(host: string, port: number): Promise<SyncPingInfo> {
    await this.init();
    return this.client.ping(host, port);
  }

  /**
   * 使用已保存的 IP/端口 + token 重连。
   * 不会重新配对；token 失效时返回 TOKEN_INVALID 并标记 needsRepair。
   */
  async connect(): Promise<SyncConnectionOutcome> {
    await this.init();
    if (!this.store.isPaired()) {
      return new SyncConnectionOutcome(
        SyncConnectionState.NOT_PAIRED, null, null, '尚未配对电脑'
      );
    }
    const saved = this.store.savedEndpoint();
    if (saved === null) {
      return new SyncConnectionOutcome(
        SyncConnectionState.NOT_PAIRED, null, null, '尚未配对电脑'
      );
    }
    const token = this.store.token;

    // 1) 保存的 IP + token 直接探活，避免每次同步都广播。
    let ping: SyncPingInfo | null = null;
    try {
      ping = await this.client.ping(saved.ip, saved.port);
    } catch (err) {
      Logger.warn(`保存的电脑地址不可用: ${saved.address()}`);
    }
    if (ping !== null) {
      this.store.updateEndpoint(saved.ip, saved.port, ping.name);
      return this.validateToken(new SyncEndpoint(ping.name, saved.ip, saved.port), token, true);
    }

    // 2) 地址失效（DHCP 变化/换网络）：重新发现，电脑名相同者优先。
    let discovered: SyncEndpoint[] = [];
    try {
      discovered = await this.discovery.discover();
    } catch (err) {
      Logger.warn('重新发现电脑失败');
    }
    if (discovered.length === 0) {
      return new SyncConnectionOutcome(
        SyncConnectionState.FAILED,
        saved,
        null,
        '无法连接电脑，请确认电脑端已启动「手机同步」、手机与电脑在同一 Wi-Fi，并允许防火墙入站'
      );
    }
    const ordered: SyncEndpoint[] = [];
    const seen: Set<string> = new Set<string>();
    if (saved.name.length > 0) {
      for (let i = 0; i < discovered.length; i++) {
        if (discovered[i].name.toLowerCase() === saved.name.toLowerCase() && !seen.has(discovered[i].ip)) {
          seen.add(discovered[i].ip);
          ordered.push(discovered[i]);
        }
      }
    }
    for (let i = 0; i < discovered.length; i++) {
      if (!seen.has(discovered[i].ip)) {
        seen.add(discovered[i].ip);
        ordered.push(discovered[i]);
      }
    }

    let lastError = '';
    let rejected: SyncEndpoint | null = null;
    for (let i = 0; i < ordered.length; i++) {
      const candidate = ordered[i];
      let candidatePing: SyncPingInfo | null = null;
      try {
        candidatePing = await this.client.ping(candidate.ip, candidate.port);
      } catch (err) {
        lastError = failureReason(err as Error);
        continue;
      }
      const endpoint = new SyncEndpoint(candidatePing.name, candidate.ip, candidate.port);
      this.store.updateEndpoint(candidate.ip, candidate.port, candidatePing.name);
      // 同一局域网可能有多台 LumaCraft 电脑；只有电脑名与保存值一致（或唯一候选）
      // 时，401 才能确定是“本机 token 失效”，否则先继续尝试其他候选。
      const definitive = ordered.length === 1 ||
        (saved.name.length > 0 && candidatePing.name.toLowerCase() === saved.name.toLowerCase());
      const outcome = await this.validateToken(endpoint, token, definitive);
      if (outcome.state === SyncConnectionState.CONNECTED) {
        return outcome;
      }
      if (outcome.state === SyncConnectionState.TOKEN_INVALID) {
        if (definitive) {
          return outcome;
        }
        rejected = endpoint;
      }
    }
    if (rejected !== null) {
      this.markRepairRequired();
      return new SyncConnectionOutcome(
        SyncConnectionState.TOKEN_INVALID,
        rejected,
        null,
        '电脑端已解除配对或重置，请重新配对'
      );
    }
    return new SyncConnectionOutcome(
      SyncConnectionState.FAILED,
      saved,
      null,
      lastError.length > 0 ? lastError : '已发现电脑，但无法完成连接'
    );
  }

  /** ping 成功后必须用 /api/status 验证 token；401 表示电脑端已解除配对。 */
  private async validateToken(endpoint: SyncEndpoint, token: string,
    markRepairOnAuth: boolean = true): Promise<SyncConnectionOutcome> {
    try {
      const remote = await this.client.status(endpoint.ip, endpoint.port, token);
      this.store.needsRepair = false;
      return new SyncConnectionOutcome(
        SyncConnectionState.CONNECTED, endpoint, remote, `已连接：${endpoint.displayName()}`
      );
    } catch (err) {
      if (err instanceof SyncAuthError) {
        if (markRepairOnAuth) {
          this.markRepairRequired();
        }
        return new SyncConnectionOutcome(
          SyncConnectionState.TOKEN_INVALID,
          endpoint,
          null,
          '电脑端已解除配对或重置，请重新配对'
        );
      }
      // ping 成功但状态接口暂时失败（服务繁忙/超时）：仍允许继续上传尝试。
      Logger.warn(`电脑状态查询失败: ${endpoint.address()}`);
      return new SyncConnectionOutcome(
        SyncConnectionState.CONNECTED, endpoint, null, `已连接：${endpoint.displayName()}`
      );
    }
  }

  /**
   * 使用 6 位配对码绑定电脑并保存 token。
   *
   * @throws SyncAuthError 配对码错误/过频。
   * @throws SyncNetworkError 电脑不可达。
   */
  async pair(endpoint: SyncEndpoint, code: string): Promise<SyncConnectionOutcome> {
    await this.init();
    if (!isValidPairingCode(code)) {
      throw new SyncProtocolError('配对码应为 6 位数字');
    }
    if (!isValidIpv4(endpoint.ip)) {
      throw new SyncProtocolError(`电脑 IP 无效：${endpoint.ip}`);
    }
    if (!isValidPort(endpoint.port)) {
      throw new SyncProtocolError(`电脑端口无效：${endpoint.port}`);
    }
    const credentials = await this.client.pair(
      endpoint.ip,
      endpoint.port,
      code,
      this.deviceName()
    );
    this.store.savePairing(
      endpoint.ip,
      endpoint.port,
      credentials.token,
      credentials.serverName
    );
    const saved = new SyncEndpoint(credentials.serverName, endpoint.ip, endpoint.port);
    // 配对已成功；状态查询失败不影响绑定结果。
    try {
      const remote = await this.client.status(saved.ip, saved.port, credentials.token);
      return new SyncConnectionOutcome(
        SyncConnectionState.CONNECTED, saved, remote, `已连接：${saved.displayName()}`
      );
    } catch (err) {
      if (err instanceof SyncAuthError) {
        // 刚保存的 token 被拒：标记需要重新配对，避免 UI 显示成功假象。
        this.markRepairRequired();
        return new SyncConnectionOutcome(
          SyncConnectionState.TOKEN_INVALID, saved, null, '配对凭证未被电脑接受，请重新配对'
        );
      }
      Logger.warn(`配对后状态查询失败: ${saved.address()}`);
      return new SyncConnectionOutcome(
        SyncConnectionState.CONNECTED, saved, null, `已连接：${saved.displayName()}`
      );
    }
  }

  /** 解除配对：停止自动同步并清空 token 与同步标记。 */
  async unpair(): Promise<void> {
    await this.init();
    this.cancelAutoTimer();
    this.stopAutoObserver();
    this.store.clearPairing();
    this.autoStatus = '已解除配对，自动同步已关闭';
    this.notifyStatus();
    Logger.info('已解除手机同步配对');
  }

  // ---------------------------------------------------------------------
  // 自动同步
  // ---------------------------------------------------------------------

  /**
   * 应用启动/进入“我的”页时恢复自动同步。幂等。
   * 首次开启以当前时间为水位，避免把历史照片全部上传。
   */
  onAppStart(): void {
    if (this.started) {
      return;
    }
    this.started = true;
    this.init().then((): void => {
      if (!this.store.autoSyncEnabled) {
        return;
      }
      if (!this.store.isPaired()) {
        this.store.setAutoSyncEnabled(false);
        this.setAutoStatus('自动同步已关闭：尚未配对电脑');
        return;
      }
      this.store.ensureWatermark(currentSeconds());
      if (!this.startAutoObserver()) {
        this.store.setAutoSyncEnabled(false);
        this.setAutoStatus('自动同步未生效：无法监听相册变更，请检查相册读取权限');
        return;
      }
      this.setAutoStatus('自动同步已开启：应用运行期间的新照片会自动上传');
      this.scheduleAutoSync(AUTO_INITIAL_DELAY_MS);
    }).catch((err: Error): void => {
      Logger.warn(`恢复自动同步失败: ${failureReason(err)}`);
      this.setAutoStatus('自动同步恢复失败，请重新打开应用');
    });
  }

  /**
   * 切换自动同步。开启前必须已配对且能注册相册变更监听；
   * 失败时保持关闭并返回 false，不伪造成功状态。
   */
  async setAutoSyncEnabled(enabled: boolean): Promise<boolean> {
    await this.init();
    if (enabled) {
      if (!this.store.isPaired()) {
        this.setAutoStatus('请先配对电脑后再开启自动同步');
        return false;
      }
      if (!this.startAutoObserver()) {
        this.store.setAutoSyncEnabled(false);
        this.setAutoStatus('自动同步未生效：无法监听相册变更，请检查相册读取权限');
        return false;
      }
      this.store.ensureWatermark(currentSeconds());
      this.store.setAutoSyncEnabled(true);
      this.setAutoStatus('自动同步已开启：仅在应用运行期间生效');
      this.scheduleAutoSync(AUTO_INITIAL_DELAY_MS);
      return true;
    }
    this.store.setAutoSyncEnabled(false);
    this.cancelAutoTimer();
    this.stopAutoObserver();
    this.setAutoStatus('自动同步已关闭');
    return true;
  }

  private startAutoObserver(): boolean {
    if (this.observerRegistered) {
      return true;
    }
    try {
      const helper = photoAccessHelper.getPhotoAccessHelper(this.context);
      const callback: Callback<photoAccessHelper.ChangeData> =
        (data: photoAccessHelper.ChangeData): void => {
          this.onMediaChanged(data);
        };
      helper.registerChange(
        photoAccessHelper.DefaultChangeUri.DEFAULT_PHOTO_URI,
        true,
        callback
      );
      this.autoHelper = helper;
      this.autoCallback = callback;
      this.observerRegistered = true;
      return true;
    } catch (err) {
      Logger.warn('注册相册变更监听失败');
      this.autoHelper = null;
      this.autoCallback = null;
      this.observerRegistered = false;
      return false;
    }
  }

  private stopAutoObserver(): void {
    if (!this.observerRegistered) {
      return;
    }
    try {
      const helper = this.autoHelper;
      const callback = this.autoCallback;
      if (helper !== null && callback !== null) {
        helper.unRegisterChange(
          photoAccessHelper.DefaultChangeUri.DEFAULT_PHOTO_URI,
          callback
        );
      }
    } catch (err) {
      Logger.warn('注销相册变更监听失败');
    } finally {
      this.observerRegistered = false;
      this.autoHelper = null;
      this.autoCallback = null;
    }
  }

  private onMediaChanged(data: photoAccessHelper.ChangeData): void {
    if (data === null || data === undefined) {
      return;
    }
    if (data.type !== photoAccessHelper.NotifyType.NOTIFY_ADD) {
      return;
    }
    if (!this.store.autoSyncEnabled || !this.store.isPaired()) {
      return;
    }
    this.scheduleAutoSync(AUTO_DEBOUNCE_MS);
  }

  private scheduleAutoSync(delayMs: number): void {
    if (!this.store.autoSyncEnabled || !this.store.isPaired()) {
      return;
    }
    this.cancelAutoTimer();
    const safeDelay = delayMs > 0 ? Math.floor(delayMs) : 0;
    this.autoTimer = setTimeout((): void => {
      this.autoTimer = -1;
      this.triggerAutoSync();
    }, safeDelay);
  }

  private cancelAutoTimer(): void {
    if (this.autoTimer < 0) {
      return;
    }
    try {
      clearTimeout(this.autoTimer);
    } catch (err) {
      // 定时器已执行
    }
    this.autoTimer = -1;
  }

  private triggerAutoSync(): void {
    if (!this.store.autoSyncEnabled || !this.store.isPaired() || this.syncing) {
      return;
    }
    const now = Date.now();
    if (this.lastAutoAttemptMs > 0) {
      const elapsed = now - this.lastAutoAttemptMs;
      if (elapsed < AUTO_MIN_INTERVAL_MS) {
        // 新照片连续写入时只做节流，不丢弃最后一次触发。
        this.scheduleAutoSync(AUTO_MIN_INTERVAL_MS - elapsed);
        return;
      }
    }
    this.lastAutoAttemptMs = now;
    this.runAutoSync().catch((err: Error): void => {
      Logger.warn(`自动同步失败: ${failureReason(err)}`);
      this.setAutoStatus(`自动同步失败：${failureReason(err)}`);
    });
  }

  private async runAutoSync(): Promise<void> {
    if (!this.store.autoSyncEnabled || !this.store.isPaired() || this.syncing) {
      return;
    }
    this.syncing = true;
    try {
      const connectionOutcome = await this.connect();
      if (connectionOutcome.state === SyncConnectionState.TOKEN_INVALID) {
        this.setAutoStatus('配对已失效，自动同步已暂停；请重新配对');
        return;
      }
      if (connectionOutcome.state !== SyncConnectionState.CONNECTED ||
        connectionOutcome.endpoint === null) {
        this.setAutoStatus(`自动同步待重试：${connectionOutcome.message}`);
        return;
      }
      const endpoint = connectionOutcome.endpoint;
      const token = this.store.token;
      let pending: PendingAutoPhoto[] = [];
      try {
        pending = await this.queryNewPhotos(AUTO_BATCH_LIMIT);
      } catch (err) {
        if (isPhotoPermissionDenied(err as Error)) {
          this.setAutoStatus('自动同步无法读取相册：请在系统设置中授予「照片和视频」权限');
        } else {
          this.setAutoStatus(`自动同步读取相册失败：${failureReason(err as Error)}`);
        }
        return;
      }
      if (pending.length === 0) {
        return;
      }
      let succeeded = 0;
      let failures = 0;
      let maxDateSeconds = 0;
      for (let i = 0; i < pending.length; i++) {
        if (!this.store.autoSyncEnabled) {
          return;
        }
        const photo = pending[i];
        if (photo.dateAddedSeconds > maxDateSeconds) {
          maxDateSeconds = photo.dateAddedSeconds;
        }
        try {
          await this.client.upload(
            endpoint.ip,
            endpoint.port,
            token,
            photo.displayName,
            photo.uri
          );
          succeeded++;
          this.store.markSynced(photo.uri, photo.dateAddedSeconds, true);
        } catch (err) {
          if (err instanceof SyncAuthError) {
            this.markRepairRequired();
            this.setAutoStatus('配对已失效，自动同步已暂停；请重新配对');
            return;
          }
          failures++;
          Logger.warn(`自动同步单张照片失败: ${failureReason(err as Error)}`);
        }
      }
      // 个别失败也推进水位，避免每次有新照片都重试同一批失败项。
      if (maxDateSeconds > 0) {
        this.store.advanceWatermark(maxDateSeconds);
      }
      const message = failures > 0
        ? `自动同步：已上传 ${succeeded} 张，${failures} 张失败`
        : `自动同步：已上传 ${succeeded} 张`;
      this.setAutoStatus(message);
      Logger.info(message);
      // 达到单批上限时继续处理下一批，避免大量新照片只同步前 10 张。
      if (pending.length >= AUTO_BATCH_LIMIT) {
        this.scheduleAutoSync(2000);
      }
    } finally {
      this.syncing = false;
    }
  }

  /** 查询 DATE_ADDED 水位之后、且 URI 尚未同步的图片（按时间倒序，遇到旧数据停止）。 */
  private async queryNewPhotos(limit: number): Promise<PendingAutoPhoto[]> {
    const watermark = this.store.watermarkSeconds;
    if (watermark <= 0) {
      return [];
    }
    const alreadySynced = this.store.syncedUrisSnapshot();
    let helper: photoAccessHelper.PhotoAccessHelper;
    try {
      helper = photoAccessHelper.getPhotoAccessHelper(this.context);
    } catch (err) {
      throw new Error('无法访问系统相册');
    }
    const predicates = new dataSharePredicates.DataSharePredicates();
    predicates.equalTo(photoAccessHelper.PhotoKeys.PHOTO_TYPE, photoAccessHelper.PhotoType.IMAGE);
    predicates.orderByDesc(photoAccessHelper.PhotoKeys.DATE_ADDED);
    predicates.limit(limit, 0);
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: [
        photoAccessHelper.PhotoKeys.URI,
        photoAccessHelper.PhotoKeys.DISPLAY_NAME,
        photoAccessHelper.PhotoKeys.SIZE,
        photoAccessHelper.PhotoKeys.DATE_ADDED
      ],
      predicates: predicates
    };
    const result = await helper.getAssets(options);
    const pending: PendingAutoPhoto[] = [];
    try {
      const count = result.getCount();
      for (let i = 0; i < count && pending.length < limit; i++) {
        try {
          const asset = await result.getObjectByPosition(i);
          const uri = typeof asset.uri === 'string' ? asset.uri : '';
          if (uri.length === 0) {
            continue;
          }
          const dateSeconds = normalizeDateSeconds(
            readAssetNumber(asset, photoAccessHelper.PhotoKeys.DATE_ADDED)
          );
          if (dateSeconds <= 0) {
            continue;
          }
          // 倒序查询：早于水位的记录无需继续扫描。
          if (dateSeconds < watermark) {
            break;
          }
          if (alreadySynced.has(uri)) {
            continue;
          }
          const rawName = readAssetString(asset, photoAccessHelper.PhotoKeys.DISPLAY_NAME);
          pending.push(new PendingAutoPhoto(
            uri,
            sanitizeUploadFilename(rawName),
            dateSeconds
          ));
        } catch (err) {
          // 单条读取失败不影响其他照片
        }
      }
    } finally {
      try {
        result.close();
      } catch (err) {
        // 已关闭
      }
    }
    return pending;
  }

  // ---------------------------------------------------------------------
  // 手动同步
  // ---------------------------------------------------------------------

  /**
   * 逐张上传 [uris]。进度回调在异步链中触发，页面需自行判断存活状态。
   * 全局只允许一个同步任务；已有任务时返回 busy 结果。
   * 手动同步不推进自动同步水位，避免跳过中间的新照片。
   */
  async syncPhotos(uris: string[], onProgress: (progress: SyncProgress) => void):
    Promise<SyncRunOutcome> {
    await this.init();
    if (uris.length === 0) {
      return new SyncRunOutcome(0, 0, [], false, '没有选择照片');
    }
    if (uris.length > MAX_MANUAL_BATCH) {
      return new SyncRunOutcome(
        uris.length, 0, [], false, `单次最多上传 ${MAX_MANUAL_BATCH} 张，请分批选择`
      );
    }
    if (this.syncing) {
      return new SyncRunOutcome(uris.length, 0, [], false, '另一个同步任务正在进行，请稍候');
    }
    this.syncing = true;
    try {
      if (!this.store.isPaired()) {
        return new SyncRunOutcome(uris.length, 0, [], false, '尚未配对电脑');
      }
      const connectionOutcome = await this.connect();
      if (connectionOutcome.state === SyncConnectionState.TOKEN_INVALID) {
        return new SyncRunOutcome(uris.length, 0, [], true, connectionOutcome.message);
      }
      if (connectionOutcome.state !== SyncConnectionState.CONNECTED ||
        connectionOutcome.endpoint === null) {
        return new SyncRunOutcome(uris.length, 0, [], false, connectionOutcome.message);
      }
      const endpoint = connectionOutcome.endpoint;
      const token = this.store.token;
      let succeeded = 0;
      const failures: SyncFailure[] = [];
      for (let index = 0; index < uris.length; index++) {
        const uri = uris[index];
        const fileName = filenameFromUri(uri);
        try {
          onProgress(new SyncProgress(index + 1, uris.length, fileName));
        } catch (err) {
          // 进度回调异常不影响上传
        }
        try {
          await this.client.upload(endpoint.ip, endpoint.port, token, fileName, uri);
          succeeded++;
          this.store.markSynced(uri, 0, false);
        } catch (err) {
          if (err instanceof SyncAuthError) {
            this.markRepairRequired();
            const remainingFailures = failures.concat([
              new SyncFailure(fileName, err.message)
            ]);
            return new SyncRunOutcome(
              uris.length,
              succeeded,
              remainingFailures,
              true,
              '配对凭证已失效，请重新配对'
            );
          }
          failures.push(new SyncFailure(fileName, failureReason(err as Error)));
        }
      }
      let message = `已上传 ${succeeded}/${uris.length} 张`;
      if (failures.length > 0) {
        message += `，${failures.length} 张失败`;
      }
      return new SyncRunOutcome(uris.length, succeeded, failures, false, message);
    } finally {
      this.syncing = false;
      if (this.store.autoSyncEnabled && this.store.isPaired()) {
        this.scheduleAutoSync(10000);
      }
    }
  }

  // ---------------------------------------------------------------------
  // 内部实现
  // ---------------------------------------------------------------------

  private markRepairRequired(): void {
    this.store.needsRepair = true;
    this.store.setAutoSyncEnabled(false);
    this.cancelAutoTimer();
    this.stopAutoObserver();
  }

  private setAutoStatus(text: string): void {
    this.autoStatus = text;
    this.notifyStatus();
  }

  private notifyStatus(): void {
    const listener = this.statusListener;
    if (listener === null) {
      return;
    }
    try {
      listener(this.autoStatus);
    } catch (err) {
      // 页面已销毁或回调异常时忽略
    }
  }

  private async ensureLocalNetwork(): Promise<void> {
    try {
      const net = await connection.getDefaultNet();
      if (net === null || net === undefined || !Number.isFinite(net.netId) || net.netId === 0) {
        throw new SyncNetworkError('请先连接与电脑相同的 Wi-Fi');
      }
      const caps = await connection.getNetCapabilities(net);
      const types = caps.bearerTypes;
      let localNetwork = false;
      for (let i = 0; i < types.length; i++) {
        if (types[i] === connection.NetBearType.BEARER_WIFI ||
          types[i] === connection.NetBearType.BEARER_ETHERNET) {
          localNetwork = true;
        }
      }
      if (!localNetwork) {
        throw new SyncNetworkError('当前网络不是 Wi-Fi/以太网，请连接与电脑相同的局域网');
      }
    } catch (err) {
      if (err instanceof SyncNetworkError) {
        throw err;
      }
      // 权限/系统接口不可用时不要阻断手动 IP 连接，交给 UDP/HTTP 自行报错。
      Logger.warn('无法读取网络类型，继续尝试局域网发现');
    }
  }

  private deviceName(): string {
    try {
      const market = typeof deviceInfo.marketName === 'string'
        ? deviceInfo.marketName.trim() : '';
      const model = typeof deviceInfo.productModel === 'string'
        ? deviceInfo.productModel.trim() : '';
      const raw = market.length > 0 ? market : (model.length > 0 ? model : 'LumaGallery HarmonyOS');
      const name = raw.length > 80 ? raw.substring(0, 80) : raw;
      return name.length > 0 ? name : 'LumaGallery HarmonyOS';
    } catch (err) {
      return 'LumaGallery HarmonyOS';
    }
  }
}

class PendingAutoPhoto {
  uri: string;
  displayName: string;
  dateAddedSeconds: number;

  constructor(uri: string, displayName: string, dateAddedSeconds: number) {
    this.uri = uri;
    this.displayName = displayName;
    this.dateAddedSeconds = dateAddedSeconds;
  }
}

function readAssetNumber(asset: photoAccessHelper.PhotoAsset, key: string): number {
  try {
    const value = asset.get(key);
    if (typeof value === 'number' && Number.isFinite(value)) {
      return value;
    }
    if (typeof value === 'string') {
      const parsed = Number(value);
      return Number.isFinite(parsed) ? parsed : 0;
    }
    return 0;
  } catch (err) {
    return 0;
  }
}

function readAssetString(asset: photoAccessHelper.PhotoAsset, key: string): string {
  try {
    const value = asset.get(key);
    if (typeof value === 'string') {
      return value;
    }
    if (typeof value === 'number') {
      return `${value}`;
    }
    return '';
  } catch (err) {
    return '';
  }
}

/** 兼容秒/毫秒两种 DATE_ADDED 单位，统一为秒。 */
function normalizeDateSeconds(value: number): number {
  if (!Number.isFinite(value) || value <= 0) {
    return 0;
  }
  return value < 100000000000 ? Math.round(value) : Math.round(value / 1000);
}

function currentSeconds(): number {
  return Math.floor(Date.now() / 1000);
}

function isPhotoPermissionDenied(err: Error): boolean {
  const be = err as BusinessError;
  return be !== undefined && be !== null && (be.code === 13900012 || be.code === 201);
}

function failureReason(err: Error): string {
  if (err instanceof SyncException) {
    return err.message;
  }
  const be = err as BusinessError;
  if (be !== undefined && be !== null && typeof be.message === 'string' &&
    be.message.length > 0) {
    return be.message;
  }
  return '操作失败';
}
