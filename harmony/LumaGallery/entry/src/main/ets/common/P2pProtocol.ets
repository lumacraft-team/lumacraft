import { util } from '@kit.ArkTS';

/**
 * LCP2 P2P v2 协议的纯逻辑层（docs/p2p-v2.md）。
 *
 * 与 Android SyncProtocol.kt / SecureP2pClient.kt 对齐：
 * - LCF2 12 字节帧头、AES-GCM 加密帧布局、64 KiB 分片；
 * - HELLO/CHALLENGE/AUTH/AUTH_OK 握手消息类型与工作流/任务消息类型；
 * - 中继首行 `LCP2-RELAY <room> phone\n`；
 * - BLE Manufacturer Data（Company ID 0xFFFF）`"L2B1" || IPv4 || port u16 BE || ticket(8)`。
 *
 * 本文件不依赖网络/文件/UI，便于构建期静态检查和后续复用。
 * 所有解析函数对损坏/恶意输入做防御：长度先校验上限再分配内存。
 */

export const P2P_DEFAULT_PORT: number = 47823;
export const P2P_RELAY_DEFAULT_PORT: number = 47824;
export const P2P_CHUNK_SIZE: number = 64 * 1024;
export const P2P_MAX_FILE_BYTES: number = 4 * 1024 * 1024 * 1024;
export const P2P_MAX_RESULT_BYTES: number = 4 * 1024 * 1024 * 1024;
export const P2P_MAX_FRAME_PAYLOAD: number = 1024 * 1024 + 64;
export const P2P_MAX_BATCH_PHOTOS: number = 50;
export const P2P_FRAME_HEADER_BYTES: number = 12;
export const P2P_NONCE_BYTES: number = 12;
export const P2P_NONCE_PREFIX_BYTES: number = 4;
export const P2P_TAG_BYTES: number = 16;
export const P2P_FLAG_ENCRYPTED: number = 1;
export const P2P_CONNECT_TIMEOUT_MS: number = 15000;
export const P2P_HANDSHAKE_TIMEOUT_MS: number = 15000;
export const P2P_IDLE_TIMEOUT_MS: number = 5 * 60 * 1000;
export const P2P_RELAY_WAIT_TIMEOUT_MS: number = 65000;
export const P2P_MAX_WORKFLOWS: number = 500;
export const P2P_WORKFLOW_ID_MAX_LENGTH: number = 128;
export const P2P_MAX_ALBUM_ITEMS: number = 600;
export const P2P_MAX_PC_RESULTS: number = 200;
export const P2P_THUMB_MAX_BYTES: number = 2 * 1024 * 1024;
export const P2P_THUMB_MAX_SIZE: number = 480;

export const BLE_MANUFACTURER_ID: number = 0xFFFF;
export const BLE_SERVICE_PREFIX: string = 'L2B1';
export const BLE_TICKET_HEX_LENGTH: number = 16;
export const BLE_SCAN_WINDOW_MS: number = 5000;

/** LCP2 帧类型（docs/p2p-v2.md 3.4）。 */
export enum P2pType {
  HELLO = 1,
  CHALLENGE = 2,
  AUTH = 3,
  AUTH_OK = 4,
  ERROR = 5,
  LIST_WORKFLOWS = 10,
  WORKFLOWS = 11,
  LIST_RESULTS = 12,
  PC_RESULTS = 13,
  GET_RESULT = 14,
  LIST_ALBUM = 15,
  ALBUM_FILES = 16,
  GET_ALBUM_FILE = 17,
  GET_THUMB = 18,
  PUT_BEGIN = 20,
  PUT_CHUNK = 21,
  PUT_END = 22,
  ACK = 23,
  JOB_ACCEPTED = 30,
  JOB_PROGRESS = 31,
  RESULT_BEGIN = 32,
  RESULT_CHUNK = 33,
  RESULT_END = 34,
  JOB_ERROR = 35,
  CANCEL = 40
}

/** P2P 单文件处理阶段（UI 用于显示“上传原图/电脑处理中/接收结果/保存到相册”）。 */
export enum P2pStage {
  CONNECTING = 0,
  UPLOADING = 1,
  PROCESSING = 2,
  DOWNLOADING = 3,
  SAVING = 4,
  DONE = 5
}

/** P2P 模块统一异常基类。 */
export class P2pException extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'P2pException';
  }
}

/** 帧/JSON/分片格式不符合协议。 */
export class P2pProtocolError extends P2pException {
  constructor(message: string) {
    super(message);
    this.name = 'P2pProtocolError';
  }
}

/** 连接失败、断开或超时。 */
export class P2pNetworkError extends P2pException {
  constructor(message: string) {
    super(message);
    this.name = 'P2pNetworkError';
  }
}

/** P2P 密钥不匹配/认证失败；UI 应提示重新配对。 */
export class P2pAuthError extends P2pException {
  readonly code: string;

  constructor(message: string, code: string = 'auth_failed') {
    super(message);
    this.name = 'P2pAuthError';
    this.code = code;
  }
}

/** 电脑通过 ERROR 帧返回的业务错误。 */
export class P2pRemoteError extends P2pException {
  readonly code: string;

  constructor(code: string, message: string) {
    super(message.length > 0 ? message : '电脑处理失败');
    this.name = 'P2pRemoteError';
    this.code = code;
  }
}

/** 电脑通过 JOB_ERROR 帧返回的处理失败（不删除原图）。 */
export class P2pJobError extends P2pException {
  readonly jobId: string;

  constructor(jobId: string, message: string) {
    super(message.length > 0 ? message : '电脑处理失败');
    this.name = 'P2pJobError';
    this.jobId = jobId;
  }
}

// ---------------------------------------------------------------------
// 编码 / 十六进制
// ---------------------------------------------------------------------

const HEX_LOWER: string = '0123456789abcdef';

export function utf8Encode(value: string): Uint8Array {
  const encoder = util.TextEncoder.create('utf-8');
  return encoder.encodeInto(value);
}

export function utf8Decode(bytes: Uint8Array): string {
  const decoder = util.TextDecoder.create('utf-8', { ignoreBOM: true });
  return decoder.decodeToString(bytes, { stream: false });
}

export function bytesToHex(bytes: Uint8Array): string {
  let out = '';
  for (let i = 0; i < bytes.length; i++) {
    const value = bytes[i] & 0xFF;
    out += HEX_LOWER.charAt(value >>> 4);
    out += HEX_LOWER.charAt(value & 0x0F);
  }
  return out;
}

/** 十六进制 → 字节；长度奇数或含非十六进制字符返回 null。 */
export function hexToBytes(hex: string): Uint8Array | null {
  const value = hex.trim();
  if (value.length % 2 !== 0) {
    return null;
  }
  const out = new Uint8Array(value.length / 2);
  for (let i = 0; i < out.length; i++) {
    const high = hexDigit(value.charAt(i * 2));
    const low = hexDigit(value.charAt(i * 2 + 1));
    if (high < 0 || low < 0) {
      return null;
    }
    out[i] = (high << 4) | low;
  }
  return out;
}

export function hexToBytesStrict(hex: string): Uint8Array {
  const bytes = hexToBytes(hex);
  if (bytes === null) {
    throw new P2pProtocolError('无效的十六进制字符串');
  }
  return bytes;
}

export function isHexOfLength(value: string, length: number): boolean {
  if (value.length !== length) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    if (hexDigit(value.charAt(i)) < 0) {
      return false;
    }
  }
  return true;
}

export function isValidHex64(value: string): boolean {
  return isHexOfLength(value, 64);
}

export function isValidBleTicket(ticket: string): boolean {
  return isHexOfLength(ticket, BLE_TICKET_HEX_LENGTH);
}

export function isValidRelayRoom(room: string): boolean {
  return isHexOfLength(room, 8);
}

/** 中继地址允许 IPv4 或普通主机名（不含空白/斜杠/反斜杠）。 */
export function isValidRelayHost(host: string): boolean {
  const value = host.trim();
  if (value.length === 0 || value.length > 253) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    const ch = value.charAt(i);
    const code = value.charCodeAt(i);
    const isAlphaNum = (code >= 48 && code <= 57) || (code >= 65 && code <= 90) ||
      (code >= 97 && code <= 122);
    if (!isAlphaNum && ch !== '.' && ch !== '-' && ch !== '_') {
      return false;
    }
  }
  return true;
}

/** p2pKey 前 8 位十六进制，仅用于日志/界面，绝不打印完整密钥。 */
export function p2pKeyId(p2pKeyHex: string): string {
  return p2pKeyHex.trim().toLowerCase().substring(0, 8);
}

/** 定长比较（字符串），避免明显的时序侧信道。 */
export function constantTimeEquals(a: string, b: string): boolean {
  if (a.length !== b.length) {
    return false;
  }
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  }
  return diff === 0;
}

/** 工作流 id = 电脑端文件名；禁止路径分隔符、控制字符与 ".."。 */
export function isSafeWorkflowId(id: string): boolean {
  if (id.length === 0 || id.length > P2P_WORKFLOW_ID_MAX_LENGTH) {
    return false;
  }
  if (id.indexOf('..') >= 0 || id.indexOf('/') >= 0 || id.indexOf('\\') >= 0) {
    return false;
  }
  for (let i = 0; i < id.length; i++) {
    const code = id.charCodeAt(i);
    if (code < 32 || code === 127) {
      return false;
    }
  }
  return true;
}

function hexDigit(ch: string): number {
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

/** 拼接若干字节数组。 */
export function concatBytes(parts: Uint8Array[]): Uint8Array {
  let total = 0;
  for (let i = 0; i < parts.length; i++) {
    total += parts[i].length;
  }
  const out = new Uint8Array(total);
  let offset = 0;
  for (let i = 0; i < parts.length; i++) {
    out.set(parts[i], offset);
    offset += parts[i].length;
  }
  return out;
}

// ---------------------------------------------------------------------
// 帧头 / nonce / 分片
// ---------------------------------------------------------------------

export class P2pFrameHeader {
  type: number = 0;
  flags: number = 0;
  payloadLength: number = 0;

  encrypted(): boolean {
    return (this.flags & P2P_FLAG_ENCRYPTED) !== 0;
  }
}

/** 构造 12 字节明文帧头；参数非法时抛 P2pProtocolError。 */
export function encodeFrameHeader(type: number, flags: number, payloadLength: number): Uint8Array {
  if (!Number.isFinite(type) || type < 0 || type > 255) {
    throw new P2pProtocolError(`帧类型越界：${type}`);
  }
  if (!Number.isFinite(flags) || flags < 0 || flags > 255) {
    throw new P2pProtocolError(`flags 越界：${flags}`);
  }
  if (!Number.isFinite(payloadLength) || payloadLength < 0 ||
    payloadLength > P2P_MAX_FRAME_PAYLOAD) {
    throw new P2pProtocolError('payload 超过上限');
  }
  const header = new Uint8Array(P2P_FRAME_HEADER_BYTES);
  header[0] = 0x4C; // L
  header[1] = 0x43; // C
  header[2] = 0x46; // F
  header[3] = 0x32; // 2
  header[4] = type;
  header[5] = flags;
  // 6..7 保留必须为 0。
  header[8] = (payloadLength >>> 24) & 0xFF;
  header[9] = (payloadLength >>> 16) & 0xFF;
  header[10] = (payloadLength >>> 8) & 0xFF;
  header[11] = payloadLength & 0xFF;
  return header;
}

/** 解析前 12 字节帧头；魔数/保留位/长度不合法返回 null。 */
export function parseFrameHeader(bytes: Uint8Array): P2pFrameHeader | null {
  if (bytes.length < P2P_FRAME_HEADER_BYTES) {
    return null;
  }
  if (bytes[0] !== 0x4C || bytes[1] !== 0x43 || bytes[2] !== 0x46 || bytes[3] !== 0x32) {
    return null;
  }
  if (bytes[6] !== 0 || bytes[7] !== 0) {
    return null;
  }
  const header = new P2pFrameHeader();
  header.type = bytes[4] & 0xFF;
  header.flags = bytes[5] & 0xFF;
  header.payloadLength = readUint32BE(bytes, 8);
  if (header.payloadLength > P2P_MAX_FRAME_PAYLOAD) {
    return null;
  }
  return header;
}

/** AES-GCM nonce = 4 字节发送方前缀 || 8 字节计数器 BE；计数器从 1 开始。 */
export function buildNonce(prefix: Uint8Array, counter: number): Uint8Array {
  if (prefix.length !== P2P_NONCE_PREFIX_BYTES) {
    throw new P2pProtocolError('nonce 前缀必须 4 字节');
  }
  if (!Number.isFinite(counter) || counter <= 0 || counter > Number.MAX_SAFE_INTEGER) {
    throw new P2pProtocolError('帧计数器非法');
  }
  const nonce = new Uint8Array(P2P_NONCE_BYTES);
  nonce.set(prefix, 0);
  writeUint64BE(nonce, 4, counter);
  return nonce;
}

export function nonceCounter(nonce: Uint8Array): number {
  if (nonce.length !== P2P_NONCE_BYTES) {
    throw new P2pProtocolError('nonce 必须 12 字节');
  }
  const high = readUint32BE(nonce, 4);
  const low = readUint32BE(nonce, 8);
  const value = high * 0x100000000 + low;
  if (!Number.isSafeInteger(value)) {
    throw new P2pProtocolError('nonce 计数器超出安全整数范围');
  }
  return value;
}

export function readUint32BE(bytes: Uint8Array, offset: number): number {
  return (((bytes[offset] & 0xFF) << 24) |
    ((bytes[offset + 1] & 0xFF) << 16) |
    ((bytes[offset + 2] & 0xFF) << 8) |
    (bytes[offset + 3] & 0xFF)) >>> 0;
}

export function writeUint32BE(target: Uint8Array, offset: number, value: number): void {
  const safe = value >>> 0;
  target[offset] = (safe >>> 24) & 0xFF;
  target[offset + 1] = (safe >>> 16) & 0xFF;
  target[offset + 2] = (safe >>> 8) & 0xFF;
  target[offset + 3] = safe & 0xFF;
}

function writeUint64BE(target: Uint8Array, offset: number, value: number): void {
  const high = Math.floor(value / 0x100000000);
  const low = value % 0x100000000;
  writeUint32BE(target, offset, high);
  writeUint32BE(target, offset + 4, low);
}

/** CRC32（IEEE 802.3），返回 0..2^32-1 的无符号数值。 */
export function crc32(data: Uint8Array): number {
  let crc = 0xFFFFFFFF;
  for (let i = 0; i < data.length; i++) {
    crc ^= data[i] & 0xFF;
    for (let bit = 0; bit < 8; bit++) {
      if ((crc & 1) !== 0) {
        crc = (crc >>> 1) ^ 0xEDB88320;
      } else {
        crc = crc >>> 1;
      }
    }
  }
  return (crc ^ 0xFFFFFFFF) >>> 0;
}

/** 上传/结果分片二进制明文：index u32 BE + dataLen u32 BE + crc32 u32 BE + data。 */
export function encodeChunk(index: number, data: Uint8Array): Uint8Array {
  if (!Number.isFinite(index) || index < 0) {
    throw new P2pProtocolError('分片下标必须为非负整数');
  }
  const out = new Uint8Array(12 + data.length);
  writeUint32BE(out, 0, index);
  writeUint32BE(out, 4, data.length);
  writeUint32BE(out, 8, crc32(data));
  out.set(data, 12);
  return out;
}

export class P2pChunk {
  index: number = 0;
  dataLength: number = 0;
  crc32: number = 0;
  data: Uint8Array = new Uint8Array(0);
}

/** 解析分片；长度越界或 CRC 不符返回 null（调用方按 bad_frame 处理）。 */
export function parseChunk(payload: Uint8Array): P2pChunk | null {
  if (payload.length < 12) {
    return null;
  }
  const index = readUint32BE(payload, 0);
  const dataLength = readUint32BE(payload, 4);
  const expectedCrc = readUint32BE(payload, 8);
  if (dataLength > payload.length - 12) {
    return null;
  }
  if (payload.length - 12 !== dataLength) {
    return null;
  }
  const data = new Uint8Array(dataLength);
  data.set(payload.subarray(12));
  if (crc32(data) !== expectedCrc) {
    return null;
  }
  const chunk = new P2pChunk();
  chunk.index = index;
  chunk.dataLength = dataLength;
  chunk.crc32 = expectedCrc;
  chunk.data = data;
  return chunk;
}

// ---------------------------------------------------------------------
// 中继
// ---------------------------------------------------------------------

export function encodeRelayHello(room: string, role: string): string {
  if (!isValidRelayRoom(room)) {
    throw new P2pProtocolError('中继房间号必须是 8 位十六进制');
  }
  if (role !== 'pc' && role !== 'phone') {
    throw new P2pProtocolError('中继角色只能是 pc/phone');
  }
  return `LCP2-RELAY ${room.toLowerCase()} ${role}\n`;
}

// ---------------------------------------------------------------------
// BLE 广播
// ---------------------------------------------------------------------

/** 解析出的 BLE 配对信息（尚未绑定到某台电脑）。 */
export class BleDevice {
  name: string = '';
  ip: string = '';
  port: number = 0;
  ticket: string = '';
  rssi: number = 0;
}

/**
 * 从原始广播数据解析 Manufacturer Data 0xFFFF 的 L2B1 载荷。
 *
 * HarmonyOS ScanResult.data 是完整 AD 结构（[len][type][data...]）；少数实现
 * 可能直接给出厂商数据载荷，因此同时支持直接以 "L2B1" 开头的裸载荷。
 */
export function parseBleManufacturerData(data: ArrayBuffer, name: string,
  rssi: number): BleDevice | null {
  const bytes = new Uint8Array(data);
  let offset = 0;
  while (offset + 1 < bytes.length) {
    const length = bytes[offset] & 0xFF;
    if (length === 0) {
      break;
    }
    const end = offset + 1 + length;
    if (end > bytes.length) {
      break;
    }
    const type = bytes[offset + 1] & 0xFF;
    if (type === 0xFF && length >= 3) {
      const payloadStart = offset + 2;
      const payloadLength = length - 1;
      if (payloadLength >= 18) {
        const companyId = (bytes[payloadStart] & 0xFF) |
          ((bytes[payloadStart + 1] & 0xFF) << 8);
        if (companyId === BLE_MANUFACTURER_ID) {
          const parsed = parseBlePayload(bytes.subarray(payloadStart + 2),
            payloadLength - 2, name, rssi);
          if (parsed !== null) {
            return parsed;
          }
        }
      }
    }
    offset = end;
  }
  // 兼容直接给出“厂商 ID + 载荷”的实现（无 AD 长度/类型字节）。
  if (bytes.length >= 20 && bytes[0] === 0xFF && bytes[1] === 0xFF) {
    const parsed = parseBlePayload(bytes.subarray(2), bytes.length - 2, name, rssi);
    if (parsed !== null) {
      return parsed;
    }
  }
  // 兼容直接给出厂商载荷的实现。
  return parseBlePayload(bytes, bytes.length, name, rssi);
}

function parseBlePayload(payload: Uint8Array, length: number, name: string,
  rssi: number): BleDevice | null {
  if (length < 18 || payload.length < 18) {
    return null;
  }
  if (payload[0] !== 0x4C || payload[1] !== 0x32 || payload[2] !== 0x42 ||
    payload[3] !== 0x31) { // "L2B1"
    return null;
  }
  const ip = `${payload[4] & 0xFF}.${payload[5] & 0xFF}.${payload[6] & 0xFF}.${payload[7] & 0xFF}`;
  const port = ((payload[8] & 0xFF) << 8) | (payload[9] & 0xFF);
  if (port < 1 || port > 65535) {
    return null;
  }
  const ticket = bytesToHex(payload.subarray(10, 18));
  if (!isValidBleTicket(ticket)) {
    return null;
  }
  const device = new BleDevice();
  const trimmedName = name.trim();
  device.name = trimmedName.length > 0 ? trimmedName.substring(0, 80) : 'LumaCraft PC（蓝牙）';
  device.ip = ip;
  device.port = port;
  device.ticket = ticket;
  device.rssi = rssi;
  return device;
}

// ---------------------------------------------------------------------
// 消息 JSON 解析
// ---------------------------------------------------------------------

export class P2pWorkflow {
  id: string = '';
  name: string = '';
  description: string = '';

  displayName(): string {
    return this.name.length > 0 ? this.name : this.id;
  }
}

interface WorkflowJson {
  id?: string;
  name?: string;
  description?: string;
}

interface WorkflowsJson {
  workflows?: WorkflowJson[];
}

/** 解析 WORKFLOWS；不合法的条目直接跳过，最多保留 500 个。 */
export function parseWorkflows(raw: string): P2pWorkflow[] {
  const json = parseJsonObject<WorkflowsJson>(raw, 'WORKFLOWS');
  const result: P2pWorkflow[] = [];
  const list = json.workflows;
  if (list === undefined || !Array.isArray(list)) {
    return result;
  }
  for (let i = 0; i < list.length && result.length < P2P_MAX_WORKFLOWS; i++) {
    const item = list[i];
    if (item === null || item === undefined) {
      continue;
    }
    const id = typeof item.id === 'string' ? item.id.trim() : '';
    if (!isSafeWorkflowId(id)) {
      continue;
    }
    const workflow = new P2pWorkflow();
    workflow.id = id;
    const rawName = typeof item.name === 'string' ? item.name.trim() : '';
    workflow.name = rawName.length <= 120 ? rawName : rawName.substring(0, 120);
    const rawDescription = typeof item.description === 'string' ? item.description.trim() : '';
    workflow.description = rawDescription.length <= 500
      ? rawDescription : rawDescription.substring(0, 500);
    if (workflow.name.length === 0) {
      workflow.name = id;
    }
    result.push(workflow);
  }
  return result;
}

/**
 * 电脑相册（Pictures）或“处理结果”文件夹中的一项。
 * kind = album | result；id 对相册是相对路径，对结果是 32 位十六进制 jobId。
 */
export class PcMediaItem {
  kind: string = 'album';
  id: string = '';
  name: string = '';
  size: number = 0;
  isVideo: boolean = false;
  modifiedMs: number = 0;
}

/** 相册文件相对路径校验（与电脑端 GET_ALBUM_FILE / GET_THUMB 规则一致）。 */
export function isSafeMediaId(id: string): boolean {
  if (id.length === 0 || id.length > 1024) {
    return false;
  }
  return id.indexOf('..') < 0;
}

/** 处理结果 id 固定为 32 位十六进制 jobId。 */
export function isSafeResultId(id: string): boolean {
  return isHexOfLength(id, 32);
}

interface MediaItemJson {
  id?: string;
  name?: string;
  fileName?: string;
  size?: number;
  mtimeMs?: number;
  isVideo?: boolean;
}

interface MediaListJson {
  items?: MediaItemJson[];
}

/** 解析 ALBUM_FILES；不合法条目直接跳过，最多保留 600 个。 */
export function parsePcAlbum(raw: string): PcMediaItem[] {
  const json = parseJsonObject<MediaListJson>(raw, 'ALBUM_FILES');
  const result: PcMediaItem[] = [];
  const list = json.items;
  if (list === undefined || !Array.isArray(list)) {
    return result;
  }
  for (let i = 0; i < list.length && result.length < P2P_MAX_ALBUM_ITEMS; i++) {
    const item = list[i];
    if (item === null || item === undefined) {
      continue;
    }
    const id = typeof item.id === 'string' ? item.id.trim() : '';
    if (!isSafeMediaId(id)) {
      continue;
    }
    const size = typeof item.size === 'number' && Number.isFinite(item.size)
      ? Math.floor(item.size) : -1;
    if (size <= 0 || size > P2P_MAX_RESULT_BYTES) {
      continue;
    }
    const rawName = typeof item.name === 'string' ? item.name.trim() : '';
    const media = new PcMediaItem();
    media.kind = 'album';
    media.id = id;
    media.name = rawName.length > 0
      ? (rawName.length <= 180 ? rawName : rawName.substring(0, 180)) : id;
    media.size = size;
    media.isVideo = item.isVideo === true;
    media.modifiedMs = typeof item.mtimeMs === 'number' && Number.isFinite(item.mtimeMs)
      ? Math.floor(item.mtimeMs) : 0;
    result.push(media);
  }
  return result;
}

/** 解析 PC_RESULTS；id 必须是 32 位十六进制 jobId。 */
export function parsePcResults(raw: string): PcMediaItem[] {
  const json = parseJsonObject<MediaListJson>(raw, 'PC_RESULTS');
  const result: PcMediaItem[] = [];
  const list = json.items;
  if (list === undefined || !Array.isArray(list)) {
    return result;
  }
  for (let i = 0; i < list.length && result.length < P2P_MAX_PC_RESULTS; i++) {
    const item = list[i];
    if (item === null || item === undefined) {
      continue;
    }
    const id = typeof item.id === 'string' ? item.id.trim().toLowerCase() : '';
    if (!isSafeResultId(id)) {
      continue;
    }
    const size = typeof item.size === 'number' && Number.isFinite(item.size)
      ? Math.floor(item.size) : -1;
    if (size <= 0 || size > P2P_MAX_RESULT_BYTES) {
      continue;
    }
    const rawFileName = typeof item.fileName === 'string' ? item.fileName.trim() : '';
    const rawName = rawFileName.length > 0 ? rawFileName
      : (typeof item.name === 'string' ? item.name.trim() : '');
    const media = new PcMediaItem();
    media.kind = 'result';
    media.id = id;
    media.name = rawName.length > 0
      ? (rawName.length <= 180 ? rawName : rawName.substring(0, 180)) : id;
    media.size = size;
    media.isVideo = false;
    media.modifiedMs = 0;
    result.push(media);
  }
  return result;
}

export class P2pAck {
  transferId: string = '';
  receivedBytes: number = 0;
  nextChunk: number = 0;
  complete: boolean = false;
  saved: string = '';
  jobId: string = '';
}

interface AckJson {
  transferId?: string;
  receivedBytes?: number;
  nextChunk?: number;
  complete?: boolean;
  saved?: string;
  jobId?: string;
}

export function parseAck(raw: string): P2pAck {
  const json = parseJsonObject<AckJson>(raw, 'ACK');
  const ack = new P2pAck();
  ack.transferId = typeof json.transferId === 'string' ? json.transferId.trim() : '';
  const received = typeof json.receivedBytes === 'number' && Number.isFinite(json.receivedBytes)
    ? Math.floor(json.receivedBytes) : -1;
  const nextChunk = typeof json.nextChunk === 'number' && Number.isFinite(json.nextChunk)
    ? Math.floor(json.nextChunk) : -1;
  if (received < 0 || nextChunk < 0) {
    throw new P2pProtocolError('ACK 字段无效');
  }
  ack.receivedBytes = received;
  ack.nextChunk = nextChunk;
  ack.complete = json.complete === true;
  ack.saved = typeof json.saved === 'string' ? json.saved.trim() : '';
  ack.jobId = typeof json.jobId === 'string' ? json.jobId.trim() : '';
  return ack;
}

export class P2pResultBegin {
  jobId: string = '';
  fileName: string = '';
  size: number = 0;
  sha256: string = '';
  chunkSize: number = P2P_CHUNK_SIZE;
}

interface ResultBeginJson {
  jobId?: string;
  fileName?: string;
  size?: number;
  sha256?: string;
  chunkSize?: number;
}

export function parseResultBegin(raw: string): P2pResultBegin {
  const json = parseJsonObject<ResultBeginJson>(raw, 'RESULT_BEGIN');
  const size = typeof json.size === 'number' && Number.isFinite(json.size)
    ? Math.floor(json.size) : -1;
  if (size <= 0 || size > P2P_MAX_RESULT_BYTES) {
    throw new P2pProtocolError('结果大小无效');
  }
  const sha256 = typeof json.sha256 === 'string' ? json.sha256.trim().toLowerCase() : '';
  if (!isValidHex64(sha256)) {
    throw new P2pProtocolError('结果缺少有效 SHA-256');
  }
  const chunkSize = typeof json.chunkSize === 'number' && Number.isFinite(json.chunkSize)
    ? Math.floor(json.chunkSize) : P2P_CHUNK_SIZE;
  if (chunkSize < 1 || chunkSize > P2P_CHUNK_SIZE) {
    throw new P2pProtocolError('结果分片大小无效');
  }
  const begin = new P2pResultBegin();
  begin.jobId = typeof json.jobId === 'string' ? json.jobId.trim() : '';
  begin.fileName = typeof json.fileName === 'string' ? json.fileName.trim() : '';
  begin.size = size;
  begin.sha256 = sha256;
  begin.chunkSize = chunkSize;
  return begin;
}

export class P2pJobAccepted {
  jobId: string = '';
  transferId: string = '';
}

interface JobAcceptedJson {
  jobId?: string;
  transferId?: string;
}

export function parseJobAccepted(raw: string): P2pJobAccepted {
  const json = parseJsonObject<JobAcceptedJson>(raw, 'JOB_ACCEPTED');
  const accepted = new P2pJobAccepted();
  accepted.jobId = typeof json.jobId === 'string' ? json.jobId.trim() : '';
  accepted.transferId = typeof json.transferId === 'string' ? json.transferId.trim() : '';
  if (accepted.jobId.length === 0) {
    throw new P2pProtocolError('JOB_ACCEPTED 缺少 jobId');
  }
  return accepted;
}

/** JOB_PROGRESS 的 percent；非法内容返回 0。 */
export function parseJobPercent(raw: string): number {
  try {
    const json = parseJsonObject<JobProgressJson>(raw, 'JOB_PROGRESS');
    const percent = typeof json.percent === 'number' && Number.isFinite(json.percent)
      ? json.percent : 0;
    return Math.max(0, Math.min(100, percent));
  } catch (err) {
    return 0;
  }
}

interface JobProgressJson {
  percent?: number;
  stage?: string;
}

/** 读取 JOB_PROGRESS 的 stage 文案（最多 120 字符）。 */
export function parseJobStage(raw: string): string {
  try {
    const json = parseJsonObject<JobProgressJson>(raw, 'JOB_PROGRESS');
    const stage = typeof json.stage === 'string' ? json.stage.trim() : '';
    return stage.length <= 120 ? stage : stage.substring(0, 120);
  } catch (err) {
    return '';
  }
}

export class P2pErrorInfo {
  code: string = '';
  message: string = '';
}

interface ErrorJson {
  code?: string;
  message?: string;
  error?: string;
}

export function parseErrorJson(raw: string): P2pErrorInfo {
  const info = new P2pErrorInfo();
  try {
    const json = parseJsonObject<ErrorJson>(raw, 'ERROR');
    info.code = typeof json.code === 'string' ? json.code.trim() : '';
    const message = typeof json.message === 'string' ? json.message.trim()
      : (typeof json.error === 'string' ? json.error.trim() : '');
    info.message = message.length <= 200 ? message : message.substring(0, 200);
  } catch (err) {
    info.message = '电脑处理失败';
  }
  return info;
}

function parseJsonObject<T>(raw: string, api: string): T {
  if (raw.trim().length === 0) {
    throw new P2pProtocolError(`${api} 消息为空`);
  }
  try {
    const parsed = JSON.parse(raw) as T;
    if (parsed === null || parsed === undefined) {
      throw new Error('null');
    }
    return parsed;
  } catch (err) {
    throw new P2pProtocolError(`${api} 消息不是有效 JSON`);
  }
}
