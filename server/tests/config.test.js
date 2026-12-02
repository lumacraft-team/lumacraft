'use strict';

/**
 * 配置校验测试：用独立子进程加载 config，验证“启动即失败”的关键约束。
 */

const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const serverDir = path.resolve(__dirname, '..');

function loadConfigWith(extraEnv) {
  return spawnSync(process.execPath, ['-e', "require('./src/config')"], {
    cwd: serverDir,
    env: {
      ...process.env,
      // 隔离测试机 .env / 环境变量，避免无关配置干扰断言
      NODE_ENV: 'development',
      ALLOW_MEMORY_FALLBACK: 'false',
      PORT: '8080',
      MYSQL_HOST: '',
      MYSQL_USER: '',
      MYSQL_DATABASE: '',
      MYSQL_AUTO_MIGRATE: 'true',
      REDIS_HOST: '',
      OBS_AK: '',
      OBS_SK: '',
      OBS_ENDPOINT: '',
      OBS_BUCKET: '',
      MAAS_API_URL: '',
      MAAS_API_KEY: '',
      ...extraEnv,
    },
    encoding: 'utf8',
  });
}

test('配置校验：生产环境禁止 ALLOW_MEMORY_FALLBACK=true', () => {
  const result = loadConfigWith({ NODE_ENV: 'production', ALLOW_MEMORY_FALLBACK: 'true' });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /禁止 ALLOW_MEMORY_FALLBACK=true/);
});

test('配置校验：非法端口启动即失败', () => {
  const result = loadConfigWith({ PORT: 'not-a-number' });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /PORT 必须是整数/);
});

test('配置校验：OBS 仅配置部分字段启动即失败', () => {
  const result = loadConfigWith({ OBS_AK: 'only-ak' });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /OBS 配置不完整/);
});
