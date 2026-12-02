'use strict';

/**
 * OBS 预签名适配测试：使用占位 AK/SK 在本地完成签名计算（不发网络请求）。
 * 真实 PUT 上传仍需华为云环境验证（见 README 已知限制）。
 */

process.env.NODE_ENV = 'test';
process.env.OBS_AK = 'AK_PLACEHOLDER';
process.env.OBS_SK = 'SK_PLACEHOLDER';
process.env.OBS_ENDPOINT = 'https://obs.cn-north-4.myhuaweicloud.com';
process.env.OBS_BUCKET = 'lumacraft-test-bucket';

const test = require('node:test');
const assert = require('node:assert/strict');
const storage = require('../src/storage/obs');

test('OBS：已配置时签发预签名 PUT URL（本地签名，不联网）', async () => {
  const descriptor = await storage.createUpload({
    assetId: '1',
    projectId: '2',
    objectKey: 'assets/2/2026/12/demo.jpg',
    contentType: 'image/jpeg',
    expiresSeconds: 900,
  });

  assert.equal(descriptor.mode, 'obs');
  assert.equal(descriptor.upload.method, 'PUT');
  assert.match(
    descriptor.upload.url,
    /^https:\/\/lumacraft-test-bucket\.obs\.cn-north-4\.myhuaweicloud\.com:443\//,
  );
  assert.match(descriptor.upload.url, /AccessKeyId=AK_PLACEHOLDER/);
  assert.match(descriptor.upload.url, /Expires=\d+/);
  assert.match(descriptor.upload.url, /Signature=/);
  assert.equal(descriptor.upload.headers['Content-Type'], 'image/jpeg');
  assert.equal(descriptor.upload.headers.Host, undefined, 'Host 应由 HTTP 客户端自动生成');
});

test('OBS：状态接口只报告配置信息，不发起网络探测', () => {
  const status = storage.status();
  assert.equal(status.status, 'configured');
  assert.equal(status.mode, 'obs');
  assert.equal(status.bucket, 'lumacraft-test-bucket');
  assert.equal(status.endpoint, 'obs.cn-north-4.myhuaweicloud.com');
  assert.equal(status.sdkAvailable, true);
});
