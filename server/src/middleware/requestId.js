'use strict';

/**
 * 请求 ID 中间件。
 *
 * 允许调用方传入 X-Request-Id（例如网关/客户端链路追踪），但必须通过字符集与长度校验，
 * 防止日志注入或超长头部；非法值一律替换为新生成的 UUID。
 */

const { randomUUID } = require('node:crypto');

const SAFE_REQUEST_ID = /^[A-Za-z0-9._:-]{8,128}$/;

function isValidRequestId(value) {
  return typeof value === 'string' && SAFE_REQUEST_ID.test(value);
}

module.exports = function requestId(req, res, next) {
  const incoming = req.get('x-request-id');
  req.id = isValidRequestId(incoming) ? incoming : randomUUID();
  res.setHeader('X-Request-Id', req.id);
  req.startedAt = process.hrtime.bigint();
  next();
};

module.exports.isValidRequestId = isValidRequestId;
