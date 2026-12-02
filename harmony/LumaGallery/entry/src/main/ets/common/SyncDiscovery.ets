import { BusinessError } from '@kit.BasicServicesKit';
import { connection, socket } from '@kit.NetworkKit';
import { delay } from './Async';
import { Logger } from './Logger';
import {
  decodeUtf8,
  dedupeEndpoints,
  isValidIpv4,
  parseDiscoveryReply,
  SyncEndpoint,
  SyncNetworkError,
  SYNC_DISCOVERY_PORT,
  SYNC_DISCOVERY_REQUEST,
  SYNC_DISCOVERY_WINDOW_MS
} from './SyncProtocol';

/**
 * UDP 47822 局域网发现。
 *
 * 向 255.255.255.255 与当前网卡子网广播地址发送 "LUMACRAFT_DISCOVER_V1"，
 * 等待 1.5 秒收集电脑 JSON 回复，并按 IP 去重。
 *
 * 广播不需要位置权限（不读取 Wi-Fi SSID）。GET_NETWORK_INFO 只用于读取
 * 网络类型与子网广播地址；权限不可用时仍会尝试受限广播。
 */
export class SyncDiscovery {
  async discover(): Promise<SyncEndpoint[]> {
    const targets: string[] = await this.broadcastTargets();
    const udp: socket.UDPSocket = socket.constructUDPSocketInstance();
    const found: Map<string, SyncEndpoint> = new Map<string, SyncEndpoint>();
    const messageHandler = (info: socket.SocketMessageInfo): void => {
      try {
        if (info === null || info === undefined || info.message === undefined) {
          return;
        }
        const raw = decodeUtf8(info.message);
        const senderIp: string = info.remoteInfo !== undefined && info.remoteInfo !== null
          ? info.remoteInfo.address : '';
        const endpoint = parseDiscoveryReply(raw, senderIp);
        if (endpoint !== null && !found.has(endpoint.ip)) {
          found.set(endpoint.ip, endpoint);
        }
      } catch (err) {
        // 单条损坏回复不影响其他电脑
      }
    };
    const errorHandler = (err: BusinessError): void => {
      Logger.warn('UDP 发现套接字错误');
    };
    try {
      await udp.bind({ address: '0.0.0.0', family: 1, port: 0 });
      await udp.setExtraOptions({ broadcast: true, reuseAddress: true });
      udp.on('message', messageHandler);
      try {
        udp.on('error', errorHandler);
      } catch (err) {
        // 部分版本不支持 error 监听
      }

      let sent = 0;
      for (let i = 0; i < targets.length; i++) {
        const target = targets[i];
        try {
          await udp.send({
            data: SYNC_DISCOVERY_REQUEST,
            address: { address: target, family: 1, port: SYNC_DISCOVERY_PORT }
          });
          sent++;
        } catch (err) {
          Logger.warn(`发送 UDP 发现包失败: ${target}`);
        }
      }
      if (sent === 0) {
        throw new SyncNetworkError('无法发送 UDP 发现广播，请检查网络或直接手动输入电脑 IP');
      }
      await delay(SYNC_DISCOVERY_WINDOW_MS);
    } catch (err) {
      if (err instanceof SyncNetworkError) {
        throw err;
      }
      const be = err as BusinessError;
      const detail = be !== undefined && be !== null && typeof be.message === 'string' &&
        be.message.length > 0 ? be.message : 'UDP 套接字不可用';
      throw new SyncNetworkError(`局域网发现失败：${detail}`);
    } finally {
      try {
        udp.off('message', messageHandler);
      } catch (err) {
        // 已关闭
      }
      try {
        udp.off('error', errorHandler);
      } catch (err) {
        // 部分版本不支持
      }
      try {
        await udp.close();
      } catch (err) {
        // 已关闭
      }
    }

    const endpoints: SyncEndpoint[] = [];
    found.forEach((value: SyncEndpoint) => {
      endpoints.push(value);
    });
    return dedupeEndpoints(endpoints);
  }

  /** 255.255.255.255 + 每个已启用网卡的子网广播地址（仅 IPv4）。 */
  private async broadcastTargets(): Promise<string[]> {
    const targets: string[] = ['255.255.255.255'];
    const seen: Set<string> = new Set<string>();
    seen.add('255.255.255.255');
    try {
      const nets = await connection.getAllNets();
      for (let i = 0; i < nets.length; i++) {
        try {
          const props = await connection.getConnectionProperties(nets[i]);
          for (let j = 0; j < props.linkAddresses.length; j++) {
            const link = props.linkAddresses[j];
            const broadcast = ipv4Broadcast(link.address.address, link.prefixLength);
            if (broadcast.length > 0 && !seen.has(broadcast)) {
              seen.add(broadcast);
              targets.push(broadcast);
            }
          }
        } catch (err) {
          // 单个网络读取失败继续
        }
      }
    } catch (err) {
      Logger.warn('读取网络广播地址失败，仅使用受限广播');
    }
    return targets;
  }
}

/** 由 IPv4 地址与前缀长度计算子网广播地址；非法输入返回空串。 */
export function ipv4Broadcast(ip: string, prefixLength: number): string {
  if (!isValidIpv4(ip) || !Number.isFinite(prefixLength)) {
    return '';
  }
  const prefix = Math.floor(prefixLength);
  if (prefix < 1 || prefix > 31) {
    return '';
  }
  const ipInt = ipv4ToInt(ip);
  if (ipInt < 0) {
    return '';
  }
  const mask = (0xFFFFFFFF << (32 - prefix)) >>> 0;
  const broadcast = (ipInt | ((~mask) >>> 0)) >>> 0;
  if (broadcast === ipInt) {
    return '';
  }
  return intToIpv4(broadcast);
}

function ipv4ToInt(ip: string): number {
  const parts = ip.split('.');
  if (parts.length !== 4) {
    return -1;
  }
  let value = 0;
  for (let i = 0; i < parts.length; i++) {
    value = ((value << 8) | Number(parts[i])) >>> 0;
  }
  return value;
}

function intToIpv4(value: number): string {
  const a = (value >>> 24) & 0xFF;
  const b = (value >>> 16) & 0xFF;
  const c = (value >>> 8) & 0xFF;
  const d = value & 0xFF;
  return `${a}.${b}.${c}.${d}`;
}
