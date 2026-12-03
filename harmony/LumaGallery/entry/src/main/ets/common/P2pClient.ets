import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo } from '@kit.CoreFileKit';
import { connection, socket } from '@kit.NetworkKit';
import { CancelToken, delay, OperationCancelledError, withTimeout } from './Async';
import { LanDirectPolicy } from './LanDirectPolicy';
import { P2pUdpConfig, UdpP2pConnector } from './UdpP2pConnector';
import { MqttTunnelConnector, MqttTunnelTransport } from './MqttTunnel';
import {
  encodeP2PUdpPacket,
  parseP2PUdpPacket,
  P2PUdpDatagram,
  P2P_UDP_MAX_OUT_OF_ORDER,
  P2P_UDP_MAX_PAYLOAD,
  P2P_UDP_TYPE_ACK,
  P2P_UDP_TYPE_DATA,
  P2P_UDP_TYPE_FIN,
  P2P_UDP_TYPE_RST,
  P2P_UDP_TYPE_SYN,
  P2P_UDP_WINDOW_SEGMENTS
} from './P2PUdpProtocol';
import { Logger } from './Logger';
import {
  isValidIpHost,
  isValidIpv4,
  isValidPort,
  sanitizeResultFilename,
  sanitizeUploadFilename,
  SyncFileError
} from './SyncProtocol';
import {
  buildNonce,
  concatBytes,
  constantTimeEquals,
  encodeChunk,
  encodeFrameHeader,
  encodeRelayHello,
  hexToBytesStrict,
  isSafeMediaId,
  isSafeResultId,
  isSafeWorkflowId,
  isValidHex64,
  isValidRelayHost,
  isValidRelayRoom,
  nonceCounter,
  parseAck,
  parseChunk,
  parseErrorJson,
  parseFrameHeader,
  parseJobAccepted,
  parseJobPercent,
  parsePcAlbum,
  parsePcResults,
  parseResultBegin,
  parseWorkflows,
  p2pKeyId,
  PcMediaItem,
  P2pAck,
  P2pAuthError,
  P2pChunk,
  P2pException,
  P2pJobAccepted,
  P2pJobError,
  P2pNetworkError,
  P2pProtocolError,
  P2pRemoteError,
  P2pResultBegin,
  P2pStage,
  P2pType,
  P2pWorkflow,
  P2P_CHUNK_SIZE,
  P2P_CONNECT_TIMEOUT_MS,
  P2P_DEFAULT_PORT,
  P2P_FLAG_ENCRYPTED,
  P2P_FRAME_HEADER_BYTES,
  P2P_HANDSHAKE_TIMEOUT_MS,
  P2P_IDLE_TIMEOUT_MS,
  P2P_MAX_FILE_BYTES,
  P2P_MAX_FRAME_PAYLOAD,
  P2P_NONCE_BYTES,
  P2P_NONCE_PREFIX_BYTES,
  P2P_RELAY_DEFAULT_PORT,
  P2P_RELAY_WAIT_TIMEOUT_MS,
  P2P_TAG_BYTES,
  P2P_THUMB_MAX_BYTES,
  P2P_THUMB_MAX_SIZE,
  utf8Decode,
  utf8Encode
} from './P2pProtocol';
import {
  AesGcmContext,
  deriveSessionKeys,
  randomBytesHex,
  Sha256Hasher,
  sha256Hex
} from './P2pCrypto';

/**
 * LCP2 安全 P2P 客户端（HarmonyOS）。
 *
 * 与 Android SecureP2pClient.kt、docs/p2p-v2.md 对齐：
 * - TCP 直连电脑 47823，或经中继 47824（先发 `LCP2-RELAY <room> phone`）；
 * - HELLO / CHALLENGE / AUTH / AUTH_OK 握手，HMAC-SHA256 双向证明；
 * - 认证后全部帧 AES-256-GCM（nonce 前缀 + 递增计数器，拒绝重放帧）；
 * - 64 KiB 分片上传（支持 ACK.nextChunk 断点续传）、SHA-256 整文件校验；
 * - LIST_WORKFLOWS、PUT_BEGIN/CHUNK/END、JOB_*、RESULT_* 分片回传。
 *
 * 结果下载到应用 cacheDir 临时文件，由 PhotoSyncManager 保存到系统相册；
 * p2pKey / token / proof 不写日志（日志最多出现 p2pKeyId）。
 */

const READ_BUFFER_LIMIT: number = 8 * 1024 * 1024;
const HASH_CHUNK_BYTES: number = 1024 * 1024;
const PROGRESS_CHUNK_INTERVAL: number = 8;
const JOB_LIST_TIMEOUT_MS: number = 30000;
const MAX_RELAY_LINE_BYTES: number = 128;
/** 同一局域网直连优先窗口；跨网络不会等这么久，会直接进入远程路径。 */
const LAN_DIRECT_TIMEOUT_MS: number = 3500;

/** P2P 连接参数。relay 有效时走中继，否则局域网直连。 */
export class P2pConnectConfig {
  host: string = '';
  /** 直连候选（局域网 IPv4 → 公网 IPv6）；为空时退回 host。 */
  hosts: string[] = [];
  port: number = P2P_DEFAULT_PORT;
  /** 安装级设备标识（32 位十六进制），用于 P2P v3 MQTT 信令主题。 */
  deviceId: string = '';
  p2pKeyHex: string = '';
  deviceName: string = 'LumaGallery HarmonyOS';
  useRelay: boolean = false;
  relayHost: string = '';
  relayPort: number = P2P_RELAY_DEFAULT_PORT;
  relayRoom: string = '';
  tempDir: string = '';
}

/** 连接阶段广播：页面订阅后显示“正在尝试直连/打洞/中继”等状态。 */
export class P2pStageTracker {
  static listener: ((text: string) => void) | null = null;

  static report(text: string): void {
    const listener = P2pStageTracker.listener;
    if (listener !== null) {
      try {
        listener(text);
      } catch (err) {
        // 页面已销毁：忽略。
      }
    }
  }
}

/** 单次上传任务。 */
export class P2pUploadInput {
  uri: string = '';
  fileName: string = '';
  workflowId: string = '';
}

/** 单文件处理进度（fraction 为该文件当前阶段 0..1）。 */
export class P2pProgress {
  stage: P2pStage = P2pStage.UPLOADING;
  fileName: string = '';
  fraction: number = 0;
  jobPercent: number = 0;
}

/** 已接收并通过 SHA-256 校验的处理结果（沙箱临时文件）。 */
export class P2pProcessedPhoto {
  jobId: string = '';
  savedName: string = '';
  resultPath: string = '';
  bytes: number = 0;
}

class P2pRawFrame {
  type: number = 0;
  flags: number = 0;
  payload: Uint8Array = new Uint8Array(0);
}

class P2pDecryptedFrame {
  type: number = 0;
  payload: Uint8Array = new Uint8Array(0);
}

class HelloJson {
  v: number = 2;
  clientNonce: string = '';
  device: string = '';
}

class AuthJson {
  proof: string = '';
}

class PutBeginJson {
  transferId: string = '';
  fileName: string = '';
  size: number = 0;
  sha256: string = '';
  chunkSize: number = P2P_CHUNK_SIZE;
  workflowId: string = '';
  returnResult: boolean = true;
  lastModifiedMs: number = 0;
}

class TransferIdJson {
  transferId: string = '';
}

class MediaIdJson {
  id: string = '';
}

class ThumbRequestJson {
  kind: string = '';
  id: string = '';
  maxSize: number = P2P_THUMB_MAX_SIZE;
}

class CancelJson {
  jobId: string = '';
}

interface ChallengeJson {
  serverNonce?: string;
  serverName?: string;
  p2pKeyId?: string;
}

interface AuthOkJson {
  proof?: string;
  serverName?: string;
}

interface ResultEndJson {
  jobId?: string;
}

// ---------------------------------------------------------------------
// 低层 TCP 套接字：字节缓冲 + 帧/行读取
// ---------------------------------------------------------------------

export class P2pSocket {
  private tcp: socket.TCPSocket | null = null;
  protected buffer: Uint8Array = new Uint8Array(64 * 1024);
  protected readOffset: number = 0;
  protected writeOffset: number = 0;
  protected waiters: Array<() => void> = [];
  protected closed: boolean = false;
  protected errorText: string = '';
  protected sendChain: Promise<void> = Promise.resolve();
  private messageHandler: ((info: socket.SocketMessageInfo) => void) | null = null;
  private closeHandler: (() => void) | null = null;
  private errorHandler: ((err: BusinessError) => void) | null = null;

  isOpen(): boolean {
    return !this.closed && this.tcp !== null;
  }

  async connect(host: string, port: number, timeoutMs: number): Promise<void> {
    const tcp: socket.TCPSocket = socket.constructTCPSocketInstance();
    this.tcp = tcp;
    const messageHandler = (info: socket.SocketMessageInfo): void => {
      this.handleMessage(info);
    };
    const closeHandler = (): void => {
      this.closed = true;
      if (this.errorText.length === 0) {
        this.errorText = '电脑已断开连接';
      }
      this.wake();
    };
    const errorHandler = (err: BusinessError): void => {
      this.closed = true;
      const detail = err !== undefined && err !== null && typeof err.message === 'string'
        ? err.message : '';
      this.errorText = detail.length > 0 ? `P2P 连接错误：${detail}` : 'P2P 连接错误';
      this.wake();
    };
    this.messageHandler = messageHandler;
    this.closeHandler = closeHandler;
    this.errorHandler = errorHandler;
    tcp.on('message', messageHandler);
    tcp.on('close', closeHandler);
    tcp.on('error', errorHandler);
    try {
      await tcp.setExtraOptions({ keepAlive: true });
    } catch (err) {
      // 部分设备不支持 keepAlive，不影响传输。
    }
    // 客户端连接通常由系统自动绑定；显式 bind 失败时继续尝试 connect。
    const isIpv6 = host.indexOf(':') >= 0;
    try {
      await tcp.bind({ address: isIpv6 ? '::' : '0.0.0.0', family: isIpv6 ? 2 : 1, port: 0 });
    } catch (err) {
      // 忽略：connect 仍会隐式绑定本地地址。
    }
    try {
      await tcp.connect({
        address: { address: host, family: isIpv6 ? 2 : 1, port: port },
        timeout: timeoutMs
      });
    } catch (err) {
      this.closed = true;
      await this.close();
      throw new P2pNetworkError(`无法连接电脑 P2P 服务：${messageOf(err as Error)}`);
    }
  }

  private handleMessage(info: socket.SocketMessageInfo): void {
    try {
      if (info === undefined || info === null || info.message === undefined) {
        return;
      }
      const chunk = new Uint8Array(info.message);
      if (chunk.length === 0) {
        return;
      }
      if (!this.appendBytes(chunk)) {
        this.errorText = '电脑返回的数据超过缓冲上限';
        this.closed = true;
        this.wake();
        return;
      }
      this.wake();
    } catch (err) {
      // 单条消息异常不终止连接；后续帧可能仍可解析。
    }
  }

  protected appendBytes(chunk: Uint8Array): boolean {
    if (this.writeOffset + chunk.length > this.buffer.length) {
      this.compactBuffer();
      if (this.writeOffset + chunk.length > this.buffer.length) {
        const needed = this.writeOffset + chunk.length;
        if (needed > READ_BUFFER_LIMIT) {
          return false;
        }
        let capacity = this.buffer.length;
        while (capacity < needed && capacity < READ_BUFFER_LIMIT) {
          capacity *= 2;
        }
        if (capacity > READ_BUFFER_LIMIT) {
          capacity = READ_BUFFER_LIMIT;
        }
        const grown = new Uint8Array(capacity);
        grown.set(this.buffer.subarray(0, this.writeOffset), 0);
        this.buffer = grown;
      }
    }
    this.buffer.set(chunk, this.writeOffset);
    this.writeOffset += chunk.length;
    return true;
  }

  private compactBuffer(): void {
    if (this.readOffset === 0) {
      return;
    }
    const remaining = this.writeOffset - this.readOffset;
    if (remaining > 0) {
      this.buffer.copyWithin(0, this.readOffset, this.writeOffset);
    }
    this.readOffset = 0;
    this.writeOffset = remaining;
  }

  protected availableBytes(): number {
    return this.writeOffset - this.readOffset;
  }

  protected waitForData(timeoutMs: number): Promise<void> {
    return new Promise<void>((resolve) => {
      let done = false;
      const finish = (): void => {
        if (done) {
          return;
        }
        done = true;
        resolve();
      };
      this.waiters.push(finish);
      setTimeout(finish, Math.max(1, Math.floor(timeoutMs)));
    });
  }

  protected wake(): void {
    const list = this.waiters;
    this.waiters = [];
    for (let i = 0; i < list.length; i++) {
      try {
        list[i]();
      } catch (err) {
        // 忽略单个等待者异常
      }
    }
  }

  private throwIfCancelled(token: CancelToken): void {
    token.throwIfCancelled();
  }

  async readFrame(timeoutMs: number, token: CancelToken): Promise<P2pRawFrame> {
    const deadline = Date.now() + (timeoutMs > 0 ? timeoutMs : P2P_IDLE_TIMEOUT_MS);
    while (true) {
      this.throwIfCancelled(token);
      if (this.availableBytes() >= P2P_FRAME_HEADER_BYTES) {
        const header = parseFrameHeader(
          this.buffer.subarray(this.readOffset, this.writeOffset));
        if (header === null) {
          throw new P2pProtocolError('电脑返回非法帧头');
        }
        const total = P2P_FRAME_HEADER_BYTES + header.payloadLength;
        if (this.availableBytes() >= total) {
          const frame = new P2pRawFrame();
          frame.type = header.type;
          frame.flags = header.flags;
          frame.payload = new Uint8Array(header.payloadLength);
          frame.payload.set(this.buffer.subarray(
            this.readOffset + P2P_FRAME_HEADER_BYTES, this.readOffset + total));
          this.readOffset += total;
          if (this.readOffset === this.writeOffset) {
            this.readOffset = 0;
            this.writeOffset = 0;
          }
          return frame;
        }
      }
      if (this.closed) {
        throw new P2pNetworkError(this.errorText.length > 0
          ? this.errorText : 'P2P 连接已关闭');
      }
      const remaining = deadline - Date.now();
      if (remaining <= 0) {
        throw new P2pNetworkError('等待电脑响应超时，请检查网络或重新连接');
      }
      await this.waitForData(Math.min(remaining, 250));
    }
  }

  /** 读取以 '\n' 结尾的一行（中继握手专用），最多 128 字节。 */
  async readLine(timeoutMs: number, token: CancelToken): Promise<string> {
    const deadline = Date.now() + timeoutMs;
    while (true) {
      this.throwIfCancelled(token);
      let newline = -1;
      for (let i = this.readOffset; i < this.writeOffset; i++) {
        if (this.buffer[i] === 0x0A) {
          newline = i;
          break;
        }
      }
      if (newline >= 0) {
        if (newline - this.readOffset > MAX_RELAY_LINE_BYTES) {
          throw new P2pNetworkError('中继响应过长');
        }
        const lineBytes = new Uint8Array(newline - this.readOffset);
        lineBytes.set(this.buffer.subarray(this.readOffset, newline));
        this.readOffset = newline + 1;
        if (this.readOffset === this.writeOffset) {
          this.readOffset = 0;
          this.writeOffset = 0;
        }
        return utf8Decode(lineBytes).replace('\r', '').trim();
      }
      if (this.availableBytes() > MAX_RELAY_LINE_BYTES) {
        throw new P2pNetworkError('中继响应过长');
      }
      if (this.closed) {
        throw new P2pNetworkError(this.errorText.length > 0
          ? this.errorText : '中继连接已断开');
      }
      const remaining = deadline - Date.now();
      if (remaining <= 0) {
        throw new P2pNetworkError('中继等待配对超时，请确认电脑已连接同一房间');
      }
      await this.waitForData(Math.min(remaining, 250));
    }
  }

  sendBytes(bytes: Uint8Array): Promise<void> {
    const copy = new Uint8Array(bytes.length);
    copy.set(bytes);
    const task: Promise<void> = this.sendChain.then((): Promise<void> => {
      return this.doSend(copy);
    });
    this.sendChain = task.catch((err: Error): void => {
      // 单次发送失败由调用方处理；保持后续发送链可继续。
    });
    return task;
  }

  protected async doSend(bytes: Uint8Array): Promise<void> {
    if (this.closed) {
      throw new P2pNetworkError(this.errorText.length > 0
        ? this.errorText : 'P2P 连接已关闭');
    }
    const tcp: socket.TCPSocket | null = this.tcp;
    if (tcp === null) {
      throw new P2pNetworkError('P2P 连接未建立');
    }
    const buffer = new ArrayBuffer(bytes.length);
    new Uint8Array(buffer).set(bytes);
    try {
      await tcp.send({ data: buffer });
    } catch (err) {
      this.closed = true;
      this.errorText = `发送数据失败：${messageOf(err as Error)}`;
      this.wake();
      throw new P2pNetworkError(this.errorText);
    }
  }

  async close(): Promise<void> {
    this.closed = true;
    this.wake();
    const tcp: socket.TCPSocket | null = this.tcp;
    this.tcp = null;
    if (tcp !== null) {
      const messageHandler = this.messageHandler;
      const closeHandler = this.closeHandler;
      const errorHandler = this.errorHandler;
      try {
        if (messageHandler !== null) {
          tcp.off('message', messageHandler);
        }
      } catch (err) {
        // 已关闭
      }
      try {
        if (closeHandler !== null) {
          tcp.off('close', closeHandler);
        }
      } catch (err) {
        // 已关闭
      }
      try {
        if (errorHandler !== null) {
          tcp.off('error', errorHandler);
        }
      } catch (err) {
        // 已关闭
      }
      try {
        await tcp.close();
      } catch (err) {
        // 已关闭
      }
    }
    this.messageHandler = null;
    this.closeHandler = null;
    this.errorHandler = null;
    this.buffer = new Uint8Array(64 * 1024);
    this.readOffset = 0;
    this.writeOffset = 0;
  }

  closeQuietly(): void {
    this.close().catch((err: Error): void => {
      // 忽略关闭异常
    });
  }
}

class UdpSendSegment {
  readonly data: Uint8Array;
  lastSentMs: number;
  retries: number;

  constructor(data: Uint8Array, lastSentMs: number) {
    this.data = data;
    this.lastSentMs = lastSentMs;
    this.retries = 0;
  }
}

/**
 * P2P v3 的可靠 UDP 字节流（LCU2）。
 *
 * 复用 P2pSocket 的字节缓冲与 LCF2 帧读取；只替换底层 send/接收：
 * SYN/SYNACK 由 UdpP2pConnector 完成，之后 DATA/ACK/FIN/RST 在这里处理。
 */
class P2pUdpSocket extends P2pSocket {
  private udp: socket.UDPSocket | null = null;
  private udpMessageHandler: ((info: socket.SocketMessageInfo) => void) | null = null;
  private remoteIp: string = '';
  private remotePort: number = 0;
  private connectionId: number = 0;
  private sendNextSeq: number = 0;
  private recvNext: number = 0;
  private finSeq: number = -1;
  private established: boolean = false;
  private unacked: Map<number, UdpSendSegment> = new Map<number, UdpSendSegment>();
  private outOfOrder: Map<number, Uint8Array> = new Map<number, Uint8Array>();
  private windowWaiters: Array<() => void> = [];
  private timer: number = -1;
  private lastReceiveMs: number = 0;
  private lastSendMs: number = 0;
  private closing: boolean = false;

  async connectUdp(config: P2pUdpConfig, token: CancelToken): Promise<void> {
    const connector: UdpP2pConnector = new UdpP2pConnector();
    try {
      const link = await connector.connect(config, token);
      this.udp = link.udp;
      this.remoteIp = link.remoteIp;
      this.remotePort = link.remotePort;
      this.connectionId = link.connectionId;
      this.sendNextSeq = 0;
      this.recvNext = 0;
      this.finSeq = -1;
      this.established = true;
      this.closed = false;
      this.errorText = '';
      this.lastReceiveMs = Date.now();
      this.lastSendMs = Date.now();
      const handler = (info: socket.SocketMessageInfo): void => {
        this.handleUdpMessage(info);
      };
      this.udpMessageHandler = handler;
      this.udp.on('message', handler);
      this.timer = setInterval((): void => {
        this.tick();
      }, 50);
    } catch (err) {
      connector.closeQuietly();
      throw err as Error;
    }
  }

  isOpen(): boolean {
    return !this.closed && this.udp !== null && this.established;
  }

  protected async doSend(bytes: Uint8Array): Promise<void> {
    if (this.closed || !this.established || this.udp === null) {
      throw new P2pNetworkError(this.errorText.length > 0
        ? this.errorText : 'UDP 连接已关闭');
    }
    let offset = 0;
    while (offset < bytes.length) {
      // 窗口满时循环等待 ACK（waitForWindow 每次最多等 200ms，慢网络下不会超窗）。
      while (this.unacked.size >= P2P_UDP_WINDOW_SEGMENTS) {
        await this.waitForWindow();
        if (this.closed || this.udp === null) {
          throw new P2pNetworkError(this.errorText.length > 0
            ? this.errorText : 'UDP 连接已关闭');
        }
      }
      if (this.closed || this.udp === null) {
        throw new P2pNetworkError(this.errorText.length > 0
          ? this.errorText : 'UDP 连接已关闭');
      }
      const count = Math.min(P2P_UDP_MAX_PAYLOAD, bytes.length - offset);
      const data = bytes.slice(offset, offset + count);
      const seq = this.sendNextSeq;
      this.sendNextSeq += count;
      this.unacked.set(seq, new UdpSendSegment(data, Date.now()));
      await this.sendDatagram(P2P_UDP_TYPE_DATA, seq, this.recvNext, data);
      offset += count;
    }
  }

  private waitForWindow(): Promise<void> {
    if (this.unacked.size < P2P_UDP_WINDOW_SEGMENTS) {
      return Promise.resolve();
    }
    return new Promise<void>((resolve) => {
      let done = false;
      const finish = (): void => {
        if (done) {
          return;
        }
        done = true;
        resolve();
      };
      this.windowWaiters.push(finish);
      setTimeout(finish, 200);
    });
  }

  private wakeWindowWaiters(): void {
    const list = this.windowWaiters;
    this.windowWaiters = [];
    for (let i = 0; i < list.length; i++) {
      try {
        list[i]();
      } catch (err) {
        // 忽略。
      }
    }
  }

  private handleUdpMessage(info: socket.SocketMessageInfo): void {
    try {
      if (info === undefined || info === null || info.message === undefined) {
        return;
      }
      const remoteInfo: socket.SocketRemoteInfo | undefined = info.remoteInfo;
      if (remoteInfo === undefined) {
        return;
      }
      // 建立连接后只接受电脑候选端点；其他来源的 DATA/RST 一律丢弃。
      if (remoteInfo.address !== this.remoteIp ||
        remoteInfo.port !== this.remotePort) {
        return;
      }
      const packet: P2PUdpDatagram | null =
        parseP2PUdpPacket(new Uint8Array(info.message));
      if (packet === null || packet.connectionId !== this.connectionId) {
        return;
      }
      this.lastReceiveMs = Date.now();
      if (packet.type === P2P_UDP_TYPE_ACK) {
        this.handleAck(packet.ack);
        return;
      }
      if (packet.type === P2P_UDP_TYPE_DATA) {
        this.handleData(packet.seq, packet.payload);
        this.sendAck();
        return;
      }
      if (packet.type === P2P_UDP_TYPE_FIN) {
        this.finSeq = packet.seq;
        if (this.recvNext >= this.finSeq && this.outOfOrder.size === 0) {
          this.finishRemote();
        }
        this.sendAck();
        return;
      }
      if (packet.type === P2P_UDP_TYPE_RST) {
        this.fail('电脑已重置 UDP 连接');
      }
    } catch (err) {
      // 单包异常不终止连接；重传会恢复。
    }
  }

  private handleAck(ack: number): void {
    const remove: number[] = [];
    this.unacked.forEach((segment: UdpSendSegment, seq: number): void => {
      if (seq + segment.data.length <= ack) {
        remove.push(seq);
      }
    });
    for (let i = 0; i < remove.length; i++) {
      this.unacked.delete(remove[i]);
    }
    if (remove.length > 0) {
      this.wakeWindowWaiters();
    }
  }

  private handleData(seq: number, payload: Uint8Array): void {
    if (seq === this.recvNext) {
      if (!this.appendBytes(payload)) {
        this.fail('UDP 接收缓冲溢出');
        return;
      }
      this.recvNext += payload.length;
      while (this.outOfOrder.has(this.recvNext)) {
        const next: Uint8Array | undefined = this.outOfOrder.get(this.recvNext);
        this.outOfOrder.delete(this.recvNext);
        if (next === undefined) {
          break;
        }
        if (!this.appendBytes(next)) {
          this.fail('UDP 接收缓冲溢出');
          return;
        }
        this.recvNext += next.length;
      }
      this.wake();
      if (this.finSeq >= 0 && this.recvNext >= this.finSeq &&
        this.outOfOrder.size === 0) {
        this.finishRemote();
      }
    } else if (seq > this.recvNext) {
      if (this.outOfOrder.size < P2P_UDP_MAX_OUT_OF_ORDER &&
        !this.outOfOrder.has(seq)) {
        this.outOfOrder.set(seq, payload);
      }
    }
    // seq < recvNext：重复包，只回 ACK。
  }

  private sendAck(): void {
    this.sendDatagram(P2P_UDP_TYPE_ACK, 0, this.recvNext, new Uint8Array(0))
      .catch((err: Error): void => {
        // 重传与空闲超时负责恢复。
      });
  }

  private async sendDatagram(type: number, seq: number, ack: number,
    payload: Uint8Array): Promise<void> {
    const udp: socket.UDPSocket | null = this.udp;
    if (udp === null || this.closed) {
      throw new P2pNetworkError(this.errorText.length > 0
        ? this.errorText : 'UDP 连接已关闭');
    }
    const packet = encodeP2PUdpPacket(type, this.connectionId, seq, ack, payload);
    const buffer = new ArrayBuffer(packet.length);
    new Uint8Array(buffer).set(packet);
    this.lastSendMs = Date.now();
    await udp.send({
      data: buffer,
      address: { address: this.remoteIp, family: 1, port: this.remotePort }
    });
  }

  private tick(): void {
    if (this.closed) {
      return;
    }
    const now = Date.now();
    const resend: number[] = [];
    this.unacked.forEach((segment: UdpSendSegment, seq: number): void => {
      const rto = Math.min(2000, 300 * Math.pow(2, Math.min(segment.retries, 3)));
      if (now - segment.lastSentMs >= rto) {
        if (segment.retries >= 10) {
          this.fail('UDP 重传超过上限');
          return;
        }
        segment.retries += 1;
        segment.lastSentMs = now;
        resend.push(seq);
      }
    });
    if (this.closed) {
      return;
    }
    for (let i = 0; i < resend.length; i++) {
      const segment: UdpSendSegment | undefined = this.unacked.get(resend[i]);
      if (segment === undefined) {
        continue;
      }
      this.sendDatagram(P2P_UDP_TYPE_DATA, resend[i], this.recvNext, segment.data)
        .catch((err: Error): void => {
          // 定时器继续重发。
        });
    }
    if (this.unacked.size === 0 && now - this.lastSendMs >= 10000) {
      this.sendAck();
    }
    if (this.lastReceiveMs > 0 && now - this.lastReceiveMs >= 60000) {
      this.fail('UDP 连接空闲超时');
    }
  }

  private finishRemote(): void {
    if (this.closed) {
      return;
    }
    this.closed = true;
    if (this.errorText.length === 0) {
      this.errorText = '电脑已关闭 UDP 连接';
    }
    this.wake();
    this.cleanupTransport();
  }

  private fail(message: string): void {
    if (this.closed) {
      return;
    }
    this.closed = true;
    this.errorText = message;
    this.wake();
    this.wakeWindowWaiters();
    this.cleanupTransport();
  }

  private cleanupTransport(): void {
    if (this.timer >= 0) {
      clearInterval(this.timer);
      this.timer = -1;
    }
    const udp: socket.UDPSocket | null = this.udp;
    this.udp = null;
    if (udp !== null) {
      if (this.udpMessageHandler !== null) {
        try {
          udp.off('message', this.udpMessageHandler);
        } catch (err) {
          // 已关闭。
        }
      }
      udp.close().catch((err: Error): void => {
        // 忽略。
      });
    }
    this.udpMessageHandler = null;
    this.wakeWindowWaiters();
  }

  async close(): Promise<void> {
    if (this.closing) {
      return;
    }
    this.closing = true;
    const canFinish = !this.closed && this.established && this.udp !== null;
    if (canFinish) {
      const deadline = Date.now() + 2000;
      while (this.unacked.size > 0 && Date.now() < deadline && !this.closed) {
        await delay(20);
      }
      if (!this.closed && this.udp !== null) {
        try {
          await this.sendDatagram(P2P_UDP_TYPE_FIN, this.sendNextSeq, this.recvNext,
            new Uint8Array(0));
          await delay(80);
        } catch (err) {
          // 尽力而为。
        }
      }
    }
    this.closed = true;
    this.cleanupTransport();
    this.wake();
    this.wakeWindowWaiters();
  }
}

/**
 * LCT1：公共 MQTT 小文件中继。
 *
 * 复用 P2pSocket 的字节缓冲与 LCF2 帧读取，只把底层收发换成 MQTT 隧道；
 * 用于双方都是对称 NAT、又没有自建中继时的最后兜底。
 */
class P2pMqttSocket extends P2pSocket {
  private transport: MqttTunnelTransport | null = null;
  private closing: boolean = false;

  isOpen(): boolean {
    return !this.closed && this.transport !== null;
  }

  async connectMqtt(config: P2pConnectConfig, token: CancelToken): Promise<void> {
    const tunnel = await MqttTunnelConnector.connect(
      config.deviceId,
      config.p2pKeyHex,
      token,
      (message: string): void => {
        Logger.info(message);
      },
      (message: string): void => {
        this.fail(message);
      }
    );
    this.transport = tunnel;
    tunnel.bind(
      (data: Uint8Array): void => {
        if (this.closed) {
          return;
        }
        if (!this.appendBytes(data)) {
          this.fail('MQTT 中继接收缓冲溢出');
          return;
        }
        this.wake();
      },
      (): void => {
        if (!this.closed) {
          this.closed = true;
          if (this.errorText.length === 0) {
            this.errorText = '电脑已关闭 MQTT 中继连接';
          }
          this.wake();
        }
      }
    );
  }

  protected async doSend(bytes: Uint8Array): Promise<void> {
    if (this.closed || this.transport === null) {
      throw new P2pNetworkError(this.errorText.length > 0
        ? this.errorText : 'MQTT 中继未连接');
    }
    try {
      await this.transport.write(bytes, new CancelToken());
    } catch (err) {
      const message = (err as Error).message;
      this.fail(message);
      throw new P2pNetworkError(message);
    }
  }

  private fail(message: string): void {
    if (this.closed) {
      return;
    }
    this.closed = true;
    this.errorText = message;
    this.wake();
    const tunnel = this.transport;
    this.transport = null;
    if (tunnel !== null) {
      tunnel.close().catch((err: Error): void => {
        // 忽略。
      });
    }
  }

  async close(): Promise<void> {
    if (this.closing) {
      return;
    }
    this.closing = true;
    const tunnel = this.transport;
    this.transport = null;
    if (tunnel !== null) {
      try {
        await tunnel.close();
      } catch (err) {
        // 忽略。
      }
    }
    await super.close();
  }
}

// ---------------------------------------------------------------------
// 加密帧通道
// ---------------------------------------------------------------------

class P2pSecureChannel {
  private readonly socket: P2pSocket;
  private readonly aes: AesGcmContext;
  private readonly ownPrefix: Uint8Array = new Uint8Array(P2P_NONCE_PREFIX_BYTES);
  private readonly peerPrefix: Uint8Array = new Uint8Array(P2P_NONCE_PREFIX_BYTES);
  private sendCounter: number = 0;
  private lastRecvCounter: number = 0;

  constructor(socket: P2pSocket, transferKey: Uint8Array, clientNonce: Uint8Array,
    serverNonce: Uint8Array) {
    this.socket = socket;
    this.aes = new AesGcmContext(transferKey);
    this.ownPrefix.set(clientNonce.subarray(0, P2P_NONCE_PREFIX_BYTES));
    this.peerPrefix.set(serverNonce.subarray(0, P2P_NONCE_PREFIX_BYTES));
  }

  async sendPlain(type: number, payload: Uint8Array): Promise<void> {
    if (payload.length > P2P_MAX_FRAME_PAYLOAD) {
      throw new P2pProtocolError('明文帧超过上限');
    }
    const header = encodeFrameHeader(type, 0, payload.length);
    await this.socket.sendBytes(concatBytes([header, payload]));
  }

  async sendEncrypted(type: number, plaintext: Uint8Array): Promise<void> {
    if (plaintext.length > P2P_MAX_FRAME_PAYLOAD) {
      throw new P2pProtocolError('消息超过单帧上限');
    }
    if (this.sendCounter >= Number.MAX_SAFE_INTEGER) {
      throw new P2pProtocolError('帧计数器耗尽，需要重新握手');
    }
    this.sendCounter += 1;
    const payloadLength = P2P_NONCE_BYTES + plaintext.length + P2P_TAG_BYTES;
    const header = encodeFrameHeader(type, P2P_FLAG_ENCRYPTED, payloadLength);
    const nonce = buildNonce(this.ownPrefix, this.sendCounter);
    const encrypted = await this.aes.encrypt(nonce, header, plaintext);
    if (encrypted.ciphertext.length !== plaintext.length ||
      encrypted.tag.length !== P2P_TAG_BYTES) {
      throw new P2pProtocolError('AES-GCM 输出长度异常');
    }
    const payload = new Uint8Array(payloadLength);
    payload.set(nonce, 0);
    payload.set(encrypted.ciphertext, P2P_NONCE_BYTES);
    payload.set(encrypted.tag, P2P_NONCE_BYTES + encrypted.ciphertext.length);
    await this.socket.sendBytes(concatBytes([header, payload]));
  }

  async readEncrypted(timeoutMs: number, token: CancelToken): Promise<P2pDecryptedFrame> {
    const raw = await this.socket.readFrame(timeoutMs, token);
    if ((raw.flags & P2P_FLAG_ENCRYPTED) === 0) {
      throw new P2pProtocolError('认证后收到未加密帧');
    }
    if (raw.payload.length < P2P_NONCE_BYTES + P2P_TAG_BYTES) {
      throw new P2pProtocolError('加密帧过短');
    }
    const nonce = raw.payload.subarray(0, P2P_NONCE_BYTES);
    const prefix = nonce.subarray(0, P2P_NONCE_PREFIX_BYTES);
    if (!bytesEqual(prefix, this.peerPrefix)) {
      throw new P2pProtocolError('加密帧 nonce 前缀不匹配');
    }
    const counter = nonceCounter(nonce);
    if (counter <= this.lastRecvCounter) {
      throw new P2pProtocolError('检测到重放帧，连接已拒绝');
    }
    const header = encodeFrameHeader(raw.type, raw.flags, raw.payload.length);
    const ciphertextLength = raw.payload.length - P2P_NONCE_BYTES - P2P_TAG_BYTES;
    const ciphertext = raw.payload.subarray(P2P_NONCE_BYTES,
      P2P_NONCE_BYTES + ciphertextLength);
    const tag = raw.payload.subarray(P2P_NONCE_BYTES + ciphertextLength);
    const plaintext = await this.aes.decrypt(nonce, header, ciphertext, tag);
    this.lastRecvCounter = counter;
    const frame = new P2pDecryptedFrame();
    frame.type = raw.type;
    frame.payload = plaintext;
    return frame;
  }
}

// ---------------------------------------------------------------------
// P2P 会话
// ---------------------------------------------------------------------

export class P2pClient {
  static open(config: P2pConnectConfig, token: CancelToken): Promise<P2pSession> {
    return P2pSession.open(config, token);
  }
}

export class P2pSession {
  private readonly socket: P2pSocket;
  private readonly channel: P2pSecureChannel;
  private readonly tempDir: string;
  private closed: boolean = false;
  private activeJobId: string = '';
  private pending: P2pDecryptedFrame[] = [];

  private constructor(socket: P2pSocket, channel: P2pSecureChannel, tempDir: string) {
    this.socket = socket;
    this.channel = channel;
    this.tempDir = tempDir;
  }

  static async open(config: P2pConnectConfig, token: CancelToken): Promise<P2pSession> {
    token.throwIfCancelled();
    const key = config.p2pKeyHex.trim().toLowerCase();
    if (!isValidHex64(key)) {
      throw new P2pAuthError('P2P 密钥无效，请重新配对电脑', 'bad_key');
    }
    if (!isValidPort(config.port)) {
      throw new P2pProtocolError('电脑 P2P 端口无效');
    }

    // 就近原则：先按候选直连（局域网 IPv4 → 公网 IPv6），全部失败才回退中继。
    const rawHosts: string[] = config.hosts.length > 0 ? config.hosts : [config.host];
    const hosts: string[] = [];
    for (let i = 0; i < rawHosts.length; i++) {
      const host = rawHosts[i].trim();
      if (host.length > 0 && isValidIpHost(host) &&
        !hosts.some((value: string): boolean => value.toLowerCase() === host.toLowerCase())) {
        hosts.push(host);
      }
    }

    let lastError: Error | null = null;
    const deviceId = config.deviceId.trim().toLowerCase();

    // 局域网优先（与 Android 端一致）：电脑候选与手机某个 IPv4 接口同子网时，
    // 先独占尝试局域网 TCP；连不上才启动 MQTT/UDP 打洞/中继。
    const lanHosts: string[] = await LanDirectPolicy.sameLanHosts(hosts);
    if (lanHosts.length > 0) {
      P2pStageTracker.report('检测到同一局域网，正在直连电脑…');
      for (let i = 0; i < lanHosts.length; i++) {
        token.throwIfCancelled();
        const lanSocket = new P2pSocket();
        try {
          await withTimeout(
            lanSocket.connect(lanHosts[i], config.port, P2P_CONNECT_TIMEOUT_MS),
            LAN_DIRECT_TIMEOUT_MS,
            '局域网直连超时'
          );
          const channel = await performHandshake(lanSocket, key, config.deviceName, token);
          return new P2pSession(lanSocket, channel, config.tempDir);
        } catch (err) {
          lastError = err as Error;
          await lanSocket.close();
        }
      }
    }

    const remoteHosts: string[] = hosts.filter((host: string): boolean =>
      !lanHosts.some((lan: string): boolean => lan.toLowerCase() === host.toLowerCase()));

    // 参考 Iroh：公共 MQTT 中继在直连开始前就发起，直连失败后直接接管，
    // 不再等完 TCP/UDP 的全部超时才尝试中继。局域网已在上面独占尝试过。
    let mqttSocket: P2pMqttSocket | null = null;
    let mqttPromise: Promise<P2pSession> | null = null;
    if (deviceId.length === 32) {
      mqttSocket = new P2pMqttSocket();
      const socket: P2pMqttSocket = mqttSocket;
      mqttPromise = (async (): Promise<P2pSession> => {
        await socket.connectMqtt(config, token);
        const channel = await performHandshake(socket, key, config.deviceName, token);
        return new P2pSession(socket, channel, config.tempDir);
      })();
      // 直连胜出时会丢弃该尝试，先挂拒绝处理避免未捕获异常。
      mqttPromise.catch((): void => {});
    }

    P2pStageTracker.report(mqttPromise !== null && remoteHosts.length > 0
      ? '正在并行尝试直连与公共中继…' : '正在尝试局域网/直连…');
    for (let i = 0; i < remoteHosts.length; i++) {
      token.throwIfCancelled();
      const p2pSocket = new P2pSocket();
      try {
        await p2pSocket.connect(remoteHosts[i], config.port, P2P_CONNECT_TIMEOUT_MS);
        const channel = await performHandshake(p2pSocket, key, config.deviceName, token);
        if (mqttSocket !== null) {
          await mqttSocket.close();
        }
        if (mqttPromise !== null) {
          mqttPromise.then((session: P2pSession): void => {
            session.close().catch((): void => {});
          }).catch((): void => {});
        }
        return new P2pSession(p2pSocket, channel, config.tempDir);
      } catch (err) {
        lastError = err as Error;
        await p2pSocket.close();
      }
    }

    if (mqttPromise !== null) {
      P2pStageTracker.report('正在尝试公共 MQTT 中继…');
      try {
        return await mqttPromise;
      } catch (err) {
        lastError = err as Error;
        Logger.warn(`MQTT 小文件中继失败：${(err as Error).message}`);
        if (mqttSocket !== null) {
          await mqttSocket.close();
        }
      }
    }

    // 公共 STUN + MQTT 信令 + UDP 打洞：仅当配对记录带 deviceId 时尝试；
    // 失败不阻塞中继回退。
    if (deviceId.length === 32) {
      token.throwIfCancelled();
      P2pStageTracker.report('正在尝试 UDP 打洞…');
      const udpSocket = new P2pUdpSocket();
      try {
        const udpConfig = new P2pUdpConfig();
        udpConfig.deviceId = deviceId;
        udpConfig.p2pKeyHex = key;
        udpConfig.port = config.port;
        udpConfig.hosts = hosts;
        udpConfig.deviceName = config.deviceName;
        await udpSocket.connectUdp(udpConfig, token);
        const channel = await performHandshake(udpSocket, key, config.deviceName, token);
        return new P2pSession(udpSocket, channel, config.tempDir);
      } catch (err) {
        lastError = err as Error;
        Logger.warn(`UDP 打洞直连失败，回退 TCP/中继：${(err as Error).message}`);
        await udpSocket.close();
      }
    }

    if (config.useRelay) {
      P2pStageTracker.report('正在尝试自建中继…');
      const relaySocket = new P2pSocket();
      try {
        if (!isValidRelayHost(config.relayHost) || !isValidPort(config.relayPort) ||
          !isValidRelayRoom(config.relayRoom)) {
          throw new P2pProtocolError('中继地址、端口或房间号无效');
        }
        const relayAddress = await resolveRelayHost(config.relayHost.trim());
        await relaySocket.connect(relayAddress, config.relayPort,
          P2P_CONNECT_TIMEOUT_MS);
        await relayHandshake(relaySocket, config.relayRoom, token);
        const channel = await performHandshake(relaySocket, key, config.deviceName, token);
        return new P2pSession(relaySocket, channel, config.tempDir);
      } catch (err) {
        lastError = err as Error;
        await relaySocket.close();
      }
    }

    // 最后兜底：公共 MQTT 小文件中继。不依赖公网 IP，但只适合小图。
    if (deviceId.length === 32) {
      token.throwIfCancelled();
      P2pStageTracker.report('正在尝试公共 MQTT 中继…');
      const mqttSocket = new P2pMqttSocket();
      try {
        await mqttSocket.connectMqtt(config, token);
        const channel = await performHandshake(mqttSocket, key, config.deviceName, token);
        return new P2pSession(mqttSocket, channel, config.tempDir);
      } catch (err) {
        lastError = err as Error;
        Logger.warn(`MQTT 小文件中继失败：${(err as Error).message}`);
        await mqttSocket.close();
      }
    }

    if (lastError !== null) {
      throw lastError;
    }
    throw new P2pProtocolError('电脑 P2P 地址无效，请重新配对或重新发现电脑');
  }

  isOpen(): boolean {
    return !this.closed && this.socket.isOpen();
  }

  async listWorkflows(token: CancelToken): Promise<P2pWorkflow[]> {
    this.ensureOpen();
    await this.sendJson(P2pType.LIST_WORKFLOWS, '{}');
    while (true) {
      const frame = await this.nextFrame(JOB_LIST_TIMEOUT_MS, token);
      if (frame.type === P2pType.WORKFLOWS) {
        return parseWorkflows(utf8Decode(frame.payload));
      }
      if (frame.type === P2pType.ERROR) {
        throw remoteErrorFromPayload(frame.payload);
      }
      throw new P2pProtocolError(`等待工作流列表时收到帧类型 ${frame.type}`);
    }
  }

  /** 电脑“处理结果”文件夹里可重新下载的项（PC_RESULTS）。 */
  async listPcResults(token: CancelToken): Promise<PcMediaItem[]> {
    this.ensureOpen();
    await this.sendJson(P2pType.LIST_RESULTS, '{}');
    while (true) {
      const frame = await this.nextFrame(JOB_LIST_TIMEOUT_MS, token);
      if (frame.type === P2pType.PC_RESULTS) {
        return parsePcResults(utf8Decode(frame.payload));
      }
      if (frame.type === P2pType.ERROR) {
        throw remoteErrorFromPayload(frame.payload);
      }
      throw new P2pProtocolError(`等待电脑结果列表时收到帧类型 ${frame.type}`);
    }
  }

  /** 列出电脑 Pictures 下的图片/视频（ALBUM_FILES，按时间倒序）。 */
  async listPcAlbum(token: CancelToken): Promise<PcMediaItem[]> {
    this.ensureOpen();
    await this.sendJson(P2pType.LIST_ALBUM, '{}');
    while (true) {
      const frame = await this.nextFrame(JOB_LIST_TIMEOUT_MS, token);
      if (frame.type === P2pType.ALBUM_FILES) {
        return parsePcAlbum(utf8Decode(frame.payload));
      }
      if (frame.type === P2pType.ERROR) {
        throw remoteErrorFromPayload(frame.payload);
      }
      throw new P2pProtocolError(`等待电脑相册列表时收到帧类型 ${frame.type}`);
    }
  }

  /** 重新下载电脑上已保存的处理结果（GET_RESULT）；返回沙箱临时文件。 */
  async downloadPcResult(id: string, token: CancelToken): Promise<P2pProcessedPhoto> {
    this.ensureOpen();
    const safeId = id.trim().toLowerCase();
    if (!isSafeResultId(safeId)) {
      throw new P2pProtocolError('结果 id 无效');
    }
    const request = new MediaIdJson();
    request.id = safeId;
    await this.sendJson(P2pType.GET_RESULT, JSON.stringify(request));
    return this.receiveResult(safeId, '', null, token);
  }

  /** 从电脑相册下载一张图片/视频（GET_ALBUM_FILE）；保留原扩展名。 */
  async downloadPcAlbum(id: string, token: CancelToken): Promise<P2pProcessedPhoto> {
    this.ensureOpen();
    const safeId = id.trim();
    if (!isSafeMediaId(safeId)) {
      throw new P2pProtocolError('相册文件路径无效');
    }
    const request = new MediaIdJson();
    request.id = safeId;
    await this.sendJson(P2pType.GET_ALBUM_FILE, JSON.stringify(request));
    return this.receiveResult(safeId, '', null, token, true);
  }

  /** 低清缩略图：不落相册，直接返回 JPEG 字节供网格预览。 */
  async loadPcThumb(kind: string, id: string, token: CancelToken): Promise<Uint8Array> {
    this.ensureOpen();
    const safeKind = kind.trim().toLowerCase();
    const safeId = id.trim();
    if ((safeKind !== 'album' && safeKind !== 'result') || !isSafeMediaId(safeId)) {
      throw new P2pProtocolError('缩略图参数无效');
    }
    const request = new ThumbRequestJson();
    request.kind = safeKind;
    request.id = safeId;
    request.maxSize = P2P_THUMB_MAX_SIZE;
    await this.sendJson(P2pType.GET_THUMB, JSON.stringify(request));
    const jobId = `thumb:${safeKind}:${safeId}`;
    const photo = await this.receiveResult(jobId, '', null, token);
    let file: fileIo.File | null = null;
    try {
      const stat = await fileIo.stat(photo.resultPath);
      const size = Math.floor(stat.size);
      if (size <= 0 || size > P2P_THUMB_MAX_BYTES) {
        throw new P2pProtocolError('缩略图大小异常');
      }
      file = await fileIo.open(photo.resultPath, fileIo.OpenMode.READ_ONLY);
      const target = new Uint8Array(size);
      const read = await readFully(file.fd, target, size);
      if (read !== size) {
        throw new P2pProtocolError('缩略图读取不完整');
      }
      return target;
    } finally {
      if (file !== null) {
        try {
          await fileIo.close(file);
        } catch (err) {
          // 已关闭
        }
      }
      try {
        await fileIo.unlink(photo.resultPath);
      } catch (err) {
        // 临时文件可能已被清理
      }
    }
  }

  /**
   * 上传一张照片并等待电脑处理结果。返回已校验的沙箱临时文件；
   * 相册保存由调用方完成（失败不会删除原图）。
   */
  async processPhoto(input: P2pUploadInput,
    onProgress: ((progress: P2pProgress) => void) | null,
    token: CancelToken): Promise<P2pProcessedPhoto> {
    this.ensureOpen();
    const workflowId = input.workflowId.trim();
    if (!isSafeWorkflowId(workflowId)) {
      throw new P2pProtocolError('工作流 id 无效');
    }
    const fileName = sanitizeUploadFilename(input.fileName);
    let file: fileIo.File | null = null;
    try {
      try {
        file = await fileIo.open(input.uri, fileIo.OpenMode.READ_ONLY);
      } catch (err) {
        throw new SyncFileError('无法读取照片（可能缺少访问权限或照片已被移动）');
      }
      const stat = await fileIo.stat(file.fd);
      const size = Math.floor(stat.size);
      if (!Number.isFinite(size) || size <= 0) {
        throw new SyncFileError('照片为空或无法读取大小');
      }
      if (size > P2P_MAX_FILE_BYTES) {
        throw new SyncFileError('照片超过 512 MB，无法上传');
      }
      const lastModifiedMs = normalizeMtime(stat.mtime);

      notifyProgress(onProgress, P2pStage.UPLOADING, fileName, 0, 0);
      const sha256 = await hashFile(file.fd, size, token);
      // 哈希读取后关闭句柄，上传阶段重新打开，避免依赖 lseek 复位。
      try {
        await fileIo.close(file);
      } catch (closeErr) {
        // 句柄可能已被系统关闭
      }
      file = null;
      const transferId = (await sha256Hex([
        utf8Encode(`${fileName}|${size}|${lastModifiedMs}`)
      ])).substring(0, 32);

      const begin = new PutBeginJson();
      begin.transferId = transferId;
      begin.fileName = fileName;
      begin.size = size;
      begin.sha256 = sha256;
      begin.chunkSize = P2P_CHUNK_SIZE;
      begin.workflowId = workflowId;
      begin.returnResult = true;
      begin.lastModifiedMs = lastModifiedMs;
      await this.sendJson(P2pType.PUT_BEGIN, JSON.stringify(begin));

      const totalChunks = Math.max(1, Math.ceil(size / P2P_CHUNK_SIZE));
      const initialAck = await this.awaitInitialAck(transferId, size, totalChunks, token);
      const uploadFile: fileIo.File = await openForUpload(input.uri);
      try {
        await this.uploadChunks(uploadFile.fd, size, transferId, initialAck.nextChunk,
          totalChunks, fileName, onProgress, token);
      } finally {
        try {
          await fileIo.close(uploadFile);
        } catch (closeErr) {
          // 句柄可能已被系统关闭
        }
      }

      const end = new TransferIdJson();
      end.transferId = transferId;
      await this.sendJson(P2pType.PUT_END, JSON.stringify(end));
      await this.awaitFinalAck(transferId, size, fileName, onProgress, token);
      const accepted = await this.awaitJobAccepted(fileName, onProgress, token);
      this.activeJobId = accepted.jobId;
      const result = await this.receiveResult(accepted.jobId, fileName, onProgress, token);
      notifyProgress(onProgress, P2pStage.DONE, fileName, 1, 100);
      return result;
    } catch (err) {
      if (err instanceof OperationCancelledError) {
        this.sendCancelQuietly(this.activeJobId).catch((cancelErr: Error): void => {
          // 取消消息尽力而为
        });
      }
      this.activeJobId = '';
      throw err as Error;
    } finally {
      if (file !== null) {
        try {
          await fileIo.close(file);
        } catch (err) {
          // 句柄可能已被系统关闭
        }
      }
    }
  }

  /** 取消时由 UI 调用：发送 CANCEL（若已知 jobId）并关闭连接。 */
  abort(): void {
    const jobId = this.activeJobId;
    if (jobId.length > 0 && !this.closed) {
      this.sendCancelQuietly(jobId).then((): void => {
        this.closeQuietly();
      }, (): void => {
        this.closeQuietly();
      });
      return;
    }
    this.closeQuietly();
  }

  close(): Promise<void> {
    this.closed = true;
    this.pending = [];
    return this.socket.close();
  }

  private closeQuietly(): void {
    this.close().catch((err: Error): void => {
      // 忽略关闭异常
    });
  }

  private ensureOpen(): void {
    if (!this.isOpen()) {
      throw new P2pNetworkError('P2P 尚未连接，请先连接电脑');
    }
  }

  private async sendJson(type: number, raw: string): Promise<void> {
    await this.channel.sendEncrypted(type, utf8Encode(raw));
  }

  private async nextFrame(timeoutMs: number, token: CancelToken): Promise<P2pDecryptedFrame> {
    if (this.pending.length > 0) {
      const first = this.pending.shift();
      if (first !== undefined) {
        return first;
      }
    }
    return this.channel.readEncrypted(timeoutMs, token);
  }

  private defer(frame: P2pDecryptedFrame): void {
    this.pending.push(frame);
  }

  private takePending(): P2pDecryptedFrame | null {
    if (this.pending.length === 0) {
      return null;
    }
    const first = this.pending.shift();
    return first !== undefined ? first : null;
  }

  private async awaitInitialAck(transferId: string, size: number, totalChunks: number,
    token: CancelToken): Promise<P2pAck> {
    while (true) {
      const frame = await this.nextFrame(P2P_IDLE_TIMEOUT_MS, token);
      if (frame.type === P2pType.ACK) {
        const ack = this.parseAckFor(frame, transferId);
        if (ack.nextChunk > totalChunks) {
          throw new P2pProtocolError('电脑返回的续传位置超出文件范围');
        }
        if (ack.receivedBytes > size) {
          throw new P2pProtocolError('电脑返回的已接收字节数异常');
        }
        return ack;
      }
      if (frame.type === P2pType.ERROR) {
        throw remoteErrorFromPayload(frame.payload);
      }
      throw new P2pProtocolError(`等待上传 ACK 时收到帧类型 ${frame.type}`);
    }
  }

  private async uploadChunks(fd: number, size: number, transferId: string,
    startChunk: number, totalChunks: number, fileName: string,
    onProgress: ((progress: P2pProgress) => void) | null, token: CancelToken): Promise<void> {
    const offset = Math.max(0, startChunk) * P2P_CHUNK_SIZE;
    await seekOrSkip(fd, offset, token);
    const buffer = new Uint8Array(P2P_CHUNK_SIZE);
    for (let index = Math.max(0, startChunk); index < totalChunks; index++) {
      token.throwIfCancelled();
      const chunkOffset = index * P2P_CHUNK_SIZE;
      const want = Math.min(P2P_CHUNK_SIZE, size - chunkOffset);
      if (want <= 0) {
        break;
      }
      const read = await readFully(fd, buffer, want);
      if (read !== want) {
        throw new SyncFileError('照片在传输过程中发生变化，请重试');
      }
      const data = new Uint8Array(want);
      data.set(buffer.subarray(0, want));
      await this.channel.sendEncrypted(P2pType.PUT_CHUNK, encodeChunk(index, data));
      if (index % PROGRESS_CHUNK_INTERVAL === 0 || index === totalChunks - 1) {
        notifyProgress(onProgress, P2pStage.UPLOADING, fileName,
          (index + 1) / totalChunks, 0);
      }
    }
  }

  private async awaitFinalAck(transferId: string, size: number, fileName: string,
    onProgress: ((progress: P2pProgress) => void) | null, token: CancelToken): Promise<P2pAck> {
    while (true) {
      const frame = await this.nextFrame(P2P_IDLE_TIMEOUT_MS, token);
      if (frame.type === P2pType.ACK) {
        const ack = this.parseAckFor(frame, transferId);
        if (ack.complete) {
          if (ack.receivedBytes > 0 && ack.receivedBytes !== size) {
            throw new P2pProtocolError('电脑确认完成但字节数不一致');
          }
          return ack;
        }
        if (ack.receivedBytes > 0) {
          notifyProgress(onProgress, P2pStage.UPLOADING, fileName,
            Math.min(1, ack.receivedBytes / size), 0);
        }
        continue;
      }
      if (frame.type === P2pType.ERROR || frame.type === P2pType.JOB_ERROR) {
        throw this.errorFor(frame);
      }
      this.defer(frame);
    }
  }

  private async awaitJobAccepted(fileName: string,
    onProgress: ((progress: P2pProgress) => void) | null,
    token: CancelToken): Promise<P2pJobAccepted> {
    while (true) {
      let frame = this.takePending();
      if (frame === null) {
        frame = await this.nextFrame(P2P_IDLE_TIMEOUT_MS, token);
      }
      if (frame.type === P2pType.JOB_ACCEPTED) {
        return parseJobAccepted(utf8Decode(frame.payload));
      }
      if (frame.type === P2pType.JOB_PROGRESS) {
        notifyProgress(onProgress, P2pStage.PROCESSING, fileName, 0,
          parseJobPercent(utf8Decode(frame.payload)));
        continue;
      }
      if (frame.type === P2pType.ERROR || frame.type === P2pType.JOB_ERROR) {
        throw this.errorFor(frame);
      }
      if (frame.type === P2pType.ACK) {
        continue;
      }
      throw new P2pProtocolError(`等待任务接收时收到帧类型 ${frame.type}`);
    }
  }

  private async receiveResult(jobId: string, fileName: string,
    onProgress: ((progress: P2pProgress) => void) | null,
    token: CancelToken,
    preserveLibraryExtension: boolean = false): Promise<P2pProcessedPhoto> {
    let outFile: fileIo.File | null = null;
    let tempPath = '';
    let begin: P2pResultBegin | null = null;
    let hasher: Sha256Hasher | null = null;
    let expectedIndex = 0;
    let received = 0;
    try {
      while (true) {
        token.throwIfCancelled();
        let frame = this.takePending();
        if (frame === null) {
          frame = await this.nextFrame(P2P_IDLE_TIMEOUT_MS, token);
        }
        if (frame.type === P2pType.JOB_PROGRESS) {
          notifyProgress(onProgress, P2pStage.PROCESSING, fileName, 0,
            parseJobPercent(utf8Decode(frame.payload)));
          continue;
        }
        if (frame.type === P2pType.RESULT_BEGIN) {
          if (begin !== null || outFile !== null) {
            throw new P2pProtocolError('重复的 RESULT_BEGIN');
          }
          const parsed = parseResultBegin(utf8Decode(frame.payload));
          if (parsed.jobId.length > 0 && parsed.jobId !== jobId) {
            throw new P2pProtocolError('结果 jobId 不匹配');
          }
          const rawName = parsed.fileName.length > 0
            ? parsed.fileName : `LumaCraft_${jobId}.jpg`;
          const safeName = preserveLibraryExtension
            ? sanitizeUploadFilename(rawName)
            : sanitizeResultFilename(rawName);
          await ensureDir(this.tempDir);
          tempPath = `${this.tempDir}/${uniqueTempPrefix()}_${safeName}`;
          outFile = await fileIo.open(tempPath,
            fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC);
          begin = parsed;
          hasher = new Sha256Hasher();
          expectedIndex = 0;
          received = 0;
          notifyProgress(onProgress, P2pStage.DOWNLOADING, fileName, 0, 0);
          continue;
        }
        if (frame.type === P2pType.RESULT_CHUNK) {
          if (outFile === null || begin === null || hasher === null) {
            throw new P2pProtocolError('收到结果分片但未开始结果传输');
          }
          const chunk: P2pChunk | null = parseChunk(frame.payload);
          if (chunk === null) {
            throw new P2pProtocolError('结果分片 CRC/长度校验失败');
          }
          if (chunk.index !== expectedIndex) {
            throw new P2pProtocolError(
              `结果分片顺序异常：期望 ${expectedIndex}，收到 ${chunk.index}`);
          }
          if (chunk.dataLength <= 0 || chunk.dataLength > begin.chunkSize) {
            throw new P2pProtocolError('结果分片长度无效');
          }
          if (received + chunk.dataLength > begin.size) {
            throw new P2pProtocolError('结果数据超过声明大小');
          }
          await writeFully(outFile.fd, chunk.data);
          await hasher.update(chunk.data);
          received += chunk.dataLength;
          expectedIndex++;
          notifyProgress(onProgress, P2pStage.DOWNLOADING, fileName,
            received / begin.size, 0);
          continue;
        }
        if (frame.type === P2pType.RESULT_END) {
          if (outFile === null || begin === null || hasher === null) {
            throw new P2pProtocolError('未开始结果传输即结束');
          }
          const endJson = parseJson<ResultEndJson>(utf8Decode(frame.payload), 'RESULT_END');
          const endJobId = typeof endJson.jobId === 'string' ? endJson.jobId.trim() : '';
          if (endJobId.length > 0 && endJobId !== jobId) {
            throw new P2pProtocolError('RESULT_END jobId 不匹配');
          }
          try {
            await fileIo.close(outFile);
          } catch (err) {
            // 已关闭
          }
          outFile = null;
          if (received !== begin.size) {
            throw new P2pProtocolError(`结果字节数不一致：${received}/${begin.size}`);
          }
          const actualSha = await hasher.digestHex();
          if (!constantTimeEquals(actualSha, begin.sha256)) {
            throw new P2pProtocolError('结果 SHA-256 校验失败');
          }
          notifyProgress(onProgress, P2pStage.SAVING, fileName, 1, 100);
          const result = new P2pProcessedPhoto();
          result.jobId = jobId;
          const finalRawName = begin.fileName.length > 0
            ? begin.fileName : `LumaCraft_${jobId}.jpg`;
          result.savedName = preserveLibraryExtension
            ? sanitizeUploadFilename(finalRawName)
            : sanitizeResultFilename(finalRawName);
          result.resultPath = tempPath;
          result.bytes = begin.size;
          this.activeJobId = '';
          return result;
        }
        if (frame.type === P2pType.ERROR || frame.type === P2pType.JOB_ERROR) {
          throw this.errorFor(frame);
        }
        if (frame.type === P2pType.ACK || frame.type === P2pType.JOB_ACCEPTED) {
          continue;
        }
        throw new P2pProtocolError(`接收结果时收到帧类型 ${frame.type}`);
      }
    } catch (err) {
      if (outFile !== null) {
        try {
          await fileIo.close(outFile);
        } catch (closeErr) {
          // 已关闭
        }
      }
      if (tempPath.length > 0) {
        try {
          await fileIo.unlink(tempPath);
        } catch (unlinkErr) {
          // 文件可能尚未创建
        }
      }
      throw err as Error;
    }
  }

  private parseAckFor(frame: P2pDecryptedFrame, expectedTransferId: string): P2pAck {
    const ack = parseAck(utf8Decode(frame.payload));
    if (ack.transferId.length > 0 && ack.transferId !== expectedTransferId) {
      throw new P2pProtocolError('ACK transferId 不匹配');
    }
    return ack;
  }

  private errorFor(frame: P2pDecryptedFrame): P2pException {
    if (frame.type === P2pType.JOB_ERROR) {
      const info = parseErrorJson(utf8Decode(frame.payload));
      return new P2pJobError(this.activeJobId, info.message);
    }
    return remoteErrorFromPayload(frame.payload);
  }

  private async sendCancelQuietly(jobId: string): Promise<void> {
    if (this.closed || jobId.length === 0 || !this.isOpen()) {
      return;
    }
    try {
      const cancel = new CancelJson();
      cancel.jobId = jobId;
      await this.sendJson(P2pType.CANCEL, JSON.stringify(cancel));
    } catch (err) {
      // 连接可能已断开；取消属于尽力而为
    }
  }
}

// ---------------------------------------------------------------------
// 握手
// ---------------------------------------------------------------------

/** 中继地址允许域名；TCPSocket 只接受 IP，因此先解析 IPv4。 */
async function resolveRelayHost(host: string): Promise<string> {
  if (isValidIpv4(host)) {
    return host;
  }
  try {
    const addresses = await connection.getAddressesByName(host);
    for (let i = 0; i < addresses.length; i++) {
      const address = addresses[i];
      if (address.address.length > 0 &&
        (address.family === undefined || address.family === 1)) {
        return address.address;
      }
    }
  } catch (err) {
    // 解析失败统一转换为可读错误
  }
  throw new P2pNetworkError('无法解析中继地址，请填写 IPv4 地址或检查网络');
}

async function relayHandshake(p2pSocket: P2pSocket, room: string,
  token: CancelToken): Promise<void> {
  await p2pSocket.sendBytes(utf8Encode(encodeRelayHello(room, 'phone')));
  let ok = false;
  let attempts = 0;
  while (!ok) {
    attempts++;
    if (attempts > 2) {
      throw new P2pNetworkError('中继等待配对超时，请确认电脑已连接同一房间');
    }
    const line = await p2pSocket.readLine(P2P_RELAY_WAIT_TIMEOUT_MS, token);
    if (line === 'LCP2-RELAY WAIT') {
      continue;
    }
    if (line === 'LCP2-RELAY OK') {
      ok = true;
      break;
    }
    throw new P2pNetworkError(`中继响应异常：${line.substring(0, 40)}`);
  }
}

async function performHandshake(p2pSocket: P2pSocket, p2pKeyHex: string,
  deviceName: string, token: CancelToken): Promise<P2pSecureChannel> {
  const clientNonceHex = await randomBytesHex(16);
  const hello = new HelloJson();
  hello.v = 2;
  hello.clientNonce = clientNonceHex;
  hello.device = truncate(deviceName.trim(), 80);
  if (hello.device.length === 0) {
    hello.device = 'LumaGallery HarmonyOS';
  }
  await sendPlainJson(p2pSocket, P2pType.HELLO, JSON.stringify(hello));

  const challengePayload = await readPlainFrame(p2pSocket, P2pType.CHALLENGE, token);
  const challenge = parseJson<ChallengeJson>(utf8Decode(challengePayload), 'CHALLENGE');
  const serverNonceHex = typeof challenge.serverNonce === 'string'
    ? challenge.serverNonce.trim().toLowerCase() : '';
  if (!isHex32(serverNonceHex)) {
    throw new P2pProtocolError('CHALLENGE serverNonce 无效');
  }
  const keyId = typeof challenge.p2pKeyId === 'string'
    ? challenge.p2pKeyId.trim().toLowerCase() : '';
  if (keyId.length > 0 &&
    !constantTimeEquals(keyId, p2pKeyId(p2pKeyHex))) {
    throw new P2pAuthError('电脑 P2P 密钥与本机不一致，请重新配对电脑', 'bad_key');
  }
  let serverName = typeof challenge.serverName === 'string'
    ? challenge.serverName.trim() : '';
  if (serverName.length === 0) {
    serverName = 'LumaCraft PC';
  }

  const keys = await deriveSessionKeys(p2pKeyHex, clientNonceHex, serverNonceHex);
  const auth = new AuthJson();
  auth.proof = keys.clientProofHex;
  await sendPlainJson(p2pSocket, P2pType.AUTH, JSON.stringify(auth));

  const authPayload = await readPlainFrame(p2pSocket, P2pType.AUTH_OK, token);
  const authOk = parseJson<AuthOkJson>(utf8Decode(authPayload), 'AUTH_OK');
  const serverProof = typeof authOk.proof === 'string'
    ? authOk.proof.trim().toLowerCase() : '';
  if (!constantTimeEquals(serverProof, keys.serverProofHex)) {
    throw new P2pAuthError('电脑身份校验失败，请重新配对电脑', 'auth_failed');
  }
  const authName = typeof authOk.serverName === 'string' ? authOk.serverName.trim() : '';
  if (authName.length > 0) {
    serverName = authName;
  }
  Logger.info(`LCP2 握手完成：${serverName}（p2pKeyId=${p2pKeyId(p2pKeyHex)}）`);
  const clientNonce = hexToBytesStrict(clientNonceHex);
  const serverNonce = hexToBytesStrict(serverNonceHex);
  return new P2pSecureChannel(p2pSocket, keys.transferKey, clientNonce, serverNonce);
}

async function sendPlainJson(p2pSocket: P2pSocket, type: number, raw: string): Promise<void> {
  const payload = utf8Encode(raw);
  if (payload.length > P2P_MAX_FRAME_PAYLOAD) {
    throw new P2pProtocolError('握手消息过长');
  }
  const header = encodeFrameHeader(type, 0, payload.length);
  await p2pSocket.sendBytes(concatBytes([header, payload]));
}

async function readPlainFrame(p2pSocket: P2pSocket, expectedType: number,
  token: CancelToken): Promise<Uint8Array> {
  const frame = await p2pSocket.readFrame(P2P_HANDSHAKE_TIMEOUT_MS, token);
  if ((frame.flags & P2P_FLAG_ENCRYPTED) !== 0) {
    throw new P2pProtocolError('握手阶段收到加密帧');
  }
  if (frame.type === P2pType.ERROR) {
    throw remoteErrorFromPayload(frame.payload);
  }
  if (frame.type !== expectedType) {
    throw new P2pProtocolError(`握手帧类型异常：${frame.type}`);
  }
  return frame.payload;
}

function remoteErrorFromPayload(payload: Uint8Array): P2pException {
  const info = parseErrorJson(utf8Decode(payload));
  const code = info.code;
  if (code === 'auth_failed' || code === 'bad_key') {
    return new P2pAuthError(info.message.length > 0
      ? info.message : 'P2P 认证失败，请重新配对电脑', code);
  }
  if (code === 'bad_frame' || code === 'replay' || code === 'counter_exhausted' ||
    code === 'bad_nonce' || code === 'bad_version' || code === 'bad_type' ||
    code === 'frame_too_large' || code === 'bad_hex') {
    // 这些错误意味着连接状态不可继续；关闭后由下一次操作重新握手。
    return new P2pProtocolError(info.message.length > 0
      ? info.message : 'P2P 会话已失效，请重新连接');
  }
  return new P2pRemoteError(code, info.message);
}

// ---------------------------------------------------------------------
// 文件辅助
// ---------------------------------------------------------------------

async function openForUpload(uri: string): Promise<fileIo.File> {
  try {
    return await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
  } catch (err) {
    throw new SyncFileError('无法重新打开照片上传，请重试');
  }
}

async function hashFile(fd: number, size: number, token: CancelToken): Promise<string> {
  const hasher = new Sha256Hasher();
  const buffer = new Uint8Array(HASH_CHUNK_BYTES);
  let hashed = 0;
  while (hashed < size) {
    token.throwIfCancelled();
    const want = Math.min(HASH_CHUNK_BYTES, size - hashed);
    const read = await readFully(fd, buffer, want);
    if (read !== want) {
      throw new SyncFileError('照片在读取过程中发生变化，请重试');
    }
    await hasher.update(buffer.subarray(0, want));
    hashed += want;
  }
  if (hashed !== size) {
    throw new SyncFileError('照片在读取过程中发生变化，请重试');
  }
  return hasher.digestHex();
}

async function readFully(fd: number, target: Uint8Array, length: number): Promise<number> {
  let got = 0;
  while (got < length) {
    const buffer = new ArrayBuffer(length - got);
    let read = 0;
    try {
      read = await fileIo.read(fd, buffer);
    } catch (err) {
      throw new SyncFileError('读取照片失败，请重试');
    }
    if (!Number.isFinite(read) || read <= 0) {
      throw new SyncFileError('照片读取不完整，请重试');
    }
    target.set(new Uint8Array(buffer).subarray(0, read), got);
    got += read;
  }
  return got;
}

async function writeFully(fd: number, data: Uint8Array): Promise<void> {
  let offset = 0;
  while (offset < data.length) {
    const buffer = new ArrayBuffer(data.length - offset);
    new Uint8Array(buffer).set(data.subarray(offset));
    let written = 0;
    try {
      written = await fileIo.write(fd, buffer);
    } catch (err) {
      throw new P2pProtocolError('写入结果文件失败');
    }
    if (!Number.isFinite(written) || written <= 0) {
      throw new P2pProtocolError('写入结果文件失败');
    }
    offset += written;
  }
}

async function seekOrSkip(fd: number, offset: number, token: CancelToken): Promise<void> {
  if (offset <= 0) {
    return;
  }
  try {
    fileIo.lseek(fd, offset, fileIo.WhenceType.SEEK_SET);
    return;
  } catch (err) {
    // 文件描述符不支持 seek 时，从当前位置读取并丢弃。
  }
  let remaining = offset;
  const scratch = new Uint8Array(HASH_CHUNK_BYTES);
  while (remaining > 0) {
    token.throwIfCancelled();
    const want = Math.min(HASH_CHUNK_BYTES, remaining);
    await readFully(fd, scratch, want);
    remaining -= want;
  }
}

async function ensureDir(path: string): Promise<void> {
  if (path.length === 0) {
    return;
  }
  try {
    await fileIo.mkdir(path, true);
  } catch (err) {
    // 目录已存在或无权限；后续 open 会给出可读错误
  }
}

function uniqueTempPrefix(): string {
  return `${Date.now()}_${Math.floor(Math.random() * 100000)}`;
}

function normalizeMtime(value: number): number {
  if (!Number.isFinite(value) || value <= 0) {
    return 0;
  }
  return value < 10000000000 ? Math.floor(value * 1000) : Math.floor(value);
}

function notifyProgress(callback: ((progress: P2pProgress) => void) | null,
  stage: P2pStage, fileName: string, fraction: number, jobPercent: number): void {
  if (callback === null) {
    return;
  }
  try {
    const progress = new P2pProgress();
    progress.stage = stage;
    progress.fileName = fileName;
    progress.fraction = Math.max(0, Math.min(1, fraction));
    progress.jobPercent = Math.max(0, Math.min(100, jobPercent));
    callback(progress);
  } catch (err) {
    // 进度回调异常不影响传输
  }
}

function bytesEqual(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) {
    return false;
  }
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a[i] ^ b[i];
  }
  return diff === 0;
}

function isHex32(value: string): boolean {
  if (value.length !== 32) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    const isDigit = code >= 48 && code <= 57;
    const isHexLower = code >= 97 && code <= 102;
    if (!isDigit && !isHexLower) {
      return false;
    }
  }
  return true;
}

function truncate(value: string, maxLength: number): string {
  return value.length <= maxLength ? value : value.substring(0, maxLength);
}

function parseJson<T>(raw: string, api: string): T {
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

function messageOf(err: Error): string {
  const be = err as BusinessError;
  if (be !== undefined && be !== null && typeof be.message === 'string' &&
    be.message.length > 0) {
    return be.message;
  }
  return '网络错误';
}
