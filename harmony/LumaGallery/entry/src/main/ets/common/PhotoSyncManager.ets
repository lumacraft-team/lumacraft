import { common } from '@kit.AbilityKit';
import { dataSharePredicates } from '@kit.ArkData';
import { BusinessError, Callback, deviceInfo } from '@kit.BasicServicesKit';
import { fileIo } from '@kit.CoreFileKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { connection } from '@kit.NetworkKit';
import { CancelToken, OperationCancelledError } from './Async';
import { BleDiscovery, BleScanOutcome } from './BleDiscovery';
import { Logger } from './Logger';
import { PcGallerySaver, PcSaveItem, PcSaveStatus } from './PcGallerySaver';
import { PcMediaCache } from './PcMediaCache';
import { P2pKeepAlive } from './P2pKeepAlive';
import { DiscoveredPc, PcMqttDiscovery } from './PcMqttDiscovery';
import {
  P2pClient,
  P2pConnectConfig,
  P2pProcessedPhoto,
  P2pProgress,
  P2pSession,
  P2pUploadInput
} from './P2pClient';
import { deriveLegacyP2pKey, randomBytesHex } from './P2pCrypto';
import {
  isValidBleTicket,
  PcMediaItem,
  P2pAuthError,
  P2pException,
  P2pNetworkError,
  P2pProtocolError,
  P2pStage,
  P2pWorkflow,
  P2P_MAX_BATCH_PHOTOS
} from './P2pProtocol';
import { LanDirectPolicy } from './LanDirectPolicy';
import { SyncDiscovery } from './SyncDiscovery';
import { SyncHttpClient } from './SyncHttpClient';
import { SyncStore } from './SyncStore';
import {
  dedupeEndpoints,
  filenameFromUri,
  isValidIpHost,
  isValidIpv4,
  isValidPairingCode,
  isValidPort,
  isValidToken,
  sanitizeUploadFilename,
  SyncAuthError,
  SyncConnectionOutcome,
  SyncConnectionState,
  SyncEndpoint,
  SyncException,
  SyncFailure,
  SyncFileError,
  SyncNetworkError,
  SyncPingInfo,
  SyncProgress,
  SyncProtocolError,
  SyncRelayConfig,
  SyncRunOutcome
} from './SyncProtocol';

const AUTO_BATCH_LIMIT: number = 10;
const AUTO_DEBOUNCE_MS: number = 3000;
const AUTO_MIN_INTERVAL_MS: number = 30000;
const AUTO_INITIAL_DELAY_MS: number = 1500;
const MAX_MANUAL_BATCH: number = 50;
const PC_FIRST_BATCH_WINDOW_SECONDS: number = 7 * 24 * 3600;
const PC_SCAN_ROW_LIMIT: number = 500;

/** 局域网/BLE 发现结果；bleMessage 用于 UI 说明降级原因。 */
export class DiscoveryOutcome {
  endpoints: SyncEndpoint[] = [];
  bleAvailable: boolean = false;
  bleMessage: string = '';
}

/** 可送到电脑处理的照片。 */
export class PcPhotoInput {
  uri: string = '';
  displayName: string = '';
  dateAddedSeconds: number = 0;
}

/** 电脑处理进度（current/total 为批次内第几张）。 */
export class PcProcessProgress {
  stage: P2pStage = P2pStage.CONNECTING;
  current: number = 0;
  total: number = 0;
  fileName: string = '';
  fraction: number = 0;
  jobPercent: number = 0;
}

/** 批量电脑处理结果。 */
export class PcProcessOutcome {
  total: number = 0;
  processed: number = 0;
  savedCount: number = 0;
  failures: SyncFailure[] = [];
  cancelled: boolean = false;
  connectionFailure: string = '';
  message: string = '';
}

/**
 * 进程级 P2P 会话快照：页面切走/返回时从这里恢复连接状态、进度与结果。
 * 连接与处理任务由 PhotoSyncManager 单例持有，页面销毁不会关闭或取消。
 */
export class PcSessionState {
  connected: boolean = false;
  connecting: boolean = false;
  running: boolean = false;
  downloading: boolean = false;
  statusText: string = '';
  progressPercent: number = 0;
  progressText: string = '';
  resultText: string = '';
  savedCount: number = 0;
  failures: SyncFailure[] = [];
  workflows: P2pWorkflow[] = [];
  selectedWorkflowId: string = '';
}

/** 电脑相册/处理结果列表结果；cacheOnly 表示处理任务进行中，只读本地缓存。 */
export class PcMediaListOutcome {
  items: PcMediaItem[] = [];
  fromCache: boolean = false;
  cacheOnly: boolean = false;
  message: string = '';
}

/** 缩略图结果；fromCache 表示网络不可用或处理中使用了本地缓存。 */
export class PcThumbOutcome {
  bytes: Uint8Array = new Uint8Array(0);
  fromCache: boolean = false;
}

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
  private readonly bleDiscovery: BleDiscovery;
  private readonly gallerySaver: PcGallerySaver;
  private initialized: boolean = false;
  private initPromise: Promise<void> | null = null;
  private syncing: boolean = false;

  private pcSession: P2pSession | null = null;
  private pcToken: CancelToken | null = null;
  private pcRunning: boolean = false;
  private pcDownloading: boolean = false;
  private pcConnecting: boolean = false;
  private pcLastJobIdValue: string = '';
  private pcStatusTextValue: string = '未连接电脑处理通道';
  private pcProgressPercentValue: number = 0;
  private pcProgressTextValue: string = '';
  private pcResultTextValue: string = '';
  private pcSavedCountValue: number = 0;
  private pcFailuresValue: SyncFailure[] = [];
  private pcWorkflowsValue: P2pWorkflow[] = [];
  private pcSelectedWorkflowIdValue: string = '';
  private pcStateListener: ((state: PcSessionState) => void) | null = null;
  private pcOpChain: Promise<void> = Promise.resolve();
  private lastPcStateNotifyMs: number = 0;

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
    this.bleDiscovery = new BleDiscovery(context);
    this.gallerySaver = new PcGallerySaver(context);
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

  /** P2P 密钥可用（已保存或可由 token 兼容派生）。 */
  hasP2pKey(): boolean {
    return this.store.p2pKey.length > 0 || this.store.token.length > 0;
  }

  p2pPort(): number {
    return this.store.p2pPort;
  }

  relayConfig(): SyncRelayConfig | null {
    return this.store.relayConfig();
  }

  relayHost(): string {
    return this.store.relayHost;
  }

  relayPort(): number {
    return this.store.relayPort;
  }

  relayRoom(): string {
    return this.store.relayRoom;
  }

  pcLastJobId(): string {
    return this.pcLastJobIdValue.length > 0
      ? this.pcLastJobIdValue : this.store.pcLastJobId;
  }

  isPcRunning(): boolean {
    return this.pcRunning;
  }

  isPcDownloading(): boolean {
    return this.pcDownloading;
  }

  /** P2P 通道正在连接、处理或下载：此时相册只读缓存，互斥操作按钮应禁用。 */
  isPcBusy(): boolean {
    return this.pcRunning || this.pcDownloading || this.pcConnecting;
  }

  /** 持久 P2P 会话是否仍可用；页面切走后仍由单例持有。 */
  hasP2pSession(): boolean {
    return this.pcSession !== null && this.pcSession.isOpen();
  }

  /** 进程级会话快照；页面 onPageShow 用它恢复进度/结果/连接状态。 */
  pcState(): PcSessionState {
    const state = new PcSessionState();
    state.connected = this.hasP2pSession();
    state.connecting = this.pcConnecting;
    state.running = this.pcRunning;
    state.downloading = this.pcDownloading;
    state.statusText = this.pcStatusTextValue;
    state.progressPercent = this.pcProgressPercentValue;
    state.progressText = this.pcProgressTextValue;
    state.resultText = this.pcResultTextValue;
    state.savedCount = this.pcSavedCountValue;
    state.failures = this.pcFailuresValue.slice();
    state.workflows = this.pcWorkflowsValue.slice();
    state.selectedWorkflowId = this.pcSelectedWorkflowIdValue;
    return state;
  }

  setPcStateListener(listener: ((state: PcSessionState) => void) | null): void {
    this.pcStateListener = listener;
  }

  /** 记住用户选择的工作流，切页返回后恢复。 */
  selectWorkflow(workflowId: string): void {
    this.pcSelectedWorkflowIdValue = workflowId.trim();
    this.notifyPcState(true);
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

  /**
   * 扫描局域网中的电脑：UDP 与 BLE 并行；BLE 票据优先合并到同一 IP 的端点。
   * 无 Wi-Fi/以太网时给出明确提示；BLE 不可用不影响 UDP 结果。
   */
  async discover(requestBlePermission: boolean = true): Promise<DiscoveryOutcome> {
    await this.init();
    await this.ensureLocalNetwork();
    let udpError = '';
    const udpTask: Promise<SyncEndpoint[]> = this.discovery.discover()
      .catch((err: Error): SyncEndpoint[] => {
        udpError = failureReason(err);
        return [];
      });
    const bleTask: Promise<BleScanOutcome> = this.bleDiscovery.discover(requestBlePermission)
      .catch((err: Error): BleScanOutcome => {
        const outcome = new BleScanOutcome();
        outcome.message = '蓝牙扫描失败，已改用局域网扫描';
        return outcome;
      });
    const bleOutcome = await bleTask;
    const udpList = await udpTask;
    if (udpList.length === 0 && bleOutcome.devices.length === 0 &&
      udpError.length > 0) {
      throw new SyncNetworkError(udpError);
    }
    const merged = dedupeEndpoints(udpList.concat(bleOutcome.devices));
    const outcome = new DiscoveryOutcome();
    outcome.endpoints = merged;
    outcome.bleAvailable = bleOutcome.available;
    outcome.bleMessage = bleOutcome.message;
    return outcome;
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
      // 跨网段（手机流量/校园网）广播不可达：用已配对的 MQTT 信令向电脑要当前地址。
      const viaMqtt: SyncConnectionOutcome | null = await this.discoverViaMqtt(saved, token);
      if (viaMqtt !== null) {
        return viaMqtt;
      }
      return new SyncConnectionOutcome(
        SyncConnectionState.FAILED,
        saved,
        null,
        '无法连接电脑，请确认电脑端已启动「手机同步」、手机与电脑在同一 Wi-Fi，并允许防火墙入站；' +
          '跨网络请确认电脑端已启用 P2P/中继'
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
    const viaMqtt: SyncConnectionOutcome | null = await this.discoverViaMqtt(saved, token);
    if (viaMqtt !== null) {
      return viaMqtt;
    }
    return new SyncConnectionOutcome(
      SyncConnectionState.FAILED,
      saved,
      null,
      lastError.length > 0 ? lastError : '已发现电脑，但无法完成连接'
    );
  }

  /**
   * 跨网段发现：MQTT 信令返回电脑真实 LAN IPv4 + HTTP/P2P 端口。
   * 只在广播发现失败时调用；失败返回 null。
   */
  private async discoverViaMqtt(saved: SyncEndpoint,
    token: string): Promise<SyncConnectionOutcome | null> {
    const deviceId: string = this.store.deviceId.trim();
    if (deviceId.length !== 32) {
      return null;
    }
    let p2pKey: string = '';
    try {
      p2pKey = await this.ensureP2pKey();
    } catch (err) {
      return null;
    }
    let found: DiscoveredPc | null = null;
    try {
      found = await PcMqttDiscovery.discover(deviceId, p2pKey);
    } catch (err) {
      Logger.warn(`MQTT 跨网段发现失败：${(err as Error).message}`);
      return null;
    }
    if (found === null) {
      return null;
    }
    for (let i = 0; i < found.hosts.length; i++) {
      const host: string = found.hosts[i];
      let ping: SyncPingInfo | null = null;
      try {
        ping = await this.client.ping(host, found.httpPort);
      } catch (err) {
        continue;
      }
      const endpoint = new SyncEndpoint(
        ping.name.length > 0 ? ping.name : (found.name.length > 0 ? found.name : saved.name),
        host,
        found.httpPort);
      this.store.updateEndpoint(host, found.httpPort, endpoint.name);
      const outcome = await this.validateToken(endpoint, token, true);
      if (outcome.state === SyncConnectionState.CONNECTED) {
        return outcome;
      }
    }
    return null;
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
   * 使用 6 位配对码或 BLE 一次性票据绑定电脑并保存 token 与 P2P v2 密钥。
   *
   * 蓝牙票据优先：端点带有效 ticket 时不再要求输入 6 位码。
   *
   * @throws SyncAuthError 配对码错误/过频。
   * @throws SyncNetworkError 电脑不可达。
   */
  async pair(endpoint: SyncEndpoint, code: string): Promise<SyncConnectionOutcome> {
    await this.init();
    const ticket = endpoint.ticket.trim().toLowerCase();
    const hasTicket = isValidBleTicket(ticket);
    if (!hasTicket && !isValidPairingCode(code)) {
      throw new SyncProtocolError('请输入 6 位数字配对码或靠近电脑使用蓝牙配对');
    }
    if (!isValidIpv4(endpoint.ip)) {
      throw new SyncProtocolError(`电脑 IP 无效：${endpoint.ip}`);
    }
    if (!isValidPort(endpoint.port)) {
      throw new SyncProtocolError(`电脑端口无效：${endpoint.port}`);
    }
    const clientKey = await randomBytesHex(32);
    const credentials = await this.client.pair(
      endpoint.ip,
      endpoint.port,
      hasTicket ? '' : code,
      this.deviceName(),
      clientKey,
      hasTicket ? ticket : '',
      this.store.deviceId
    );
    let p2pKey = credentials.p2pKey;
    if (p2pKey.length === 0) {
      // 旧电脑未返回 p2pKey：按协议兼容公式从 token 派生。
      p2pKey = await deriveLegacyP2pKey(credentials.token);
    }
    this.store.savePairing(
      endpoint.ip,
      endpoint.port,
      credentials.token,
      credentials.serverName,
      p2pKey,
      credentials.p2pPort,
      credentials.relay,
      credentials.p2pHosts
    );
    await this.closePcSession();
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

  /** 解除配对：停止自动同步、关闭 P2P 会话并清空 token/密钥与同步标记。 */
  async unpair(): Promise<void> {
    await this.init();
    this.cancelAutoTimer();
    this.stopAutoObserver();
    const token = this.pcToken;
    if (token !== null) {
      token.cancel();
    }
    await this.closePcSession();
    this.pcRunning = false;
    this.pcDownloading = false;
    this.pcConnecting = false;
    this.pcToken = null;
    this.pcLastJobIdValue = '';
    this.pcStatusTextValue = '未连接电脑处理通道';
    this.pcProgressPercentValue = 0;
    this.pcProgressTextValue = '';
    this.pcResultTextValue = '';
    this.pcSavedCountValue = 0;
    this.pcFailuresValue = [];
    this.pcWorkflowsValue = [];
    this.pcSelectedWorkflowIdValue = '';
    P2pKeepAlive.stop(this.context);
    this.notifyPcState(true);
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
  // 电脑处理（P2P v2）
  // ---------------------------------------------------------------------

  /** 保存/清除远程中继配置；有变化时关闭旧 P2P 连接。 */
  async saveRelaySettings(host: string, port: number, room: string): Promise<void> {
    await this.init();
    const trimmedHost = host.trim();
    const trimmedRoom = room.trim().toLowerCase();
    if (trimmedHost.length === 0 && trimmedRoom.length === 0) {
      this.store.clearRelay();
      await this.closePcSession();
      return;
    }
    const relay = new SyncRelayConfig(trimmedHost, port, trimmedRoom);
    if (!relay.isValid()) {
      throw new SyncProtocolError('中继地址、端口或房间号无效');
    }
    this.store.saveRelay(relay.host, relay.port, relay.room);
    await this.closePcSession();
  }

  /** 获取 p2pKey：优先用配对时保存的值；旧配对按 token 兼容派生并写回。 */
  private async ensureP2pKey(): Promise<string> {
    const stored = this.store.p2pKey;
    if (stored.length > 0) {
      return stored;
    }
    const token = this.store.token;
    if (!isValidToken(token)) {
      throw new SyncProtocolError('尚未配对电脑');
    }
    const derived = await deriveLegacyP2pKey(token);
    this.store.saveP2pKey(derived);
    return derived;
  }

  private async buildP2pConfig(): Promise<P2pConnectConfig> {
    const config = new P2pConnectConfig();
    config.p2pKeyHex = await this.ensureP2pKey();
    config.deviceId = this.store.deviceId;
    config.deviceName = this.deviceName();
    config.tempDir = `${this.context.cacheDir}/pc_results`;
    const relay = this.store.relayConfig();
    const hosts: string[] = this.store.p2pHosts.slice();
    // 旧配对可能只保存了电脑旧的网卡地址；把当前 HTTP 同步实际使用的 IP 也加入候选。
    const saved = this.store.savedEndpoint();
    if (saved !== null && saved.ip.length > 0 && !hosts.includes(saved.ip)) {
      hosts.push(saved.ip);
    }
    // 旧配对可能只保存了电脑换网前的地址：手机确有局域网接口时先短超时发现，
    // 把电脑当前 IP 补进候选，避免同一 Wi-Fi 下仍走 P2P 中继。
    const lanHosts = await LanDirectPolicy.sameLanHosts(hosts);
    if (lanHosts.length === 0 && (await LanDirectPolicy.localSubnets()).length > 0) {
      try {
        const discovered = await this.discovery.discover();
        for (let i = 0; i < discovered.length; i++) {
          const ip = discovered[i].ip.trim();
          if (ip.length > 0 && isValidIpHost(ip) && !hosts.includes(ip)) {
            hosts.push(ip);
          }
        }
      } catch (err) {
        // 发现失败沿用旧候选，P2pClient 仍会走原有远程回退。
      }
    }
    config.hosts = hosts;
    config.port = this.store.p2pPort;
    if (hosts.length > 0) {
      config.host = hosts[0];
    }
    if (relay !== null) {
      config.useRelay = true;
      config.relayHost = relay.host;
      config.relayPort = relay.port;
      config.relayRoom = relay.room;
    } else {
      config.useRelay = false;
      if (hosts.length === 0 || !isValidPort(config.port)) {
        throw new SyncProtocolError('电脑 P2P 地址无效，请重新配对或重新发现电脑');
      }
    }
    return config;
  }

  private async openPcSession(token: CancelToken): Promise<P2pSession> {
    const existing = this.pcSession;
    if (existing !== null) {
      if (existing.isOpen()) {
        this.syncKeepAlive();
        return existing;
      }
      try {
        await existing.close();
      } catch (err) {
        // 旧连接已断开
      }
      this.pcSession = null;
    }
    let config = await this.buildP2pConfig();
    try {
      const opened = await P2pClient.open(config, token);
      return this.acceptPcSession(opened);
    } catch (err) {
      // 保存的 IP 可能因 DHCP 变化失效：UDP 发现同一台电脑后更新地址重试一次。
      if (!(err instanceof P2pNetworkError) || config.useRelay ||
        token.isCancelled()) {
        throw err as Error;
      }
      let discovered: SyncEndpoint[] = [];
      try {
        discovered = await this.discovery.discover();
      } catch (discoverErr) {
        discovered = [];
      }
      token.throwIfCancelled();
      let candidate: SyncEndpoint | null = null;
      const savedName = this.store.computerName;
      for (let i = 0; i < discovered.length; i++) {
        if (savedName.length > 0 &&
          discovered[i].name.toLowerCase() === savedName.toLowerCase()) {
          candidate = discovered[i];
          break;
        }
      }
      if (candidate === null && discovered.length > 0) {
        candidate = discovered[0];
      }
      if (candidate === null) {
        throw err as Error;
      }
      this.store.updateEndpoint(candidate.ip, candidate.port, candidate.name);
      config = await this.buildP2pConfig();
      const retry = await P2pClient.open(config, token);
      return this.acceptPcSession(retry);
    }
  }

  /** 保存新会话并开启后台保活；页面切走后由单例继续持有。 */
  private acceptPcSession(session: P2pSession): P2pSession {
    this.pcSession = session;
    this.pcStatusTextValue = '已连接电脑处理通道';
    // 连接保持期间申请后台持续任务；接口不可用时静默降级。
    P2pKeepAlive.ensure(this.context);
    this.notifyPcState(true);
    return session;
  }

  private async closePcSession(): Promise<void> {
    const session = this.pcSession;
    this.pcSession = null;
    if (session !== null) {
      try {
        await session.close();
      } catch (err) {
        // 已断开
      }
    }
    this.syncKeepAlive();
  }

  /**
   * 等待已排队的相册请求全部结束。
   * 关闭相册后仍可能有在途缩略图请求（按要求不取消），开始处理前必须让它们
   * 先在该会话上完成，避免处理帧与缩略图响应交叉。
   */
  private waitPcOpsIdle(): Promise<void> {
    return this.pcOpChain.then((): void => {
    }, (): void => {
    });
  }

  /** P2P 请求串行化：同一会话上的列表/缩略图/下载不能交叉读写帧。 */
  private enqueuePcOp<T>(task: () => Promise<T>): Promise<T> {
    const result: Promise<T> = this.pcOpChain.then((): Promise<T> => {
      return task();
    });
    this.pcOpChain = result.then((): void => {
    }, (): void => {
    });
    return result;
  }

  /**
   * 连接 P2P 通道并（可选）刷新工作流；已有连接直接复用，不关闭。
   * 页面切走不会调用 cancel/close，连接由本单例持有。
   */
  async refreshP2p(loadWorkflows: boolean): Promise<void> {
    await this.init();
    if (!this.store.isPaired()) {
      throw new SyncProtocolError('尚未配对电脑');
    }
    if (!this.hasP2pKey()) {
      this.pcStatusTextValue = '电脑处理通道不可用，请重新配对电脑';
      this.notifyPcState(true);
      throw new SyncProtocolError(this.pcStatusTextValue);
    }
    if (this.pcRunning || this.pcDownloading || this.pcConnecting) {
      return;
    }
    this.pcConnecting = true;
    this.pcStatusTextValue = '正在连接电脑处理通道…';
    this.notifyPcState(true);
    try {
      const list = await this.enqueuePcOp((): Promise<P2pWorkflow[] | null> => {
        return this.refreshP2pTask(loadWorkflows);
      });
      if (list !== null) {
        this.setPcWorkflows(list);
      }
      this.pcStatusTextValue = '已连接电脑处理通道';
    } catch (err) {
      await this.handleP2pFailure(err as Error);
      this.pcStatusTextValue = `连接失败：${failureReason(err as Error)}`;
      throw err as Error;
    } finally {
      this.pcConnecting = false;
      this.notifyPcState(true);
      this.syncKeepAlive();
    }
  }

  private async refreshP2pTask(loadWorkflows: boolean): Promise<P2pWorkflow[] | null> {
    const token = new CancelToken();
    const session = await this.openPcSession(token);
    if (!loadWorkflows) {
      return null;
    }
    return await session.listWorkflows(token);
  }

  /** 连接电脑并拉取工作流列表；会话保留供后续相册/处理复用。 */
  async listWorkflows(): Promise<P2pWorkflow[]> {
    await this.init();
    if (!this.store.isPaired()) {
      throw new SyncProtocolError('尚未配对电脑');
    }
    if (this.pcRunning || this.pcDownloading) {
      throw new P2pProtocolError('电脑正在处理任务，请稍后再试');
    }
    await this.refreshP2p(true);
    return this.pcWorkflowsValue.slice();
  }

  private setPcWorkflows(list: P2pWorkflow[]): void {
    this.pcWorkflowsValue = list;
    let keep = '';
    if (this.pcSelectedWorkflowIdValue.length > 0) {
      for (let i = 0; i < list.length; i++) {
        if (list[i].id === this.pcSelectedWorkflowIdValue) {
          keep = list[i].id;
          break;
        }
      }
    }
    if (keep.length === 0 && list.length > 0) {
      keep = list[0].id;
    }
    this.pcSelectedWorkflowIdValue = keep;
    this.notifyPcState(true);
  }

  /**
   * 查询可自动批量处理的“新照片”（不标记自动同步、不影响自动同步水位）。
   *
   * 水位取最近一次电脑处理成功照片的最大 DATE_ADDED；首次使用回看 7 天。
   * 结果图（文件名以 `_pc` 结尾）不计入候选，避免循环处理。
   */
  async queryProcessCandidates(limit: number = P2P_MAX_BATCH_PHOTOS):
    Promise<PcPhotoInput[]> {
    await this.init();
    const safeLimit = Math.max(1, Math.min(P2P_MAX_BATCH_PHOTOS,
      Math.floor(Number.isFinite(limit) ? limit : P2P_MAX_BATCH_PHOTOS)));
    const watermark = this.store.pcWatermarkSeconds;
    const base = watermark > 0
      ? watermark : Math.max(0, currentSeconds() - PC_FIRST_BATCH_WINDOW_SECONDS);
    let helper: photoAccessHelper.PhotoAccessHelper;
    try {
      helper = photoAccessHelper.getPhotoAccessHelper(this.context);
    } catch (err) {
      throw new Error('无法访问系统相册');
    }
    const predicates = new dataSharePredicates.DataSharePredicates();
    predicates.equalTo(photoAccessHelper.PhotoKeys.PHOTO_TYPE,
      photoAccessHelper.PhotoType.IMAGE);
    predicates.orderByDesc(photoAccessHelper.PhotoKeys.DATE_ADDED);
    predicates.limit(PC_SCAN_ROW_LIMIT, 0);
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
    const collected: PcPhotoInput[] = [];
    try {
      const count = result.getCount();
      for (let i = 0; i < count && collected.length < safeLimit; i++) {
        try {
          const asset = await result.getObjectByPosition(i);
          const uri = typeof asset.uri === 'string' ? asset.uri : '';
          if (uri.length === 0) {
            continue;
          }
          if (this.store.isPcProcessed(uri)) {
            continue;
          }
          const dateSeconds = normalizeDateSeconds(
            readAssetNumber(asset, photoAccessHelper.PhotoKeys.DATE_ADDED));
          if (dateSeconds <= 0) {
            continue;
          }
          // 倒序查询：早于水位即可停止。
          if (dateSeconds < base) {
            break;
          }
          const displayName = sanitizeUploadFilename(
            readAssetString(asset, photoAccessHelper.PhotoKeys.DISPLAY_NAME));
          if (isPcResultFilename(displayName)) {
            continue;
          }
          const input = new PcPhotoInput();
          input.uri = uri;
          input.displayName = displayName;
          input.dateAddedSeconds = dateSeconds;
          collected.push(input);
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
    // 按时间升序处理，保证批次内从旧到新推进水位。
    const ordered: PcPhotoInput[] = [];
    for (let i = collected.length - 1; i >= 0; i--) {
      ordered.push(collected[i]);
    }
    return ordered;
  }

  /**
   * 批量电脑处理：连接一次，逐张上传/处理/接收结果并保存到系统相册。
   * 原图只读不删除；失败项保留原图并返回可读原因。
   *
   * @param advanceWatermark 自动批量处理传 true（按成功照片推进处理水位）；
   *   手动选片传 false，避免把用户尚未处理的照片跳过。
   */
  async processPhotosWithPc(items: PcPhotoInput[], workflow: P2pWorkflow,
    advanceWatermark: boolean,
    onProgress: ((progress: PcProcessProgress) => void) | null): Promise<PcProcessOutcome> {
    await this.init();
    const outcome = new PcProcessOutcome();
    outcome.total = items.length;
    if (items.length === 0) {
      outcome.message = '没有选择照片';
      return outcome;
    }
    if (items.length > P2P_MAX_BATCH_PHOTOS) {
      outcome.message = `一次最多处理 ${P2P_MAX_BATCH_PHOTOS} 张，请分批选择`;
      return outcome;
    }
    if (!this.store.isPaired()) {
      outcome.message = '尚未配对电脑';
      return outcome;
    }
    if (this.syncing || this.pcRunning || this.pcDownloading) {
      outcome.message = '另一个同步任务正在进行，请稍候';
      return outcome;
    }
    if (workflow === null || workflow === undefined || workflow.id.length === 0) {
      outcome.message = '请先选择电脑工作流';
      return outcome;
    }
    const token = new CancelToken();
    this.pcToken = token;
    this.pcRunning = true;
    this.syncing = true;
    this.pcProgressPercentValue = 0;
    this.pcProgressTextValue = '准备处理…';
    this.pcResultTextValue = '';
    this.pcSavedCountValue = 0;
    this.pcFailuresValue = [];
    this.pcStatusTextValue = this.hasP2pSession()
      ? '已连接电脑处理通道' : '正在连接电脑处理通道…';
    this.notifyPcState(true);
    P2pKeepAlive.ensure(this.context);
    let saved = 0;
    let cancelled = false;
    let connectionFailure = '';
    const failures: SyncFailure[] = [];
    const pendingSaves: PcSaveItem[] = [];
    let useDialogForRest = false;
    try {
      // 关闭相册后仍可能有在途缩略图请求：先等它们完成再占用会话。
      await this.waitPcOpsIdle();
      for (let index = 0; index < items.length; index++) {
        if (token.isCancelled()) {
          cancelled = true;
          break;
        }
        const item = items[index];
        this.emitPcProgress(onProgress, P2pStage.CONNECTING, index + 1,
          items.length, item.displayName, 0, 0);
        let session: P2pSession;
        try {
          session = await this.openPcSession(token);
        } catch (err) {
          if (token.isCancelled()) {
            cancelled = true;
            break;
          }
          connectionFailure = failureReason(err as Error);
          if (err instanceof P2pAuthError) {
            this.markRepairRequired();
          }
          break;
        }
        const input = new P2pUploadInput();
        input.uri = item.uri;
        input.fileName = sanitizeUploadFilename(item.displayName);
        input.workflowId = workflow.id;
        try {
          const result: P2pProcessedPhoto = await session.processPhoto(input,
            (progress: P2pProgress): void => {
              this.emitPcProgress(onProgress, progress.stage, index + 1,
                items.length, item.displayName, progress.fraction,
                progress.jobPercent);
            }, token);
          outcome.processed++;
          this.pcLastJobIdValue = result.jobId;
          this.emitPcProgress(onProgress, P2pStage.SAVING, index + 1,
            items.length, item.displayName, 1, 100);
          let saveHandled = false;
          if (useDialogForRest) {
            pendingSaves.push(new PcSaveItem(result.resultPath, result.savedName));
            saveHandled = true;
          } else {
            const attempt = await this.gallerySaver.saveOne(result.resultPath,
              result.savedName);
            if (attempt.status === PcSaveStatus.OK) {
              saved++;
              saveHandled = true;
              await removeFileQuietly(result.resultPath);
            } else if (attempt.status === PcSaveStatus.NEED_DIALOG) {
              // 受限写权限不可用时，后续结果直接积累，最后统一弹一次系统确认。
              useDialogForRest = true;
              saveHandled = true;
              pendingSaves.push(new PcSaveItem(result.resultPath, result.savedName));
            } else {
              failures.push(new SyncFailure(item.displayName, attempt.reason));
              await removeFileQuietly(result.resultPath);
            }
          }
          if (advanceWatermark && saveHandled) {
            this.store.markPcProcessed(result.jobId, item.dateAddedSeconds, Date.now(),
              item.uri);
          }
        } catch (err) {
          if (token.isCancelled() || err instanceof OperationCancelledError) {
            cancelled = true;
            break;
          }
          if (err instanceof P2pAuthError) {
            failures.push(new SyncFailure(item.displayName, err.message));
            this.markRepairRequired();
            connectionFailure = err.message;
            await this.closePcSession();
            break;
          }
          failures.push(new SyncFailure(item.displayName, failureReason(err as Error)));
          const current = this.pcSession;
          if (current !== null && !current.isOpen()) {
            await this.closePcSession();
          }
          if (err instanceof P2pProtocolError || err instanceof P2pNetworkError ||
            err instanceof SyncFileError) {
            await this.closePcSession();
          }
        }
      }
    } finally {
      // 权限不足的结果统一走一次系统“创建媒体资产”确认弹窗。
      if (pendingSaves.length > 0 && !cancelled && !token.isCancelled()) {
        try {
          const batch = await this.gallerySaver.saveBatch(pendingSaves);
          saved += batch.saved;
          for (let i = 0; i < batch.failedItems.length; i++) {
            failures.push(new SyncFailure(batch.failedItems[i].name,
              batch.cancelled ? '保存已取消' : '保存到相册失败'));
          }
        } catch (err) {
          for (let i = 0; i < pendingSaves.length; i++) {
            failures.push(new SyncFailure(pendingSaves[i].name, '保存到相册失败'));
          }
        }
      }
      for (let i = 0; i < pendingSaves.length; i++) {
        await removeFileQuietly(pendingSaves[i].path);
      }
      this.syncing = false;
      this.pcRunning = false;
      this.pcToken = null;
      // 取消时 abort() 已关闭 socket；正常完成后保留连接供相册/下次处理复用。
      if (cancelled) {
        await this.closePcSession();
        this.pcStatusTextValue = '未连接电脑处理通道';
      }
      this.pcProgressPercentValue = 0;
      this.pcProgressTextValue = '';
      this.notifyPcState(true);
      this.syncKeepAlive();
    }
    outcome.savedCount = saved;
    outcome.cancelled = cancelled;
    outcome.failures = failures;
    outcome.connectionFailure = connectionFailure;
    if (cancelled) {
      outcome.message = saved > 0
        ? `已取消处理 · 已保存 ${saved} 张` : '已取消处理';
    } else if (connectionFailure.length > 0 && saved === 0 && failures.length === 0) {
      outcome.message = `处理失败：${connectionFailure}`;
    } else if (failures.length === 0 && saved > 0) {
      outcome.message = `已处理 ${outcome.processed} 张，保存 ${saved} 张到系统相册`;
    } else {
      outcome.message = `处理完成：已保存 ${saved} 张，失败 ${failures.length} 张`;
      if (connectionFailure.length > 0) {
        outcome.message += `\n${connectionFailure}`;
      }
    }
    // 结果与状态写入进程级单例：页面切走后回来仍能看到进度结果。
    this.pcSavedCountValue = saved;
    this.pcFailuresValue = failures.slice();
    this.pcResultTextValue = outcome.message;
    this.pcProgressPercentValue = 0;
    this.pcProgressTextValue = '';
    if (connectionFailure.length > 0) {
      this.pcStatusTextValue = `连接失败：${connectionFailure}`;
    } else if (this.hasP2pSession()) {
      this.pcStatusTextValue = '已连接电脑处理通道';
    } else {
      this.pcStatusTextValue = '未连接电脑处理通道';
    }
    this.notifyPcState(true);
    this.syncKeepAlive();
    return outcome;
  }

  /** UI 取消按钮：取消令牌并关闭当前 P2P 连接（尽力发送 CANCEL）。 */
  cancelPcProcessing(): void {
    const token = this.pcToken;
    if (token !== null) {
      token.cancel();
    }
    const session = this.pcSession;
    if (session !== null) {
      session.abort();
    }
  }

  private emitPcProgress(callback: ((progress: PcProcessProgress) => void) | null,
    stage: P2pStage, current: number, total: number, fileName: string,
    fraction: number, jobPercent: number): void {
    const progress = new PcProcessProgress();
    progress.stage = stage;
    progress.current = current;
    progress.total = total;
    progress.fileName = fileName;
    progress.fraction = Math.max(0, Math.min(1, fraction));
    progress.jobPercent = Math.max(0, Math.min(100, jobPercent));
    // 进度写入单例（限频 100ms），页面隐藏时也保持最新快照。
    this.pcProgressPercentValue = Math.floor(progress.fraction * 100);
    this.pcProgressTextValue = buildPcProgressText(progress);
    this.notifyPcState(false);
    if (callback === null) {
      return;
    }
    try {
      callback(progress);
    } catch (err) {
      // 进度回调异常不影响处理
    }
  }

  // ---------------------------------------------------------------------
  // 电脑相册 / 处理结果（LIST_ALBUM / ALBUM_FILES / GET_THUMB / GET_RESULT）
  // ---------------------------------------------------------------------

  /**
   * 打开电脑相册或“处理结果”列表。
   * 处理任务/连接进行中时只读本地缓存，避免向同一条 P2P 会话插入请求。
   */
  async listPcMedia(kind: string, cacheOnly: boolean): Promise<PcMediaListOutcome> {
    await this.init();
    const safeKind = kind === 'result' ? 'result' : 'album';
    const cached = await PcMediaCache.loadItems(this.context, safeKind);
    const outcome = new PcMediaListOutcome();
    const useCacheOnly = cacheOnly || this.isPcBusy();
    if (useCacheOnly) {
      outcome.items = cached;
      outcome.fromCache = true;
      outcome.cacheOnly = true;
      outcome.message = cached.length > 0 ? '处理中：缓存预览' : '处理中：暂无缓存预览';
      return outcome;
    }
    try {
      const items = await this.enqueuePcOp((): Promise<PcMediaItem[]> => {
        return this.listRemoteMedia(safeKind);
      });
      await PcMediaCache.saveItems(this.context, safeKind, items);
      outcome.items = items;
      outcome.fromCache = false;
      outcome.cacheOnly = false;
      outcome.message = items.length > 0 ? '轻点图片下载原文件' : '该目录暂无图片';
      return outcome;
    } catch (err) {
      await this.handleP2pFailure(err as Error);
      // 相册打开失败也会结束连接尝试：同步连接状态，避免页面停在“正在连接”。
      if (this.isConnectionFailure(err as Error)) {
        this.pcConnecting = false;
        this.pcStatusTextValue = `连接失败：${failureReason(err as Error)}`;
        this.notifyPcState(true);
      }
      if (cached.length > 0) {
        outcome.items = cached;
        outcome.fromCache = true;
        outcome.cacheOnly = false;
        outcome.message = `连接失败，显示缓存预览：${failureReason(err as Error)}`;
        return outcome;
      }
      throw err as Error;
    }
  }

  private async listRemoteMedia(kind: string): Promise<PcMediaItem[]> {
    // 已进入串行队列：任务开始前处理循环会等待队列清空，这里可安全复用会话。
    const token = new CancelToken();
    const session = await this.openPcSession(token);
    if (kind === 'result') {
      return await session.listPcResults(token);
    }
    return await session.listPcAlbum(token);
  }

  /**
   * 读取缩略图：处理中/明确要求缓存时只读本地缓存；在线时网络优先并写入缓存，
   * 失败回退缓存。缓存也没有时返回 null，由页面显示占位。
   */
  async loadPcMediaThumb(kind: string, id: string,
    cacheOnly: boolean): Promise<PcThumbOutcome | null> {
    const safeKind = kind === 'result' ? 'result' : 'album';
    const safeId = id.trim();
    if (safeId.length === 0) {
      return null;
    }
    if (cacheOnly || this.isPcBusy()) {
      const cached = await PcMediaCache.loadThumb(this.context, safeKind, safeId);
      return cached === null ? null : makeThumbOutcome(cached, true);
    }
    try {
      const bytes = await this.enqueuePcOp((): Promise<Uint8Array> => {
        return this.loadRemoteThumb(safeKind, safeId);
      });
      await PcMediaCache.saveThumb(this.context, safeKind, safeId, bytes);
      return makeThumbOutcome(bytes, false);
    } catch (err) {
      await this.handleP2pFailure(err as Error);
      if (this.isConnectionFailure(err as Error)) {
        this.pcConnecting = false;
        this.pcStatusTextValue = `连接失败：${failureReason(err as Error)}`;
        this.notifyPcState(true);
      }
      const cached = await PcMediaCache.loadThumb(this.context, safeKind, safeId);
      return cached === null ? null : makeThumbOutcome(cached, true);
    }
  }

  private async loadRemoteThumb(kind: string, id: string): Promise<Uint8Array> {
    // 已进入串行队列；处理循环启动前会等待队列清空，避免帧交叉。
    const token = new CancelToken();
    const session = await this.openPcSession(token);
    return await session.loadPcThumb(kind, id, token);
  }

  /** 下载电脑相册原文件/处理结果并保存到系统相册；返回保存后的文件名。 */
  async downloadPcMedia(kind: string, id: string, displayName: string): Promise<string> {
    await this.init();
    if (!this.store.isPaired()) {
      throw new SyncProtocolError('尚未配对电脑');
    }
    if (this.pcRunning || this.pcDownloading) {
      throw new P2pProtocolError('电脑正在处理任务，请稍后再试');
    }
    const safeKind = kind === 'result' ? 'result' : 'album';
    const name = displayName.trim().length > 0 ? displayName.trim() : '相册文件';
    this.pcDownloading = true;
    this.pcStatusTextValue = `正在下载：${name}`;
    this.notifyPcState(true);
    P2pKeepAlive.ensure(this.context);
    try {
      const photo = await this.enqueuePcOp((): Promise<P2pProcessedPhoto> => {
        return this.downloadRemoteMedia(safeKind, id);
      });
      const savedName = await this.saveDownloadedPhoto(photo);
      this.pcResultTextValue = `已保存：${savedName}`;
      this.pcStatusTextValue = this.hasP2pSession()
        ? '已连接电脑处理通道' : '未连接电脑处理通道';
      this.notifyPcState(true);
      return savedName;
    } catch (err) {
      await this.handleP2pFailure(err as Error);
      this.pcConnecting = false;
      this.pcStatusTextValue = `下载失败：${failureReason(err as Error)}`;
      this.notifyPcState(true);
      throw err as Error;
    } finally {
      this.pcDownloading = false;
      this.notifyPcState(true);
      this.syncKeepAlive();
    }
  }

  private async downloadRemoteMedia(kind: string, id: string): Promise<P2pProcessedPhoto> {
    const token = new CancelToken();
    const session = await this.openPcSession(token);
    if (kind === 'result') {
      return await session.downloadPcResult(id, token);
    }
    return await session.downloadPcAlbum(id, token);
  }

  private async saveDownloadedPhoto(photo: P2pProcessedPhoto): Promise<string> {
    try {
      const attempt = await this.gallerySaver.saveOne(photo.resultPath, photo.savedName);
      if (attempt.status === PcSaveStatus.OK) {
        return photo.savedName;
      }
      if (attempt.status === PcSaveStatus.NEED_DIALOG) {
        const batch = await this.gallerySaver.saveBatch(
          [new PcSaveItem(photo.resultPath, photo.savedName)]);
        if (batch.saved > 0) {
          return photo.savedName;
        }
        throw new P2pProtocolError(batch.cancelled ? '保存已取消' : '保存到相册失败');
      }
      throw new P2pProtocolError(attempt.reason.length > 0
        ? attempt.reason : '保存到相册失败');
    } finally {
      await removeFileQuietly(photo.resultPath);
    }
  }

  // ---------------------------------------------------------------------
  // 内部实现
  // ---------------------------------------------------------------------

  private isConnectionFailure(err: Error): boolean {
    return err instanceof P2pNetworkError || err instanceof P2pProtocolError ||
      err instanceof P2pAuthError;
  }

  /** 连接类错误后丢弃死会话；认证失败同时标记需要重新配对。 */
  private async handleP2pFailure(err: Error): Promise<void> {
    if (err instanceof P2pAuthError) {
      this.markRepairRequired();
      await this.closePcSession();
      return;
    }
    if (err instanceof P2pNetworkError || err instanceof P2pProtocolError) {
      await this.closePcSession();
    }
  }

  private notifyPcState(force: boolean): void {
    const now = Date.now();
    if (!force && now - this.lastPcStateNotifyMs < 100) {
      return;
    }
    this.lastPcStateNotifyMs = now;
    const listener = this.pcStateListener;
    if (listener === null) {
      return;
    }
    try {
      listener(this.pcState());
    } catch (err) {
      // 页面已销毁或回调异常时忽略
    }
  }

  /** 连接/处理/下载任一存在时保持后台持续任务；全部停止后释放。 */
  private syncKeepAlive(): void {
    P2pKeepAlive.sync(this.context,
      this.hasP2pSession() || this.pcRunning || this.pcDownloading || this.pcConnecting);
  }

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

/** 电脑处理结果文件名以 `_pc` 结尾（扩展名前），避免自动批量反复处理结果图。 */
function isPcResultFilename(name: string): boolean {
  const lower = name.trim().toLowerCase();
  const dot = lower.lastIndexOf('.');
  const base = dot > 0 ? lower.substring(0, dot) : lower;
  return base.endsWith('_pc');
}

async function removeFileQuietly(path: string): Promise<void> {
  if (path.length === 0) {
    return;
  }
  try {
    await fileIo.unlink(path);
  } catch (err) {
    // 文件不存在或已被清理
  }
}

function makeThumbOutcome(bytes: Uint8Array, fromCache: boolean): PcThumbOutcome {
  const outcome = new PcThumbOutcome();
  outcome.bytes = bytes;
  outcome.fromCache = fromCache;
  return outcome;
}

/** 与页面一致的进度文案：批次位置 + 阶段 + 百分比（处理阶段附电脑进度）。 */
function buildPcProgressText(progress: PcProcessProgress): string {
  const percent = Math.floor(progress.fraction * 100);
  let text = `${progress.current}/${progress.total} · ${progress.fileName}\n` +
    `${phaseLabel(progress.stage)} · ${percent}%`;
  if (progress.stage === P2pStage.PROCESSING && progress.jobPercent > 0) {
    text += `（电脑 ${Math.floor(progress.jobPercent)}%）`;
  }
  return text;
}

function phaseLabel(stage: P2pStage): string {
  if (stage === P2pStage.CONNECTING) {
    return '连接电脑';
  }
  if (stage === P2pStage.UPLOADING) {
    return '上传原图';
  }
  if (stage === P2pStage.PROCESSING) {
    return '电脑处理中';
  }
  if (stage === P2pStage.DOWNLOADING) {
    return '接收结果';
  }
  if (stage === P2pStage.SAVING) {
    return '保存到相册';
  }
  return '完成';
}

function isPhotoPermissionDenied(err: Error): boolean {
  const be = err as BusinessError;
  return be !== undefined && be !== null && (be.code === 13900012 || be.code === 201);
}

function failureReason(err: Error): string {
  if (err instanceof SyncException) {
    return err.message;
  }
  if (err instanceof P2pException) {
    return err.message;
  }
  if (err instanceof OperationCancelledError) {
    return '操作已取消';
  }
  const be = err as BusinessError;
  if (be !== undefined && be !== null && typeof be.message === 'string' &&
    be.message.length > 0) {
    return be.message;
  }
  return '操作失败';
}
