'use strict';

/**
 * 日志脱敏工具：本地上传 URL 中的令牌是短期上传凭据，不应出现在访问日志中。
 */

const LOCAL_UPLOAD_TOKEN = /(\/api\/v1\/assets\/local-upload\/)[^/?# ]+/g;

function redactUrl(url) {
  return String(url || '')
    .replace(LOCAL_UPLOAD_TOKEN, '$1[redacted]')
    .slice(0, 200);
}

module.exports = { redactUrl };
