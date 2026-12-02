'use strict';

/**
 * AI 接口：
 * - POST /api/v1/ai/grade  调色/风格建议（MaaS 适配；未配置时 503，绝不伪造）
 * - GET  /api/v1/ai/status 配置状态（不返回密钥）
 */

const express = require('express');
const maas = require('../ai/maas');
const logger = require('../utils/logger');
const {
  assertAllowedKeys,
  readOptionalString,
  readHttpUrl,
} = require('../middleware/validate');
const { ValidationError } = require('../utils/errors');

const router = express.Router();

router.post('/grade', async (req, res, next) => {
  // 客户端断开时取消上游请求，避免无意义计费与资源占用。
  // 注意：必须监听 res 的 close（Node 的 req 'close' 在请求体读完时也会触发，
  // 会误判为断开并取消仍在处理的请求）；res.writableEnded 用于区分正常完成与提前断开。
  const controller = new AbortController();
  const onClose = () => {
    if (!res.writableEnded) controller.abort();
  };
  res.on('close', onClose);

  try {
    const body = assertAllowedKeys(req.body, ['prompt', 'imageUrl', 'style'], '体');
    const prompt = readOptionalString(body.prompt, { field: 'prompt', min: 1, max: 2000 });
    const imageUrl = readHttpUrl(body.imageUrl, {
      field: 'imageUrl',
      max: 2048,
      required: false,
    });
    const style = readOptionalString(body.style, { field: 'style', min: 1, max: 64 });

    if (!prompt && !imageUrl && !style) {
      throw new ValidationError('至少提供 prompt、imageUrl、style 之一');
    }

    const result = await maas.grade({ prompt, imageUrl, style, signal: controller.signal });
    res.json({ data: result });
  } catch (err) {
    if (controller.signal.aborted) {
      logger.info('客户端提前断开，AI 请求已取消', { requestId: req.id });
      return;
    }
    next(err);
  } finally {
    res.removeListener('close', onClose);
  }
});

router.get('/status', (req, res) => {
  res.json({ data: maas.status(), requestId: req.id });
});

module.exports = router;
