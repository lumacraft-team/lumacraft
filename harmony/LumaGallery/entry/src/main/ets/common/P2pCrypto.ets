import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import {
  bytesToHex,
  concatBytes,
  hexToBytesStrict,
  isValidHex64,
  p2pKeyId,
  P2pProtocolError,
  P2P_NONCE_BYTES,
  P2P_TAG_BYTES,
  utf8Encode
} from './P2pProtocol';

/**
 * LCP2 P2P v2 所需的密码学封装（@kit.CryptoArchitectureKit）。
 *
 * - SHA-256：密钥派生、文件整验；
 * - HMAC-SHA256：客户端/服务端双向证明；
 * - AES-256-GCM：认证加密帧（12 字节 nonce、16 字节 tag、AAD=12 字节帧头）；
 * - 安全随机：clientKey、clientNonce。
 *
 * 注意：p2pKey / sessionKey / proof 不写入日志，日志最多出现 p2pKeyId。
 */

const KEY_LABEL_V1: string = 'LumaCraft-P2P-Key-v1';
const SESSION_LABEL_V2: string = 'LumaCraft-P2P-Session-v2';
const TRANSFER_LABEL_V2: string = 'LumaCraft-P2P-Transfer-v2';

/** AES-GCM 加密输出：密文与 16 字节认证标签分开保存。 */
export class P2pGcmOutput {
  ciphertext: Uint8Array = new Uint8Array(0);
  tag: Uint8Array = new Uint8Array(0);
}

/** LCP2 会话派生结果（sessionKey 仅在派生阶段用于计算 proof，不缓存）。 */
export class P2pSessionKeys {
  transferKey: Uint8Array = new Uint8Array(0);
  clientProofHex: string = '';
  serverProofHex: string = '';
}

/** 生成安全随机字节并转小写十六进制；长度 1..128。 */
export async function randomBytesHex(byteCount: number): Promise<string> {
  if (!Number.isFinite(byteCount) || byteCount < 1 || byteCount > 128) {
    throw new P2pProtocolError('随机字节数无效');
  }
  try {
    const random = cryptoFramework.createRandom();
    const blob = await random.generateRandom(Math.floor(byteCount));
    return bytesToHex(blob.data);
  } catch (err) {
    throw new P2pProtocolError('设备安全随机数不可用，无法建立加密连接');
  }
}

/** 多段数据的 SHA-256（每段依次 update，等价于拼接后哈希）。 */
export async function sha256Parts(parts: Uint8Array[]): Promise<Uint8Array> {
  let md: cryptoFramework.Md | null = null;
  try {
    md = cryptoFramework.createMd('SHA256');
  } catch (err) {
    throw new P2pProtocolError('设备不支持 SHA-256');
  }
  if (md === null) {
    throw new P2pProtocolError('设备不支持 SHA-256');
  }
  for (let i = 0; i < parts.length; i++) {
    const blob: cryptoFramework.DataBlob = { data: parts[i] };
    await md.update(blob);
  }
  const out = await md.digest();
  return out.data;
}

export async function sha256Hex(parts: Uint8Array[]): Promise<string> {
  return bytesToHex(await sha256Parts(parts));
}

/** HMAC-SHA256；key 为任意长度字节。 */
export async function hmacSha256(key: Uint8Array, data: Uint8Array): Promise<Uint8Array> {
  try {
    const generator = cryptoFramework.createSymKeyGenerator('HMAC');
    const keyBlob: cryptoFramework.DataBlob = { data: key };
    const symKey = await generator.convertKey(keyBlob);
    const mac = cryptoFramework.createMac('SHA256');
    await mac.init(symKey);
    const dataBlob: cryptoFramework.DataBlob = { data: data };
    await mac.update(dataBlob);
    const out = await mac.doFinal();
    return out.data;
  } catch (err) {
    throw new P2pProtocolError('设备不支持 HMAC-SHA256');
  }
}

/**
 * 旧配对（电脑未返回 p2pKey）的兼容派生：
 * `SHA256(tokenBytes || "LumaCraft-P2P-Key-v1")`。
 * 与 Android SyncProtocol.deriveLegacyP2pKey 完全一致。
 */
export async function deriveLegacyP2pKey(tokenHex: string): Promise<string> {
  const token = tokenHex.trim();
  if (!isValidHex64(token)) {
    throw new P2pProtocolError('配对 token 无效，无法派生 P2P 密钥');
  }
  return sha256Hex([hexToBytesStrict(token), utf8Encode(KEY_LABEL_V1)]);
}

/**
 * 按 docs/p2p-v2.md 3.2 派生会话密钥与双向证明。
 *
 * sessionKey = SHA256(p2pKey || clientNonce || serverNonce || "LumaCraft-P2P-Session-v2")
 * transferKey = SHA256(p2pKey || clientNonce || serverNonce || "LumaCraft-P2P-Transfer-v2")
 * clientProof = HMAC(sessionKey, "LCP2-CLIENT|<clientNonceHex>|<serverNonceHex>")
 * serverProof = HMAC(sessionKey, "LCP2-SERVER|<clientNonceHex>|<serverNonceHex>")
 */
export async function deriveSessionKeys(p2pKeyHex: string, clientNonceHex: string,
  serverNonceHex: string): Promise<P2pSessionKeys> {
  const key = p2pKeyHex.trim().toLowerCase();
  const clientNonce = clientNonceHex.trim().toLowerCase();
  const serverNonce = serverNonceHex.trim().toLowerCase();
  if (!isValidHex64(key)) {
    throw new P2pProtocolError('P2P 密钥无效，请重新配对电脑');
  }
  if (!isValidHexOfLength(clientNonce, 32) || !isValidHexOfLength(serverNonce, 32)) {
    throw new P2pProtocolError('握手 nonce 无效');
  }
  const keyBytes = hexToBytesStrict(key);
  const clientBytes = hexToBytesStrict(clientNonce);
  const serverBytes = hexToBytesStrict(serverNonce);
  const sessionKey = await sha256Parts([
    keyBytes, clientBytes, serverBytes, utf8Encode(SESSION_LABEL_V2)
  ]);
  const transferKey = await sha256Parts([
    keyBytes, clientBytes, serverBytes, utf8Encode(TRANSFER_LABEL_V2)
  ]);
  const clientProof = await hmacSha256(sessionKey,
    utf8Encode(`LCP2-CLIENT|${clientNonce}|${serverNonce}`));
  const serverProof = await hmacSha256(sessionKey,
    utf8Encode(`LCP2-SERVER|${clientNonce}|${serverNonce}`));
  const keys = new P2pSessionKeys();
  keys.transferKey = transferKey;
  keys.clientProofHex = bytesToHex(clientProof);
  keys.serverProofHex = bytesToHex(serverProof);
  return keys;
}

/** 供外部展示的日志标识；绝不返回完整密钥。 */
export function safeKeyId(p2pKeyHex: string): string {
  return p2pKeyId(p2pKeyHex);
}

/** 流式 SHA-256（用于 512 MB 上限内的文件整验，避免整文件读入内存）。 */
export class Sha256Hasher {
  private md: cryptoFramework.Md | null = null;

  private ensureMd(): cryptoFramework.Md {
    if (this.md === null) {
      try {
        this.md = cryptoFramework.createMd('SHA256');
      } catch (err) {
        throw new P2pProtocolError('设备不支持 SHA-256');
      }
    }
    const md = this.md;
    if (md === null) {
      throw new P2pProtocolError('设备不支持 SHA-256');
    }
    return md;
  }

  async update(data: Uint8Array): Promise<void> {
    const md = this.ensureMd();
    const blob: cryptoFramework.DataBlob = { data: data };
    await md.update(blob);
  }

  async digestHex(): Promise<string> {
    const md = this.ensureMd();
    const out = await md.digest();
    return bytesToHex(out.data);
  }
}

const AES_CANDIDATES: string[] = [
  'AES256|GCM|NoPadding',
  'AES256|GCM',
  'AES256|GCM|PKCS7'
];

/**
 * 可复用的 AES-256-GCM 上下文：密钥对象只转换一次，每帧重新 init 新的 IV/AAD/tag。
 * GCM 要求 nonce 永不复用，由调用方用递增计数器保证。
 */
export class AesGcmContext {
  private readonly keyBytes: Uint8Array;
  private key: cryptoFramework.SymKey | null = null;
  private transformation: string = '';

  constructor(keyBytes: Uint8Array) {
    this.keyBytes = keyBytes;
  }

  private async ensureKey(): Promise<cryptoFramework.SymKey> {
    if (this.key !== null) {
      return this.key;
    }
    try {
      const generator = cryptoFramework.createSymKeyGenerator('AES256');
      const keyBlob: cryptoFramework.DataBlob = { data: this.keyBytes };
      this.key = await generator.convertKey(keyBlob);
      return this.key;
    } catch (err) {
      throw new P2pProtocolError('设备不支持 AES-256 密钥');
    }
  }

  private buildParams(iv: Uint8Array, aad: Uint8Array,
    tag: Uint8Array): cryptoFramework.GcmParamsSpec {
    const ivBlob: cryptoFramework.DataBlob = { data: iv };
    const aadBlob: cryptoFramework.DataBlob = { data: aad };
    const tagBlob: cryptoFramework.DataBlob = { data: tag };
    const params: cryptoFramework.GcmParamsSpec = {
      algName: 'GcmParamsSpec',
      iv: ivBlob,
      aad: aadBlob,
      authTag: tagBlob
    };
    return params;
  }

  private async initCipher(mode: cryptoFramework.CryptoMode,
    params: cryptoFramework.GcmParamsSpec): Promise<cryptoFramework.Cipher> {
    const key = await this.ensureKey();
    const candidates: string[] = [];
    if (this.transformation.length > 0) {
      candidates.push(this.transformation);
    }
    for (let i = 0; i < AES_CANDIDATES.length; i++) {
      if (AES_CANDIDATES[i] !== this.transformation) {
        candidates.push(AES_CANDIDATES[i]);
      }
    }
    let lastMessage = '';
    for (let i = 0; i < candidates.length; i++) {
      try {
        const cipher = cryptoFramework.createCipher(candidates[i]);
        await cipher.init(mode, key, params);
        this.transformation = candidates[i];
        return cipher;
      } catch (err) {
        const e = err as Error;
        lastMessage = e !== undefined && e !== null && typeof e.message === 'string'
          ? e.message : '';
      }
    }
    throw new P2pProtocolError(`设备不支持 AES-256-GCM${lastMessage.length > 0
      ? `：${lastMessage}` : ''}`);
  }

  /** 加密；返回密文与认证标签（部分实现把 tag 附在密文尾部，这里统一拆分）。 */
  async encrypt(iv: Uint8Array, aad: Uint8Array,
    plaintext: Uint8Array): Promise<P2pGcmOutput> {
    if (iv.length !== P2P_NONCE_BYTES || aad.length !== 12) {
      throw new P2pProtocolError('AES-GCM 参数长度非法');
    }
    const placeholderTag = new Uint8Array(P2P_TAG_BYTES);
    const params = this.buildParams(iv, aad, placeholderTag);
    const cipher = await this.initCipher(cryptoFramework.CryptoMode.ENCRYPT_MODE, params);
    const plainBlob: cryptoFramework.DataBlob = { data: plaintext };
    const updateOut = await cipher.update(plainBlob);
    const finalOut = await cipher.doFinal(null);
    const outBytes = concatBytes([updateOut.data, finalOut.data]);
    const result = new P2pGcmOutput();
    if (outBytes.length === plaintext.length + P2P_TAG_BYTES) {
      result.ciphertext = new Uint8Array(outBytes.length - P2P_TAG_BYTES);
      result.ciphertext.set(outBytes.subarray(0, outBytes.length - P2P_TAG_BYTES));
      result.tag = new Uint8Array(P2P_TAG_BYTES);
      result.tag.set(outBytes.subarray(outBytes.length - P2P_TAG_BYTES));
      return result;
    }
    if (outBytes.length === plaintext.length) {
      const tag = params.authTag.data;
      if (tag.length !== P2P_TAG_BYTES) {
        throw new P2pProtocolError('AES-GCM 认证标签生成失败');
      }
      result.ciphertext = new Uint8Array(outBytes.length);
      result.ciphertext.set(outBytes);
      result.tag = new Uint8Array(P2P_TAG_BYTES);
      result.tag.set(tag);
      return result;
    }
    throw new P2pProtocolError('AES-GCM 输出长度异常');
  }

  /**
   * 通用 AAD 的 AES-GCM 加密（信令使用）：不限制 AAD 必须 12 字节。
   * 输出密文与 tag 分开；调用方负责随机 nonce 的唯一性。
   */
  async encryptWithAad(iv: Uint8Array, aad: Uint8Array,
    plaintext: Uint8Array): Promise<P2pGcmOutput> {
    const placeholderTag = new Uint8Array(P2P_TAG_BYTES);
    const params = this.buildParams(iv, aad, placeholderTag);
    const cipher = await this.initCipher(cryptoFramework.CryptoMode.ENCRYPT_MODE, params);
    const plainBlob: cryptoFramework.DataBlob = { data: plaintext };
    const updateOut = await cipher.update(plainBlob);
    const finalOut = await cipher.doFinal(null);
    const outBytes = concatBytes([updateOut.data, finalOut.data]);
    const result = new P2pGcmOutput();
    if (outBytes.length === plaintext.length + P2P_TAG_BYTES) {
      result.ciphertext = new Uint8Array(outBytes.length - P2P_TAG_BYTES);
      result.ciphertext.set(outBytes.subarray(0, outBytes.length - P2P_TAG_BYTES));
      result.tag = new Uint8Array(P2P_TAG_BYTES);
      result.tag.set(outBytes.subarray(outBytes.length - P2P_TAG_BYTES));
      return result;
    }
    if (outBytes.length === plaintext.length) {
      const tag = params.authTag.data;
      if (tag.length !== P2P_TAG_BYTES) {
        throw new P2pProtocolError('AES-GCM 认证标签生成失败');
      }
      result.ciphertext = new Uint8Array(outBytes.length);
      result.ciphertext.set(outBytes);
      result.tag = new Uint8Array(P2P_TAG_BYTES);
      result.tag.set(tag);
      return result;
    }
    throw new P2pProtocolError('AES-GCM 输出长度异常');
  }

  /** 通用 AAD 的 AES-GCM 解密；认证失败抛 P2pProtocolError。 */
  async decryptWithAad(iv: Uint8Array, aad: Uint8Array, ciphertext: Uint8Array,
    tag: Uint8Array): Promise<Uint8Array> {
    if (tag.length !== P2P_TAG_BYTES) {
      throw new P2pProtocolError('AES-GCM 标签长度非法');
    }
    const params = this.buildParams(iv, aad, tag);
    const cipher = await this.initCipher(cryptoFramework.CryptoMode.DECRYPT_MODE, params);
    const cipherBlob: cryptoFramework.DataBlob = { data: ciphertext };
    try {
      const updateOut = await cipher.update(cipherBlob);
      const finalOut = await cipher.doFinal(null);
      return concatBytes([updateOut.data, finalOut.data]);
    } catch (err) {
      throw new P2pProtocolError('信令认证失败');
    }
  }

  /** 解密；tag 必须来自发送方密文尾部，认证失败抛 P2pProtocolError。 */
  async decrypt(iv: Uint8Array, aad: Uint8Array, ciphertext: Uint8Array,
    tag: Uint8Array): Promise<Uint8Array> {
    if (iv.length !== P2P_NONCE_BYTES || aad.length !== 12 || tag.length !== P2P_TAG_BYTES) {
      throw new P2pProtocolError('AES-GCM 参数长度非法');
    }
    const params = this.buildParams(iv, aad, tag);
    const cipher = await this.initCipher(cryptoFramework.CryptoMode.DECRYPT_MODE, params);
    const cipherBlob: cryptoFramework.DataBlob = { data: ciphertext };
    try {
      const updateOut = await cipher.update(cipherBlob);
      const finalOut = await cipher.doFinal(null);
      return concatBytes([updateOut.data, finalOut.data]);
    } catch (err) {
      throw new P2pProtocolError('加密帧认证失败');
    }
  }
}

function isValidHexOfLength(value: string, length: number): boolean {
  if (value.length !== length) {
    return false;
  }
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    const isDigit = code >= 48 && code <= 57;
    const isLower = code >= 97 && code <= 102;
    const isUpper = code >= 65 && code <= 70;
    if (!isDigit && !isLower && !isUpper) {
      return false;
    }
  }
  return true;
}
