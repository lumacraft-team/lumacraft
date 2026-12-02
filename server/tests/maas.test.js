'use strict';

// 确保处于“未配置 MaaS”的场景，验证服务端不会伪造 AI 结果。
// 置空而非删除：dotenv 不会覆盖已存在的环境变量，避免测试机 .env 影响结果。
process.env.MAAS_API_URL = '';
process.env.MAAS_API_KEY = '';
process.env.MAAS_MODEL = '';

const test = require('node:test');
const assert = require('node:assert/strict');
const maas = require('../src/ai/maas');

test('MaaS：未配置时状态为 not_configured', () => {
  const status = maas.status();
  assert.equal(status.status, 'not_configured');
  assert.equal(status.adapter, 'openai-compatible');
});

test('MaaS：未配置时 grade 返回 503 MAAS_NOT_CONFIGURED，不伪造结果', async () => {
  await assert.rejects(
    () => maas.grade({ prompt: '日落海边' }),
    (err) => {
      assert.equal(err.statusCode, 503);
      assert.equal(err.code, 'MAAS_NOT_CONFIGURED');
      assert.match(err.message, /不返回伪造结果/);
      return true;
    },
  );
});
