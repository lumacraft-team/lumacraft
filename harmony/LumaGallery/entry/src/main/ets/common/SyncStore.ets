import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { Logger } from './Logger';
import { SyncEndpoint, SYNC_HTTP_PORT } from './SyncProtocol';

/**
 * 同步设置持久化（Preferences，应用私有）。
 *
 * 保存内容：
 * - 电脑 IP / 端口 / 名称；
 * - 配对后电脑返回的长期 token（仅本机存储，不写日志、不上传）；
 * - 自动同步开关、最近同步时间、自动同步水位与已同步 URI 集合。
 *
 * 写入使用串行队列 + 快照，避免多个异步操作交叉导致半更新状态。
 */

const PREF_NAME: string = 'lumagallery_phone_sync_v1';
const KEY_IP: string = 'pcIp';
const KEY_PORT: string = 'pcPort';
const KEY_TOKEN: string = 'pairToken';
const KEY_NAME: string = 'pcName';
const KEY_AUTO_SYNC: string = 'autoSync';
const KEY_LAST_SYNC_AT: string = 'lastSyncAt';
const KEY_WATERMARK: string = 'autoWatermarkSeconds';
const KEY_SYNCED_URIS: string = 'syncedUris';
const KEY_NEEDS_REPAIR: string = 'needsRepair';

/** 自动同步去重集合上限；水位负责更早数据，旧 URI 可安全淘汰。 */
const MAX_SYNCED_URIS: number = 1000;

class SyncStoreSnapshot {
  ip: string = '';
  port: number = SYNC_HTTP_PORT;
  token: string = '';
  name: string = '';
  autoSync: boolean = false;
  lastSyncAt: number = 0;
  watermark: number = 0;
  syncedUrisJson: string = '[]';
  needsRepair: boolean = false;
}

export class SyncStore {
  private prefs: preferences.Preferences | null = null;
  private ipValue: string = '';
  private portValue: number = SYNC_HTTP_PORT;
  private tokenValue: string = '';
  private nameValue: string = '';
  private autoSyncValue: boolean = false;
  private lastSyncAtValue: number = 0;
  private watermarkValue: number = 0;
  private syncedUrisValue: Set<string> = new Set<string>();
  private needsRepairValue: boolean = false;
  private queue: Promise<void> = Promise.resolve();

  /** 读取磁盘设置；失败抛错，由页面显示可读提示（不静默伪造已配对）。 */
  async load(context: common.UIAbilityContext): Promise<void> {
    const prefs = await preferences.getPreferences(context, PREF_NAME);
    this.prefs = prefs;
    this.ipValue = await this.readString(prefs, KEY_IP, '');
    this.portValue = await this.readNumber(prefs, KEY_PORT, SYNC_HTTP_PORT);
    this.tokenValue = await this.readString(prefs, KEY_TOKEN, '');
    this.nameValue = await this.readString(prefs, KEY_NAME, '');
    this.autoSyncValue = await this.readBoolean(prefs, KEY_AUTO_SYNC, false);
    this.lastSyncAtValue = await this.readNumber(prefs, KEY_LAST_SYNC_AT, 0);
    this.watermarkValue = await this.readNumber(prefs, KEY_WATERMARK, 0);
    this.needsRepairValue = await this.readBoolean(prefs, KEY_NEEDS_REPAIR, false);
    const rawUris = await this.readString(prefs, KEY_SYNCED_URIS, '[]');
    this.syncedUrisValue = parseUriList(rawUris);
    Logger.info('手机同步设置已加载');
  }

  get ip(): string {
    return this.ipValue;
  }

  get port(): number {
    return this.portValue;
  }

  get token(): string {
    return this.tokenValue;
  }

  get computerName(): string {
    return this.nameValue;
  }

  get autoSyncEnabled(): boolean {
    return this.autoSyncValue;
  }

  get lastSyncAtMs(): number {
    return this.lastSyncAtValue;
  }

  /** 自动同步水位（DATE_ADDED 秒）；首次开启时初始化为当前时间。 */
  get watermarkSeconds(): number {
    return this.watermarkValue;
  }

  get needsRepair(): boolean {
    return this.needsRepairValue;
  }

  set needsRepair(value: boolean) {
    if (this.needsRepairValue === value) {
      return;
    }
    this.needsRepairValue = value;
    this.persist();
  }

  /** 已配对 = 同时具备电脑地址与 token。 */
  isPaired(): boolean {
    return this.ipValue.length > 0 && this.tokenValue.length > 0;
  }

  savedEndpoint(): SyncEndpoint | null {
    if (this.ipValue.length === 0) {
      return null;
    }
    return new SyncEndpoint(this.nameValue, this.ipValue, this.portValue);
  }

  /** 配对成功：保存电脑地址、token 与电脑名，并清除“需要重新配对”标记。 */
  savePairing(ip: string, port: number, token: string, computerName: string): void {
    this.ipValue = ip.trim();
    this.portValue = Math.floor(port);
    this.tokenValue = token.trim();
    this.nameValue = computerName.trim();
    this.needsRepairValue = false;
    this.persist();
  }

  /** 重连后电脑 IP 可能变化（DHCP），只更新地址/名称，保留 token。 */
  updateEndpoint(ip: string, port: number, computerName: string): void {
    this.ipValue = ip.trim();
    this.portValue = Math.floor(port);
    if (computerName.trim().length > 0) {
      this.nameValue = computerName.trim();
    }
    this.persist();
  }

  /** 清除配对：token、地址、自动同步开关、同步进度标记一并清空。 */
  clearPairing(): void {
    this.ipValue = '';
    this.portValue = SYNC_HTTP_PORT;
    this.tokenValue = '';
    this.nameValue = '';
    this.autoSyncValue = false;
    this.lastSyncAtValue = 0;
    this.watermarkValue = 0;
    this.syncedUrisValue = new Set<string>();
    this.needsRepairValue = false;
    this.persist();
  }

  setAutoSyncEnabled(enabled: boolean): void {
    if (this.autoSyncValue === enabled) {
      return;
    }
    this.autoSyncValue = enabled;
    this.persist();
  }

  /** 首次开启自动同步时设置水位（秒）；已有水位时保持不变。 */
  ensureWatermark(seconds: number): void {
    if (seconds <= 0 || this.watermarkValue > 0) {
      return;
    }
    this.watermarkValue = Math.floor(seconds);
    this.persist();
  }

  /**
   * 记录一张照片已成功上传。
   *
   * @param advanceWatermark 自动同步传 true（推进 DATE_ADDED 水位）；手动同步传 false，
   *   避免手动选择较新的照片时把中间尚未自动同步的照片跳过。
   */
  markSynced(uri: string, dateAddedSeconds: number, advanceWatermark: boolean): void {
    this.lastSyncAtValue = Date.now();
    if (uri.length > 0) {
      this.syncedUrisValue.add(uri);
      trimSyncedUris(this.syncedUrisValue, MAX_SYNCED_URIS);
    }
    if (advanceWatermark && dateAddedSeconds > 0 && dateAddedSeconds > this.watermarkValue) {
      this.watermarkValue = Math.floor(dateAddedSeconds);
    }
    this.persist();
  }

  /** 自动同步处理完一批照片后强制推进水位（单个失败也不反复重试）。 */
  advanceWatermark(seconds: number): void {
    if (seconds <= 0 || seconds <= this.watermarkValue) {
      return;
    }
    this.watermarkValue = Math.floor(seconds);
    this.persist();
  }

  isSynced(uri: string): boolean {
    return this.syncedUrisValue.has(uri);
  }

  /** 一次性读取已同步 URI 快照，供自动同步批量过滤。 */
  syncedUrisSnapshot(): Set<string> {
    const copy = new Set<string>();
    this.syncedUrisValue.forEach((value: string) => {
      copy.add(value);
    });
    return copy;
  }

  private snapshot(): SyncStoreSnapshot {
    const snap = new SyncStoreSnapshot();
    snap.ip = this.ipValue;
    snap.port = this.portValue;
    snap.token = this.tokenValue;
    snap.name = this.nameValue;
    snap.autoSync = this.autoSyncValue;
    snap.lastSyncAt = this.lastSyncAtValue;
    snap.watermark = this.watermarkValue;
    snap.syncedUrisJson = JSON.stringify(uriSetToArray(this.syncedUrisValue));
    snap.needsRepair = this.needsRepairValue;
    return snap;
  }

  private persist(): void {
    const snapshot = this.snapshot();
    this.queue = this.queue.then((): Promise<void> => {
      return this.writeSnapshot(snapshot);
    }).catch((err: Error): void => {
      Logger.warn(`同步设置写入失败: ${err.message}`);
    });
  }

  private async writeSnapshot(snapshot: SyncStoreSnapshot): Promise<void> {
    const prefs = this.prefs;
    if (prefs === null) {
      return;
    }
    await prefs.put(KEY_IP, snapshot.ip);
    await prefs.put(KEY_PORT, snapshot.port);
    await prefs.put(KEY_TOKEN, snapshot.token);
    await prefs.put(KEY_NAME, snapshot.name);
    await prefs.put(KEY_AUTO_SYNC, snapshot.autoSync);
    await prefs.put(KEY_LAST_SYNC_AT, snapshot.lastSyncAt);
    await prefs.put(KEY_WATERMARK, snapshot.watermark);
    await prefs.put(KEY_SYNCED_URIS, snapshot.syncedUrisJson);
    await prefs.put(KEY_NEEDS_REPAIR, snapshot.needsRepair);
    await prefs.flush();
  }

  private async readString(prefs: preferences.Preferences, key: string,
    fallback: string): Promise<string> {
    try {
      const value = await prefs.get(key, fallback);
      return typeof value === 'string' ? value.trim() : fallback;
    } catch (err) {
      return fallback;
    }
  }

  private async readNumber(prefs: preferences.Preferences, key: string,
    fallback: number): Promise<number> {
    try {
      const value = await prefs.get(key, fallback);
      if (typeof value === 'number' && Number.isFinite(value)) {
        return value;
      }
      if (typeof value === 'string') {
        const parsed = Number(value);
        return Number.isFinite(parsed) ? parsed : fallback;
      }
      return fallback;
    } catch (err) {
      return fallback;
    }
  }

  private async readBoolean(prefs: preferences.Preferences, key: string,
    fallback: boolean): Promise<boolean> {
    try {
      const value = await prefs.get(key, fallback);
      if (typeof value === 'boolean') {
        return value;
      }
      if (typeof value === 'string') {
        return value === 'true';
      }
      return fallback;
    } catch (err) {
      return fallback;
    }
  }
}

function parseUriList(raw: string): Set<string> {
  const result = new Set<string>();
  if (raw.length === 0) {
    return result;
  }
  try {
    const parsed = JSON.parse(raw) as string[];
    if (!Array.isArray(parsed)) {
      return result;
    }
    for (let i = 0; i < parsed.length && result.size < MAX_SYNCED_URIS; i++) {
      const value = parsed[i];
      if (typeof value === 'string' && value.length > 0) {
        result.add(value);
      }
    }
  } catch (err) {
    return result;
  }
  return result;
}

function uriSetToArray(source: Set<string>): string[] {
  const result: string[] = [];
  source.forEach((value: string) => {
    result.push(value);
  });
  return result;
}

function trimSyncedUris(source: Set<string>, limit: number): void {
  if (source.size <= limit) {
    return;
  }
  const values = uriSetToArray(source);
  source.clear();
  const start = values.length - limit;
  for (let i = start; i < values.length; i++) {
    source.add(values[i]);
  }
}
