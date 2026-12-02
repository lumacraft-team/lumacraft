import { util } from '@kit.ArkTS';
import {
  bytesToHex,
  hexToBytesStrict,
  isValidHex64,
  utf8Decode,
  utf8Encode
} from './P2pProtocol';
import { AesGcmContext, hmacSha256, randomBytesHex } from './P2pCrypto';

/**
 * P2P v3 信令加密（与 Windows P2PSignalCrypto 一致）：
 * signalKey = HMAC-SHA256(p2pKey, "LumaCraft-P2P-Signal-Key-v3")
 * payload   = [3][nonce 12][ciphertext][tag 16]，Base64 后作为 MQTT body。
 * AAD = UTF8(topic + "|3")，把候选绑定到设备主题。
 */

const SIGNAL_VERSION: number = 3;
const SIGNAL_NONCE_BYTES: number = 12;
const SIGNAL_TAG_BYTES: number = 16;

const BASE64: util.Base64Helper = new util.Base64Helper();

export class P2PCandidate {
  ip: string = '';
  port: number = 0;
  kind: string = '';

  constructor(ip: string = '', port: number = 0, kind: string = '') {
    this.ip = ip;
    this.port = port;
    this.kind = kind;
  }
}

export class P2PSignalMessage {
  v: number = SIGNAL_VERSION;
  /** candidates / discover / endpoints；旧版本缺失时按 candidates 处理。 */
  type: string = 'candidates';
  role: string = '';
  deviceId: string = '';
  session: string = '';
  ts: number = 0;
  httpPort: number = 0;
  p2pPort: number = 0;
  serverName: string = '';
  candidates: P2PCandidate[] = [];
}

export function signalTopic(deviceId: string): string {
  return `lumacraft/p2p/v3/${deviceId.trim().toLowerCase()}`;
}

export async function deriveSignalKey(p2pKeyHex: string): Promise<Uint8Array> {
  const key = p2pKeyHex.trim().toLowerCase();
  if (!isValidHex64(key)) {
    throw new Error('P2P 密钥无效，无法派生信令密钥');
  }
  return hmacSha256(hexToBytesStrict(key), utf8Encode('LumaCraft-P2P-Signal-Key-v3'));
}

export async function encryptSignal(signalKey: Uint8Array, topic: string,
  json: string): Promise<string> {
  const nonce = hexToBytesStrict(await randomBytesHex(SIGNAL_NONCE_BYTES));
  const aad = utf8Encode(`${topic}|${SIGNAL_VERSION}`);
  const encrypted = await new AesGcmContext(signalKey).encryptWithAad(
    nonce, aad, utf8Encode(json));
  const payload = new Uint8Array(1 + SIGNAL_NONCE_BYTES +
    encrypted.ciphertext.length + SIGNAL_TAG_BYTES);
  payload[0] = SIGNAL_VERSION;
  payload.set(nonce, 1);
  payload.set(encrypted.ciphertext, 1 + SIGNAL_NONCE_BYTES);
  payload.set(encrypted.tag, 1 + SIGNAL_NONCE_BYTES + encrypted.ciphertext.length);
  return BASE64.encodeToStringSync(payload);
}

/** 解密失败（格式/认证/版本）返回 null；调用方静默丢弃。 */
export async function tryDecryptSignal(signalKey: Uint8Array, topic: string,
  base64: string): Promise<string | null> {
  let payload: Uint8Array;
  try {
    payload = BASE64.decodeSync(base64.trim());
  } catch (err) {
    return null;
  }
  if (payload.length < 1 + SIGNAL_NONCE_BYTES + SIGNAL_TAG_BYTES ||
    payload[0] !== SIGNAL_VERSION) {
    return null;
  }
  const nonce = payload.subarray(1, 1 + SIGNAL_NONCE_BYTES);
  const tagStart = payload.length - SIGNAL_TAG_BYTES;
  const ciphertext = payload.subarray(1 + SIGNAL_NONCE_BYTES, tagStart);
  const tag = payload.subarray(tagStart);
  const aad = utf8Encode(`${topic}|${SIGNAL_VERSION}`);
  try {
    const plaintext = await new AesGcmContext(signalKey).decryptWithAad(
      nonce, aad, ciphertext, tag);
    return utf8Decode(plaintext);
  } catch (err) {
    return null;
  }
}

/** 16 字节 session（32 位十六进制）；非法返回空串。 */
export function parseSessionHex(value: string): string {
  const session = value.trim().toLowerCase();
  return session.length === 32 && /^[0-9a-f]{32}$/.test(session) ? session : '';
}

export function newSessionHex(): Promise<string> {
  return randomBytesHex(16);
}

export function candidateIpv4Hex(value: Uint8Array): string {
  return bytesToHex(value);
}
