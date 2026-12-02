'use strict';

/**
 * Redis（华为云 DCS Redis）缓存层。
 *
 * 设计要点：
 * - ioredis，连接惰性建立；重连策略最多 5 次（指数退避 + 抖动），绝不无限重连；
 * - enableOfflineQueue=false：连接不可用时命令立即失败，避免请求排队堆积；
 * - 缓存键带命名空间版本号，写操作递增版本即可失效列表缓存，避免 SCAN/KEYS 全库操作；
 * - ALLOW_MEMORY_FALLBACK=true（仅开发）时降级为带 TTL 与容量上限的进程内 Map；
 * - 缓存故障不阻断核心读写：调用方（projects 路由）捕获异常后回退 MySQL。
 */

const Redis = require('ioredis');
const config = require('../config');
const logger = require('../utils/logger');
const { withTimeout } = require('../utils/retry');
const { ServiceUnavailableError } = require('../utils/errors');

const state = {
  configured: config.redis.configured,
  client: null,
  ready: false,
  memoryActive: false,
  lastError: null,
  lastCheckAt: null,
  latencyMs: null,
};

/** 内存缓存：key -> { value, expiresAt(ms|null) } */
const memory = new Map();
const MAX_MEMORY_KEYS = 5000;
let lastErrorLogAt = 0;
let initPromise = null;

function describeError(err) {
  if (!err) return null;
  return `${err.code || err.name || 'ERROR'}: ${err.message || String(err)}`;
}

function logClientError(err) {
  const now = Date.now();
  state.lastError = describeError(err);
  // 断网时 ioredis 可能高频触发 error，做 30 秒限流，避免日志把磁盘写满。
  if (now - lastErrorLogAt >= 30000) {
    lastErrorLogAt = now;
    logger.warn('Redis 客户端错误（30 秒内同类日志已限流）', {
      error: err,
      clientStatus: state.client ? state.client.status : 'none',
    });
  }
}

function createClient() {
  const client = new Redis({
    host: config.redis.host,
    port: config.redis.port,
    password: config.redis.password || undefined,
    db: config.redis.db,
    keyPrefix: config.redis.keyPrefix,
    lazyConnect: true,
    connectTimeout: config.redis.connectTimeoutMs,
    commandTimeout: config.redis.commandTimeoutMs,
    enableOfflineQueue: false,
    maxRetriesPerRequest: 1,
    retryStrategy(times) {
      // 最多 5 次重连（约 0.2s/0.4s/0.8s/1.6s/3.2s，带随机抖动），超过则停止。
      if (times > 5) return null;
      const exponential = Math.min(200 * 2 ** (times - 1), 3200);
      return exponential + Math.floor(Math.random() * 100);
    },
  });

  client.on('error', logClientError);
  client.on('ready', () => {
    state.ready = true;
    state.lastError = null;
    logger.info('Redis 已连接', { host: config.redis.host, port: config.redis.port, db: config.redis.db });
  });
  client.on('close', () => {
    state.ready = false;
  });
  client.on('end', () => {
    state.ready = false;
    logger.warn('Redis 连接已结束（达到最大重连次数或主动关闭）');
  });
  return client;
}

/** 等待 ready 事件；超时后返回失败，但客户端仍在后台按重连策略尝试。 */
function waitForReady(client, timeoutMs) {
  return new Promise((resolve, reject) => {
    if (client.status === 'ready') {
      resolve();
      return;
    }
    let settled = false;
    const finish = (err) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      client.removeListener('ready', onReady);
      client.removeListener('end', onEnd);
      if (err) reject(err);
      else resolve();
    };
    const onReady = () => finish(null);
    const onEnd = () => finish(new Error('Redis 连接已结束'));
    const timer = setTimeout(
      () => finish(new Error(`Redis 连接超时（${timeoutMs}ms）`)),
      Math.max(1000, timeoutMs),
    );
    client.once('ready', onReady);
    client.once('end', onEnd);
    // 首次连接失败会由 retryStrategy 继续重试；connect() 的拒绝在这里单独吞掉，避免未处理拒绝。
    client.connect().catch(() => {});
  });
}

async function doInit() {
  if (!state.configured) {
    if (config.allowMemoryFallback) {
      state.memoryActive = true;
      logger.warn('Redis 未配置，已启用内存缓存降级（仅开发，数据不跨进程共享）');
    } else {
      logger.warn('Redis 未配置（缺少 REDIS_HOST），缓存不可用且健康检查将返回 503');
    }
    return;
  }

  state.client = createClient();
  const started = Date.now();
  try {
    // 首次连接最多等待 2 倍连接超时；后台重连仍会继续。
    await waitForReady(state.client, config.redis.connectTimeoutMs * 2);
    state.ready = true;
    state.latencyMs = Date.now() - started;
    logger.info('Redis 连接成功', {
      host: config.redis.host,
      port: config.redis.port,
      db: config.redis.db,
      latencyMs: state.latencyMs,
    });
  } catch (err) {
    state.ready = false;
    state.latencyMs = Date.now() - started;
    state.lastError = describeError(err);
    if (config.allowMemoryFallback) {
      state.memoryActive = true;
      logger.warn('Redis 不可用，已降级到内存缓存（仅开发）', { error: err });
    } else {
      logger.error('Redis 不可用且未允许降级，健康检查将返回 503（缓存读写会回退到数据库）', {
        error: err,
      });
    }
  }
}

function init() {
  if (!initPromise) initPromise = doInit();
  return initPromise;
}

// ---------------- 内存缓存实现 ----------------

function pruneMemory() {
  const now = Date.now();
  for (const [key, entry] of memory) {
    if (entry.expiresAt !== null && entry.expiresAt <= now) memory.delete(key);
  }
  // 容量上限：按插入顺序淘汰最旧键，防止无界增长。
  while (memory.size > MAX_MEMORY_KEYS) {
    const oldestKey = memory.keys().next().value;
    if (oldestKey === undefined) break;
    memory.delete(oldestKey);
  }
}

function memoryGet(key) {
  const entry = memory.get(key);
  if (!entry) return null;
  if (entry.expiresAt !== null && entry.expiresAt <= Date.now()) {
    memory.delete(key);
    return null;
  }
  return entry.value;
}

function memorySet(key, value, ttlSeconds) {
  memory.delete(key);
  const expiresAt =
    ttlSeconds === null || ttlSeconds === undefined ? null : Date.now() + Math.max(1, ttlSeconds) * 1000;
  memory.set(key, { value, expiresAt });
  pruneMemory();
}

// ---------------- 通用缓存接口 ----------------

function assertRedis() {
  if (state.memoryActive) return null;
  if (!state.configured || !state.client) {
    throw new ServiceUnavailableError('Redis 未配置或未初始化', 'REDIS_UNAVAILABLE');
  }
  if (state.client.status !== 'ready') {
    throw new ServiceUnavailableError('Redis 连接未就绪', 'REDIS_UNAVAILABLE');
  }
  return state.client;
}

async function get(key) {
  if (state.memoryActive) return memoryGet(key);
  const client = assertRedis();
  const value = await withTimeout(() => client.get(key), {
    timeoutMs: config.redis.commandTimeoutMs,
    label: 'Redis GET',
  });
  return value === null || value === undefined ? null : String(value);
}

async function set(key, value, ttlSeconds = null) {
  const text = String(value);
  if (state.memoryActive) {
    memorySet(key, text, ttlSeconds);
    return;
  }
  if (ttlSeconds !== null && ttlSeconds !== undefined && !(Number.isFinite(ttlSeconds) && ttlSeconds > 0)) {
    throw new TypeError('ttlSeconds 必须是正数或 null');
  }
  const client = assertRedis();
  await withTimeout(
    () => {
      if (ttlSeconds === null || ttlSeconds === undefined) return client.set(key, text);
      return client.set(key, text, 'PX', Math.max(1, Math.floor(ttlSeconds * 1000)));
    },
    { timeoutMs: config.redis.commandTimeoutMs, label: 'Redis SET' },
  );
}

async function del(key) {
  if (state.memoryActive) {
    memory.delete(key);
    return;
  }
  const client = assertRedis();
  await withTimeout(() => client.del(key), {
    timeoutMs: config.redis.commandTimeoutMs,
    label: 'Redis DEL',
  });
}

/**
 * 命名空间版本号：缓存键形如 `projects:list:v3:20:0`。
 * 写操作只需 INCR 版本号即可让旧缓存自然失效，避免 SCAN/KEYS。
 */
async function getNamespaceVersion(name) {
  const value = await get(`nsver:${name}`);
  return value === null ? '0' : value;
}

async function bumpNamespaceVersion(name) {
  if (state.memoryActive) {
    const memoryKey = `nsver:${name}`;
    const current = Number.parseInt(memoryGet(memoryKey) || '0', 10) || 0;
    const next = current + 1;
    memorySet(memoryKey, String(next), null);
    return next;
  }
  const client = assertRedis();
  const next = await withTimeout(() => client.incr(`nsver:${name}`), {
    timeoutMs: config.redis.commandTimeoutMs,
    label: 'Redis INCR',
  });
  return Number(next);
}

async function healthCheck() {
  state.lastCheckAt = new Date().toISOString();

  if (!state.configured) {
    if (state.memoryActive) {
      return {
        status: 'fallback',
        mode: 'memory',
        upstream: 'not_configured',
        keys: memory.size,
        message: 'Redis 未配置，使用内存缓存（仅开发）',
      };
    }
    return { status: 'not_configured', mode: 'none', message: 'Redis 未配置' };
  }

  const client = state.client;
  let failure = null;

  if (client && client.status === 'ready') {
    const started = Date.now();
    try {
      const pong = await withTimeout(() => client.ping(), {
        timeoutMs: config.health.timeoutMs,
        label: 'Redis 健康检查',
      });
      if (pong !== 'PONG') throw new Error(`PING 返回异常：${pong}`);
      state.ready = true;
      state.latencyMs = Date.now() - started;
      state.lastError = null;
    } catch (err) {
      failure = err;
      state.ready = false;
      state.latencyMs = Date.now() - started;
      state.lastError = describeError(err);
    }
  } else {
    state.ready = false;
    failure = new Error(client ? `连接状态：${client.status}` : '客户端未初始化');
    // 连接彻底结束后，健康检查时尝试重新发起（ioredis 不会自动恢复已 end 的客户端）。
    if (client && client.status === 'end') {
      client.connect().catch(() => {});
    }
  }

  if (state.memoryActive) {
    return {
      status: 'fallback',
      mode: 'memory',
      upstream: failure ? 'down' : 'up',
      keys: memory.size,
      latencyMs: state.latencyMs,
      errorCode: failure ? failure.code || failure.name : undefined,
      message: '内存缓存降级中（仅开发）',
    };
  }

  if (failure) {
    return {
      status: 'down',
      mode: 'redis',
      latencyMs: state.latencyMs,
      errorCode: failure.code || failure.name,
      message: 'Redis 不可用',
    };
  }

  return { status: 'up', mode: 'redis', latencyMs: state.latencyMs };
}

function getState() {
  return {
    configured: state.configured,
    ready: state.ready,
    memoryActive: state.memoryActive,
    clientStatus: state.client ? state.client.status : 'none',
    lastError: state.lastError,
    lastCheckAt: state.lastCheckAt,
    latencyMs: state.latencyMs,
    memoryKeys: memory.size,
  };
}

async function close() {
  const client = state.client;
  state.client = null;
  state.ready = false;
  memory.clear();
  if (!client) return;
  try {
    if (client.status === 'ready') {
      await withTimeout(() => client.quit(), { timeoutMs: 3000, label: '关闭 Redis 连接' });
    } else {
      client.disconnect();
    }
  } catch (err) {
    try {
      client.disconnect();
    } catch (ignored) {
      // 连接已不可用时忽略。
    }
    logger.warn('关闭 Redis 连接失败或超时', { error: err });
  }
}

module.exports = {
  init,
  healthCheck,
  getState,
  get,
  set,
  del,
  getNamespaceVersion,
  bumpNamespaceVersion,
  close,
};
