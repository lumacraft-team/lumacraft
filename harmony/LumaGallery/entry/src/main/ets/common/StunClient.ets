import { connection } from '@kit.NetworkKit';
import { hexToBytesStrict, utf8Encode } from './P2pProtocol';
import { isValidIpv4 } from './SyncProtocol';
import { randomBytesHex } from './P2pCrypto';

/**
 * 最小 STUN（RFC 5389）客户端解析：只做 Binding Request / XOR-MAPPED-ADDRESS。
 * 发送与接收由 UdpP2pConnector 在“同一个打洞 UDP socket”上完成，
 * 这里只负责构造请求、解析响应与解析服务器地址。
 */

export const STUN_SERVERS: string[] = [
  'stun.miwifi.com:3478',
  'stun.qq.com:3478',
  'stun.chat.bilibili.com:3478',
  'stun.l.google.com:19302',
  'stun.cloudflare.com:3478',
  'stun.nextcloud.com:443'
];

const STUN_MAGIC_COOKIE: number = 0x2112A442;

export class StunMappedAddress {
  ip: string = '';
  port: number = 0;
  family: number = 1;
}

export class StunServerAddress {
  host: string = '';
  port: number = 3478;
  ip: string = '';
}

export function parseStunServer(value: string): StunServerAddress | null {
  const text = value.trim();
  const colon = text.lastIndexOf(':');
  if (colon <= 0) {
    return null;
  }
  const host = text.substring(0, colon).trim();
  const port = Number(text.substring(colon + 1));
  if (host.length === 0 || !Number.isFinite(port) || port <= 0 || port > 65535) {
    return null;
  }
  const server = new StunServerAddress();
  server.host = host;
  server.port = Math.floor(port);
  return server;
}

export async function resolveStunIpv4(host: string): Promise<string> {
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
    // 解析失败由调用方跳过该服务器。
  }
  return '';
}

export async function newStunTransactionHex(): Promise<string> {
  return randomBytesHex(12);
}

export function buildStunBindingRequest(transactionHex: string): Uint8Array {
  const txid = hexToBytesStrict(transactionHex);
  if (txid.length !== 12) {
    throw new Error('STUN transaction id 必须是 12 字节');
  }
  const packet = new Uint8Array(20);
  packet[0] = 0x00;
  packet[1] = 0x01;
  packet[2] = 0x00;
  packet[3] = 0x00;
  packet[4] = 0x21;
  packet[5] = 0x12;
  packet[6] = 0xA4;
  packet[7] = 0x42;
  packet.set(txid, 8);
  return packet;
}

/** 返回 null 表示不是本次 transaction 的 Binding Success Response。 */
export function parseStunBindingResponse(data: Uint8Array,
  transactionHex: string): StunMappedAddress | null {
  const txid = hexToBytesStrict(transactionHex);
  if (data.length < 20 || txid.length !== 12) {
    return null;
  }
  const type = ((data[0] & 0xFF) << 8) | (data[1] & 0xFF);
  if (type !== 0x0101) {
    return null;
  }
  const magic = ((data[4] & 0xFF) * 0x1000000) + ((data[5] & 0xFF) << 16) +
    ((data[6] & 0xFF) << 8) + (data[7] & 0xFF);
  if (magic !== STUN_MAGIC_COOKIE) {
    return null;
  }
  for (let i = 0; i < 12; i++) {
    if (data[8 + i] !== txid[i]) {
      return null;
    }
  }
  const length = ((data[2] & 0xFF) << 8) | (data[3] & 0xFF);
  const end = Math.min(data.length, 20 + length);
  let offset = 20;
  while (offset + 4 <= end) {
    const attrType = ((data[offset] & 0xFF) << 8) | (data[offset + 1] & 0xFF);
    const attrLength = ((data[offset + 2] & 0xFF) << 8) | (data[offset + 3] & 0xFF);
    const valueStart = offset + 4;
    if (valueStart + attrLength > end) {
      return null;
    }
    if (attrType === 0x0020 || attrType === 0x0001) {
      const mapped = parseMappedAddress(data.subarray(valueStart, valueStart + attrLength),
        attrType === 0x0020, txid);
      if (mapped !== null) {
        return mapped;
      }
    }
    offset = valueStart + ((attrLength + 3) & ~3);
  }
  return null;
}

function parseMappedAddress(value: Uint8Array, xor: boolean,
  transactionId: Uint8Array): StunMappedAddress | null {
  if (value.length < 8) {
    return null;
  }
  const family = value[1] & 0xFF;
  let port = ((value[2] & 0xFF) << 8) | (value[3] & 0xFF);
  if (xor) {
    port = (port ^ 0x2112) & 0xFFFF;
  }
  if (port <= 0 || port > 65535) {
    return null;
  }
  if (family === 0x01 && value.length >= 8) {
    const b0 = value[4] ^ (xor ? 0x21 : 0);
    const b1 = value[5] ^ (xor ? 0x12 : 0);
    const b2 = value[6] ^ (xor ? 0xA4 : 0);
    const b3 = value[7] ^ (xor ? 0x42 : 0);
    const mapped = new StunMappedAddress();
    mapped.ip = `${b0}.${b1}.${b2}.${b3}`;
    mapped.port = port;
    mapped.family = 1;
    return mapped;
  }
  if (family === 0x02 && value.length >= 20) {
    const mask = new Uint8Array(16);
    mask[0] = 0x21;
    mask[1] = 0x12;
    mask[2] = 0xA4;
    mask[3] = 0x42;
    mask.set(transactionId, 4);
    const bytes = new Uint8Array(16);
    for (let i = 0; i < 16; i++) {
      bytes[i] = value[4 + i] ^ (xor ? mask[i] : 0);
    }
    const parts: string[] = [];
    for (let i = 0; i < 16; i += 2) {
      parts.push(((bytes[i] & 0xFF) << 8 | (bytes[i + 1] & 0xFF)).toString(16));
    }
    const mapped = new StunMappedAddress();
    mapped.ip = parts.join(':');
    mapped.port = port;
    mapped.family = 2;
    return mapped;
  }
  return null;
}

export function isStunMessage(data: Uint8Array): boolean {
  if (data.length < 20) {
    return false;
  }
  const magic = ((data[4] & 0xFF) * 0x1000000) + ((data[5] & 0xFF) << 16) +
    ((data[6] & 0xFF) << 8) + (data[7] & 0xFF);
  return magic === STUN_MAGIC_COOKIE;
}

/** 仅用于把 host:port 拼成日志/诊断文本，不包含任何密钥。 */
export function stunServerLabel(server: StunServerAddress): string {
  return `${server.host}:${server.port}`;
}

export function utf8Label(value: string): Uint8Array {
  return utf8Encode(value);
}
