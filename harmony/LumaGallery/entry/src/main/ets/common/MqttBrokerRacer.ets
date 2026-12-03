import { connection } from '@kit.NetworkKit';
import { CancelToken, delay } from './Async';
import { Mqtt311Client } from './Mqtt311Client';
import { randomBytesHex } from './P2pCrypto';
import { isValidIpv4 } from './SyncProtocol';

/** 公共 MQTT 接入点：TLS 8883 优先，失败再退回明文 1883。 */
export class MqttEndpoint {
  readonly host: string;
  readonly port: number;
  readonly useTls: boolean;

  constructor(host: string, port: number, useTls: boolean) {
    this.host = host;
    this.port = port;
    this.useTls = useTls;
  }

  toString(): string {
    return `${this.useTls ? 'mqtts' : 'mqtt'}://${this.host}:${this.port}`;
  }
}

export class MqttBrokerPair {
  readonly client: Mqtt311Client;
  readonly endpoint: MqttEndpoint;

  constructor(client: Mqtt311Client, endpoint: MqttEndpoint) {
    this.client = client;
    this.endpoint = endpoint;
  }
}

export const MQTT_ENDPOINTS: MqttEndpoint[] = [
  new MqttEndpoint('broker-cn.emqx.io', 8883, true),
  new MqttEndpoint('broker.emqx.io', 8883, true),
  new MqttEndpoint('broker-cn.emqx.io', 1883, false),
  new MqttEndpoint('broker.codenow.cn', 1883, false)
];

/**
 * 并行竞速：同一组内全部同时连接+订阅，第一个 SUBACK 胜出。
 * 手机侧不再逐个 broker 串行等待，跨网络失败时间从几分钟压到约 20 秒。
 */
export class MqttBrokerRacer {
  static async connect(clientPrefix: string, topics: string[], token: CancelToken,
    log: (message: string) => void): Promise<MqttBrokerPair> {
    const tls: MqttEndpoint[] = MQTT_ENDPOINTS.filter(
      (endpoint: MqttEndpoint): boolean => endpoint.useTls);
    const plain: MqttEndpoint[] = MQTT_ENDPOINTS.filter(
      (endpoint: MqttEndpoint): boolean => !endpoint.useTls);
    let winner: MqttBrokerPair | null = await MqttBrokerRacer.race(
      clientPrefix, topics, tls, token);
    if (winner === null) {
      winner = await MqttBrokerRacer.race(clientPrefix, topics, plain, token);
    }
    if (winner === null) {
      throw new Error('公共 MQTT 信令不可用：TLS 8883 与明文 1883 均失败');
    }
    log(`MQTT 已连接（${winner.endpoint.toString()}）`);
    return winner;
  }

  /**
   * 多连接模式：并行连接全部接入点，收集 10 秒内成功订阅的连接。
   * 至少一条成功即可；失败的不影响其它连接。
   */
  static async connectAll(clientPrefix: string, topics: string[], token: CancelToken,
    log: (message: string) => void): Promise<MqttBrokerPair[]> {
    const total: number = MQTT_ENDPOINTS.length;
    const winners: MqttBrokerPair[] = [];
    let completed: number = 0;
    let stopped: boolean = false;

    const attempt = async (endpoint: MqttEndpoint): Promise<void> => {
      if (stopped) {
        completed++;
        return;
      }
      const ip: string = await MqttBrokerRacer.resolveIpv4(endpoint.host);
      if (ip.length === 0) {
        completed++;
        return;
      }
      const client = new Mqtt311Client();
      try {
        const clientId = `${clientPrefix}-${await randomBytesHex(4)}`;
        await client.connect(ip, endpoint.port, clientId, 4000,
          endpoint.useTls, endpoint.useTls);
        await client.subscribe(topics, 5000);
        if (stopped) {
          await client.close();
        } else {
          winners.push(new MqttBrokerPair(client, endpoint));
        }
      } catch (err) {
        await client.close();
      } finally {
        completed++;
      }
    };

    for (let i = 0; i < MQTT_ENDPOINTS.length; i++) {
      attempt(MQTT_ENDPOINTS[i]).catch((err: Error): void => {
        completed++;
      });
    }

    const deadline = Date.now() + 10000;
    while (Date.now() < deadline && completed < total) {
      token.throwIfCancelled();
      await delay(100);
    }
    stopped = true;
    if (winners.length === 0) {
      throw new Error('公共 MQTT 中继不可用：所有 broker 均未响应');
    }
    log(`MQTT 已连接 ${winners.length} 个 broker`);
    return winners;
  }

  private static async race(clientPrefix: string, topics: string[],
    endpoints: MqttEndpoint[], token: CancelToken): Promise<MqttBrokerPair | null> {
    if (endpoints.length === 0) {
      return null;
    }
    let winner: MqttBrokerPair | null = null;
    let stopped: boolean = false;
    let completed: number = 0;

    const attempt = async (endpoint: MqttEndpoint): Promise<void> => {
      if (stopped) {
        completed++;
        return;
      }
      const ip: string = await MqttBrokerRacer.resolveIpv4(endpoint.host);
      if (ip.length === 0) {
        completed++;
        return;
      }
      const client = new Mqtt311Client();
      try {
        const clientId = `${clientPrefix}-${await randomBytesHex(4)}`;
        await client.connect(ip, endpoint.port, clientId, 4000,
          endpoint.useTls, endpoint.useTls);
        await client.subscribe(topics, 5000);
        if (winner === null && !stopped) {
          winner = new MqttBrokerPair(client, endpoint);
        } else {
          await client.close();
        }
      } catch (err) {
        await client.close();
      } finally {
        completed++;
      }
    };

    for (let i = 0; i < endpoints.length; i++) {
      attempt(endpoints[i]).catch((err: Error): void => {
        completed++;
      });
    }

    const deadline = Date.now() + 12000;
    while (Date.now() < deadline && winner === null && completed < endpoints.length) {
      token.throwIfCancelled();
      await delay(100);
    }
    stopped = true;
    return winner;
  }

  private static async resolveIpv4(host: string): Promise<string> {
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
}
