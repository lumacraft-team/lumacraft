'use strict';

/**
 * 输入校验工具。
 *
 * 原则：
 * - 所有路由参数、查询参数、请求体字段都必须经过本模块校验；
 * - 校验失败抛 ValidationError（400），由统一错误中间件格式化；
 * - 不信任客户端类型（数组、对象、超长字符串、CRLF 等）。
 */

const { ValidationError } = require('../utils/errors');

function isPlainObject(value) {
  return (
    typeof value === 'object' &&
    value !== null &&
    !Array.isArray(value) &&
    !Buffer.isBuffer(value)
  );
}

/**
 * 校验请求体必须是 JSON 对象，并拒绝未知字段（尽早发现拼写错误）。
 * @param {unknown} body
 * @param {string[]} allowedKeys
 * @param {string} [field]
 * @returns {Record<string, unknown>}
 */
function assertAllowedKeys(body, allowedKeys, field = '体') {
  if (!isPlainObject(body)) {
    throw new ValidationError(`请求${field}必须是 JSON 对象`);
  }
  const allowed = new Set(allowedKeys);
  const unknown = Object.keys(body).filter((key) => !allowed.has(key));
  if (unknown.length > 0) {
    throw new ValidationError(`请求${field}包含未知字段：${unknown.join(', ')}`, {
      unknownFields: unknown,
    });
  }
  return body;
}

/**
 * 读取必填/可选字符串。
 * @param {unknown} value
 * @param {{ field: string, min?: number, max?: number, required?: boolean, pattern?: RegExp, trim?: boolean }} options
 * @returns {string | undefined}
 */
function readString(value, options) {
  const {
    field,
    min = 1,
    max = 255,
    required = true,
    pattern,
    trim = true,
  } = options || {};
  if (value === undefined || value === null || value === '') {
    if (required) throw new ValidationError(`字段 ${field} 必填`);
    return undefined;
  }
  if (typeof value !== 'string') {
    throw new ValidationError(`字段 ${field} 必须是字符串`);
  }
  const text = trim ? value.trim() : value;
  if (text.length < min || text.length > max) {
    throw new ValidationError(`字段 ${field} 长度必须在 ${min}~${max} 个字符之间`);
  }
  if (pattern && !pattern.test(text)) {
    throw new ValidationError(`字段 ${field} 格式不合法`);
  }
  return text;
}

function readOptionalString(value, options) {
  return readString(value, { ...options, required: false });
}

/**
 * 读取整数（主要用于 query 参数）。
 * @param {unknown} value
 * @param {{ field: string, min?: number, max?: number, default?: number }} options
 * @returns {number}
 */
function readInt(value, options) {
  const { field, min = 0, max = Number.MAX_SAFE_INTEGER, default: defaultValue } = options || {};
  if (value === undefined || value === null || value === '') {
    if (defaultValue === undefined) throw new ValidationError(`参数 ${field} 必填`);
    return defaultValue;
  }
  if (Array.isArray(value)) {
    throw new ValidationError(`参数 ${field} 不能重复传入`);
  }
  const text = String(value).trim();
  if (!/^-?\d+$/.test(text)) {
    throw new ValidationError(`参数 ${field} 必须是整数`);
  }
  const parsed = Number(text);
  if (!Number.isSafeInteger(parsed) || parsed < min || parsed > max) {
    throw new ValidationError(`参数 ${field} 必须在 ${min}~${max} 之间`);
  }
  return parsed;
}

/**
 * 解析路径中的正整数 ID（返回字符串，避免 BIGINT 精度丢失）。
 * @param {string} value
 * @param {string} [field]
 * @returns {string}
 */
function parsePositiveId(value, field = 'id') {
  if (typeof value !== 'string' || !/^[1-9]\d{0,19}$/.test(value)) {
    throw new ValidationError(`路径参数 ${field} 必须是正整数`);
  }
  if (BigInt(value) > 18446744073709551615n) {
    throw new ValidationError(`路径参数 ${field} 超出 BIGINT UNSIGNED 范围`);
  }
  return value;
}

/**
 * 读取 HTTP(S) URL，拒绝带内嵌账号密码的 URL（避免凭据进入日志）。
 */
function readHttpUrl(value, options) {
  const { field, max = 2048, required = true } = options || {};
  const text = readString(value, { field, min: 8, max, required });
  if (text === undefined) return undefined;
  let url;
  try {
    url = new URL(text);
  } catch (err) {
    throw new ValidationError(`字段 ${field} 必须是合法 URL`);
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    throw new ValidationError(`字段 ${field} 仅支持 http/https`);
  }
  if (url.username || url.password) {
    throw new ValidationError(`字段 ${field} 不能包含内嵌账号密码`);
  }
  return url.toString();
}

/**
 * 读取并校验请求头（例如 Idempotency-Key）。
 */
function readHeader(value, options) {
  const { field, min = 1, max = 128, pattern, required = false } = options || {};
  if (value === undefined || value === null || value === '') {
    if (required) throw new ValidationError(`请求头 ${field} 必填`);
    return undefined;
  }
  if (typeof value !== 'string') {
    throw new ValidationError(`请求头 ${field} 必须是字符串`);
  }
  const text = value.trim();
  if (text.length < min || text.length > max) {
    throw new ValidationError(`请求头 ${field} 长度必须在 ${min}~${max} 之间`);
  }
  if (pattern && !pattern.test(text)) {
    throw new ValidationError(`请求头 ${field} 格式不合法`);
  }
  return text;
}

module.exports = {
  isPlainObject,
  assertAllowedKeys,
  readString,
  readOptionalString,
  readInt,
  parsePositiveId,
  readHttpUrl,
  readHeader,
};
