'use strict';

/**
 * 统一错误处理与错误格式：{ code, message, requestId }。
 *
 * - 4xx：可安全展示的中文提示；
 * - 5xx：日志记录完整错误与堆栈，响应只返回通用信息，避免泄漏内部细节；
 * - body-parser 的 JSON 解析错误、请求体过大等也在这里映射为稳定错误码。
 */

const logger = require('../utils/logger');
const { redactUrl } = require('../utils/redact');
const { AppError } = require('../utils/errors');

function notFoundHandler(req, res) {
  res.status(404).json({
    code: 'NOT_FOUND',
    message: '接口不存在',
    requestId: req.id || null,
  });
}

function mapError(err) {
  if (err instanceof AppError) return err;

  if (err && err.type === 'entity.parse.failed') {
    return new AppError(400, 'INVALID_JSON', '请求体不是合法 JSON');
  }
  if (err && err.type === 'entity.too.large') {
    return new AppError(413, 'PAYLOAD_TOO_LARGE', '请求体超过允许的大小限制', {
      limitBytes: err.limit,
    });
  }
  if (err && err.type === 'encoding.unsupported') {
    return new AppError(415, 'UNSUPPORTED_ENCODING', '不支持的请求编码');
  }
  if (err && err.type === 'charset.unsupported') {
    return new AppError(415, 'UNSUPPORTED_CHARSET', '不支持的请求字符集');
  }
  if (err && err.status === 400 && err.name === 'SyntaxError') {
    return new AppError(400, 'INVALID_REQUEST', '请求格式不合法');
  }
  return null;
}

// Express 通过参数个数识别错误中间件，四个参数不可省略。
// eslint-disable-next-line no-unused-vars
function errorHandler(err, req, res, next) {
  if (res.headersSent) {
    logger.error('响应已发送后发生错误，转交 Express 默认处理', {
      requestId: req.id,
      error: err,
    });
    return next(err);
  }

  const mapped = mapError(err) || new AppError(500, 'INTERNAL_ERROR', '服务器内部错误');
  const status = mapped.statusCode || 500;

  if (status >= 500) {
    logger.error('请求处理失败', {
      requestId: req.id,
      method: req.method,
      path: redactUrl(req.originalUrl),
      status,
      code: mapped.code,
      error: err,
    });
  } else {
    logger.warn('请求参数或路由错误', {
      requestId: req.id,
      method: req.method,
      path: redactUrl(req.originalUrl),
      status,
      code: mapped.code,
    });
  }

  const body = {
    code: mapped.code,
    message: mapped.message,
    requestId: req.id || null,
  };
  if (mapped.details !== undefined) body.details = mapped.details;

  res.status(status).json(body);
}

module.exports = { notFoundHandler, errorHandler };
