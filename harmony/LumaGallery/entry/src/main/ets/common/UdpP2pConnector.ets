import { BusinessError } from '@kit.BasicServicesKit';
import { connection, socket } from '@kit.NetworkKit';
import { CancelToken, delay, withTimeout } from './Async';
import { Logger } from './Logger';
import { utf8Decode, utf8Encode } from './P2pProtocol';
import { isValidIpv4 } from './SyncProtocol';
import { randomBytesHex } from './P2pCrypto';
import {
  encodeP2PUdpPacket,
  parseP2PUdpPacket,
  P2PUdpDatagram,
  P2P_UDP_TYPE_PROBE,
  P2P_UDP_TYPE_PROBEACK,
  P2P_UDP_TYPE_SYN,
  P2P_UDP_TYPE_SYNACK
} from './P2PUdpProtocol';
import {
  candidateIpv4Hex,
  deriveSignalKey,
  encryptSignal,
  newSessionHex,
  P2PCandidate,
  P2PSignalMessage,
  parseSessionHex,
  signalTopic,
  tryDecryptSignal
} from './P2PSignalCrypto';
import { Mqtt311Client } from './Mqtt311Client';
import {
  buildStunBindingRequest,
  isStunMessage,
  newStunTransactionHex,
  parseStunBindingResponse,
  parseStunServer,
  resolveStunIpv4,
  StunMappedAddress,
  STUN_SERVERS
} from './StunClient';

function isUsableLanIpv4(ip: string): boolean {
  if (!isValidIpv4(ip) || ip.startsWith('127.') || ip.startsWith('169.254.')) {
    return false;
  }
  const parts: string[] = ip.split('.');
  const first: number = Number(parts[0]);
  const second: number = Number(parts[1]);
  if (!Number.isFinite(first) || !Number.isFinite(second)) {
    return false;
  }
  if (first === 0 || first >= 224) {
    return false;
  }
  // 198.18.0.0/15 常被 Clash/Meta TUN 用作 fake-IP，对方不可达。
  if (first === 198 && (second === 18 || second === 19)) {
    return false;
  }
  return true;
}

const TAG: string = 'UdpP2pConnector';
const MQTT_HOST: string = 'broker-cn.emqx.io';
const MQTT_PORT: number = 1883;
const MQTT_ALTERNATE_HOST: string = 'test.mosquitto.org';
const STUN_SERVER_TIMEOUT_MS: number = 800;
const STUN_TOTAL_TIMEOUT_MS: number = 2600;
const SIGNAL_WAIT_MS: number = 9000;
const PUNCH_TIMEOUT_MS: number = 12000;
const SYN_TIMEOUT_MS: number = 5000;
const SIGNAL_PUBLISH_INTERVAL_MS: number = 4000;
const MAX_CANDIDATES: number = 8;

/** UDP 打洞参数。 */
export class P2pUdpConfig {
  deviceId: string = '';
  p2pKeyHex: string = '';
  port: number = 47823;
  hosts: string[] = [];
  deviceName: string = 'LumaGallery HarmonyOS';
  timeoutMs: number = 30000;
}

/** 打洞成功后的底层链路，交给 P2pUdpSocket 接管。 */
export class UdpP2pLink {
  readonly udp: socket.UDPSocket;
  readonly remoteIp: string;
  readonly remotePort: number;
  readonly connectionId: number;

  constructor(udp: socket.UDPSocket, remoteIp: string, remotePort: number,
    connectionId: number) {
    this.udp = udp;
    this.remoteIp = remoteIp;
    this.remotePort = remotePort;
    this.connectionId = connectionId;
  }
}

/**
 * P2P v3 连接建立：STUN 公网映射 → MQTT 交换加密候选 → UDP 打洞 → SYN。
 * 全程使用同一个 UDP socket，保证 STUN 映射端口与实际传输端口一致。
 */
export class UdpP2pConnector {
  private udp: socket.UDPSocket | null = null;
  private handler: ((info: socket.SocketMessageInfo) => void) | null = null;
  private mqtt: Mqtt311Client | null = null;
  private signalKey: Uint8Array = new Uint8Array(0);
  private config: P2pUdpConfig = new P2pUdpConfig();
  private token: CancelToken = new CancelToken();
  private localPort: number = 0;
  private localCandidates: P2PCandidate[] = [];
  private stunWaiters: Map<string, (mapped: StunMappedAddress | null) => void> = new Map();
  private pcCandidatesResolver: ((value: P2PCandidate[]) => void) | null = null;
  private pendingPcCandidates: P2PCandidate[] = [];
  private reachableResolver: ((value: P2PCandidate) => void) | null = null;
  private synResolver: ((value: boolean) => void) | null = null;
  private probeSession: Uint8Array = new Uint8Array(16);
  private probeSessionHex: string = '';
  private synConnectionId: number = 0;
  private expectedRemotePort: number = 0;
  private punchCandidates: P2PCandidate[] = [];
  private closed: boolean = false;

  async connect(config: P2pUdpConfig, token: CancelToken): Promise<UdpP2pLink> {
    this.config = config;
    this.token = token;
    // 信令里的 session 必须与 PROBE 使用同一个值；电脑据此过滤打洞包。
    this.probeSessionHex = await newSessionHex();
    this.probeSession = hexBytes(this.probeSessionHex);
    this.signalKey = await deriveSignalKey(config.p2pKeyHex);
    const udp: socket.UDPSocket = socket.constructUDPSocketInstance();
    this.udp = udp;
    const handler = (info: socket.SocketMessageInfo): void => {
      this.handleUdpMessage(info);
    };
    this.handler = handler;
    await udp.bind({ address: '0.0.0.0', family: 1, port: 0 });
    udp.on('message', handler);

    try {
      const local: socket.NetAddress = await udp.getLocalAddress();
      this.localPort = local.port;
    } catch (err) {
      this.localPort = 0;
    }
    if (this.localPort <= 0) {
      throw new Error('无法获取 UDP 本地端口');
    }

    const mapped = await this.discoverStun();
    this.localCandidates = await this.buildCandidates(mapped);
    if (this.localCandidates.length === 0) {
      throw new Error('没有可用的 UDP 候选地址');
    }

    await this.startSignaling();
    const pcCandidates = await this.waitForPcCandidates();
    const reachable = await this.punch(pcCandidates);
    const connectionId = await this.sendSyn(reachable);
    await this.stopSignaling();
    if (this.handler !== null) {
      try {
        udp.off('message', this.handler);
      } catch (err) {
        // 已关闭。
      }
      this.handler = null;
    }
    Logger.info(`UDP 打洞成功：${reachable.ip}:${reachable.port}`);
    return new UdpP2pLink(udp, reachable.ip, reachable.port, connectionId);
  }

  private async discoverStun(): Promise<StunMappedAddress | null> {
    const deadline = Date.now() + STUN_TOTAL_TIMEOUT_MS;
    for (let i = 0; i < STUN_SERVERS.length; i++) {
      this.token.throwIfCancelled();
      if (Date.now() >= deadline) {
        break;
      }
      const server = parseStunServer(STUN_SERVERS[i]);
      if (server === null) {
        continue;
      }
      const ip = await resolveStunIpv4(server.host);
      if (ip.length === 0) {
        continue;
      }
      const transaction = await newStunTransactionHex();
      const request = buildStunBindingRequest(transaction);
      const response = new Promise<StunMappedAddress | null>((resolve) => {
        this.stunWaiters.set(transaction, resolve);
        setTimeout((): void => {
          if (this.stunWaiters.has(transaction)) {
            this.stunWaiters.delete(transaction);
            resolve(null);
          }
        }, STUN_SERVER_TIMEOUT_MS);
      });
      try {
        await this.sendUdp(ip, server.port, request);
      } catch (err) {
        this.stunWaiters.delete(transaction);
        continue;
      }
      const mapped = await response;
      if (mapped !== null) {
        return mapped;
      }
    }
    return null;
  }

  private async buildCandidates(mapped: StunMappedAddress | null): Promise<P2PCandidate[]> {
    const result: P2PCandidate[] = [];
    const seen: Set<string> = new Set<string>();
    if (mapped !== null && mapped.family === 1 && mapped.port > 0) {
      result.push(new P2PCandidate(mapped.ip, mapped.port, 'stun'));
      seen.add(mapped.ip);
    }
    try {
      const nets = await connection.getAllNets();
      for (let i = 0; i < nets.length; i++) {
        try {
          const props = await connection.getConnectionProperties(nets[i]);
          for (let j = 0; j < props.linkAddresses.length; j++) {
            const ip = props.linkAddresses[j].address.address;
            if (!isUsableLanIpv4(ip) || seen.has(ip)) {
              continue;
            }
            seen.add(ip);
            result.push(new P2PCandidate(ip, this.localPort, 'lan'));
          }
        } catch (err) {
          // 单个网卡读取失败继续。
        }
      }
    } catch (err) {
      Logger.warn('读取本机 IPv4 地址失败，仅使用 STUN 候选');
    }
    return result.slice(0, MAX_CANDIDATES);
  }

  private async startSignaling(): Promise<void> {
    const deviceId = this.config.deviceId.trim().toLowerCase();
    if (deviceId.length !== 32) {
      throw new Error('缺少设备标识，无法使用公共信令');
    }
    const mqtt = new Mqtt311Client();
    this.mqtt = mqtt;
    const clientId = `lumacraft-phone-${await randomBytesHex(4)}`;
    const hosts: string[] = [MQTT_HOST, 'broker.codenow.cn', 'broker.emqx.io', 'broker.hivemq.com', MQTT_ALTERNATE_HOST];
    let lastError: Error | null = null;
    for (let i = 0; i < hosts.length; i++) {
      try {
        const ip = await resolveHostIpv4(hosts[i]);
        if (ip.length === 0) {
          continue;
        }
        await mqtt.connect(ip, MQTT_PORT, clientId, 6000);
        await mqtt.subscribe([signalTopic(deviceId)], 6000);
        mqtt.startReadLoop((topic: string, payload: Uint8Array): void => {
          this.handleSignal(topic, payload).catch((err: Error): void => {
            Logger.warn(`处理信令失败：${err.message}`);
          });
        });
        this.token.throwIfCancelled();
        await this.publishCandidates();
        return;
      } catch (err) {
        lastError = err as Error;
        await mqtt.close();
      }
    }
    this.mqtt = null;
    throw new Error(`公共 MQTT 信令不可用${lastError !== null ? `：${lastError.message}` : ''}`);
  }

  private async publishCandidates(): Promise<void> {
    const mqtt = this.mqtt;
    if (mqtt === null || !mqtt.isOpen() || this.localCandidates.length === 0) {
      return;
    }
    const deviceId = this.config.deviceId.trim().toLowerCase();
    const topic = signalTopic(deviceId);
    const message = new P2PSignalMessage();
    message.role = 'phone';
    message.deviceId = deviceId;
    message.session = this.probeSessionHex;
    message.ts = Date.now();
    message.candidates = this.localCandidates;
    const encrypted = await encryptSignal(this.signalKey, topic, JSON.stringify(message));
    await mqtt.publish(topic, utf8Encode(encrypted));
  }

  private handleSignal(topic: string, payload: Uint8Array): Promise<void> {
    return this.processSignal(topic, payload);
  }

  private async processSignal(topic: string, payload: Uint8Array): Promise<void> {
    if (this.closed) {
      return;
    }
    if (topic !== signalTopic(this.config.deviceId.trim().toLowerCase())) {
      return;
    }
    const body = utf8Decode(payload).trim();
    const json = await tryDecryptSignal(this.signalKey, topic, body);
    if (json === null) {
      return;
    }
    let message: P2PSignalMessage;
    try {
      message = JSON.parse(json) as P2PSignalMessage;
    } catch (err) {
      return;
    }
    if (message === null || message === undefined || message.v !== 3 ||
      typeof message.role !== 'string' || message.role.toLowerCase() !== 'pc' ||
      typeof message.deviceId !== 'string' ||
      message.deviceId.toLowerCase() !== this.config.deviceId.trim().toLowerCase()) {
      return;
    }
    const now = Date.now();
    if (!Number.isFinite(message.ts) || Math.abs(now - message.ts) > 120000) {
      return;
    }
    const candidates: P2PCandidate[] = [];
    if (Array.isArray(message.candidates)) {
      for (let i = 0; i < message.candidates.length; i++) {
        const item = message.candidates[i];
        if (item !== null && item !== undefined && isValidIpv4(item.ip) &&
          Number.isFinite(item.port) && item.port > 0 && item.port <= 65535) {
          candidates.push(new P2PCandidate(item.ip, Math.floor(item.port), item.kind));
        }
      }
    }
    if (candidates.length === 0) {
      return;
    }
    this.pendingPcCandidates = candidates;
    if (this.pcCandidatesResolver !== null) {
      const resolver = this.pcCandidatesResolver;
      this.pcCandidatesResolver = null;
      resolver(candidates);
      // 收到对方候选后回发一次，缩短双方发现时延。
      this.publishCandidates().catch((err: Error): void => {
        Logger.warn(`回发候选失败：${err.message}`);
      });
    }
  }

  private waitForPcCandidates(): Promise<P2PCandidate[]> {
    return new Promise<P2PCandidate[]>((resolve, reject) => {
      if (this.pendingPcCandidates.length > 0) {
        const immediate = this.pendingPcCandidates;
        this.pendingPcCandidates = [];
        resolve(immediate);
        return;
      }
      let settled = false;
      let publisher: number = -1;
      let timer: number = -1;
      const finish = (candidates: P2PCandidate[]): void => {
        if (settled) {
          return;
        }
        settled = true;
        this.pcCandidatesResolver = null;
        if (publisher >= 0) {
          clearInterval(publisher);
        }
        if (timer >= 0) {
          clearTimeout(timer);
        }
        resolve(candidates);
      };
      this.pcCandidatesResolver = finish;
      publisher = setInterval((): void => {
        this.publishCandidates().catch((err: Error): void => {
          Logger.warn(`发送候选失败：${err.message}`);
        });
      }, SIGNAL_PUBLISH_INTERVAL_MS);
      timer = setTimeout((): void => {
        if (settled) {
          return;
        }
        settled = true;
        this.pcCandidatesResolver = null;
        if (publisher >= 0) {
          clearInterval(publisher);
        }
        reject(new Error('等待电脑打洞候选超时'));
      }, SIGNAL_WAIT_MS);
    });
  }

  private punch(candidates: P2PCandidate[]): Promise<P2PCandidate> {
    this.punchCandidates = candidates;
    return new Promise<P2PCandidate>((resolve, reject) => {
      let settled = false;
      let sender: number = -1;
      let timer: number = -1;
      const finish = (candidate: P2PCandidate): void => {
        if (settled) {
          return;
        }
        settled = true;
        this.reachableResolver = null;
        if (sender >= 0) {
          clearInterval(sender);
        }
        if (timer >= 0) {
          clearTimeout(timer);
        }
        resolve(candidate);
      };
      this.reachableResolver = finish;
      sender = setInterval((): void => {
        for (let i = 0; i < candidates.length; i++) {
          this.sendUdp(candidates[i].ip, candidates[i].port,
            encodeP2PUdpPacket(P2P_UDP_TYPE_PROBE, 0, 0, 0, this.probeSession))
            .catch((err: Error): void => {
              // 候选不可达：继续其他候选。
            });
        }
      }, 250);
      timer = setTimeout((): void => {
        if (settled) {
          return;
        }
        settled = true;
        this.reachableResolver = null;
        if (sender >= 0) {
          clearInterval(sender);
        }
        reject(new Error('UDP 打洞超时（NAT 可能为对称型）'));
      }, PUNCH_TIMEOUT_MS);
    });
  }

  private sendSyn(candidate: P2PCandidate): Promise<number> {
    return new Promise<number>((resolve, reject) => {
      this.synConnectionId = (Math.floor(Math.random() * 65534) + 1) & 0xFFFF;
      this.expectedRemotePort = candidate.port;
      let settled = false;
      let sender: number = -1;
      let timer: number = -1;
      const finish = (ok: boolean): void => {
        if (settled) {
          return;
        }
        settled = true;
        this.synResolver = null;
        if (sender >= 0) {
          clearInterval(sender);
        }
        if (timer >= 0) {
          clearTimeout(timer);
        }
        if (ok) {
          resolve(this.synConnectionId);
        } else {
          reject(new Error('UDP 打洞后连接电脑超时'));
        }
      };
      this.synResolver = (ok: boolean): void => {
        finish(ok);
      };
      sender = setInterval((): void => {
        this.sendUdp(candidate.ip, candidate.port,
          encodeP2PUdpPacket(P2P_UDP_TYPE_SYN, this.synConnectionId, 0, 0,
            new Uint8Array(0))).catch((err: Error): void => {
          // 重发直到超时。
        });
      }, 300);
      this.sendUdp(candidate.ip, candidate.port,
        encodeP2PUdpPacket(P2P_UDP_TYPE_SYN, this.synConnectionId, 0, 0,
          new Uint8Array(0))).catch((err: Error): void => {
        finish(false);
      });
      timer = setTimeout((): void => {
        finish(false);
      }, SYN_TIMEOUT_MS);
    });
  }

  private handleUdpMessage(info: socket.SocketMessageInfo): void {
    try {
      if (info === undefined || info === null || info.message === undefined) {
        return;
      }
      const data: Uint8Array = new Uint8Array(info.message);
      if (isStunMessage(data)) {
        this.stunWaiters.forEach((resolve: (mapped: StunMappedAddress | null) => void,
          transaction: string): void => {
          const mapped = parseStunBindingResponse(data, transaction);
          if (mapped !== null) {
            this.stunWaiters.delete(transaction);
            resolve(mapped);
          }
        });
        return;
      }
      const packet: P2PUdpDatagram | null = parseP2PUdpPacket(data);
      if (packet === null) {
        return;
      }
      const remoteInfo: socket.SocketRemoteInfo | undefined = info.remoteInfo;
      const remoteIp: string = remoteInfo !== undefined ? remoteInfo.address : '';
      const remotePort: number = remoteInfo !== undefined ? remoteInfo.port : 0;
      // 只接受电脑候选发来的打洞包；避免任意第三方注入 PROBE/RST/SYNACK。
      if (!this.isPunchCandidate(remoteIp, remotePort)) {
        return;
      }
      if (packet.type === P2P_UDP_TYPE_PROBE || packet.type === P2P_UDP_TYPE_PROBEACK) {
        if (bytesEqual(packet.payload, this.probeSession) && remoteIp.length > 0) {
          if (packet.type === P2P_UDP_TYPE_PROBE) {
            this.sendUdp(remoteIp, remotePort,
              encodeP2PUdpPacket(P2P_UDP_TYPE_PROBEACK, 0, 0, 0, this.probeSession))
              .catch((err: Error): void => {
                // 对方候选可能已失效。
              });
          }
          if (this.reachableResolver !== null) {
            this.reachableResolver(new P2PCandidate(remoteIp, remotePort, 'stun'));
          }
        }
        return;
      }
      if (packet.type === P2P_UDP_TYPE_SYNACK &&
        packet.connectionId === this.synConnectionId &&
        this.synResolver !== null) {
        this.synResolver(true);
      }
    } catch (err) {
      // 单包异常不影响打洞。
    }
  }

  private isPunchCandidate(ip: string, port: number): boolean {
    for (let i = 0; i < this.punchCandidates.length; i++) {
      if (this.punchCandidates[i].ip === ip && this.punchCandidates[i].port === port) {
        return true;
      }
    }
    return false;
  }

  private async sendUdp(ip: string, port: number, data: Uint8Array): Promise<void> {
    const udp: socket.UDPSocket | null = this.udp;
    if (udp === null || this.closed) {
      throw new Error('UDP 套接字已关闭');
    }
    const buffer = new ArrayBuffer(data.length);
    new Uint8Array(buffer).set(data);
    await udp.send({
      data: buffer,
      address: { address: ip, family: 1, port: port }
    });
  }

  private async stopSignaling(): Promise<void> {
    const mqtt = this.mqtt;
    this.mqtt = null;
    if (mqtt !== null) {
      await mqtt.close();
    }
  }

  closeQuietly(): void {
    this.closed = true;
    this.stopSignaling().catch((err: Error): void => {
      // 忽略。
    });
    const udp: socket.UDPSocket | null = this.udp;
    this.udp = null;
    if (udp !== null) {
      if (this.handler !== null) {
        try {
          udp.off('message', this.handler);
        } catch (err) {
        }
      }
      udp.close().catch((err: Error): void => {
        // 忽略。
      });
    }
  }
}

async function resolveHostIpv4(host: string): Promise<string> {
  if (isValidIpv4(host)) {
    return host;
  }
  try {
    const addresses = await connection.getAddressesByName(host);
    for (let i = 0; i < addresses.length; i++) {
      if (isValidIpv4(addresses[i].address)) {
        return addresses[i].address;
      }
    }
  } catch (err) {
    // 解析失败。
  }
  return '';
}

function hexBytes(hex: string): Uint8Array {
  const value = hex.trim().toLowerCase();
  if (value.length !== 32 || !/^[0-9a-f]{32}$/.test(value)) {
    return new Uint8Array(16);
  }
  const out = new Uint8Array(16);
  for (let i = 0; i < 16; i++) {
    out[i] = parseInt(value.substring(i * 2, i * 2 + 2), 16);
  }
  return out;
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
