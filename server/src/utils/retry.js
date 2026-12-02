'use strict';

/**
 * 超时、取消与指数退避重试工具。
 *
 * 约束（对应实施计划「高鲁棒性通用要求」）：
 * - 只对幂等操作重试；
 * - 指数退避 + 抖动，有上限，最多固定次数，绝不无限重试；
 * - 所有外部调用都能拿到 AbortSignal，支持协作式取消。
 */

class TimeoutError extends Error {
  constructor(message, details = {}) {
    super(message);
    this.name = 'TimeoutError';
    this.code = 'ETIMEDOUT';
    this.timeoutMs = details.timeoutMs;
    Error.captureStackTrace?.(this, TimeoutError);
  }
}

class AbortError extends Error {
  constructor(message = '操作已取消') {
    super(message);
    this.name = 'AbortError';
    this.code = 'ABORT_ERR';
    Error.captureStackTrace?.(this, AbortError);
  }
}

class RetryExhaustedError extends Error {
  constructor(attempts, lastError) {
    const reason = lastError && lastError.message ? `：${lastError.message}` : '';
    super(`操作在 ${attempts} 次尝试后仍失败${reason}`);
    this.name = 'RetryExhaustedError';
    this.code = 'RETRY_EXHAUSTED';
    this.attempts = attempts;
    this.lastError = lastError;
    this.cause = lastError;
    Error.captureStackTrace?.(this, RetryExhaustedError);
  }
}

/** 从 AbortSignal 生成标准化的取消错误。 */
function abortError(signal) {
  const reason = signal && signal.reason;
  if (reason instanceof Error) return reason;
  if (typeof reason === 'string' && reason) return new AbortError(reason);
  return new AbortError();
}

/**
 * 可取消的 sleep。
 * @param {number} ms
 * @param {AbortSignal} [signal]
 */
function sleep(ms, signal) {
  return new Promise((resolve, reject) => {
    if (signal && signal.aborted) {
      reject(abortError(signal));
      return;
    }
    let timer = null;
    const onAbort = () => {
      cleanup();
      reject(abortError(signal));
    };
    const cleanup = () => {
      if (timer !== null) clearTimeout(timer);
      if (signal) signal.removeEventListener('abort', onAbort);
    };
    timer = setTimeout(() => {
      cleanup();
      resolve();
    }, Math.max(0, ms));
    if (signal) signal.addEventListener('abort', onAbort, { once: true });
  });
}

/**
 * 计算带抖动的指数退避延迟。
 * @param {number} attempt 从 1 开始的尝试序号
 * @param {number} baseDelayMs
 * @param {number} maxDelayMs
 * @param {number} jitterRatio 0~1 之间的抖动比例
 * @returns {number} 毫秒
 */
function computeBackoffDelay(attempt, baseDelayMs = 200, maxDelayMs = 5000, jitterRatio = 0.2) {
  const safeAttempt = Math.max(1, Math.floor(Number(attempt) || 1));
  const base = Math.max(0, baseDelayMs);
  const cap = Math.max(base, maxDelayMs);
  const exponential = Math.min(cap, base * 2 ** (safeAttempt - 1));
  const jitterCap = Math.max(0, Math.min(1, jitterRatio));
  const jitter = exponential * jitterCap * Math.random();
  return Math.min(cap, Math.round(exponential + jitter));
}

/** 判断错误是否属于可重试的瞬时故障（认证/参数错误不重试）。 */
function isTransientError(err) {
  if (!err) return false;
  const code = String(err.code || '');
  const transientCodes = new Set([
    'ECONNREFUSED',
    'ECONNRESET',
    'ECONNABORTED',
    'EPIPE',
    'ETIMEDOUT',
    'EAI_AGAIN',
    'ENOTFOUND',
    'ENETUNREACH',
    'EHOSTUNREACH',
    'PROTOCOL_CONNECTION_LOST',
    'PROTOCOL_SEQUENCE_TIMEOUT',
    'ER_CON_COUNT_ERROR',
    'ER_LOCK_DEADLOCK',
    'ER_LOCK_WAIT_TIMEOUT',
    'ER_TOO_MANY_USER_CONNECTIONS',
    'ER_SERVER_SHUTDOWN',
    'ER_QUERY_INTERRUPTED',
  ]);
  if (transientCodes.has(code)) return true;
  if (err.name === 'TimeoutError' || err.name === 'AbortError') return true;
  return false;
}

/**
 * 带超时执行异步任务。
 *
 * 注意：超时/取消通过 AbortSignal 通知任务；不配合 signal 的第三方库底层请求
 * 可能仍会继续执行一段时间（例如 mysql2 查询），此函数只保证调用方及时返回。
 *
 * @template T
 * @param {(signal: AbortSignal) => Promise<T> | T} task
 * @param {{ timeoutMs?: number, label?: string, signal?: AbortSignal }} [options]
 * @returns {Promise<T>}
 */
async function withTimeout(task, options = {}) {
  const timeoutMs = Number.isFinite(options.timeoutMs) ? Math.max(1, options.timeoutMs) : 10000;
  const label = options.label || '操作';
  const external = options.signal;
  const controller = new AbortController();

  let onExternalAbort = null;
  if (external) {
    if (external.aborted) controller.abort(external.reason);
    else {
      onExternalAbort = () => controller.abort(external.reason);
      external.addEventListener('abort', onExternalAbort, { once: true });
    }
  }

  let rejectAbort = null;
  const abortPromise = new Promise((_, reject) => {
    rejectAbort = reject;
  });
  const onAbort = () => rejectAbort(controller.signal.reason || new AbortError(`${label} 已取消`));
  if (controller.signal.aborted) onAbort();
  else controller.signal.addEventListener('abort', onAbort, { once: true });

  const timer = setTimeout(() => {
    controller.abort(new TimeoutError(`${label} 超时（${timeoutMs}ms）`, { timeoutMs }));
  }, timeoutMs);

  try {
    return await Promise.race([
      Promise.resolve().then(() => task(controller.signal)),
      abortPromise,
    ]);
  } finally {
    clearTimeout(timer);
    controller.signal.removeEventListener('abort', onAbort);
    if (external && onExternalAbort) external.removeEventListener('abort', onExternalAbort);
  }
}

/**
 * 指数退避重试。
 * @template T
 * @param {(ctx: { attempt: number, signal?: AbortSignal }) => Promise<T>} task
 * @param {{
 *   attempts?: number,
 *   baseDelayMs?: number,
 *   maxDelayMs?: number,
 *   jitterRatio?: number,
 *   signal?: AbortSignal,
 *   shouldRetry?: (err: unknown, attempt: number) => boolean,
 *   onRetry?: (info: { attempt: number, delayMs: number, error: unknown }) => void,
 * }} [options]
 * @returns {Promise<T>}
 */
async function retry(task, options = {}) {
  const attempts = Math.max(1, Math.floor(Number(options.attempts) || 1));
  const baseDelayMs = Number.isFinite(options.baseDelayMs) ? options.baseDelayMs : 200;
  const maxDelayMs = Number.isFinite(options.maxDelayMs) ? options.maxDelayMs : 5000;
  const jitterRatio = Number.isFinite(options.jitterRatio) ? options.jitterRatio : 0.2;
  const signal = options.signal;
  const shouldRetry = typeof options.shouldRetry === 'function' ? options.shouldRetry : () => true;

  let lastError = null;
  for (let attempt = 1; attempt <= attempts; attempt += 1) {
    if (signal && signal.aborted) throw abortError(signal);
    try {
      return await task({ attempt, signal });
    } catch (err) {
      lastError = err;
      const isLast = attempt >= attempts;
      if (isLast || !shouldRetry(err, attempt)) {
        // 主动放弃（例如认证失败）时保留原始错误，方便调用方诊断。
        throw err;
      }
      const delayMs = computeBackoffDelay(attempt, baseDelayMs, maxDelayMs, jitterRatio);
      if (typeof options.onRetry === 'function') {
        try {
          options.onRetry({ attempt, delayMs, error: err });
        } catch (ignored) {
          // 日志回调失败不影响重试。
        }
      }
      await sleep(delayMs, signal);
    }
  }
  throw new RetryExhaustedError(attempts, lastError);
}

module.exports = {
  TimeoutError,
  AbortError,
  RetryExhaustedError,
  abortError,
  sleep,
  computeBackoffDelay,
  isTransientError,
  withTimeout,
  retry,
};
