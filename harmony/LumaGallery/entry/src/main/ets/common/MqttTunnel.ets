import { CancelToken, delay } from './Async';
import { Mqtt311Client } from './Mqtt311Client';
import { MqttBrokerPair, MqttBrokerRacer } from './MqttBrokerRacer';
import { AesGcmContext, hmacSha256, randomBytesHex } from './P2pCrypto';
import {
  bytesToHex,
  concatBytes,
  hexToBytesStrict,
  utf8Encode
} from './P2pProtocol';

/**
 * LCT1：公共 MQTT broker 上的“小文件中继”隧道（HarmonyOS 侧）。
 *
 * 与 Android MqttTunnel.kt、Windows MqttTunnel.cs 对齐：
 * - up/down 两个方向主题，避免自己收到自己的消息；
 * - 整帧 AES-256-GCM，密钥由 p2pKey 派生，AAD 绑定主题；
 * - 默认 4 KiB/8 帧；新客户端在 OPEN 中协商（最大 64 KiB/32 帧），旧客户端仍走 4 KiB/8 帧；
 * - 单会话上限 64 MiB。
 */

export const MQTT_TUNNEL_MAX_FRAME_PAYLOAD: number = 65520;
export const MQTT_TUNNEL_DEFAULT_CHUNK_SIZE: number = 4096;
export const MQTT_TUNNEL_DEFAULT_WINDOW_FRAMES: number = 8;
export const MQTT_TUNNEL_MAX_CHUNK_SIZE: number = 64 * 1024;
export const MQTT_TUNNEL_MAX_WINDOW_FRAMES: number = 32;
export const MQTT_TUNNEL_INITIAL_CHUNK_SIZE: number = 48 * 1024;
export const MQTT_TUNNEL_INITIAL_WINDOW_FRAMES: number = 32;
export const MQTT_TUNNEL_CAPABILITY_BYTES: number = 4;
export const MQTT_TUNNEL_MAX_SESSION_BYTES: number = 64 * 1024 * 1024;
export const MQTT_TUNNEL_MAX_FRAME_BYTES: number =
  4 + 1 + 12 + 15 + MQTT_TUNNEL_MAX_FRAME_PAYLOAD + 16;
export const MQTT_TUNNEL_MAX_RETRIES: number = 8;
export const MQTT_TUNNEL_OPEN_RETRY_MS: number = 1200;
export const MQTT_TUNNEL_OPEN_TIMEOUT_MS: number = 9000;
export const MQTT_TUNNEL_RETRANSMIT_MS: number = 1200;

export const MQTT_TUNNEL_TYPE_OPEN: number = 1;
export const MQTT_TUNNEL_TYPE_OPEN_ACK: number = 2;
export const MQTT_TUNNEL_TYPE_DATA: number = 3;
export const MQTT_TUNNEL_TYPE_ACK: number = 4;
export const MQTT_TUNNEL_TYPE_FIN: number = 5;
export const MQTT_TUNNEL_TYPE_RESET: number = 6;

export const MQTT_TUNNEL_BROKERS: string[] = [
  'broker-cn.emqx.io',
  'broker.codenow.cn',
  'broker.emqx.io',
  'broker.hivemq.com',
  'test.mosquitto.org'
];

export function mqttTunnelUpTopic(deviceId: string): string {
  return `lumacraft/p2p/v3/${deviceId.trim().toLowerCase()}/lct1/up`;
}

export function mqttTunnelDownTopic(deviceId: string): string {
  return `lumacraft/p2p/v3/${deviceId.trim().toLowerCase()}/lct1/down`;
}

/** OPEN/OPEN_ACK 能力字段：分片 KiB + 窗口帧数；可选追加手机所在 broker（host:port）。 */
export function encodeTunnelCapabilities(chunkSize: number, windowFrames: number,
  endpoint: string = ''): Uint8Array {
  const chunkKb = Math.max(4, Math.min(MQTT_TUNNEL_MAX_CHUNK_SIZE / 1024,
    Math.floor(chunkSize / 1024)));
  const window = Math.max(1, Math.min(MQTT_TUNNEL_MAX_WINDOW_FRAMES, windowFrames));
  let endpointBytes = new Uint8Array(0);
  if (endpoint.length > 0) {
    endpointBytes = utf8Encode(endpoint.trim());
    if (endpointBytes.length > 64) {
      endpointBytes = endpointBytes.subarray(0, 64);
    }
  }
  const bytes = new Uint8Array(MQTT_TUNNEL_CAPABILITY_BYTES + endpointBytes.length);
  const view = new DataView(bytes.buffer);
  view.setUint16(0, chunkKb, false);
  view.setUint16(2, window, false);
  bytes.set(endpointBytes, MQTT_TUNNEL_CAPABILITY_BYTES);
  return bytes;
}

/** 返回 [chunkSize, windowFrames]；空 payload 表示旧版电脑，返回 null。 */
export function negotiateTunnelCapabilities(payload: Uint8Array): number[] | null {
  if (payload.length < MQTT_TUNNEL_CAPABILITY_BYTES) {
    return null;
  }
  const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
  const chunkKb = view.getUint16(0, false);
  const window = view.getUint16(2, false);
  const chunkSize = Math.max(4, Math.min(MQTT_TUNNEL_MAX_CHUNK_SIZE / 1024, chunkKb)) * 1024;
  const windowFrames = Math.max(1, Math.min(MQTT_TUNNEL_MAX_WINDOW_FRAMES, window));
  return [chunkSize, windowFrames];
}

/** 由 p2pKey 派生独立的隧道密钥，不复用信令密钥。 */
export async function deriveMqttTunnelKey(p2pKeyHex: string): Promise<Uint8Array> {
  return hmacSha256(
    hexToBytesStrict(p2pKeyHex.trim().toLowerCase()),
    utf8Encode('LumaCraft-P2P-Mqtt-Tunnel-Key-v1')
  );
}

export class MqttTunnelFrame {
  type: number = 0;
  session: number = 0;
  seq: number = 0;
  ack: number = 0;
  payload: Uint8Array = new Uint8Array(0);
}

async function encodeTunnelFrame(
  aes: AesGcmContext,
  topic: string,
  type: number,
  session: number,
  seq: number,
  ack: number,
  payload: Uint8Array
): Promise<Uint8Array> {
  if (payload.length > MQTT_TUNNEL_MAX_FRAME_PAYLOAD) {
    throw new Error('MQTT 中继分片过大');
  }
  const body = new Uint8Array(15 + payload.length);
  const view = new DataView(body.buffer);
  body[0] = type;
  view.setInt32(1, session, false);
  view.setInt32(5, seq, false);
  view.setInt32(9, ack, false);
  view.setUint16(13, payload.length, false);
  body.set(payload, 15);

  const nonce = hexToBytesStrict(await randomBytesHex(12));
  const aad = utf8Encode(`${topic}|1`);
  const encrypted = await aes.encryptWithAad(nonce, aad, body);
  const frame = new Uint8Array(5 + 12 + encrypted.ciphertext.length + 16);
  frame[0] = 0x4C; // L
  frame[1] = 0x43; // C
  frame[2] = 0x54; // T
  frame[3] = 0x31; // 1
  frame[4] = 1;
  frame.set(nonce, 5);
  frame.set(encrypted.ciphertext, 17);
  frame.set(encrypted.tag, 17 + encrypted.ciphertext.length);
  return frame;
}

async function decodeTunnelFrame(
  aes: AesGcmContext,
  topic: string,
  frame: Uint8Array
): Promise<MqttTunnelFrame | null> {
  if (frame.length < 4 + 1 + 12 + 15 + 16 ||
    frame.length > MQTT_TUNNEL_MAX_FRAME_BYTES ||
    frame[0] !== 0x4C || frame[1] !== 0x43 ||
    frame[2] !== 0x54 || frame[3] !== 0x31 || frame[4] !== 1) {
    return null;
  }
  const nonce = frame.subarray(5, 17);
  const ciphertext = frame.subarray(17, frame.length - 16);
  const tag = frame.subarray(frame.length - 16);
  const aad = utf8Encode(`${topic}|1`);
  let plaintext: Uint8Array;
  try {
    plaintext = await aes.decryptWithAad(nonce, aad, ciphertext, tag);
  } catch (err) {
    return null;
  }
  if (plaintext.length < 15) {
    return null;
  }
  const view = new DataView(plaintext.buffer, plaintext.byteOffset, plaintext.byteLength);
  const type = plaintext[0];
  const session = view.getInt32(1, false);
  const seq = view.getInt32(5, false);
  const ack = view.getInt32(9, false);
  const length = view.getUint16(13, false);
  if (type < MQTT_TUNNEL_TYPE_OPEN || type > MQTT_TUNNEL_TYPE_RESET ||
    length > MQTT_TUNNEL_MAX_FRAME_PAYLOAD || plaintext.length !== 15 + length) {
    return null;
  }
  const result = new MqttTunnelFrame();
  result.type = type;
  result.session = session;
  result.seq = seq;
  result.ack = ack;
  result.payload = new Uint8Array(length);
  result.payload.set(plaintext.subarray(15));
  return result;
}

class MqttTunnelSegment {
  readonly data: Uint8Array;
  lastSentMs: number = 0;
  retries: number = 0;

  constructor(data: Uint8Array, lastSentMs: number) {
    this.data = data;
    this.lastSentMs = lastSentMs;
  }
}

/** 可靠字节流传输层：P2pMqttSocket 只负责把它接到 P2pSocket 的缓冲区。 */
export class MqttTunnelTransport {
  private readonly mqtts: Mqtt311Client[];
  private mqttIndex: number = 0;
  private readonly key: Uint8Array;
  private readonly aes: AesGcmContext;
  private readonly upTopic: string;
  private readonly downTopic: string;
  private readonly session: number;
  private readonly onFault: (message: string) => void;
  private readonly unacked: Map<number, MqttTunnelSegment> = new Map<number, MqttTunnelSegment>();
  private readonly outOfOrder: Map<number, Uint8Array> = new Map<number, Uint8Array>();
  private readonly windowWaiters: Array<() => void> = [];
  private timer: number = -1;
  private sendNext: number = 0;
  private recvNext: number = 0;
  private finOffset: number = -1;
  private remoteFin: boolean = false;
  private sentFin: boolean = false;
  private lastFinSentMs: number = 0;
  private finRetries: number = 0;
  private lastReceiveMs: number = Date.now();
  private pendingAck: number = -1;
  private ackScheduled: boolean = false;
  private closed: boolean = false;
  private faultText: string = '';
  private chunkSize: number = MQTT_TUNNEL_DEFAULT_CHUNK_SIZE;
  private windowFrames: number = MQTT_TUNNEL_DEFAULT_WINDOW_FRAMES;
  private onData: (data: Uint8Array) => void = (data: Uint8Array): void => {};
  private onEof: () => void = (): void => {};

  constructor(mqtts: Mqtt311Client[], key: Uint8Array, upTopic: string,
    downTopic: string, session: number, onFault: (message: string) => void) {
    this.mqtts = mqtts;
    this.key = key;
    this.aes = new AesGcmContext(key);
    this.upTopic = upTopic;
    this.downTopic = downTopic;
    this.session = session;
    this.onFault = onFault;
    this.timer = setInterval((): void => {
      this.tick().catch((err: Error): void => {
        this.fault(err.message);
      });
    }, 200);
  }

  bind(onData: (data: Uint8Array) => void, onEof: () => void): void {
    this.onData = onData;
    this.onEof = onEof;
  }

  /** 协商完成后更新发送侧参数；接收侧与分片边界无关。 */
  configure(chunkSize: number, windowFrames: number): void {
    this.chunkSize = Math.max(1024, Math.min(MQTT_TUNNEL_MAX_CHUNK_SIZE, chunkSize));
    this.windowFrames = Math.max(1, Math.min(MQTT_TUNNEL_MAX_WINDOW_FRAMES, windowFrames));
  }

  chunkSizeBytes(): number {
    return this.chunkSize;
  }

  windowFrameCount(): number {
    return this.windowFrames;
  }

  isOpen(): boolean {
    return !this.closed && this.faultText.length === 0;
  }

  async handleFrame(frame: MqttTunnelFrame): Promise<void> {
    if (frame.session !== this.session || this.closed) {
      return;
    }
    this.lastReceiveMs = Date.now();
    if (frame.type === MQTT_TUNNEL_TYPE_DATA) {
      this.handleData(frame.seq, frame.payload);
      this.scheduleAck(this.recvNext);
      return;
    }
    if (frame.type === MQTT_TUNNEL_TYPE_ACK) {
      this.handleAck(frame.ack);
      return;
    }
    if (frame.type === MQTT_TUNNEL_TYPE_FIN) {
      this.handleFin(frame.seq);
      return;
    }
    if (frame.type === MQTT_TUNNEL_TYPE_RESET) {
      this.fault('MQTT 中继被对方重置');
    }
  }

  private handleData(seq: number, payload: Uint8Array): void {
    if (this.faultText.length > 0 || this.remoteFin) {
      return;
    }
    if (seq === this.recvNext) {
      this.deliver(payload);
      this.recvNext += payload.length;
      while (this.outOfOrder.has(this.recvNext)) {
        const next = this.outOfOrder.get(this.recvNext);
        this.outOfOrder.delete(this.recvNext);
        if (next !== undefined) {
          this.deliver(next);
          this.recvNext += next.length;
        }
      }
    } else if (seq > this.recvNext && this.outOfOrder.size < 64 &&
      !this.outOfOrder.has(seq)) {
      this.outOfOrder.set(seq, payload);
    }
    if (this.recvNext > MQTT_TUNNEL_MAX_SESSION_BYTES) {
      this.fault('MQTT 中继单次会话超过 64 MiB，已中止');
      return;
    }
    if (this.finOffset >= 0 && this.recvNext >= this.finOffset &&
      this.outOfOrder.size === 0) {
      this.remoteFin = true;
      this.onEof();
    }
  }

  private deliver(payload: Uint8Array): void {
    this.onData(payload);
  }

  private handleAck(ack: number): void {
    while (true) {
      let firstKey: number = -1;
      let firstSize: number = 0;
      this.unacked.forEach((segment: MqttTunnelSegment, seq: number): void => {
        if (firstKey < 0) {
          firstKey = seq;
          firstSize = segment.data.length;
        }
      });
      if (firstKey < 0 || firstKey + firstSize > ack) {
        break;
      }
      this.unacked.delete(firstKey);
      const waiter = this.windowWaiters.shift();
      if (waiter !== undefined) {
        waiter();
      }
    }
  }

  private handleFin(finSeq: number): void {
    this.finOffset = finSeq;
    if (this.recvNext >= finSeq && this.outOfOrder.size === 0) {
      this.remoteFin = true;
      this.onEof();
    }
  }

  private async acquireWindow(token: CancelToken): Promise<void> {
    while (this.unacked.size >= this.windowFrames) {
      token.throwIfCancelled();
      if (this.faultText.length > 0) {
        throw new Error(this.faultText);
      }
      await new Promise<void>((resolve: () => void): void => {
        this.windowWaiters.push(resolve);
      });
    }
  }

  async write(bytes: Uint8Array, token: CancelToken): Promise<void> {
    if (this.closed) {
      throw new Error('MQTT 中继已关闭');
    }
    if (this.faultText.length > 0) {
      throw new Error(this.faultText);
    }
    let offset: number = 0;
    while (offset < bytes.length) {
      const size = Math.min(this.chunkSize, bytes.length - offset);
      await this.acquireWindow(token);
      const chunk = new Uint8Array(size);
      chunk.set(bytes.subarray(offset, offset + size));
      const seq = this.sendNext;
      this.sendNext += size;
      this.unacked.set(seq, new MqttTunnelSegment(chunk, Date.now()));
      await this.sendData(seq, chunk);
      offset += size;
    }
  }

  /**
   * 数据帧在健康连接间轮询；命中已断开/发布失败的 broker 时自动改走下一条，
   * 任意一条存活即可完成发送，只有全部不可用才抛错交给上层续传。
   */
  private async publishFrame(frame: Uint8Array): Promise<void> {
    const count: number = this.mqtts.length;
    if (count === 0) {
      throw new Error('MQTT 未连接');
    }
    const start: number = this.mqttIndex % count;
    this.mqttIndex = (start + 1) % count;
    let lastError: Error | undefined = undefined;
    for (let offset = 0; offset < count; offset++) {
      const client: Mqtt311Client = this.mqtts[(start + offset) % count];
      if (!client.isOpen()) {
        continue;
      }
      try {
        await client.publish(this.upTopic, frame);
        return;
      } catch (err) {
        lastError = err as Error;
        // 该路已失效：关闭并从后续轮询中剔除，立即尝试下一条健康连接。
        try {
          await client.close();
        } catch (closeErr) {
          // 忽略单条连接关闭失败。
        }
      }
    }
    throw lastError !== undefined ? lastError : new Error('MQTT 所有连接均不可用');
  }

  /** 40ms 内只回一次累计 ACK，减少公共 broker 报文数。 */
  private scheduleAck(ack: number): void {
    this.pendingAck = ack;
    if (this.ackScheduled) {
      return;
    }
    this.ackScheduled = true;
    setTimeout((): void => {
      this.ackScheduled = false;
      const latest: number = this.pendingAck;
      if (latest >= 0) {
        this.sendControl(MQTT_TUNNEL_TYPE_ACK, 0, latest).catch((): void => {});
      }
    }, 40);
  }

  private async sendData(seq: number, payload: Uint8Array): Promise<void> {
    const frame = await encodeTunnelFrame(this.aes, this.upTopic,
      MQTT_TUNNEL_TYPE_DATA, this.session, seq, 0, payload);
    await this.publishFrame(frame);
  }

  private async sendControl(type: number, seq: number, ack: number): Promise<void> {
    try {
      const frame = await encodeTunnelFrame(this.aes, this.upTopic,
        type, this.session, seq, ack, new Uint8Array(0));
      await this.publishFrame(frame);
    } catch (err) {
      // 连接已断：由读取方/tick 感知。
    }
  }

  private async tick(): Promise<void> {
    if (this.closed) {
      return;
    }
    const now = Date.now();
    const resend: number[] = [];
    this.unacked.forEach((segment: MqttTunnelSegment, seq: number): void => {
      if (now - segment.lastSentMs < MQTT_TUNNEL_RETRANSMIT_MS) {
        return;
      }
      if (segment.retries >= MQTT_TUNNEL_MAX_RETRIES) {
        this.fault('MQTT 中继重传失败，对端可能已离线');
        return;
      }
      segment.retries++;
      segment.lastSentMs = now;
      resend.push(seq);
    });
    for (let i = 0; i < resend.length; i++) {
      const segment = this.unacked.get(resend[i]);
      if (segment !== undefined) {
        await this.sendData(resend[i], segment.data);
      }
    }
    // 有未确认数据却 30 秒收不到任何帧：broker 半开或对端掉线。
    if (this.unacked.size > 0 && now - this.lastReceiveMs > 30_000) {
      this.fault('MQTT 中继 30 秒无响应，正在重连');
      return;
    }
    if (this.sentFin && now - this.lastFinSentMs >= MQTT_TUNNEL_RETRANSMIT_MS) {
      if (this.finRetries++ >= MQTT_TUNNEL_MAX_RETRIES) {
        return;
      }
      this.lastFinSentMs = now;
      await this.sendControl(MQTT_TUNNEL_TYPE_FIN, this.sendNext, 0);
    }
  }

  private fault(message: string): void {
    if (this.faultText.length > 0) {
      return;
    }
    this.faultText = message;
    while (this.windowWaiters.length > 0) {
      const waiter = this.windowWaiters.shift();
      if (waiter !== undefined) {
        waiter();
      }
    }
    this.onFault(message);
  }

  async close(): Promise<void> {
    if (this.closed) {
      return;
    }
    this.closed = true;
    if (this.timer >= 0) {
      clearInterval(this.timer);
      this.timer = -1;
    }
    if (!this.remoteFin) {
      this.sentFin = true;
      this.lastFinSentMs = Date.now();
      await this.sendControl(MQTT_TUNNEL_TYPE_FIN, this.sendNext, 0);
    }
    try {
      for (let i = 0; i < this.mqtts.length; i++) {
        await this.mqtts[i].close();
      }
    } catch (err) {
      // 忽略。
    }
    this.onEof();
  }
}

/** 手机侧发起：逐个 broker 重发 OPEN，直到电脑回 OPEN_ACK。 */
export class MqttTunnelConnector {
  static async connect(deviceId: string, p2pKeyHex: string,
    token: CancelToken, log: (message: string) => void,
    onFault: ((message: string) => void) | null): Promise<MqttTunnelTransport> {
    const normalizedId = deviceId.trim().toLowerCase();
    if (normalizedId.length !== 32) {
      throw new Error('MQTT 中继需要有效的设备 ID');
    }
    const key = await deriveMqttTunnelKey(p2pKeyHex);
    const upTopic = mqttTunnelUpTopic(normalizedId);
    const downTopic = mqttTunnelDownTopic(normalizedId);
    const pairs: MqttBrokerPair[] = await MqttBrokerRacer.connectAll(
      'lumacraft-mt-ph', [downTopic], token, log);
    const pair: MqttBrokerPair = pairs[0];
    const mqtts: Mqtt311Client[] = pairs.map(
      (item: MqttBrokerPair): Mqtt311Client => item.client);
    let transport: MqttTunnelTransport | null = null;
    try {
        const sessionBytes = hexToBytesStrict(await randomBytesHex(4));
        const sessionView = new DataView(sessionBytes.buffer);
        let session = sessionView.getInt32(0, false);
        if (session === 0) {
          session = 1;
        }
        let accepted: boolean = false;
        let rejected: string = '';
        let ackPayload: Uint8Array = new Uint8Array(0);
        const proposal = encodeTunnelCapabilities(
          MQTT_TUNNEL_INITIAL_CHUNK_SIZE, MQTT_TUNNEL_INITIAL_WINDOW_FRAMES,
          `${pair.endpoint.host}:${pair.endpoint.port}`);
        const aes = new AesGcmContext(key);
        const tunnel = new MqttTunnelTransport(
          mqtts, key, upTopic, downTopic, session,
          (message: string): void => {
            log(message);
            if (onFault !== null) {
              onFault(message);
            }
          }
        );
        transport = tunnel;

        for (let i = 0; i < mqtts.length; i++) {
        mqtts[i].startReadLoop((topic: string, payload: Uint8Array): void => {
          if (topic !== downTopic) {
            return;
          }
          decodeTunnelFrame(aes, topic, payload).then((frame: MqttTunnelFrame | null): void => {
            if (frame === null || frame.session !== session) {
              return;
            }
            if (frame.type === MQTT_TUNNEL_TYPE_OPEN_ACK) {
              ackPayload = frame.payload;
              accepted = true;
              return;
            }
            if (frame.type === MQTT_TUNNEL_TYPE_RESET) {
              rejected = '电脑拒绝建立 MQTT 中继会话';
              return;
            }
            tunnel.handleFrame(frame).catch((err: Error): void => {
              log(`MQTT 中继帧处理失败：${err.message}`);
            });
          }).catch((err: Error): void => {
            log(`MQTT 中继解码失败：${err.message}`);
          });
        });
        }

        const deadline = Date.now() + MQTT_TUNNEL_OPEN_TIMEOUT_MS;
        while (Date.now() < deadline && !accepted && rejected.length === 0) {
          const open = await encodeTunnelFrame(aes, upTopic,
            MQTT_TUNNEL_TYPE_OPEN, session, 0, 0, proposal);
          await mqtts[0].publish(upTopic, open);
          const until = Date.now() + MQTT_TUNNEL_OPEN_RETRY_MS;
          while (Date.now() < until && !accepted && rejected.length === 0) {
            token.throwIfCancelled();
            await delay(100);
          }
        }
        if (rejected.length > 0) {
          throw new Error(rejected);
        }
        if (!accepted) {
          throw new Error('MQTT 中继等待电脑响应超时');
        }
        const negotiated = negotiateTunnelCapabilities(ackPayload);
        if (negotiated !== null) {
          tunnel.configure(negotiated[0], negotiated[1]);
        }
        log(`MQTT 小文件中继已连接（${pair.endpoint.toString()}，` +
          `${Math.floor(tunnel.chunkSizeBytes() / 1024)} KiB × ` +
          `${tunnel.windowFrameCount()} 帧）`);
        return tunnel;
    } catch (err) {
      const message = (err as Error).message;
      if (transport !== null) {
        try {
          await transport.close();
        } catch (closeError) {
          // 忽略。
        }
      }
      try {
        for (let i = 0; i < mqtts.length; i++) {
          await mqtts[i].close();
        }
      } catch (closeError) {
        // 忽略。
      }
      throw new Error(`MQTT 中继建立失败（${pair.endpoint.toString()}）：${message}`);
    }
  }
}
