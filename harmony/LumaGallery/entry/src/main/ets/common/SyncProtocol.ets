import { util } from '@kit.ArkTS';
import {
  isValidBleTicket,
  isValidHex64,
  isValidRelayHost,
  isValidRelayRoom,
  P2P_DEFAULT_PORT,
  P2P_RELAY_DEFAULT_PORT
} from './P2pProtocol';

/**
 * 手机 ↔ 电脑同步协议（v1）的纯逻辑层。
 *
 * 与 docs/phone-pc-sync.md、docs/p2p-v2.md、Android SyncProtocol.kt 对齐：
 * - UDP 47822 发现（LUMACRAFT_DISCOVER_V1 / lumacraft-sync JSON 回复）；
 * - TCP 47821 HTTP /api/ping、/api/pair、/api/upload、/api/status；
 * - 配对响应可携带 p2pKey / p2pPort / relay（P2P v2）；
 * - X-Luma-Token / X-Luma-Filename（percent-encoded UTF-8）；
 * - 单文件上限 4 GB，配对码 6 位数字，token 为 64 位十六进制。
 *
 * 本文件不依赖 UI 与网络，所有解析函数对损坏/恶意输入做防御：
 * 发现回复解析失败返回 null；业务响应解析失败抛 SyncProtocolError。
 */

export const SYNC_DISCOVERY_PORT: number = 47822;
export const SYNC_HTTP_PORT: number = 47821;
export const SYNC_P2P_PORT: number = P2P_DEFAULT_PORT;
export const SYNC_RELAY_PORT: number = P2P_RELAY_DEFAULT_PORT;
export const SYNC_DISCOVERY_REQUEST: string = 'LUMACRAFT_DISCOVER_V1';
export const SYNC_SERVICE_NAME: string = 'lumacraft-sync';
export const SYNC_VERSION: number = 1;
export const SYNC_DISCOVERY_WINDOW_MS: number = 1500;
export const SYNC_MAX_UPLOAD_BYTES: number = 4 * 1024 * 1024 * 1024;
export const SYNC_PAIR_CODE_LENGTH: number = 6;
export const SYNC_MAX_FILENAME_LENGTH: number = 120;
export const SYNC_MAX_EXTENSION_LENGTH: number = 8;

const TOKEN_PATTERN: RegExp = new RegExp('^[0-9a-fA-F]{64}$');
const HEX_DIGITS: string = '0123456789ABCDEF';

/** 可连接的电脑端点。ticket 仅由 BLE 广播携带（16 位十六进制，一次性）。 */
export class SyncEndpoint {
  name: string;
  ip: string;
  port: number;
  ticket: string;

  constructor(name: string, ip: string, port: number = SYNC_HTTP_PORT,
    ticket: string = '') {
    this.name = name;
    this.ip = ip;
    this.port = port;
    this.ticket = ticket;
  }

  /** 用于日志/界面的 ip:port（不含 token/ticket）。 */
  address(): string {
    return `${this.ip}:${this.port}`;
  }

  /** 电脑名缺失时用 IP 兜底，避免界面出现空白标题。 */
  displayName(): string {
    return this.name.length > 0 ? this.name : this.ip;
  }

  /** 是否通过蓝牙票据发现（配对时无需 6 位码）。 */
  viaBluetooth(): boolean {
    return isValidBleTicket(this.ticket);
  }
}

/** GET /api/ping 的响应。 */
export class SyncPingInfo {
  service: string;
  version: number;
  name: string;

  constructor(service: string, version: number, name: string) {
    this.service = service;
    this.version = version;
    this.name = name;
  }
}

/** 配对响应中的远程中继配置。 */
export class SyncRelayConfig {
  host: string;
  port: number;
  room: string;

  constructor(host: string, port: number = SYNC_RELAY_PORT, room: string = '') {
    this.host = host;
    this.port = port;
    this.room = room;
  }

  isValid(): boolean {
    return isValidRelayHost(this.host) && isValidPort(this.port) &&
      isValidRelayRoom(this.room);
  }

  address(): string {
    return `${this.host}:${this.port}`;
  }
}

/** POST /api/pair 成功后的长期凭证（v2 增加 P2P 密钥、端口与中继）。 */
export class SyncPairCredentials {
  token: string;
  serverName: string;
  p2pKey: string;
  p2pPort: number;
  /** 直连候选：局域网 IPv4 → 公网 IPv6（就近原则）。 */
  p2pHosts: string[];
  relay: SyncRelayConfig | null;
  bleTicket: string;

  constructor(token: string, serverName: string, p2pKey: string = '',
    p2pPort: number = SYNC_P2P_PORT, relay: SyncRelayConfig | null = null,
    bleTicket: string = '', p2pHosts: string[] = []) {
    this.token = token;
    this.serverName = serverName;
    this.p2pKey = p2pKey;
    this.p2pPort = p2pPort;
    this.relay = relay;
    this.bleTicket = bleTicket;
    this.p2pHosts = p2pHosts;
  }
}

/** POST /api/upload 成功回执。 */
export class SyncUploadReceipt {
  saved: string;
  bytes: number;

  constructor(saved: string, bytes: number) {
    this.saved = saved;
    this.bytes = bytes;
  }
}

/** GET /api/status 的响应。 */
export class SyncRemoteStatus {
  paired: boolean;
  received: number;
  folder: string;

  constructor(paired: boolean, received: number, folder: string) {
    this.paired = paired;
    this.received = received;
    this.folder = folder;
  }
}

/** 连接/重连状态。 */
export enum SyncConnectionState {
  NOT_PAIRED = 0,
  CONNECTED = 1,
  TOKEN_INVALID = 2,
  FAILED = 3
}

/** 连接结果；UI 只需读取字段，不做异常分支。 */
export class SyncConnectionOutcome {
  state: SyncConnectionState;
  endpoint: SyncEndpoint | null;
  remote: SyncRemoteStatus | null;
  message: string;

  constructor(state: SyncConnectionState, endpoint: SyncEndpoint | null,
    remote: SyncRemoteStatus | null, message: string) {
    this.state = state;
    this.endpoint = endpoint;
    this.remote = remote;
    this.message = message;
  }
}

/** 手动同步进度（逐张上传，不含字节级进度）。 */
export class SyncProgress {
  current: number;
  total: number;
  fileName: string;

  constructor(current: number, total: number, fileName: string) {
    this.current = current;
    this.total = total;
    this.fileName = fileName;
  }
}

/** 单张照片上传失败。 */
export class SyncFailure {
  fileName: string;
  reason: string;

  constructor(fileName: string, reason: string) {
    this.fileName = fileName;
    this.reason = reason;
  }
}

/** 手动同步的最终结果。 */
export class SyncRunOutcome {
  total: number;
  succeeded: number;
  failures: SyncFailure[];
  abortedByAuth: boolean;
  message: string;

  constructor(total: number, succeeded: number, failures: SyncFailure[],
    abortedByAuth: boolean, message: string) {
    this.total = total;
    this.succeeded = succeeded;
    this.failures = failures;
    this.abortedByAuth = abortedByAuth;
    this.message = message;
  }
}

/** 同步模块统一异常基类，UI 可以直接展示 message。 */
export class SyncException extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'SyncException';
  }
}

export class SyncNetworkError extends SyncException {
  constructor(message: string) {
    super(message);
    this.name = 'SyncNetworkError';
  }
}

/** HTTP 401：token 无效或配对码错误。 */
export class SyncAuthError extends SyncException {
  readonly errorCode: string;

  constructor(errorCode: string) {
    super(syncAuthMessage(errorCode));
    this.name = 'SyncAuthError';
    this.errorCode = errorCode;
  }
}

/** 其他 HTTP 错误（400 文件名非法、413 文件过大、5xx 等）。 */
export class SyncHttpError extends SyncException {
  readonly statusCode: number;
  readonly errorCode: string;

  constructor(statusCode: number, errorCode: string) {
    super(syncHttpMessage(statusCode, errorCode));
    this.name = 'SyncHttpError';
    this.statusCode = statusCode;
    this.errorCode = errorCode;
  }
}

/** 响应不是合法 JSON，或字段不符合协议。 */
export class SyncProtocolError extends SyncException {
  constructor(message: string) {
    super(message);
    this.name = 'SyncProtocolError';
  }
}

/** 本地文件无法读取/大小无法确定/超过上限。 */
export class SyncFileError extends SyncException {
  constructor(message: string) {
    super(message);
    this.name = 'SyncFileError';
  }
}

interface DiscoveryReplyJson {
  service?: string;
  version?: number;
  name?: string;
  ip?: string;
  port?: number;
}

interface PingJson {
  service?: string;
  version?: number;
  name?: string;
}

interface RelayJson {
  host?: string;
  port?: number;
  room?: string;
}

interface PairJson {
  token?: string;
  serverName?: string;
  p2pKey?: string;
  p2pPort?: number;
  p2pHosts?: string[];
  relay?: RelayJson;
}

interface UploadJson {
  saved?: string;
  bytes?: number;
}

interface StatusJson {
  paired?: boolean;
  received?: number;
  folder?: string;
}

interface ErrorJson {
  error?: string;
}

interface PairRequestJson {
  code?: string;
  device: string;
  deviceId?: string;
  clientKey?: string;
  bleTicket?: string;
}

/** UTF-8 解码（发现回复、HTTP 响应）。 */
export function decodeUtf8(buffer: ArrayBuffer): string {
  const decoder = util.TextDecoder.create('utf-8', { ignoreBOM: true });
  return decoder.decodeToString(new Uint8Array(buffer), { stream: false });
}

/**
 * 解析电脑对 "LUMACRAFT_DISCOVER_V1" 的回复。
 *
 * @param senderIp UDP 数据包来源地址；部分实现可能不在 JSON 中回填 ip 字段。
 * @return 合法回复返回端点；任何不合法内容返回 null（发现阶段不抛异常）。
 */
export function parseDiscoveryReply(raw: string, senderIp: string): SyncEndpoint | null {
  if (raw.length === 0) {
    return null;
  }
  try {
    const json = JSON.parse(raw) as DiscoveryReplyJson;
    if (json === null || json === undefined) {
      return null;
    }
    const service = typeof json.service === 'string' ? json.service.trim() : '';
    if (service !== SYNC_SERVICE_NAME) {
      return null;
    }
    const version = typeof json.version === 'number' && Number.isFinite(json.version)
      ? json.version : 0;
    if (version < SYNC_VERSION) {
      return null;
    }
    const name = typeof json.name === 'string' ? json.name.trim() : '';
    const jsonIp = typeof json.ip === 'string' ? json.ip.trim() : '';
    const ip = jsonIp.length > 0 ? jsonIp : senderIp.trim();
    const port = typeof json.port === 'number' && Number.isFinite(json.port)
      ? Math.floor(json.port) : SYNC_HTTP_PORT;
    if (name.length === 0 || !isValidIpv4(ip) || !isValidPort(port)) {
      return null;
    }
    return new SyncEndpoint(name, ip, port);
  } catch (err) {
    return null;
  }
}

/**
 * 按 IP 去重，保留第一次出现的电脑；同一电脑的 UDP 与 BLE 结果合并时优先保留
 * 带蓝牙票据的端点（配对可免 6 位码）。
 */
export function dedupeEndpoints(endpoints: SyncEndpoint[]): SyncEndpoint[] {
  const byIp = new Map<string, SyncEndpoint>();
  const order: string[] = [];
  for (let i = 0; i < endpoints.length; i++) {
    const endpoint = endpoints[i];
    if (endpoint.ip.length === 0) {
      continue;
    }
    const existing = byIp.get(endpoint.ip);
    if (existing === undefined) {
      byIp.set(endpoint.ip, endpoint);
      order.push(endpoint.ip);
    } else if (existing.ticket.length === 0 && endpoint.ticket.length > 0) {
      // BLE 端点为同一台电脑补充一次性票据；名称优先保留 UDP 发现值。
      const merged = new SyncEndpoint(
        existing.name.length > 0 ? existing.name : endpoint.name,
        endpoint.ip, endpoint.port, endpoint.ticket);
      byIp.set(endpoint.ip, merged);
    }
  }
  const result: SyncEndpoint[] = [];
  for (let i = 0; i < order.length; i++) {
    const endpoint = byIp.get(order[i]);
    if (endpoint !== undefined) {
      result.push(endpoint);
    }
  }
  return result;
}

export function parsePingResponse(raw: string): SyncPingInfo {
  const json = parseObject<PingJson>(raw, 'ping');
  const service = typeof json.service === 'string' ? json.service.trim() : '';
  if (service !== SYNC_SERVICE_NAME) {
    throw new SyncProtocolError(`ping 响应 service 不匹配：${service}`);
  }
  const version = typeof json.version === 'number' && Number.isFinite(json.version)
    ? Math.floor(json.version) : 0;
  if (version < SYNC_VERSION) {
    throw new SyncProtocolError(`电脑端协议版本过低：${version}`);
  }
  const name = typeof json.name === 'string' ? json.name.trim() : '';
  if (name.length === 0) {
    throw new SyncProtocolError('ping 响应缺少电脑名');
  }
  return new SyncPingInfo(service, version, name);
}

/** 安装级设备 ID：16 字节随机数的小写十六进制（32 字符）。 */
function isValidDeviceId(value: string): boolean {
  if (value.length !== 32) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    const isDigit = code >= 48 && code <= 57;
    const isHexLetter = code >= 97 && code <= 102;
    if (!isDigit && !isHexLetter) {
      return false;
    }
  }
  return true;
}

/**
 * 构造 POST /api/pair 的 JSON 请求体（P2P v2）。
 *
 * code 与 bleTicket 至少提供一个；clientKey 为 32 字节随机数的小写十六进制，
 * 电脑据此与 serverKey 派生 p2pKey。空字段不写入 JSON。
 */
export function encodePairRequest(code: string, device: string,
  clientKey: string = '', bleTicket: string = '', deviceId: string = ''): string {
  const ticket = bleTicket.trim().toLowerCase();
  const normalizedCode = code.trim();
  if (normalizedCode.length === 0 && ticket.length === 0) {
    throw new SyncProtocolError('配对码与蓝牙票据至少提供一个');
  }
  if (ticket.length > 0 && !isValidBleTicket(ticket)) {
    throw new SyncProtocolError('bleTicket 必须是 16 位十六进制');
  }
  const request: PairRequestJson = { device: device };
  // 安装级设备 ID 只用于电脑区分同名设备；非密钥，不显示、不写日志。
  const normalizedDeviceId = deviceId.trim().toLowerCase();
  if (normalizedDeviceId.length > 0) {
    if (!isValidDeviceId(normalizedDeviceId)) {
      throw new SyncProtocolError('deviceId 必须是 32 位十六进制');
    }
    request.deviceId = normalizedDeviceId;
  }
  if (normalizedCode.length > 0) {
    request.code = normalizedCode;
  }
  if (clientKey.trim().length > 0) {
    const key = clientKey.trim().toLowerCase();
    if (!isValidHex64(key)) {
      throw new SyncProtocolError('clientKey 必须是 64 位十六进制');
    }
    request.clientKey = key;
  }
  if (ticket.length > 0) {
    request.bleTicket = ticket;
  }
  return JSON.stringify(request);
}

export function parsePairResponse(raw: string): SyncPairCredentials {
  const json = parseObject<PairJson>(raw, 'pair');
  const token = typeof json.token === 'string' ? json.token.trim() : '';
  if (!isValidToken(token)) {
    throw new SyncProtocolError('配对响应缺少有效的 64 位十六进制 token');
  }
  const rawName = typeof json.serverName === 'string' ? json.serverName.trim() : '';
  const serverName = rawName.length > 0 ? rawName : 'LumaCraft PC';
  const rawKey = typeof json.p2pKey === 'string' ? json.p2pKey.trim().toLowerCase() : '';
  if (rawKey.length > 0 && !isValidHex64(rawKey)) {
    throw new SyncProtocolError('配对响应 p2pKey 不是 64 位十六进制');
  }
  const rawPort = typeof json.p2pPort === 'number' && Number.isFinite(json.p2pPort)
    ? Math.floor(json.p2pPort) : 0;
  const p2pPort = isValidPort(rawPort) ? rawPort : SYNC_P2P_PORT;
  const relay = parseRelayConfig(json.relay);
  const hosts: string[] = [];
  const rawHosts = json.p2pHosts;
  if (rawHosts !== undefined && Array.isArray(rawHosts)) {
    for (let i = 0; i < rawHosts.length; i++) {
      const host = typeof rawHosts[i] === 'string' ? (rawHosts[i] as string).trim() : '';
      if (host.length > 0 && isValidIpHost(host) &&
        !host.toLowerCase().startsWith('fe80:') &&
        !hosts.some((value: string): boolean => value.toLowerCase() === host.toLowerCase())) {
        hosts.push(host);
      }
    }
  }
  return new SyncPairCredentials(token, serverName, rawKey, p2pPort, relay, '', hosts);
}

/** 解析配对响应里的 relay 对象；缺失或字段无效时返回 null。 */
export function parseRelayConfig(json: RelayJson | undefined): SyncRelayConfig | null {
  if (json === undefined || json === null) {
    return null;
  }
  const host = typeof json.host === 'string' ? json.host.trim() : '';
  const room = typeof json.room === 'string' ? json.room.trim().toLowerCase() : '';
  const port = typeof json.port === 'number' && Number.isFinite(json.port)
    ? Math.floor(json.port) : 0;
  if (!isValidRelayHost(host) || !isValidPort(port) || !isValidRelayRoom(room)) {
    return null;
  }
  return new SyncRelayConfig(host, port, room);
}

export function parseUploadResponse(raw: string): SyncUploadReceipt {
  const json = parseObject<UploadJson>(raw, 'upload');
  const saved = typeof json.saved === 'string' ? json.saved.trim() : '';
  if (saved.length === 0) {
    throw new SyncProtocolError('上传响应缺少文件名');
  }
  const bytes = typeof json.bytes === 'number' && Number.isFinite(json.bytes)
    ? Math.floor(json.bytes) : -1;
  if (bytes < 0) {
    throw new SyncProtocolError('上传响应缺少字节数');
  }
  return new SyncUploadReceipt(saved, bytes);
}

export function parseStatusResponse(raw: string): SyncRemoteStatus {
  const json = parseObject<StatusJson>(raw, 'status');
  const paired = typeof json.paired === 'boolean' ? json.paired : false;
  const rawReceived = typeof json.received === 'number' && Number.isFinite(json.received)
    ? Math.floor(json.received) : 0;
  const received = rawReceived > 0 ? rawReceived : 0;
  const folder = typeof json.folder === 'string' ? json.folder.trim() : '';
  return new SyncRemoteStatus(paired, received, folder);
}

/** 从错误响应中提取 {"error":"..."}，没有则返回空串。 */
export function parseErrorCode(raw: string): string {
  if (raw.length === 0) {
    return '';
  }
  try {
    const json = JSON.parse(raw) as ErrorJson;
    if (json === null || json === undefined) {
      return '';
    }
    return typeof json.error === 'string' ? json.error.trim() : '';
  } catch (err) {
    return '';
  }
}

// ---------------------------------------------------------------------
// 文件名
// ---------------------------------------------------------------------

/**
 * RFC 3986 percent-encode（UTF-8）。只保留 unreserved 字符，空格编码为 %20，
 * 不使用 URLEncoder 的 "+"（电脑端把 + 原样保留）。
 */
export function percentEncode(value: string): string {
  const encoder = util.TextEncoder.create('utf-8');
  const bytes = encoder.encodeInto(value);
  let builder = '';
  for (let i = 0; i < bytes.length; i++) {
    const code = bytes[i];
    if (isUnreservedCode(code)) {
      builder += String.fromCharCode(code);
    } else {
      const high = Math.floor(code / 16);
      const low = code % 16;
      builder += `%${HEX_DIGITS.charAt(high)}${HEX_DIGITS.charAt(low)}`;
    }
  }
  return builder;
}

/**
 * 生成可安全写入电脑文件系统的文件名。
 *
 * - 去掉客户端路径（只保留最后一段，防止 ../ 穿越）；
 * - 去掉控制字符，把 Windows 非法字符替换为下划线；
 * - 保留中文/空格（随后由 percentEncode 放进头部）；
 * - 空名或缺失扩展名时用 LumaCraft_时间戳 + jpg 兜底。
 */
export function sanitizeUploadFilename(raw: string): string {
  let leaf = raw;
  const slash = Math.max(leaf.lastIndexOf('/'), leaf.lastIndexOf('\\'));
  if (slash >= 0) {
    leaf = leaf.substring(slash + 1);
  }
  leaf = stripQueryAndFragment(leaf);
  let cleaned = '';
  for (let i = 0; i < leaf.length; i++) {
    const code = leaf.charCodeAt(i);
    let ch = leaf.charAt(i);
    if (code < 32 || code === 127 || isInvalidFilenameChar(ch)) {
      ch = '_';
    }
    cleaned += ch;
  }
  cleaned = trimEdgeChars(cleaned);
  if (cleaned.length > SYNC_MAX_FILENAME_LENGTH) {
    cleaned = trimEdgeChars(cleaned.substring(0, SYNC_MAX_FILENAME_LENGTH));
  }
  if (cleaned.length === 0) {
    return `LumaCraft_${timestampSuffix()}.jpg`;
  }
  if (hasUsableExtension(cleaned)) {
    return cleaned;
  }
  return `${cleaned}.jpg`;
}

/**
 * 电脑处理结果文件名清洗：去掉路径/控制字符，强制 png/jpg/webp 扩展名；
 * 其他扩展名按 Android 行为追加 `.jpg` 兜底。
 */
export function sanitizeResultFilename(raw: string): string {
  const cleaned = sanitizeUploadFilename(raw);
  const dot = cleaned.lastIndexOf('.');
  const extension = dot >= 0 ? cleaned.substring(dot + 1).toLowerCase() : '';
  if (extension === 'png' || extension === 'jpg' || extension === 'jpeg' ||
    extension === 'webp') {
    return cleaned;
  }
  return `${cleaned}.jpg`;
}

/**
 * 从系统照片选择器返回的 URI 提取展示文件名。
 * URI 末段可能是 percent-encoded UTF-8；解码失败时保留原文并交给 sanitize。
 */
export function filenameFromUri(uri: string): string {
  let path = stripQueryAndFragment(uri);
  const slash = path.lastIndexOf('/');
  let leaf = slash >= 0 ? path.substring(slash + 1) : path;
  if (leaf.length === 0) {
    leaf = `LumaCraft_${timestampSuffix()}.jpg`;
  } else if (leaf.indexOf('%') >= 0) {
    leaf = percentDecodeUtf8(leaf);
  }
  return sanitizeUploadFilename(leaf);
}

/** MIME → 文件扩展名；未知类型返回空串（调用方用 jpg 兜底）。 */
export function extensionForMime(mimeType: string): string {
  const normalized = mimeType.substring(0, mimeType.indexOf(';') >= 0
    ? mimeType.indexOf(';') : mimeType.length).trim().toLowerCase();
  switch (normalized) {
    case 'image/jpeg':
    case 'image/jpg':
      return 'jpg';
    case 'image/png':
      return 'png';
    case 'image/webp':
      return 'webp';
    case 'image/gif':
      return 'gif';
    case 'image/heic':
      return 'heic';
    case 'image/heif':
      return 'heif';
    case 'image/avif':
      return 'avif';
    default:
      return '';
  }
}

// ---------------------------------------------------------------------
// 校验
// ---------------------------------------------------------------------

/** 配对码固定 6 位数字。 */
export function isValidPairingCode(code: string): boolean {
  if (code.length !== SYNC_PAIR_CODE_LENGTH) {
    return false;
  }
  for (let i = 0; i < code.length; i++) {
    const ch = code.charAt(i);
    if (ch < '0' || ch > '9') {
      return false;
    }
  }
  return true;
}

/** 配对后电脑返回 64 位十六进制 token。 */
export function isValidToken(token: string): boolean {
  return TOKEN_PATTERN.test(token);
}

export function isValidIpv4(value: string): boolean {
  const parts = value.split('.');
  if (parts.length !== 4) {
    return false;
  }
  for (let i = 0; i < parts.length; i++) {
    const part = parts[i];
    if (part.length === 0 || part.length > 3) {
      return false;
    }
    for (let j = 0; j < part.length; j++) {
      const ch = part.charAt(j);
      if (ch < '0' || ch > '9') {
        return false;
      }
    }
    const numeric = Number(part);
    if (!Number.isFinite(numeric) || numeric < 0 || numeric > 255) {
      return false;
    }
  }
  return true;
}

/** IPv6 字面量（不做 DNS 解析）；支持去方括号与 zone id。 */
export function isValidIpv6(value: string): boolean {
  let host = value.trim();
  if (host.startsWith('[') && host.endsWith(']')) {
    host = host.substring(1, host.length - 1);
  }
  const zone = host.indexOf('%');
  if (zone >= 0) {
    host = host.substring(0, zone);
  }
  if (host.length === 0 || host.indexOf(':') < 0) {
    return false;
  }
  const pattern = new RegExp(
    '^(([0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}|' +
    '([0-9a-fA-F]{1,4}:){1,7}:|' +
    '([0-9a-fA-F]{1,4}:){1,6}:[0-9a-fA-F]{1,4}|' +
    '([0-9a-fA-F]{1,4}:){1,5}(:[0-9a-fA-F]{1,4}){1,2}|' +
    '([0-9a-fA-F]{1,4}:){1,4}(:[0-9a-fA-F]{1,4}){1,3}|' +
    '([0-9a-fA-F]{1,4}:){1,3}(:[0-9a-fA-F]{1,4}){1,4}|' +
    '([0-9a-fA-F]{1,4}:){1,2}(:[0-9a-fA-F]{1,4}){1,5}|' +
    '[0-9a-fA-F]{1,4}:((:[0-9a-fA-F]{1,4}){1,6})|' +
    ':((:[0-9a-fA-F]{1,4}){1,7}|:))$');
  return pattern.test(host);
}

export function isValidIpHost(value: string): boolean {
  return isValidIpv4(value) || isValidIpv6(value);
}

export function isValidPort(port: number): boolean {
  return Number.isFinite(port) && port >= 1 && port <= 65535 && Math.floor(port) === port;
}

/** 错误码 → 可读文案（不包含任何凭证）。 */
export function syncAuthMessage(errorCode: string): string {
  if (errorCode === 'invalid_code') {
    return '配对码错误或已过期';
  }
  if (errorCode === 'too_many_attempts') {
    return '尝试次数过多，请稍后再试';
  }
  if (errorCode === 'invalid_token') {
    return '配对凭证已失效，请重新配对';
  }
  return '认证失败';
}

export function syncHttpMessage(statusCode: number, errorCode: string): string {
  if (errorCode === 'invalid_filename') {
    return '电脑端拒绝了文件名（文件名非法）';
  }
  if (errorCode === 'missing_content_length') {
    return '上传请求缺少文件大小';
  }
  if (errorCode === 'too_large') {
    return '文件超过 4 GB，电脑端拒绝接收';
  }
  if (errorCode === 'too_many_attempts') {
    return '尝试次数过多，请稍后再试';
  }
  if (errorCode === 'not_found') {
    return '电脑端不支持该接口，请确认 LumaCraft Studio 版本与同步协议一致';
  }
  if (errorCode === 'save_failed') {
    return '电脑端保存文件失败，请检查电脑磁盘空间与目标目录权限';
  }
  if (errorCode === 'internal_error') {
    return '电脑端内部错误，请稍后重试';
  }
  if (errorCode.length > 0) {
    return `电脑端返回错误：${errorCode}`;
  }
  return `电脑端返回 HTTP ${statusCode}`;
}

// ---------------------------------------------------------------------
// 内部实现
// ---------------------------------------------------------------------

function parseObject<T>(raw: string, api: string): T {
  if (raw.trim().length === 0) {
    throw new SyncProtocolError(`${api} 响应为空`);
  }
  try {
    const parsed = JSON.parse(raw) as T;
    if (parsed === null || parsed === undefined) {
      throw new Error('null');
    }
    return parsed;
  } catch (err) {
    throw new SyncProtocolError(`${api} 响应不是有效 JSON`);
  }
}

function isUnreservedCode(code: number): boolean {
  return (code >= 65 && code <= 90) ||
    (code >= 97 && code <= 122) ||
    (code >= 48 && code <= 57) ||
    code === 45 || code === 95 || code === 46 || code === 126;
}

function isInvalidFilenameChar(ch: string): boolean {
  return ch === '\\' || ch === '/' || ch === ':' || ch === '*' || ch === '?' ||
    ch === '"' || ch === '<' || ch === '>' || ch === '|';
}

function trimEdgeChars(value: string): string {
  let start = 0;
  let end = value.length;
  while (start < end && isEdgeChar(value.charAt(start))) {
    start++;
  }
  while (end > start && isEdgeChar(value.charAt(end - 1))) {
    end--;
  }
  return value.substring(start, end);
}

function isEdgeChar(ch: string): boolean {
  return ch === ' ' || ch === '.' || ch === '_';
}

function hasUsableExtension(name: string): boolean {
  const dot = name.lastIndexOf('.');
  if (dot <= 0 || dot >= name.length - 1) {
    return false;
  }
  const extension = name.substring(dot + 1);
  if (extension.length < 1 || extension.length > SYNC_MAX_EXTENSION_LENGTH) {
    return false;
  }
  for (let i = 0; i < extension.length; i++) {
    const ch = extension.charCodeAt(i);
    const isDigit = ch >= 48 && ch <= 57;
    const isUpper = ch >= 65 && ch <= 90;
    const isLower = ch >= 97 && ch <= 122;
    if (!isDigit && !isUpper && !isLower) {
      return false;
    }
  }
  return true;
}

function stripQueryAndFragment(value: string): string {
  let result = value;
  const query = result.indexOf('?');
  if (query >= 0) {
    result = result.substring(0, query);
  }
  const fragment = result.indexOf('#');
  if (fragment >= 0) {
    result = result.substring(0, fragment);
  }
  return result;
}

function percentDecodeUtf8(value: string): string {
  const bytes: number[] = [];
  const encoder = util.TextEncoder.create('utf-8');
  let i = 0;
  while (i < value.length) {
    const ch = value.charAt(i);
    if (ch === '%' && i + 2 < value.length) {
      const high = hexValue(value.charAt(i + 1));
      const low = hexValue(value.charAt(i + 2));
      if (high >= 0 && low >= 0) {
        bytes.push(high * 16 + low);
        i += 3;
        continue;
      }
    }
    const encoded = encoder.encodeInto(ch);
    for (let j = 0; j < encoded.length; j++) {
      bytes.push(encoded[j]);
    }
    i++;
  }
  try {
    const decoder = util.TextDecoder.create('utf-8', { ignoreBOM: true });
    return decoder.decodeToString(new Uint8Array(bytes), { stream: false });
  } catch (err) {
    return value;
  }
}

function hexValue(ch: string): number {
  const code = ch.charCodeAt(0);
  if (code >= 48 && code <= 57) {
    return code - 48;
  }
  if (code >= 65 && code <= 70) {
    return code - 55;
  }
  if (code >= 97 && code <= 102) {
    return code - 87;
  }
  return -1;
}

function pad2(value: number): string {
  return value < 10 ? `0${value}` : `${value}`;
}

function pad3(value: number): string {
  if (value < 10) {
    return `00${value}`;
  }
  return value < 100 ? `0${value}` : `${value}`;
}

/** 兜底文件名使用本机时间；格式与相机命名风格一致。 */
export function timestampSuffix(): string {
  try {
    const d = new Date();
    return `${d.getFullYear()}${pad2(d.getMonth() + 1)}${pad2(d.getDate())}_` +
      `${pad2(d.getHours())}${pad2(d.getMinutes())}${pad2(d.getSeconds())}_${pad3(d.getMilliseconds())}`;
  } catch (err) {
    return `${Date.now()}`;
  }
}
