'use strict';

// 必须在 require config 之前指定测试环境，确保本地磁盘降级通道可用。
process.env.NODE_ENV = 'test';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const fsp = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');

const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'lumacraft-storage-'));
process.env.LOCAL_STORAGE_DIR = tempDir;

const storage = require('../src/storage/obs');

test.after(async () => {
  await fsp.rm(tempDir, { recursive: true, force: true });
});

test('本地预签名：签发令牌可校验，且签名防篡改', async () => {
  const objectKey = 'assets/2/2026/12/abc-demo.jpg';
  const descriptor = await storage.createUpload({
    assetId: '10',
    projectId: '2',
    objectKey,
    contentType: 'image/jpeg',
    expiresSeconds: 120,
  });
  assert.equal(descriptor.mode, 'local');
  assert.equal(descriptor.upload.method, 'PUT');
  assert.match(descriptor.upload.headers['Content-Type'], /image\/jpeg/);

  const token = descriptor.upload.url.split('/').pop();
  const claims = storage.verifyLocalUploadToken(token);
  assert.equal(claims.objectKey, objectKey);
  assert.equal(claims.assetId, '10');
  assert.equal(claims.projectId, '2');

  // 篡改 payload 首字符：首字符 6 位全部有效，必然改变 HMAC 输入并导致签名校验失败。
  // （不要只改末尾字符：base64url 最后一个字符含未使用的填充位，可能解码后字节不变，测试会偶发误通过。）
  const tampered = (token[0] === 'e' ? 'f' : 'e') + token.slice(1);
  assert.throws(() => storage.verifyLocalUploadToken(tampered), /上传令牌/);
});

test('本地写入：真实落盘，拒绝越界对象键', async () => {
  const objectKey = 'assets/2/2026/12/test-file.bin';
  const result = await storage.writeLocalObject(objectKey, Buffer.from('hello-obs'));
  assert.equal(result.sizeBytes, 9);
  assert.equal(await fsp.readFile(result.path, 'utf8'), 'hello-obs');

  await assert.rejects(
    () => storage.writeLocalObject('assets/../../etc/passwd', Buffer.from('x')),
    /对象键/,
  );
  await assert.rejects(() => storage.writeLocalObject(objectKey, Buffer.alloc(0)), /上传内容为空/);
});

test('本地写入：支持中文文件名对象键', async () => {
  const objectKey = storage.objectKeyFor('42', '我的照片.jpg');
  assert.match(objectKey, /我的照片\.jpg$/);
  const result = await storage.writeLocalObject(objectKey, Buffer.from('cn'));
  assert.equal(await fsp.readFile(result.path, 'utf8'), 'cn');
});

test('文件名清洗与对象键结构', () => {
  assert.equal(storage.sanitizeFileName('../../evil name?.jpg'), 'evil_name_.jpg');
  const key = storage.objectKeyFor('42', '我的照片.jpg');
  assert.match(key, /^assets\/42\/\d{4}\/\d{2}\/[0-9a-f-]{36}-[^/]+$/);
  assert.equal(key.split('/').some((segment) => segment === '..'), false);
});
