'use strict';

/**
 * 统一错误类型。
 * 对外错误格式固定为 { code, message, requestId }，详见 middleware/error.js。
 */

class AppError extends Error {
  /**
   * @param {number} statusCode HTTP 状态码
   * @param {string} code 稳定的业务错误码（客户端可据此分支处理）
   * @param {string} message 可安全展示给调用方的中文信息
   * @param {unknown} [details] 可选的字段级明细
   */
  constructor(statusCode, code, message, details) {
    super(message);
    this.name = 'AppError';
    this.statusCode = statusCode;
    this.code = code;
    this.expose = true;
    if (details !== undefined) this.details = details;
    Error.captureStackTrace?.(this, AppError);
  }
}

class ValidationError extends AppError {
  constructor(message = '请求参数校验失败', details) {
    super(400, 'VALIDATION_ERROR', message, details);
    this.name = 'ValidationError';
  }
}

class NotFoundError extends AppError {
  constructor(message = '资源不存在') {
    super(404, 'NOT_FOUND', message);
    this.name = 'NotFoundError';
  }
}

class ServiceUnavailableError extends AppError {
  constructor(message = '依赖服务暂不可用，请稍后重试', code = 'SERVICE_UNAVAILABLE') {
    super(503, code, message);
    this.name = 'ServiceUnavailableError';
  }
}

class UpstreamError extends AppError {
  constructor(message = '上游服务调用失败', code = 'UPSTREAM_ERROR') {
    super(502, code, message);
    this.name = 'UpstreamError';
  }
}

module.exports = {
  AppError,
  ValidationError,
  NotFoundError,
  ServiceUnavailableError,
  UpstreamError,
};
