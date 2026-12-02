'use strict';

/**
 * 环境变量解析与校验（启动即失败，避免带病运行）。
 *
 * 约定：
 * - 类型/范围错误 → 直接抛 ConfigError，进程启动失败；
 * - 依赖服务（MySQL/Redis）允许“未配置”状态：服务仍可启动，
 *   /health 会明确返回 503，便于容器编排与运维观察；
 * - ALLOW_MEMORY_FALLBACK 默认 false，只有本地开发才应显式开启。
 */

const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');

// 固定从 server/.env 加载，避免从仓库其他目录启动时读不到配置（已存在环境变量优先）。
require('dotenv').config({ path: path.resolve(__dirname, '..', '.env') });

const pkg = require('../package.json');

function configError(message) {
  const err = new Error(`配置错误：${message}`);
  err.name = 'ConfigError';
  err.code = 'CONFIG_ERROR';
  return err;
}

function raw(name) {
  const value = process.env[name];
  return value === undefined ? undefined : value;
}

function optionalString(name) {
  const value = raw(name);
  if (value === undefined) return undefined;
  const trimmed = String(value).trim();
  return trimmed === '' ? undefined : trimmed;
}

function parseIntEnv(name, defaultValue, min, max) {
  const value = optionalString(name);
  if (value === undefined) return defaultValue;
  if (!/^-?\d+$/.test(value)) {
    throw configError(`${name} 必须是整数，实际为 "${value}"`);
  }
  const parsed = Number(value);
  if (!Number.isSafeInteger(parsed) || parsed < min || parsed > max) {
    throw configError(`${name} 必须在 ${min}~${max} 之间，实际为 "${value}"`);
  }
  return parsed;
}

function parseBoolEnv(name, defaultValue) {
  const value = optionalString(name);
  if (value === undefined) return defaultValue;
  const normalized = value.toLowerCase();
  if (['true', '1', 'yes', 'on'].includes(normalized)) return true;
  if (['false', '0', 'no', 'off'].includes(normalized)) return false;
  throw configError(`${name} 必须是 true/false，实际为 "${value}"`);
}

function normalizeHttpUrl(name, value) {
  if (value === undefined) return undefined;
  let url;
  try {
    url = new URL(value);
  } catch (err) {
    throw configError(`${name} 不是合法 URL："${value}"`);
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    throw configError(`${name} 必须使用 http/https 协议`);
  }
  return url.toString();
}

const env = optionalString('NODE_ENV') || 'development';
const isProduction = env === 'production';

// ---------- 基础 ----------
const host = optionalString('HOST') || '0.0.0.0';
const port = parseIntEnv('PORT', 8080, 1, 65535);
const allowMemoryFallback = parseBoolEnv('ALLOW_MEMORY_FALLBACK', false);
const trustProxy = parseBoolEnv('TRUST_PROXY', false);
if (isProduction && allowMemoryFallback) {
  throw configError('生产环境（NODE_ENV=production）禁止 ALLOW_MEMORY_FALLBACK=true');
}

// ---------- MySQL（RDS for MySQL） ----------
const mysqlHost = optionalString('MYSQL_HOST');
const mysqlUser = optionalString('MYSQL_USER');
const mysqlDatabase = optionalString('MYSQL_DATABASE');
if (mysqlHost && (!mysqlUser || !mysqlDatabase)) {
  throw configError('已配置 MYSQL_HOST 时必须同时提供 MYSQL_USER 与 MYSQL_DATABASE');
}
// 未配置 MYSQL_HOST 时忽略其余 MySQL 字段：便于本地复制 .env.example 后直接以内存降级模式启动。
const mysqlConfigured = Boolean(mysqlHost && mysqlUser && mysqlDatabase);
const mysql = Object.freeze({
  configured: mysqlConfigured,
  host: mysqlHost,
  port: parseIntEnv('MYSQL_PORT', 3306, 1, 65535),
  user: mysqlUser,
  // 密码保留原始内容（不 trim），避免特殊字符被破坏
  password: raw('MYSQL_PASSWORD') === undefined ? '' : raw('MYSQL_PASSWORD'),
  database: mysqlDatabase,
  connectionLimit: parseIntEnv('MYSQL_CONNECTION_LIMIT', 10, 1, 100),
  connectTimeoutMs: parseIntEnv('MYSQL_CONNECT_TIMEOUT_MS', 5000, 500, 60000),
  queryTimeoutMs: parseIntEnv('MYSQL_QUERY_TIMEOUT_MS', 8000, 500, 120000),
  // 默认启动时自动执行幂等建表；若 RDS 账号无 DDL 权限，可由 DBA 预建表后设为 false。
  autoMigrate: parseBoolEnv('MYSQL_AUTO_MIGRATE', true),
});

// ---------- Redis（DCS Redis） ----------
const redisHost = optionalString('REDIS_HOST');
const redis = Object.freeze({
  configured: Boolean(redisHost),
  host: redisHost,
  port: parseIntEnv('REDIS_PORT', 6379, 1, 65535),
  password: raw('REDIS_PASSWORD') === undefined ? '' : raw('REDIS_PASSWORD'),
  db: parseIntEnv('REDIS_DB', 0, 0, 15),
  keyPrefix: optionalString('REDIS_KEY_PREFIX') || 'lumacraft:',
  connectTimeoutMs: parseIntEnv('REDIS_CONNECT_TIMEOUT_MS', 5000, 500, 60000),
  commandTimeoutMs: parseIntEnv('REDIS_COMMAND_TIMEOUT_MS', 3000, 200, 30000),
});

// ---------- OBS ----------
const obsAk = optionalString('OBS_AK');
const obsSk = optionalString('OBS_SK');
const obsEndpoint = optionalString('OBS_ENDPOINT');
const obsBucket = optionalString('OBS_BUCKET');
const obsParts = [obsAk, obsSk, obsEndpoint, obsBucket].filter(Boolean);
if (obsParts.length > 0 && obsParts.length < 4) {
  throw configError('OBS 配置不完整：OBS_AK/OBS_SK/OBS_ENDPOINT/OBS_BUCKET 必须同时提供');
}
const obs = Object.freeze({
  configured: obsParts.length === 4,
  ak: obsAk,
  sk: obsSk,
  endpoint: normalizeHttpUrl('OBS_ENDPOINT', obsEndpoint),
  bucket: obsBucket,
  presignExpiresSeconds: parseIntEnv('OBS_PRESIGN_EXPIRES_SECONDS', 900, 60, 604800),
});

// ---------- MaaS ----------
const maasApiUrl = optionalString('MAAS_API_URL');
const maasApiKey = optionalString('MAAS_API_KEY');
if (Boolean(maasApiUrl) !== Boolean(maasApiKey)) {
  throw configError('MAAS_API_URL 与 MAAS_API_KEY 必须同时配置');
}
const maas = Object.freeze({
  configured: Boolean(maasApiUrl && maasApiKey),
  apiUrl: normalizeHttpUrl('MAAS_API_URL', maasApiUrl),
  apiKey: maasApiKey,
  model: optionalString('MAAS_MODEL'),
  timeoutMs: parseIntEnv('MAAS_TIMEOUT_MS', 20000, 1000, 120000),
});

// ---------- 本地存储（仅开发降级） ----------
const generatedLocalSecret = !optionalString('LOCAL_STORAGE_SECRET');
const storage = Object.freeze({
  // 默认放在系统临时目录：本地磁盘通道仅开发使用，避免运行时文件污染仓库工作区。
  localDir:
    optionalString('LOCAL_STORAGE_DIR') ||
    path.join(os.tmpdir(), 'lumacraft-server-local'),
  // 未显式配置时使用进程级随机密钥：重启后旧的本地上传 URL 失效，仅开发环境可接受。
  localSecret: optionalString('LOCAL_STORAGE_SECRET') || crypto.randomBytes(32).toString('hex'),
  generatedLocalSecret,
  localMaxBytes: parseIntEnv('LOCAL_UPLOAD_MAX_BYTES', 50 * 1024 * 1024, 1024, 500 * 1024 * 1024),
  localExpiresSeconds: parseIntEnv('LOCAL_UPLOAD_EXPIRES_SECONDS', 900, 60, 86400),
  // 仅 development/test 允许本地磁盘；production、staging 等其他环境一律禁用。
  get localEnabled() {
    return env === 'development' || env === 'test';
  },
});

const config = {
  serviceName: 'lumacraft-server',
  version: pkg.version,
  env,
  isProduction,
  host,
  port,
  allowMemoryFallback,
  trustProxy,
  http: Object.freeze({
    bodyLimit: '1mb',
    requestTimeoutMs: parseIntEnv('HTTP_REQUEST_TIMEOUT_MS', 20000, 1000, 120000),
    headersTimeoutMs: parseIntEnv('HTTP_HEADERS_TIMEOUT_MS', 15000, 1000, 120000),
    keepAliveTimeoutMs: parseIntEnv('HTTP_KEEPALIVE_TIMEOUT_MS', 5000, 1000, 60000),
  }),
  health: Object.freeze({
    timeoutMs: parseIntEnv('HEALTH_TIMEOUT_MS', 2000, 500, 10000),
  }),
  shutdownTimeoutMs: parseIntEnv('SHUTDOWN_TIMEOUT_MS', 10000, 1000, 60000),
  cacheTtlSeconds: parseIntEnv('CACHE_TTL_SECONDS', 60, 1, 3600),
  mysql,
  redis,
  obs,
  maas,
  storage,
  retry: Object.freeze({
    attempts: parseIntEnv('RETRY_MAX_ATTEMPTS', 5, 1, 10),
    baseDelayMs: parseIntEnv('RETRY_BASE_DELAY_MS', 300, 10, 10000),
    maxDelayMs: parseIntEnv('RETRY_MAX_DELAY_MS', 5000, 100, 60000),
  }),
};

module.exports = Object.freeze(config);
