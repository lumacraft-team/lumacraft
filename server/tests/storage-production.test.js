'use strict';

/**
 * 生产环境存储策略测试：未配置 OBS 时必须禁用本地磁盘并返回 503，绝不伪造上传地址。
 */

process.env.NODE_ENV = 'production';
process.env.ALLOW_MEMORY_FALLBACK = 'false';
process.env.OBS_AK = '';
process.env.OBS_SK = '';
process.env.OBS_ENDPOINT = '';
process.env.OBS_BUCKET = '';

const test = require('node:test');
const assert = require('node:assert/strict');
const storage = require('../src/storage/obs');

test('生产环境未配置 OBS：状态为 not_configured', () => {
  const status = storage.status();
  assert.equal(status.status, 'not_configured');
  assert.equal(status.mode, 'none');
});

test('生产环境未配置 OBS：预签名返回 503 STORAGE_NOT_CONFIGURED', async () => {
  await assert.rejects(
    () =>
      storage.createUpload({
        assetId: '1',
        projectId: '1',
        objectKey: 'assets/1/2026/12/a.jpg',
        contentType: 'image/jpeg',
      }),
    (err) => {
      assert.equal(err.statusCode, 503);
      assert.equal(err.code, 'STORAGE_NOT_CONFIGURED');
      return true;
    },
  );
});

test('生产环境禁止本地磁盘写入', async () => {
  await assert.rejects(
    () => storage.writeLocalObject('assets/1/2026/12/a.bin', Buffer.from('x')),
    (err) => {
      assert.equal(err.statusCode, 503);
      assert.equal(err.code, 'LOCAL_STORAGE_DISABLED');
      return true;
    },
  );
});
