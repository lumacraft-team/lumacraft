'use strict';

/**
 * Express 应用装配（不负责监听端口，便于测试与 index.js 统一管理生命周期）。
 */

const express = require('express');
const config = require('./config');
const logger = require('./utils/logger');
const { redactUrl } = require('./utils/redact');
const requestId = require('./middleware/requestId');
const { notFoundHandler, errorHandler } = require('./middleware/error');
const healthRouter = require('./routes/health');
const projectsRouter = require('./routes/projects');
const assetsRouter = require('./routes/assets');
const aiRouter = require('./routes/ai');

function createApp() {
  const app = express();

  app.disable('x-powered-by');
  app.set('trust proxy', config.trustProxy);
  // 使用简单查询解析器，避免 qs 深对象带来的原型污染/大对象资源消耗。
  app.set('query parser', 'simple');
  app.locals.shuttingDown = false;

  app.use(requestId);

  // 基础安全响应头（TLS 由华为云 ELB/Nginx 终止，见部署文档）。
  app.use((req, res, next) => {
    res.setHeader('X-Content-Type-Options', 'nosniff');
    res.setHeader('X-Frame-Options', 'DENY');
    res.setHeader('Referrer-Policy', 'no-referrer');
    next();
  });

  // 结构化访问日志：requestId、方法、路径、状态码、耗时。
  app.use((req, res, next) => {
    res.on('finish', () => {
      const durationMs = Number(process.hrtime.bigint() - req.startedAt) / 1e6;
      const fields = {
        requestId: req.id,
        method: req.method,
        path: redactUrl(req.originalUrl),
        status: res.statusCode,
        durationMs: Math.round(durationMs * 100) / 100,
      };
      if (res.statusCode >= 500) logger.error('HTTP 请求完成', fields);
      else logger.info('HTTP 请求完成', fields);
    });
    next();
  });

  // JSON 请求体限制 1MB；非 JSON 请求不解析（本地上传通道单独使用 express.raw）。
  app.use(
    express.json({
      limit: config.http.bodyLimit,
      strict: true,
      type: ['application/json', 'application/*+json'],
    }),
  );

  app.use('/health', healthRouter);
  app.use('/api/v1/projects', projectsRouter);
  app.use('/api/v1/assets', assetsRouter);
  app.use('/api/v1/ai', aiRouter);

  app.use(notFoundHandler);
  app.use(errorHandler);

  return app;
}

module.exports = createApp;
