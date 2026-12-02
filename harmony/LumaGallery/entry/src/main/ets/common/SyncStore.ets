import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { Logger } from './Logger';
import { randomBytesHex } from './P2pCrypto';
import {
  SyncEndpoint,
  SyncRelayConfig,
  SYNC_HTTP_PORT,
  SYNC_P2P_PORT,
  SYNC_RELAY_PORT,
  isValidIpHost
} from './SyncProtocol';

/**
 * 同步设置持久化（Preferences，应用私有）。
 *
 * 保存内容：
 * - 电脑 IP / 端口 / 名称；
 * - 配对后电脑返回的长期 token（仅本机存储，不写日志、不上传）；
 * - P2P v2 的 p2pKey / p2pPort / relay（旧配对缺失 p2pKey 时由 Manager 按
 *   `SHA256(token || "LumaCraft-P2P-Key-v1")` 派生后写回）；
 * - 自动同步开关、最近同步时间、自动同步水位与已同步 URI 集合；
 * - 电脑处理的进度水位与最近 jobId（用于“自动批量处理新照片”去重）。
 *
 * 写入使用串行队列 + 快照，避免多个异步操作交叉导致半更新状态。
 */

const PREF_NAME: string = 'lumagallery_phone_sync_v1';
const KEY_DEVICE_ID: string = 'deviceId';
const KEY_IP: string = 'pcIp';
const KEY_PORT: string = 'pcPort';
const KEY_TOKEN: string = 'pairToken';
const KEY_NAME: string = 'pcName';
const KEY_AUTO_SYNC: string = 'autoSync';
const KEY_LAST_SYNC_AT: string = 'lastSyncAt';
const KEY_WATERMARK: string = 'autoWatermarkSeconds';
const KEY_SYNCED_URIS: string = 'syncedUris';
const KEY_NEEDS_REPAIR: string = 'needsRepair';
const KEY_P2P_KEY: string = 'p2pKey';
const KEY_P2P_PORT: string = 'p2pPort';
const KEY_P2P_HOSTS: string = 'p2pHosts';
const KEY_RELAY_HOST: string = 'relayHost';
const KEY_RELAY_PORT: string = 'relayPort';
const KEY_RELAY_ROOM: string = 'relayRoom';
const KEY_PC_WATERMARK: string = 'pcWatermarkSeconds';
const KEY_PC_LAST_JOB: string = 'pcLastJobId';
const KEY_PC_LAST_AT: string = 'pcLastProcessedAt';
const KEY_PC_PROCESSED_URIS: string = 'pcProcessedUris';

/** 自动同步去重集合上限；水位负责更早数据，旧 URI 可安全淘汰。 */
const MAX_SYNCED_URIS: number = 1000;

/** 电脑处理去重集合上限（同一秒内多张照片靠 URI 精确去重）。 */
const MAX_PC_PROCESSED_URIS: number = 500;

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
  p2pKey: string = '';
  p2pPort: number = SYNC_P2P_PORT;
  p2pHostsJson: string = '[]';
  relayHost: string = '';
  relayPort: number = SYNC_RELAY_PORT;
  relayRoom: string = '';
  pcWatermark: number = 0;
  pcLastJobId: string = '';
  pcLastProcessedAt: number = 0;
  pcProcessedUrisJson: string = '[]';
}

export class SyncStore {
  private prefs: preferences.Preferences | null = null;
  /** 安装级随机设备 ID（32 位十六进制）；仅用于电脑区分同名设备，不是密钥。 */
  private deviceIdValue: string = '';
  private ipValue: string = '';
  private portValue: number = SYNC_HTTP_PORT;
  private tokenValue: string = '';
  private nameValue: string = '';
  private autoSyncValue: boolean = false;
  private lastSyncAtValue: number = 0;
  private watermarkValue: number = 0;
  private syncedUrisValue: Set<string> = new Set<string>();
  private needsRepairValue: boolean = false;
  private p2pKeyValue: string = '';
  private p2pPortValue: number = SYNC_P2P_PORT;
  private p2pHostsValue: string[] = [];
  private relayHostValue: string = '';
  private relayPortValue: number = SYNC_RELAY_PORT;
  private relayRoomValue: string = '';
  private pcWatermarkValue: number = 0;
  private pcLastJobIdValue: string = '';
  private pcLastProcessedAtValue: number = 0;
  private pcProcessedUrisValue: Set<string> = new Set<string>();
  private queue: Promise<void> = Promise.resolve();

  /** 读取磁盘设置；失败抛错，由页面显示可读提示（不静默伪造已配对）。 */
  async load(context: common.UIAbilityContext): Promise<void> {
    const prefs = await preferences.getPreferences(context, PREF_NAME);
    this.prefs = prefs;
    this.deviceIdValue = await this.readString(prefs, KEY_DEVICE_ID, '');
    if (!isValidDeviceIdValue(this.deviceIdValue)) {
      // 首次升级/新安装：生成一次安装级 ID，之后跨配对保留；取消配对不清除。
      this.deviceIdValue = await randomBytesHex(16);
      await prefs.put(KEY_DEVICE_ID, this.deviceIdValue);
      await prefs.flush();
    }
    this.ipValue = await this.readString(prefs, KEY_IP, '');
    this.portValue = await this.readNumber(prefs, KEY_PORT, SYNC_HTTP_PORT);
    this.tokenValue = await this.readString(prefs, KEY_TOKEN, '');
    this.nameValue = await this.readString(prefs, KEY_NAME, '');
    this.autoSyncValue = await this.readBoolean(prefs, KEY_AUTO_SYNC, false);
    this.lastSyncAtValue = await this.readNumber(prefs, KEY_LAST_SYNC_AT, 0);
    this.watermarkValue = await this.readNumber(prefs, KEY_WATERMARK, 0);
    this.needsRepairValue = await this.readBoolean(prefs, KEY_NEEDS_REPAIR, false);
    const rawP2pKey = await this.readString(prefs, KEY_P2P_KEY, '');
    this.p2pKeyValue = isValidP2pKeyValue(rawP2pKey) ? rawP2pKey.toLowerCase() : '';
    const rawP2pPort = await this.readNumber(prefs, KEY_P2P_PORT, SYNC_P2P_PORT);
    this.p2pPortValue = isValidPortValue(rawP2pPort) ? Math.floor(rawP2pPort) : SYNC_P2P_PORT;
    const rawHosts = await this.readString(prefs, KEY_P2P_HOSTS, '[]');
    this.p2pHostsValue = parseHostList(rawHosts);
    this.relayHostValue = await this.readString(prefs, KEY_RELAY_HOST, '');
    const rawRelayPort = await this.readNumber(prefs, KEY_RELAY_PORT, SYNC_RELAY_PORT);
    this.relayPortValue = isValidPortValue(rawRelayPort)
      ? Math.floor(rawRelayPort) : SYNC_RELAY_PORT;
    this.relayRoomValue = await this.readString(prefs, KEY_RELAY_ROOM, '');
    this.pcWatermarkValue = await this.readNumber(prefs, KEY_PC_WATERMARK, 0);
    this.pcLastJobIdValue = await this.readString(prefs, KEY_PC_LAST_JOB, '');
    this.pcLastProcessedAtValue = await this.readNumber(prefs, KEY_PC_LAST_AT, 0);
    const rawPcUris = await this.readString(prefs, KEY_PC_PROCESSED_URIS, '[]');
    this.pcProcessedUrisValue = parseUriList(rawPcUris);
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

  /** 安装级设备 ID；仅写入配对请求，不在界面显示、不写日志。 */
  get deviceId(): string {
    return this.deviceIdValue;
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

  /** P2P v2 长期密钥（64 位十六进制）；缺失时由 Manager 按 token 兼容派生。 */
  get p2pKey(): string {
    return this.p2pKeyValue;
  }

  get p2pPort(): number {
    return this.p2pPortValue;
  }

  /** 直连候选（就近原则）：保存的电脑 IPv4 优先，其次是电脑上报的公网/IPv6。 */
  get p2pHosts(): string[] {
    const result: string[] = [];
    if (this.ipValue.length > 0 && isValidIpHost(this.ipValue)) {
      result.push(this.ipValue);
    }
    for (let i = 0; i < this.p2pHostsValue.length; i++) {
      const host = this.p2pHostsValue[i];
      if (isValidIpHost(host) &&
        !result.some((value: string): boolean => value.toLowerCase() === host.toLowerCase())) {
        result.push(host);
      }
    }
    return result;
  }

  get relayHost(): string {
    return this.relayHostValue;
  }

  get relayPort(): number {
    return this.relayPortValue;
  }

  get relayRoom(): string {
    return this.relayRoomValue;
  }

  /** 已配置且字段完整的中继；否则返回 null（走局域网直连）。 */
  relayConfig(): SyncRelayConfig | null {
    const relay = new SyncRelayConfig(this.relayHostValue, this.relayPortValue,
      this.relayRoomValue);
    return relay.isValid() ? relay : null;
  }

  get pcWatermarkSeconds(): number {
    return this.pcWatermarkValue;
  }

  get pcLastJobId(): string {
    return this.pcLastJobIdValue;
  }

  get pcLastProcessedAtMs(): number {
    return this.pcLastProcessedAtValue;
  }

  /** 保存从 token 兼容派生的 p2pKey（旧配对升级用）。 */
  saveP2pKey(key: string): void {
    const normalized = key.trim().toLowerCase();
    if (!isValidP2pKeyValue(normalized)) {
      return;
    }
    this.p2pKeyValue = normalized;
    this.persist();
  }

  /** 保存用户手动配置的中继；字段无效时清除。 */
  saveRelay(host: string, port: number, room: string): void {
    const relay = new SyncRelayConfig(host.trim(), Math.floor(port),
      room.trim().toLowerCase());
    if (relay.isValid()) {
      this.relayHostValue = relay.host;
      this.relayPortValue = relay.port;
      this.relayRoomValue = relay.room;
    } else {
      this.relayHostValue = '';
      this.relayPortValue = SYNC_RELAY_PORT;
      this.relayRoomValue = '';
    }
    this.persist();
  }

  clearRelay(): void {
    this.relayHostValue = '';
    this.relayPortValue = SYNC_RELAY_PORT;
    this.relayRoomValue = '';
    this.persist();
  }

  /** 记录一张照片的电脑处理结果；水位与 URI 集合用于“自动批量处理新照片”去重。 */
  markPcProcessed(jobId: string, dateAddedSeconds: number, nowMs: number,
    uri: string = ''): void {
    this.pcLastProcessedAtValue = nowMs > 0 ? Math.floor(nowMs) : Date.now();
    if (jobId.trim().length > 0) {
      this.pcLastJobIdValue = jobId.trim();
    }
    if (dateAddedSeconds > 0 && dateAddedSeconds > this.pcWatermarkValue) {
      this.pcWatermarkValue = Math.floor(dateAddedSeconds);
    }
    if (uri.length > 0) {
      this.pcProcessedUrisValue.add(uri);
      trimSyncedUris(this.pcProcessedUrisValue, MAX_PC_PROCESSED_URIS);
    }
    this.persist();
  }

  /** 该 URI 是否已成功完成电脑处理（同一秒多张照片精确去重）。 */
  isPcProcessed(uri: string): boolean {
    return uri.length > 0 && this.pcProcessedUrisValue.has(uri);
  }

  /** 处理整批完成后推进电脑处理水位，避免把刚保存的结果图再次送去处理。 */
  advancePcWatermark(seconds: number): void {
    if (seconds <= 0 || seconds <= this.pcWatermarkValue) {
      return;
    }
    this.pcWatermarkValue = Math.floor(seconds);
    this.persist();
  }

  savedEndpoint(): SyncEndpoint | null {
    if (this.ipValue.length === 0) {
      return null;
    }
    return new SyncEndpoint(this.nameValue, this.ipValue, this.portValue);
  }

  /**
   * 配对成功：保存电脑地址、token、电脑名与 P2P v2 凭证。
   *
   * p2pKey 缺失（旧电脑未返回）时清除旧值，读取时由 Manager 按 token 兼容派生；
   * relay 缺失表示直连模式，同时清除旧中继配置。
   */
  savePairing(ip: string, port: number, token: string, computerName: string,
    p2pKey: string = '', p2pPort: number = SYNC_P2P_PORT,
    relay: SyncRelayConfig | null = null, p2pHosts: string[] = []): void {
    this.ipValue = ip.trim();
    this.portValue = Math.floor(port);
    this.tokenValue = token.trim();
    this.nameValue = computerName.trim();
    this.needsRepairValue = false;
    const normalizedKey = p2pKey.trim().toLowerCase();
    this.p2pKeyValue = isValidP2pKeyValue(normalizedKey) ? normalizedKey : '';
    this.p2pPortValue = isValidPortValue(p2pPort) ? Math.floor(p2pPort) : SYNC_P2P_PORT;
    const hosts: string[] = [];
    for (let i = 0; i < p2pHosts.length; i++) {
      const host = p2pHosts[i].trim();
      if (host.length > 0 && isValidIpHost(host) &&
        !hosts.some((value: string): boolean => value.toLowerCase() === host.toLowerCase())) {
        hosts.push(host);
      }
    }
    this.p2pHostsValue = hosts;
    if (relay !== null && relay !== undefined && relay.isValid()) {
      this.relayHostValue = relay.host;
      this.relayPortValue = relay.port;
      this.relayRoomValue = relay.room;
    } else {
      this.relayHostValue = '';
      this.relayPortValue = SYNC_RELAY_PORT;
      this.relayRoomValue = '';
    }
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

  /** 清除配对：token、地址、P2P 密钥、中继、自动同步开关、同步进度标记一并清空。 */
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
    this.p2pKeyValue = '';
    this.p2pPortValue = SYNC_P2P_PORT;
    this.p2pHostsValue = [];
    this.relayHostValue = '';
    this.relayPortValue = SYNC_RELAY_PORT;
    this.relayRoomValue = '';
    this.pcWatermarkValue = 0;
    this.pcLastJobIdValue = '';
    this.pcLastProcessedAtValue = 0;
    this.pcProcessedUrisValue = new Set<string>();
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
    snap.p2pKey = this.p2pKeyValue;
    snap.p2pPort = this.p2pPortValue;
    snap.p2pHostsJson = JSON.stringify(this.p2pHostsValue);
    snap.relayHost = this.relayHostValue;
    snap.relayPort = this.relayPortValue;
    snap.relayRoom = this.relayRoomValue;
    snap.pcWatermark = this.pcWatermarkValue;
    snap.pcLastJobId = this.pcLastJobIdValue;
    snap.pcLastProcessedAt = this.pcLastProcessedAtValue;
    snap.pcProcessedUrisJson = JSON.stringify(uriSetToArray(this.pcProcessedUrisValue));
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
    await prefs.put(KEY_P2P_KEY, snapshot.p2pKey);
    await prefs.put(KEY_P2P_PORT, snapshot.p2pPort);
    await prefs.put(KEY_P2P_HOSTS, snapshot.p2pHostsJson);
    await prefs.put(KEY_RELAY_HOST, snapshot.relayHost);
    await prefs.put(KEY_RELAY_PORT, snapshot.relayPort);
    await prefs.put(KEY_RELAY_ROOM, snapshot.relayRoom);
    await prefs.put(KEY_PC_WATERMARK, snapshot.pcWatermark);
    await prefs.put(KEY_PC_LAST_JOB, snapshot.pcLastJobId);
    await prefs.put(KEY_PC_LAST_AT, snapshot.pcLastProcessedAt);
    await prefs.put(KEY_PC_PROCESSED_URIS, snapshot.pcProcessedUrisJson);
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

function isValidP2pKeyValue(value: string): boolean {
  if (value.length !== 64) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    const isDigit = code >= 48 && code <= 57;
    const isHex = (code >= 65 && code <= 70) || (code >= 97 && code <= 102);
    if (!isDigit && !isHex) {
      return false;
    }
  }
  return true;
}

function parseHostList(raw: string): string[] {
  const result: string[] = [];
  if (raw.length === 0) {
    return result;
  }
  try {
    const parsed = JSON.parse(raw) as string[];
    if (!Array.isArray(parsed)) {
      return result;
    }
    for (let i = 0; i < parsed.length; i++) {
      const host = typeof parsed[i] === 'string' ? parsed[i].trim() : '';
      if (host.length > 0 && isValidIpHost(host) &&
        !result.some((value: string): boolean => value.toLowerCase() === host.toLowerCase())) {
        result.push(host);
      }
    }
  } catch (err) {
    return result;
  }
  return result;
}

function isValidDeviceIdValue(value: string): boolean {
  if (value.length !== 32) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    const isDigit = code >= 48 && code <= 57;
    const isHexLetter = (code >= 65 && code <= 70) || (code >= 97 && code <= 102);
    if (!isDigit && !isHexLetter) {
      return false;
    }
  }
  return true;
}

function isValidPortValue(value: number): boolean {
  return Number.isFinite(value) && value >= 1 && value <= 65535 &&
    Math.floor(value) === value;
}

function parseUriList(raw: string): Set<string> {  const result = new Set<string>();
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
