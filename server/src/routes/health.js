'use strict';

/**
 * GET /health：分项依赖健康检查。
 *
 * 语义：
 * - 200 + status=ok：MySQL/Redis 均正常；
 * - 200 + status=degraded：允许了内存降级且降级生效（仅开发）；
 * - 503 + status=error：必需依赖不可用，或服务正在停机；
 * - OBS/MaaS 只报告配置状态，不在健康检查中发起网络请求（避免费用与抖动，且真实连通性需云端验证）。
 */

const express = require('express');
const config = require('../config');
const db = require('../db/mysql');
const cache = require('../cache/redis');
const storage = require('../storage/obs');
const maas = require('../ai/maas');

const router = express.Router();

router.get('/', async (req, res, next) => {
  try {
    const [mysqlCheck, redisCheck] = await Promise.all([db.healthCheck(), cache.healthCheck()]);
    const obsCheck = storage.status();
    const maasCheck = maas.status();

    const mysqlOk = mysqlCheck.status === 'up' || mysqlCheck.status === 'fallback';
    const redisOk = redisCheck.status === 'up' || redisCheck.status === 'fallback';
    const requiredOk = mysqlOk && redisOk;
    const fallbackActive =
      mysqlCheck.status === 'fallback' || redisCheck.status === 'fallback';
    const shuttingDown = Boolean(req.app && req.app.locals && req.app.locals.shuttingDown);

    let status = 'ok';
    if (!requiredOk || shuttingDown) status = 'error';
    else if (fallbackActive) status = 'degraded';

    res.set('Cache-Control', 'no-store');
    res.status(requiredOk && !shuttingDown ? 200 : 503).json({
      status,
      service: config.serviceName,
      version: config.version,
      env: config.env,
      uptimeSeconds: Math.round(process.uptime()),
      time: new Date().toISOString(),
      requestId: req.id,
      fallback: {
        enabled: config.allowMemoryFallback,
        active: fallbackActive,
      },
      checks: {
        mysql: mysqlCheck,
        redis: redisCheck,
        obs: obsCheck,
        maas: maasCheck,
      },
    });
  } catch (err) {
    next(err);
  }
});

module.exports = router;
