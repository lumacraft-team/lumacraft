'use strict';

/**
 * 对象存储适配层：华为云 OBS（生产） / 本地磁盘（仅开发）。
 *
 * 说明：
 * - OBS 使用官方 Node.js SDK `esdk-obs-nodejs`（Apache-2.0）。架构文档中的
 *   `@huaweicloud/huaweicloud-sdk-js-obs` 在 npm 上不存在，这里采用官方实际发布的包名。
 * - 预签名 URL 为本地同步签名计算，不发起网络请求；由于本机没有华为云 OBS 凭证，
 *   实际 PUT 上传与 CORS 行为未在本环境验证，需按 DEPLOY-HUAWEI-CLOUD.md 在云端联调。
 *   TODO: 接入真实 OBS 后补充上传成功回调/HEAD 校验，确认对象确实写入。
 * - 本地磁盘模式只允许在 NODE_ENV 为 development/test 时使用，且上传令牌带 HMAC 签名与过期时间，
 *   避免任意路径写入。生产环境未配置 OBS 时上传接口返回 503，绝不伪造成功。
 */

const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const config = require('../config');
const logger = require('../utils/logger');
const { AppError, ServiceUnavailableError } = require('../utils/errors');

const LOCAL_UPLOAD_PATH = '/api/v1/assets/local-upload';

let obsClient = null;
let obsInitError = null;

function safeEndpointHost(endpoint) {
  try {
    return new URL(endpoint).host;
  } catch (err) {
    return 'invalid-endpoint';
  }
}

function obsSdkAvailable() {
  try {
    require.resolve('esdk-obs-nodejs');
    return true;
  } catch (err) {
    return false;
  }
}

/** 懒加载 OBS 客户端：未配置 OBS 时不加载 SDK，避免无谓初始化。 */
function getObsClient() {
  if (obsClient) return obsClient;
  if (!config.obs.configured) {
    throw new ServiceUnavailableError('OBS 未配置', 'STORAGE_NOT_CONFIGURED');
  }
  if (obsInitError) {
    throw new AppError(503, 'OBS_CLIENT_INIT_FAILED', 'OBS 客户端初始化失败，请检查服务端配置');
  }
  try {
    const ObsClient = require('esdk-obs-nodejs');
    obsClient = new ObsClient({
      access_key_id: config.obs.ak,
      secret_access_key: config.obs.sk,
      server: config.obs.endpoint,
      // 关闭 SDK 内部重试，避免隐藏重试把请求耗时放大；由调用方决定策略。
      max_retry_count: 0,
      timeout: 8000,
    });
    return obsClient;
  } catch (err) {
    obsInitError = err;
    logger.error('OBS 客户端初始化失败', { error: err });
    throw new AppError(503, 'OBS_CLIENT_INIT_FAILED', 'OBS 客户端初始化失败，请检查服务端配置');
  }
}

function base64url(buffer) {
  return Buffer.from(buffer).toString('base64url');
}

function signPayload(payloadPart) {
  return crypto.createHmac('sha256', config.storage.localSecret).update(payloadPart).digest();
}

/**
 * 生成本地上传令牌（无状态）：payload 与 HMAC 签名拼接，服务重启后只要密钥不变仍可校验。
 * payload 只含服务端生成的对象键与 id，不包含用户可控路径。
 */
function createLocalToken({ assetId, projectId, objectKey, expiresSeconds }) {
  const payload = {
    v: 1,
    a: String(assetId),
    p: String(projectId),
    k: objectKey,
    e: Date.now() + Math.max(60, expiresSeconds) * 1000,
  };
  const payloadPart = base64url(JSON.stringify(payload));
  const signaturePart = base64url(signPayload(payloadPart));
  return `${payloadPart}.${signaturePart}`;
}

function parseBearerToken(token) {
  if (typeof token !== 'string' || token.length < 16 || token.length > 2048) {
    throw new AppError(401, 'UPLOAD_TOKEN_INVALID', '上传令牌无效');
  }
  const parts = token.split('.');
  if (parts.length !== 2) {
    throw new AppError(401, 'UPLOAD_TOKEN_INVALID', '上传令牌格式错误');
  }
  const [payloadPart, signaturePart] = parts;
  let providedSignature;
  try {
    providedSignature = Buffer.from(signaturePart, 'base64url');
  } catch (err) {
    throw new AppError(401, 'UPLOAD_TOKEN_INVALID', '上传令牌签名格式错误');
  }
  const expectedSignature = signPayload(payloadPart);
  if (
    providedSignature.length !== expectedSignature.length ||
    !crypto.timingSafeEqual(providedSignature, expectedSignature)
  ) {
    throw new AppError(401, 'UPLOAD_TOKEN_INVALID', '上传令牌签名校验失败');
  }
  let payload;
  try {
    payload = JSON.parse(Buffer.from(payloadPart, 'base64url').toString('utf8'));
  } catch (err) {
    throw new AppError(401, 'UPLOAD_TOKEN_INVALID', '上传令牌内容损坏');
  }
  if (
    !payload ||
    payload.v !== 1 ||
    typeof payload.k !== 'string' ||
    typeof payload.a !== 'string' ||
    typeof payload.p !== 'string' ||
    !Number.isFinite(payload.e)
  ) {
    throw new AppError(401, 'UPLOAD_TOKEN_INVALID', '上传令牌内容不完整');
  }
  if (payload.e <= Date.now()) {
    throw new AppError(410, 'UPLOAD_TOKEN_EXPIRED', '上传令牌已过期，请重新申请上传地址');
  }
  return { objectKey: payload.k, assetId: payload.a, projectId: payload.p };
}

/** 校验令牌并返回对象键等信息；签名不匹配/过期都会抛出明确错误。 */
function verifyLocalUploadToken(token) {
  return parseBearerToken(token);
}

function assertLocalEnabled() {
  if (!config.storage.localEnabled) {
    throw new ServiceUnavailableError(
      '生产环境已禁用本地磁盘存储，请配置 OBS',
      'LOCAL_STORAGE_DISABLED',
    );
  }
}

/**
 * 由服务端生成对象键，文件名只做安全清洗，不允许影响目录结构。
 * 保留中文等 Unicode 字符（对象存储与本地文件系统均支持），
 * 仅替换路径分隔符、控制字符与 Windows 非法字符，并去掉前导点避免隐藏文件/穿越。
 */
function sanitizeFileName(fileName) {
  const base = path.basename(String(fileName || 'file'));
  const cleaned = base
    .replace(/[\u0000-\u001f\u007f]+/g, '_')
    .replace(/[\\/]+/g, '_')
    .replace(/[:*?"<>|]+/g, '_')
    .replace(/\s+/g, '_')
    .replace(/_+/g, '_')
    .replace(/^[._]+/, '')
    .replace(/[. ]+$/, '')
    .slice(0, 120);
  return cleaned || 'file';
}

function objectKeyFor(projectId, fileName) {
  const now = new Date();
  const year = String(now.getUTCFullYear());
  const month = String(now.getUTCMonth() + 1).padStart(2, '0');
  const safeProjectId = String(projectId).replace(/[^0-9]/g, '') || '0';
  return `assets/${safeProjectId}/${year}/${month}/${crypto.randomUUID()}-${sanitizeFileName(fileName)}`;
}

function resolveLocalPath(objectKey) {
  if (typeof objectKey !== 'string' || objectKey.length === 0 || objectKey.length > 512) {
    throw new AppError(400, 'INVALID_OBJECT_KEY', '对象键无效');
  }
  if (
    !objectKey.startsWith('assets/') ||
    objectKey.includes('\\') ||
    /[\u0000-\u001f\u007f]/.test(objectKey)
  ) {
    throw new AppError(400, 'INVALID_OBJECT_KEY', '对象键格式不符合约定');
  }
  const segments = objectKey.split('/');
  if (
    segments.some(
      (segment) =>
        segment === '' ||
        segment === '.' ||
        segment === '..' ||
        /[<>:"|?*]/.test(segment) ||
        /[. ]$/.test(segment),
    )
  ) {
    throw new AppError(400, 'INVALID_OBJECT_KEY', '对象键包含非法路径片段');
  }
  const baseDir = path.resolve(config.storage.localDir);
  const fullPath = path.resolve(baseDir, objectKey);
  if (!fullPath.startsWith(baseDir + path.sep)) {
    throw new AppError(400, 'INVALID_OBJECT_KEY', '对象键越界');
  }
  return fullPath;
}

/**
 * 写入本地对象文件：先写临时文件再原子重命名，避免半截文件。
 * 仅在开发环境可用。
 */
async function writeLocalObject(objectKey, buffer) {
  assertLocalEnabled();
  if (!Buffer.isBuffer(buffer) || buffer.length === 0) {
    throw new AppError(400, 'EMPTY_BODY', '上传内容为空');
  }
  if (buffer.length > config.storage.localMaxBytes) {
    throw new AppError(413, 'PAYLOAD_TOO_LARGE', '上传内容超过本地存储上限');
  }
  const fullPath = resolveLocalPath(objectKey);
  const dir = path.dirname(fullPath);
  await fs.mkdir(dir, { recursive: true, mode: 0o700 });
  const tempPath = `${fullPath}.part-${process.pid}-${Date.now()}`;
  try {
    await fs.writeFile(tempPath, buffer, { mode: 0o600 });
    try {
      await fs.rename(tempPath, fullPath);
    } catch (renameErr) {
      // Windows 上目标已存在时某些文件系统重命名可能失败，退化为先删后改名。
      await fs.rm(fullPath, { force: true });
      await fs.rename(tempPath, fullPath);
    }
    return { path: fullPath, sizeBytes: buffer.length };
  } catch (err) {
    try {
      await fs.rm(tempPath, { force: true });
    } catch (ignored) {
      // 清理失败不影响主错误返回。
    }
    logger.error('写入本地对象失败', { error: err, objectKey });
    throw new AppError(500, 'STORAGE_WRITE_FAILED', '写入存储失败，请稍后重试');
  }
}

function obsPresignPut({ objectKey, contentType, expiresSeconds }) {
  const client = getObsClient();
  const headers = {};
  if (contentType) headers['Content-Type'] = contentType;
  let result;
  try {
    result = client.createSignedUrlSync({
      Method: 'PUT',
      Bucket: config.obs.bucket,
      Key: objectKey,
      Expires: expiresSeconds,
      Headers: headers,
    });
  } catch (err) {
    logger.error('生成 OBS 预签名 URL 失败', { error: err, objectKey });
    throw new AppError(503, 'OBS_PRESIGN_FAILED', '对象存储签名失败，请稍后重试');
  }
  if (!result || !result.SignedUrl) {
    throw new AppError(503, 'OBS_PRESIGN_FAILED', '对象存储未返回有效上传地址');
  }
  // ActualSignedRequestHeaders 包含 Host（由 HTTP 客户端自动设置），只返回客户端必须显式携带的头。
  const requiredHeaders = {};
  const signedHeaders = result.ActualSignedRequestHeaders || {};
  for (const [name, value] of Object.entries(signedHeaders)) {
    if (name.toLowerCase() === 'host') continue;
    requiredHeaders[name] = value;
  }
  return {
    mode: 'obs',
    objectKey,
    upload: {
      method: 'PUT',
      url: result.SignedUrl,
      headers: requiredHeaders,
      expiresIn: expiresSeconds,
    },
  };
}

function localPresignPut({ assetId, projectId, objectKey, contentType, expiresSeconds }) {
  assertLocalEnabled();
  if (config.obs.configured) {
    // 正常情况下 OBS 已配置时不会走到这里；显式拒绝避免两套存储语义混淆。
    throw new ServiceUnavailableError('已配置 OBS，本地磁盘上传通道未启用', 'LOCAL_STORAGE_DISABLED');
  }
  const token = createLocalToken({ assetId, projectId, objectKey, expiresSeconds });
  return {
    mode: 'local',
    objectKey,
    upload: {
      method: 'PUT',
      url: `${LOCAL_UPLOAD_PATH}/${token}`,
      headers: { 'Content-Type': contentType || 'application/octet-stream' },
      expiresIn: expiresSeconds,
    },
  };
}

/**
 * 创建上传描述。
 * @param {{ assetId: string|number, projectId: string|number, objectKey: string, contentType?: string, expiresSeconds?: number }} params
 */
async function createUpload(params) {
  const expiresSeconds =
    params.expiresSeconds ||
    (config.obs.configured ? config.obs.presignExpiresSeconds : config.storage.localExpiresSeconds);
  if (config.obs.configured) {
    return obsPresignPut({ ...params, expiresSeconds });
  }
  if (!config.storage.localEnabled) {
    throw new ServiceUnavailableError(
      '对象存储未配置（生产环境必须配置 OBS）',
      'STORAGE_NOT_CONFIGURED',
    );
  }
  return localPresignPut({ ...params, expiresSeconds });
}

function status() {
  if (config.obs.configured) {
    const sdkAvailable = obsSdkAvailable();
    return {
      status: sdkAvailable ? 'configured' : 'sdk_missing',
      mode: 'obs',
      bucket: config.obs.bucket,
      endpoint: safeEndpointHost(config.obs.endpoint),
      sdkAvailable,
      // 不声称连通性已验证：健康检查不发起 OBS 网络请求，实际连通性需云端联调。
      message: 'OBS 已配置；连通性需在华为云环境验证',
    };
  }
  if (config.storage.localEnabled) {
    return {
      status: 'local_dev',
      mode: 'local',
      localDir: config.storage.localDir,
      message: 'OBS 未配置，使用本地磁盘（仅开发）',
    };
  }
  return {
    status: 'not_configured',
    mode: 'none',
    message: 'OBS 未配置且生产环境禁用本地磁盘，上传接口将返回 503',
  };
}

module.exports = {
  createUpload,
  verifyLocalUploadToken,
  writeLocalObject,
  objectKeyFor,
  sanitizeFileName,
  status,
  LOCAL_UPLOAD_PATH,
};
