/**
 * LCU2：UDP 上的可靠字节流包头（与 Windows P2PUdpProtocol / docs/p2p-v3-phase2.md 一致）。
 * 20 字节大端；单个数据报 ≤ 1200 字节。
 */
export const P2P_UDP_HEADER_BYTES: number = 20;
export const P2P_UDP_MAX_PAYLOAD: number = 1180;
export const P2P_UDP_MAGIC: number = 0x4C435532; // "LCU2"

export const P2P_UDP_TYPE_SYN: number = 1;
export const P2P_UDP_TYPE_SYNACK: number = 2;
export const P2P_UDP_TYPE_DATA: number = 3;
export const P2P_UDP_TYPE_ACK: number = 4;
export const P2P_UDP_TYPE_FIN: number = 5;
export const P2P_UDP_TYPE_RST: number = 6;
export const P2P_UDP_TYPE_PROBE: number = 7;
export const P2P_UDP_TYPE_PROBEACK: number = 8;

export const P2P_UDP_WINDOW_SEGMENTS: number = 128;
export const P2P_UDP_MAX_OUT_OF_ORDER: number = 1024;
export const P2P_UDP_MAX_READ_QUEUE: number = 1024;

export class P2PUdpDatagram {
  type: number = 0;
  connectionId: number = 0;
  seq: number = 0;
  ack: number = 0;
  payload: Uint8Array = new Uint8Array(0);
}

export function encodeP2PUdpPacket(type: number, connectionId: number, seq: number,
  ack: number, payload: Uint8Array): Uint8Array {
  if (payload.length > P2P_UDP_MAX_PAYLOAD) {
    throw new Error('LCU2 payload 超过上限');
  }
  const packet = new Uint8Array(P2P_UDP_HEADER_BYTES + payload.length);
  packet[0] = 0x4C;
  packet[1] = 0x43;
  packet[2] = 0x55;
  packet[3] = 0x32;
  packet[4] = type & 0xFF;
  packet[5] = 0;
  packet[6] = (connectionId >>> 8) & 0xFF;
  packet[7] = connectionId & 0xFF;
  writeUint32(packet, 8, seq);
  writeUint32(packet, 12, ack);
  packet[16] = 0;
  packet[17] = 0;
  packet[18] = (payload.length >>> 8) & 0xFF;
  packet[19] = payload.length & 0xFF;
  packet.set(payload, P2P_UDP_HEADER_BYTES);
  return packet;
}

export function parseP2PUdpPacket(data: Uint8Array): P2PUdpDatagram | null {
  if (data.length < P2P_UDP_HEADER_BYTES ||
    data[0] !== 0x4C || data[1] !== 0x43 || data[2] !== 0x55 || data[3] !== 0x32 ||
    data[5] !== 0 || data[16] !== 0 || data[17] !== 0) {
    return null;
  }
  const type = data[4] & 0xFF;
  if (type < P2P_UDP_TYPE_SYN || type > P2P_UDP_TYPE_PROBEACK) {
    return null;
  }
  const length = ((data[18] & 0xFF) << 8) | (data[19] & 0xFF);
  if (length !== data.length - P2P_UDP_HEADER_BYTES || length > P2P_UDP_MAX_PAYLOAD) {
    return null;
  }
  const packet = new P2PUdpDatagram();
  packet.type = type;
  packet.connectionId = ((data[6] & 0xFF) << 8) | (data[7] & 0xFF);
  packet.seq = readUint32(data, 8);
  packet.ack = readUint32(data, 12);
  packet.payload = new Uint8Array(length);
  packet.payload.set(data.subarray(P2P_UDP_HEADER_BYTES));
  return packet;
}

export function writeUint32(target: Uint8Array, offset: number, value: number): void {
  const safe = value >>> 0;
  target[offset] = (safe >>> 24) & 0xFF;
  target[offset + 1] = (safe >>> 16) & 0xFF;
  target[offset + 2] = (safe >>> 8) & 0xFF;
  target[offset + 3] = safe & 0xFF;
}

export function readUint32(source: Uint8Array, offset: number): number {
  return (((source[offset] & 0xFF) << 24) |
    ((source[offset + 1] & 0xFF) << 16) |
    ((source[offset + 2] & 0xFF) << 8) |
    (source[offset + 3] & 0xFF)) >>> 0;
}
