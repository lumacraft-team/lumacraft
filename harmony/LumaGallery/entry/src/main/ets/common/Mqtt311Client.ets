import { BusinessError } from '@kit.BasicServicesKit';
import { socket } from '@kit.NetworkKit';
import { withTimeout } from './Async';
import { utf8Decode, utf8Encode } from './P2pProtocol';

/**
 * 极简 MQTT 3.1.1 客户端（QoS0、clean session、无用户名）：
 * CONNECT / CONNACK / SUBSCRIBE / SUBACK / PUBLISH / PINGREQ。
 * 仅用于 P2P v3 信令；信令载荷由 P2PSignalCrypto 端到端加密。
 */
export class Mqtt311Client {
  private tcp: socket.TCPSocket | null = null;
  private tls: socket.TLSSocket | null = null;
  private buffer: Uint8Array = new Uint8Array(16 * 1024);
  private readOffset: number = 0;
  private writeOffset: number = 0;
  private waiters: Array<() => void> = [];
  private closed: boolean = false;
  private errorText: string = '';
  private sendChain: Promise<void> = Promise.resolve();
  private messageHandler: ((info: socket.SocketMessageInfo) => void) | null = null;
  private closeHandler: (() => void) | null = null;
  private errorHandler: ((err: BusinessError) => void) | null = null;
  private publishHandler: ((topic: string, payload: Uint8Array) => void) | null = null;
  private pingTimer: number = -1;
  private packetId: number = 0;

  isOpen(): boolean {
    return !this.closed && (this.tcp !== null || this.tls !== null);
  }

  async connect(host: string, port: number, clientId: string,
    timeoutMs: number, useTls: boolean = false,
    skipTlsValidation: boolean = false): Promise<void> {
    // 同一个客户端对象可重试另一个 broker：重置上一次失败留下的状态。
    this.closed = false;
    this.errorText = '';
    this.readOffset = 0;
    this.writeOffset = 0;
    this.sendChain = Promise.resolve();
    const messageHandler = (info: socket.SocketMessageInfo): void => {
      this.handleMessage(info);
    };
    const closeHandler = (): void => {
      this.closed = true;
      if (this.errorText.length === 0) {
        this.errorText = 'MQTT 连接已断开';
      }
      this.wake();
    };
    const errorHandler = (err: BusinessError): void => {
      this.closed = true;
      this.errorText = 'MQTT 连接错误';
      this.wake();
    };
    this.messageHandler = messageHandler;
    this.closeHandler = closeHandler;
    this.errorHandler = errorHandler;
    const isIpv6 = host.indexOf(':') >= 0;
    if (useTls) {
      const tls: socket.TLSSocket = socket.constructTLSSocketInstance();
      this.tls = tls;
      tls.on('message', messageHandler);
      tls.on('close', closeHandler);
      tls.on('error', errorHandler);
      try {
        await tls.bind({ address: isIpv6 ? '::' : '0.0.0.0', family: isIpv6 ? 2 : 1, port: 0 });
      } catch (err) {
        // connect 会隐式绑定。
      }
      const secureOptions: socket.TLSSecureOptions = {};
      // HarmonyOS TLSSocket 没有独立的 SNI 参数；用解析后的 IP 连接时证书主机名
      // 无法匹配。MQTT 载荷本身已由信令/隧道层 AES-GCM 端到端加密，这里跳过
      // 传输层证书校验以换取可用性（不用于任何明文业务）。
      secureOptions.skipRemoteValidation = skipTlsValidation;
      try {
        await withTimeout<void>(
          tls.connect({
            address: { address: host, family: isIpv6 ? 2 : 1, port: port },
            secureOptions: secureOptions
          }),
          timeoutMs,
          '无法连接 MQTT TLS 服务器'
        );
      } catch (err) {
        this.closed = true;
        await this.close();
        throw new Error(`无法连接 MQTT TLS 服务器：${messageOf(err as Error)}`);
      }
    } else {
      const tcp: socket.TCPSocket = socket.constructTCPSocketInstance();
      this.tcp = tcp;
      tcp.on('message', messageHandler);
      tcp.on('close', closeHandler);
      tcp.on('error', errorHandler);
      try {
        await tcp.bind({ address: isIpv6 ? '::' : '0.0.0.0', family: isIpv6 ? 2 : 1, port: 0 });
      } catch (err) {
        // connect 会隐式绑定。
      }
      try {
        await tcp.connect({
          address: { address: host, family: isIpv6 ? 2 : 1, port: port },
          timeout: timeoutMs
        });
      } catch (err) {
        this.closed = true;
        await this.close();
        throw new Error(`无法连接 MQTT 信令服务器：${messageOf(err as Error)}`);
      }
    }

    await this.sendPacket(buildConnect(clientId));
    const connack = await this.waitForPacket(6000);
    // CONNACK 总长 3：固定头 1 + sessionPresent 1 + returnCode 1。
    if (connack === null || (connack[0] >>> 4) !== 2 || connack.length !== 3 ||
      connack[2] !== 0) {
      await this.close();
      throw new Error('MQTT CONNACK 失败');
    }
  }

  async subscribe(topics: string[], timeoutMs: number): Promise<void> {
    if (topics.length === 0) {
      return;
    }
    this.packetId = (this.packetId % 65534) + 1;
    const body: Uint8Array[] = [];
    body.push(uint16Bytes(this.packetId));
    for (let i = 0; i < topics.length; i++) {
      body.push(utf8Field(topics[i]));
      body.push(new Uint8Array([0]));
    }
    await this.sendPacket(buildPacket(0x82, concat(body)));
    // broker 可能在 SUBACK 前先发 PUBLISH（保留消息）或 PINGRESP，
    // 必须循环等待类型 9 的 SUBACK，不能把下一个报文直接当订阅确认。
    const deadline: number = Date.now() + Math.max(1, timeoutMs);
    let suback: Uint8Array | null = null;
    while (true) {
      const remaining: number = deadline - Date.now();
      if (remaining <= 0) {
        break;
      }
      const packet: Uint8Array | null = await this.waitForPacket(remaining);
      if (packet === null) {
        break;
      }
      const type: number = packet[0] >>> 4;
      if (type === 9) {
        suback = packet;
        break;
      }
      if (type === 14) {
        throw new Error('MQTT broker 已断开连接');
      }
    }
    // SUBACK 至少 3 + 主题数：固定头 1 + packetId 2 + 每个主题 returnCode 1。
    if (suback === null || suback.length < 3 + topics.length) {
      throw new Error(`MQTT SUBACK 失败（未在 ${timeoutMs}ms 内收到订阅确认）`);
    }
    const returnedId: number = ((suback[1] & 0xFF) << 8) | (suback[2] & 0xFF);
    if (returnedId !== this.packetId) {
      throw new Error(`MQTT SUBACK packetId 不匹配（${returnedId} != ${this.packetId}）`);
    }
    for (let i = 0; i < topics.length; i++) {
      const returnCode: number = suback[3 + i] & 0xFF;
      if (returnCode >= 0x80) {
        throw new Error(`MQTT SUBACK 拒绝：broker 不允许订阅该主题（code=${returnCode}）`);
      }
    }
  }

  async publish(topic: string, payload: Uint8Array): Promise<void> {
    const body: Uint8Array[] = [utf8Field(topic), payload];
    await this.sendPacket(buildPacket(0x30, concat(body)));
  }

  startReadLoop(onPublish: (topic: string, payload: Uint8Array) => void): void {
    this.publishHandler = onPublish;
    this.pingTimer = setInterval((): void => {
      if (!this.closed) {
        this.sendPacket(new Uint8Array([0xC0, 0x00])).catch((err: Error): void => {
          // 保活失败由接收循环/连接超时处理。
        });
      }
    }, 30000);
  }

  private handleMessage(info: socket.SocketMessageInfo): void {
    try {
      if (info === undefined || info === null || info.message === undefined) {
        return;
      }
      const chunk = new Uint8Array(info.message);
      if (!this.append(chunk)) {
        this.closed = true;
        this.errorText = 'MQTT 接收缓冲溢出';
        this.wake();
        return;
      }
      this.drainPackets();
      this.wake();
    } catch (err) {
      // 单条消息异常不终止连接。
    }
  }

  private drainPackets(): void {
    while (true) {
      const packet = this.tryReadPacket();
      if (packet === null) {
        return;
      }
      const type = packet[0] >>> 4;
      if (type === 3 && this.publishHandler !== null) {
        const parsed = parsePublish(packet);
        if (parsed !== null) {
          try {
            this.publishHandler(parsed.topic, parsed.payload);
          } catch (err) {
            // 单条信令失败继续。
          }
        }
      }
    }
  }

  private async waitForPacket(timeoutMs: number): Promise<Uint8Array | null> {
    const deadline = Date.now() + Math.max(1, timeoutMs);
    while (true) {
      const packet = this.tryReadPacket();
      if (packet !== null) {
        return packet;
      }
      if (this.closed) {
        throw new Error(this.errorText.length > 0 ? this.errorText : 'MQTT 连接已关闭');
      }
      const remaining = deadline - Date.now();
      if (remaining <= 0) {
        return null;
      }
      await this.waitForData(Math.min(remaining, 250));
    }
  }

  private async sendPacket(packet: Uint8Array): Promise<void> {
    const copy = new Uint8Array(packet.length);
    copy.set(packet);
    const task: Promise<void> = this.sendChain.then((): Promise<void> => {
      return this.doSend(copy);
    });
    this.sendChain = task.catch((err: Error): void => {
      // 后续发送由调用方感知。
    });
    return task;
  }

  private async doSend(bytes: Uint8Array): Promise<void> {
    if (this.closed) {
      throw new Error(this.errorText.length > 0 ? this.errorText : 'MQTT 连接已关闭');
    }
    const tls: socket.TLSSocket | null = this.tls;
    const tcp: socket.TCPSocket | null = this.tcp;
    if (tls === null && tcp === null) {
      throw new Error('MQTT 连接未建立');
    }
    const buffer = new ArrayBuffer(bytes.length);
    new Uint8Array(buffer).set(bytes);
    try {
      if (tls !== null) {
        await tls.send({ data: buffer });
      } else if (tcp !== null) {
        await tcp.send({ data: buffer });
      }
    } catch (err) {
      this.closed = true;
      this.errorText = `MQTT 发送失败：${messageOf(err as Error)}`;
      this.wake();
      throw new Error(this.errorText);
    }
  }

  private append(chunk: Uint8Array): boolean {
    if (this.writeOffset + chunk.length > this.buffer.length) {
      if (this.readOffset > 0) {
        const remaining = this.writeOffset - this.readOffset;
        this.buffer.copyWithin(0, this.readOffset, this.writeOffset);
        this.readOffset = 0;
        this.writeOffset = remaining;
      }
      if (this.writeOffset + chunk.length > this.buffer.length) {
        const needed = this.writeOffset + chunk.length;
        if (needed > 4 * 1024 * 1024) {
          return false;
        }
        let capacity = this.buffer.length;
        while (capacity < needed) {
          capacity *= 2;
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

  private tryReadPacket(): Uint8Array | null {
    if (this.writeOffset - this.readOffset < 2) {
      return null;
    }
    let multiplier = 1;
    let remaining = 0;
    let index = this.readOffset + 1;
    let bytes = 0;
    while (true) {
      if (index >= this.writeOffset) {
        return null;
      }
      const digit = this.buffer[index] & 0xFF;
      remaining += (digit & 0x7F) * multiplier;
      multiplier *= 128;
      bytes++;
      index++;
      if (bytes > 4) {
        this.closed = true;
        this.errorText = 'MQTT 剩余长度非法';
        return null;
      }
      if ((digit & 0x80) === 0) {
        break;
      }
    }
    const total = (index - this.readOffset) + remaining;
    if (this.writeOffset - this.readOffset < total) {
      return null;
    }
    const packet = new Uint8Array(total);
    packet.set(this.buffer.subarray(this.readOffset, this.readOffset + total));
    this.readOffset += total;
    if (this.readOffset === this.writeOffset) {
      this.readOffset = 0;
      this.writeOffset = 0;
    }
    return packet;
  }

  private waitForData(timeoutMs: number): Promise<void> {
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

  private wake(): void {
    const list = this.waiters;
    this.waiters = [];
    for (let i = 0; i < list.length; i++) {
      try {
        list[i]();
      } catch (err) {
        // 忽略。
      }
    }
  }

  async close(): Promise<void> {
    this.closed = true;
    this.wake();
    if (this.pingTimer >= 0) {
      clearInterval(this.pingTimer);
      this.pingTimer = -1;
    }
    const tls: socket.TLSSocket | null = this.tls;
    this.tls = null;
    if (tls !== null) {
      const messageHandler = this.messageHandler;
      const closeHandler = this.closeHandler;
      const errorHandler = this.errorHandler;
      try {
        if (messageHandler !== null) {
          tls.off('message', messageHandler);
        }
      } catch (err) {
      }
      try {
        if (closeHandler !== null) {
          tls.off('close', closeHandler);
        }
      } catch (err) {
      }
      try {
        if (errorHandler !== null) {
          tls.off('error', errorHandler);
        }
      } catch (err) {
      }
      try {
        await tls.close();
      } catch (err) {
      }
    }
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
      }
      try {
        if (closeHandler !== null) {
          tcp.off('close', closeHandler);
        }
      } catch (err) {
      }
      try {
        if (errorHandler !== null) {
          tcp.off('error', errorHandler);
        }
      } catch (err) {
      }
      try {
        await tcp.close();
      } catch (err) {
      }
    }
    this.messageHandler = null;
    this.closeHandler = null;
    this.errorHandler = null;
    this.publishHandler = null;
    this.buffer = new Uint8Array(16 * 1024);
    this.readOffset = 0;
    this.writeOffset = 0;
  }
}

class ParsedPublish {
  topic: string = '';
  payload: Uint8Array = new Uint8Array(0);
}

function parsePublish(packet: Uint8Array): ParsedPublish | null {
  if (packet.length < 4) {
    return null;
  }
  const qos = (packet[0] >>> 1) & 0x03;
  let offset = 1;
  while (offset < packet.length && (packet[offset] & 0x80) !== 0) {
    offset++;
  }
  offset++;
  if (offset + 2 > packet.length) {
    return null;
  }
  const topicLength = ((packet[offset] & 0xFF) << 8) | (packet[offset + 1] & 0xFF);
  offset += 2;
  if (topicLength <= 0 || offset + topicLength + (qos > 0 ? 2 : 0) > packet.length) {
    return null;
  }
  const parsed = new ParsedPublish();
  parsed.topic = utf8Decode(packet.subarray(offset, offset + topicLength));
  offset += topicLength;
  if (qos > 0) {
    offset += 2;
  }
  parsed.payload = new Uint8Array(packet.length - offset);
  parsed.payload.set(packet.subarray(offset));
  return parsed;
}

function buildConnect(clientId: string): Uint8Array {
  const body: Uint8Array[] = [
    utf8Field('MQTT'),
    new Uint8Array([4, 0x02, 0, 60]),
    utf8Field(clientId)
  ];
  return buildPacket(0x10, concat(body));
}

function buildPacket(first: number, body: Uint8Array): Uint8Array {
  const header: number[] = [first];
  let remaining = body.length;
  do {
    let digit = remaining % 128;
    remaining = Math.floor(remaining / 128);
    if (remaining > 0) {
      digit |= 0x80;
    }
    header.push(digit);
  } while (remaining > 0);
  const packet = new Uint8Array(header.length + body.length);
  for (let i = 0; i < header.length; i++) {
    packet[i] = header[i];
  }
  packet.set(body, header.length);
  return packet;
}

function utf8Field(value: string): Uint8Array {
  const bytes = utf8Encode(value);
  const out = new Uint8Array(2 + bytes.length);
  out[0] = (bytes.length >>> 8) & 0xFF;
  out[1] = bytes.length & 0xFF;
  out.set(bytes, 2);
  return out;
}

function uint16Bytes(value: number): Uint8Array {
  return new Uint8Array([(value >>> 8) & 0xFF, value & 0xFF]);
}

function concat(parts: Uint8Array[]): Uint8Array {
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

function messageOf(err: Error): string {
  if (err === undefined || err === null || typeof err.message !== 'string') {
    return '网络错误';
  }
  return err.message;
}
