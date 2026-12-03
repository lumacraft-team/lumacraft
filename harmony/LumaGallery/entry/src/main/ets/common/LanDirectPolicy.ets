import { connection } from '@kit.NetworkKit';
import { Logger } from './Logger';

/**
 * 局域网优先判定（与 Android 端 LanDirectPolicy 保持一致）。
 *
 * 只有当电脑候选地址与手机当前某个 IPv4 接口处于同一子网时，才认为
 * “手机和电脑在同一个局域网”，调用方应直接走局域网 TCP，不启动
 * MQTT 隧道 / UDP 打洞 / 自建中继。
 *
 * 不能只看私有地址段：手机和电脑可能分别在 192.168.1.0/24 与
 * 192.168.2.0/24 两个网络里，私网地址并不保证互通。
 */
export class LocalSubnet {
  address: string;
  prefixLength: number;

  constructor(address: string, prefixLength: number) {
    this.address = address;
    this.prefixLength = prefixLength;
  }
}

export class LanDirectPolicy {
  /** 当前手机所有可用的 IPv4 子网（排除回环/链路本地）。 */
  static async localSubnets(): Promise<LocalSubnet[]> {
    const result: LocalSubnet[] = [];
    try {
      const nets = await connection.getAllNets();
      for (let i = 0; i < nets.length; i++) {
        try {
          const props = await connection.getConnectionProperties(nets[i]);
          for (let j = 0; j < props.linkAddresses.length; j++) {
            const link = props.linkAddresses[j];
            const ip = link.address.address;
            const prefix = Math.floor(link.prefixLength);
            if (isUsableIpv4(ip) && prefix >= 0 && prefix <= 32) {
              result.push(new LocalSubnet(ip, prefix));
            }
          }
        } catch (err) {
          // 单个网络读取失败继续。
        }
      }
    } catch (err) {
      Logger.warn('读取本机 IPv4 子网失败，按非局域网处理');
    }
    return result;
  }

  /** [host] 是否与手机任一 IPv4 接口在同一子网。 */
  static isSameLan(host: string, subnets: LocalSubnet[]): boolean {
    const remote = ipv4ToInt(host);
    if (remote < 0) {
      return false;
    }
    for (let i = 0; i < subnets.length; i++) {
      const local = ipv4ToInt(subnets[i].address);
      if (local >= 0 && sameSubnet(local, subnets[i].prefixLength, remote)) {
        return true;
      }
    }
    return false;
  }

  /** 从候选地址中挑出与手机同子网的地址，保持原顺序。 */
  static async sameLanHosts(hosts: string[]): Promise<string[]> {
    const subnets = await LanDirectPolicy.localSubnets();
    if (subnets.length === 0) {
      return [];
    }
    const result: string[] = [];
    for (let i = 0; i < hosts.length; i++) {
      const host = stripBrackets(hosts[i].trim());
      if (host.length > 0 && LanDirectPolicy.isSameLan(host, subnets) &&
        !result.includes(host)) {
        result.push(host);
      }
    }
    return result;
  }
}

function sameSubnet(local: number, prefixLength: number, remote: number): boolean {
  const prefix = Math.min(32, Math.max(0, Math.floor(prefixLength)));
  if (prefix === 0) {
    return true;
  }
  const mask = (0xFFFFFFFF << (32 - prefix)) >>> 0;
  return ((local & mask) >>> 0) === ((remote & mask) >>> 0);
}

function ipv4ToInt(ip: string): number {
  const parts = ip.split('.');
  if (parts.length !== 4) {
    return -1;
  }
  let value = 0;
  for (let i = 0; i < parts.length; i++) {
    const number = Number(parts[i]);
    if (!Number.isInteger(number) || number < 0 || number > 255) {
      return -1;
    }
    value = ((value << 8) | number) >>> 0;
  }
  return value;
}

function isUsableIpv4(ip: string): boolean {
  const parts = ip.split('.');
  if (parts.length !== 4) {
    return false;
  }
  const first = Number(parts[0]);
  const second = Number(parts[1]);
  if (!Number.isInteger(first) || !Number.isInteger(second)) {
    return false;
  }
  if (first === 0 || first === 127 || first >= 224) {
    return false;
  }
  if (first === 169 && second === 254) {
    return false;
  }
  return ipv4ToInt(ip) >= 0;
}

function stripBrackets(host: string): string {
  if (host.startsWith('[') && host.endsWith(']')) {
    return host.substring(1, host.length - 1);
  }
  return host;
}
