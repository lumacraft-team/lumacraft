import { connection } from '@kit.NetworkKit';
import { Mqtt311Client } from './Mqtt311Client';
import {
  P2PCandidate,
  P2PSignalMessage,
  deriveSignalKey,
  encryptSignal,
  newSessionHex,
  signalTopic,
  tryDecryptSignal
} from './P2PSignalCrypto';
import { utf8Decode, utf8Encode } from './P2pProtocol';
import { Logger } from './Logger';

const TAG: string = 'PcMqttDiscovery';
const MQTT_PORT: number = 1883;
const BROKERS: string[] = ['broker-cn.emqx.io', 'broker.codenow.cn', 'broker.emqx.io', 'broker.hivemq.com', 'test.mosquitto.org'];

/** 电脑信令返回的当前 HTTP/P2P 地址。 */
export class DiscoveredPc {
  name: string = '';
  httpPort: number = 0;
  p2pPort: number = 0;
  hosts: string[] = [];
}

/**
 * 跨网段发现电脑：同一局域网用 UDP 广播；手机流量/校园网广播不可达时，
 * 复用已配对的 MQTT 信令（手机 discover → 电脑 endpoints），自动拿到真实 IP。
 */
export class PcMqttDiscovery {
  static async discover(deviceId: string, p2pKeyHex: string,
    timeoutMs: number = 7000): Promise<DiscoveredPc | null> {
    const device: string = deviceId.trim().toLowerCase();
    if (device.length !== 32 || !/^[0-9a-f]{32}$/.test(device)) {
      return null;
    }
    if (!/^[0-9a-f]{64}$/.test(p2pKeyHex.trim().toLowerCase())) {
      return null;
    }

    const key: Uint8Array = await deriveSignalKey(p2pKeyHex.trim());
    const topic: string = signalTopic(device);
    const mqtt: Mqtt311Client = new Mqtt311Client();
    try {
      let connected: boolean = false;
      for (let i = 0; i < BROKERS.length; i++) {
        const ip: string = await resolveIpv4(BROKERS[i]);
        if (ip.length === 0) {
          continue;
        }
        try {
          const clientId: string = `lumacraft-find-${(await newSessionHex()).substring(0, 12)}`;
          await mqtt.connect(ip, MQTT_PORT, clientId, 6000);
          connected = true;
          break;
        } catch (err) {
          Logger.warn(`发现通道连接 ${BROKERS[i]} 失败：${(err as Error).message}`);
        }
      }
      if (!connected) {
        return null;
      }

      await mqtt.subscribe([topic], 6000);
      let settled: boolean = false;
      let timer: number = -1;
      const resultPromise: Promise<DiscoveredPc | null> = new Promise<DiscoveredPc | null>(
        (resolve: (value: DiscoveredPc | null) => void): void => {
          mqtt.startReadLoop((incoming: string, payload: Uint8Array): void => {
            if (settled || incoming !== topic) {
              return;
            }
            PcMqttDiscovery.handlePayload(key, topic, device, payload).then(
              (found: DiscoveredPc | null): void => {
                if (found !== null && !settled) {
                  settled = true;
                  if (timer >= 0) {
                    clearTimeout(timer);
                  }
                  resolve(found);
                }
              }).catch((err: Error): void => {
              Logger.warn(`解析发现响应失败：${err.message}`);
            });
          });
          timer = setTimeout((): void => {
            if (!settled) {
              settled = true;
              resolve(null);
            }
          }, timeoutMs);
        });
      const request: P2PSignalMessage = new P2PSignalMessage();
      request.type = 'discover';
      request.role = 'phone';
      request.deviceId = device;
      request.ts = Date.now();
      const encrypted: string = await encryptSignal(key, topic, JSON.stringify(request));
      await mqtt.publish(topic, utf8Encode(encrypted));
      const found: DiscoveredPc | null = await resultPromise;
      if (timer >= 0) {
        clearTimeout(timer);
      }
      return found;
    } catch (err) {
      Logger.warn(`MQTT 跨网段发现失败：${(err as Error).message}`);
      return null;
    } finally {
      try {
        await mqtt.close();
      } catch (err) {
        // 忽略。
      }
    }
  }

  private static async handlePayload(key: Uint8Array, topic: string, deviceId: string,
    payload: Uint8Array): Promise<DiscoveredPc | null> {
    const body: string = utf8Decode(payload).trim();
    const json: string | null = await tryDecryptSignal(key, topic, body);
    if (json === null) {
      return null;
    }
    let message: P2PSignalMessage;
    try {
      message = JSON.parse(json) as P2PSignalMessage;
    } catch (err) {
      return null;
    }
    if (message === null || message === undefined || message.v !== 3 ||
      message.type !== 'endpoints' || message.role !== 'pc' ||
      (message.deviceId ?? '').toLowerCase() !== deviceId ||
      !Number.isFinite(message.ts) || Math.abs(Date.now() - message.ts) > 120000 ||
      !Number.isFinite(message.httpPort) || message.httpPort <= 0 || message.httpPort > 65535) {
      return null;
    }
    const hosts: string[] = [];
    if (Array.isArray(message.candidates)) {
      for (let i = 0; i < message.candidates.length; i++) {
        const candidate: P2PCandidate = message.candidates[i];
        if (candidate !== null && candidate !== undefined &&
          /^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/.test(candidate.ip) &&
          hosts.indexOf(candidate.ip) < 0) {
          hosts.push(candidate.ip);
        }
      }
    }
    if (hosts.length === 0) {
      return null;
    }
    const result: DiscoveredPc = new DiscoveredPc();
    result.name = message.serverName ?? '';
    result.httpPort = Math.floor(message.httpPort);
    result.p2pPort = Number.isFinite(message.p2pPort) ? Math.floor(message.p2pPort) : 0;
    result.hosts = hosts;
    return result;
  }
}

async function resolveIpv4(host: string): Promise<string> {
  try {
    const addresses = await connection.getAddressesByName(host);
    for (let i = 0; i < addresses.length; i++) {
      const ip: string = addresses[i].address;
      if (/^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/.test(ip)) {
        return ip;
      }
    }
  } catch (err) {
    // 解析失败。
  }
  return '';
}
