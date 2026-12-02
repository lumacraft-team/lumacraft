'use strict';

/**
 * 华为云 MaaS / ModelArts 推理适配层。
 *
 * 重要约束：
 * - 未配置 MAAS_API_URL / MAAS_API_KEY 时，调用方必须收到明确的 503，绝不返回伪造的调色结果；
 * - 请求格式按 OpenAI 兼容的 chat/completions 假设实现（华为云不同模型服务的路径与参数可能不同），
 *   因此返回值带 `note` 与 `adapter: 'openai-compatible'` 标识；
 *   TODO: 获取真实 MaaS 服务后按官方文档核对 endpoint、model 与鉴权方式，并补充集成测试。
 * - POST 推理是非幂等操作，不做自动重试，避免重复计费；仅设置超时与客户端取消。
 */

const config = require('../config');
const logger = require('../utils/logger');
const { withTimeout } = require('../utils/retry');
const { AppError, ServiceUnavailableError, UpstreamError } = require('../utils/errors');

const MAX_RESPONSE_BYTES = 256 * 1024;

function status() {
  return {
    status: config.maas.configured ? 'configured' : 'not_configured',
    adapter: 'openai-compatible',
    model: config.maas.model || null,
    message: config.maas.configured
      ? 'MaaS 已配置；请求格式需按华为云实际接口核对（本机未验证真实调用）'
      : '未配置 MAAS_API_URL/MAAS_API_KEY，AI 接口返回 503',
  };
}

function assertConfigured() {
  if (!config.maas.configured) {
    throw new ServiceUnavailableError(
      '云端 AI 服务未配置（缺少 MAAS_API_URL/MAAS_API_KEY），不返回伪造结果',
      'MAAS_NOT_CONFIGURED',
    );
  }
}

function buildMessages({ prompt, imageUrl, style }) {
  const parts = [];
  if (prompt) parts.push(prompt);
  if (imageUrl) {
    // 未确认所选 MaaS 模型是否支持视觉输入，这里把 URL 作为文本上下文传递。
    // TODO: 若使用支持图片输入的模型，应改为 image_url 内容块并做域白名单校验。
    parts.push(`参考图片 URL：${imageUrl}`);
  }
  if (style) parts.push(`期望风格：${style}`);
  if (parts.length === 0) {
    throw new AppError(400, 'VALIDATION_ERROR', '至少提供 prompt、imageUrl、style 之一');
  }
  return [
    {
      role: 'system',
      content:
        '你是专业摄影调色助手。请用中文给出可执行的风格与调色建议（曝光、对比度、色温、LUT 风格、注意事项），保持简洁。',
    },
    { role: 'user', content: parts.join('\n') },
  ];
}

/**
 * 调用 MaaS 生成调色建议。
 * @param {{ prompt?: string, imageUrl?: string, style?: string, signal?: AbortSignal }} params
 */
async function grade(params = {}) {
  assertConfigured();
  const messages = buildMessages(params);

  const body = {
    messages,
    temperature: 0.7,
    stream: false,
  };
  if (config.maas.model) body.model = config.maas.model;

  let response;
  try {
    response = await withTimeout(
      (timeoutSignal) =>
        fetch(config.maas.apiUrl, {
          method: 'POST',
          headers: {
            'Content-Type': 'application/json',
            Authorization: `Bearer ${config.maas.apiKey}`,
            'User-Agent': 'LumaCraft-Server/1.0',
          },
          body: JSON.stringify(body),
          signal: timeoutSignal,
        }),
      { timeoutMs: config.maas.timeoutMs, label: 'MaaS 推理请求', signal: params.signal },
    );
  } catch (err) {
    if (err && err.name === 'TimeoutError') {
      throw new AppError(504, 'MAAS_TIMEOUT', '云端 AI 服务响应超时，请稍后重试');
    }
    if (err && err.name === 'AbortError') {
      // 客户端主动断开：交给上层记录，不再返回响应。
      throw err;
    }
    logger.error('MaaS 请求失败', { error: err });
    throw new UpstreamError('云端 AI 服务调用失败，请稍后重试', 'MAAS_UPSTREAM_ERROR');
  }

  if (!response.ok) {
    let detail = '';
    try {
      detail = await withTimeout(() => response.text(), {
        timeoutMs: 3000,
        label: '读取 MaaS 错误响应',
      });
      detail = String(detail).slice(0, 500);
    } catch (ignored) {
      // 读取错误详情失败不影响主流程。
    }
    logger.error('MaaS 上游返回非 2xx', {
      upstreamStatus: response.status,
      bodyPreview: detail,
    });
    if (response.status === 401 || response.status === 403) {
      throw new AppError(502, 'MAAS_AUTH_ERROR', '云端 AI 鉴权失败，请检查 MAAS_API_KEY');
    }
    if (response.status === 429) {
      throw new ServiceUnavailableError('云端 AI 服务限流，请稍后重试', 'MAAS_RATE_LIMITED');
    }
    throw new UpstreamError(`云端 AI 服务返回异常状态（${response.status}）`, 'MAAS_UPSTREAM_ERROR');
  }

  let text;
  try {
    text = await withTimeout(() => response.text(), {
      timeoutMs: 5000,
      label: '读取 MaaS 响应',
    });
  } catch (err) {
    if (err && err.name === 'TimeoutError') {
      throw new AppError(504, 'MAAS_TIMEOUT', '读取云端 AI 响应超时，请稍后重试');
    }
    throw new UpstreamError('读取云端 AI 响应失败', 'MAAS_UPSTREAM_ERROR');
  }

  if (typeof text !== 'string' || text.length === 0) {
    throw new UpstreamError('云端 AI 服务返回空响应', 'MAAS_INVALID_RESPONSE');
  }
  if (Buffer.byteLength(text, 'utf8') > MAX_RESPONSE_BYTES) {
    throw new UpstreamError('云端 AI 服务响应过大，已拒绝处理', 'MAAS_INVALID_RESPONSE');
  }

  let data;
  try {
    data = JSON.parse(text);
  } catch (err) {
    throw new UpstreamError('云端 AI 服务响应不是合法 JSON', 'MAAS_INVALID_RESPONSE');
  }

  const choice = data && Array.isArray(data.choices) ? data.choices[0] : undefined;
  const content =
    choice && choice.message && typeof choice.message.content === 'string'
      ? choice.message.content
      : null;

  return {
    provider: 'maas',
    adapter: 'openai-compatible',
    model:
      data && typeof data.model === 'string'
        ? data.model
        : config.maas.model || null,
    content,
    usage: data && data.usage && typeof data.usage === 'object' ? data.usage : null,
    // 非 OpenAI 兼容响应时把原始数据交给调用方，便于适配；其中不包含请求密钥。
    raw: content === null ? data : undefined,
    note: '响应格式按 OpenAI 兼容假设解析，实际字段需按华为云 MaaS 文档核对',
  };
}

module.exports = { grade, status };
