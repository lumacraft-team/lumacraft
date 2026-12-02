'use strict';

/**
 * 结构化 JSON 日志（无第三方依赖）。
 *
 * 设计原因：
 * 1. 华为云 ECS 上使用 docker logs / journald 收集日志，单行 JSON 便于检索与转发到 LTS；
 * 2. 所有日志可携带 requestId，把一次请求的日志串起来；
 * 3. 日志写入本身绝不允许抛异常影响业务，序列化失败时退化为最简输出。
 */

const LEVELS = Object.freeze({
  debug: 10,
  info: 20,
  warn: 30,
  error: 40,
  silent: 100,
});

function resolveThreshold() {
  const raw = String(process.env.LOG_LEVEL || 'info').trim().toLowerCase();
  const value = LEVELS[raw];
  return value === undefined ? LEVELS.info : value;
}

const threshold = resolveThreshold();

/** 把任意对象安全序列化为字符串，BigInt 转字符串、Error 展开、循环引用标记。 */
function safeStringify(value) {
  const seen = new WeakSet();
  try {
    return JSON.stringify(value, (key, val) => {
      if (typeof val === 'bigint') return val.toString();
      if (val instanceof Error) {
        return {
          name: val.name,
          code: val.code,
          message: val.message,
          stack: val.stack,
        };
      }
      if (val && typeof val === 'object') {
        if (seen.has(val)) return '[Circular]';
        seen.add(val);
      }
      return val;
    });
  } catch (err) {
    return JSON.stringify({ message: '日志序列化失败', error: String(err && err.message) });
  }
}

function serializeError(err) {
  if (err === undefined || err === null) return null;
  if (err instanceof Error) {
    return {
      name: err.name,
      code: err.code,
      message: err.message,
      stack: err.stack,
      cause: err.cause ? serializeError(err.cause) : undefined,
    };
  }
  if (typeof err === 'string') return { message: err };
  return { message: safeStringify(err) };
}

/**
 * 创建带固定上下文（bindings）的 logger。
 * @param {Record<string, unknown>} [bindings]
 */
function createLogger(bindings = {}) {
  const bound = { ...bindings };

  function log(level, message, fields) {
    if (LEVELS[level] < threshold) return;
    try {
      const record = {
        ...bound,
        time: new Date().toISOString(),
        level,
        pid: process.pid,
        msg: typeof message === 'string' ? message : safeStringify(message),
      };
      if (fields && typeof fields === 'object') {
        for (const [key, value] of Object.entries(fields)) {
          if (key === 'error' || key === 'err') {
            record.error = serializeError(value);
          } else {
            record[key] = value;
          }
        }
      }
      const line = safeStringify(record) + '\n';
      const stream = level === 'error' || level === 'warn' ? process.stderr : process.stdout;
      stream.write(line);
    } catch (err) {
      // 日志通道故障不能影响业务，只能尽量留下痕迹。
      try {
        process.stderr.write(`${new Date().toISOString()} [logger-failure] ${err && err.message}\n`);
      } catch (ignored) {
        // 连 stderr 都不可用时静默放弃。
      }
    }
  }

  return {
    debug: (message, fields) => log('debug', message, fields),
    info: (message, fields) => log('info', message, fields),
    warn: (message, fields) => log('warn', message, fields),
    error: (message, fields) => log('error', message, fields),
    /** 派生带额外上下文的 logger，不修改父级。 */
    child: (extra) => createLogger({ ...bound, ...(extra || {}) }),
  };
}

const logger = createLogger({ service: 'lumacraft-server' });
logger.createLogger = createLogger;
logger.LEVELS = LEVELS;

module.exports = logger;
