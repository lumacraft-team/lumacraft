'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { createMemoryStore } = require('../src/db/memory');
const { ServiceUnavailableError } = require('../src/utils/errors');

test('内存存储：项目创建与 Idempotency-Key 幂等', async () => {
  const store = createMemoryStore();
  const first = await store.createProject({ name: 'demo', description: '描述', requestKey: 'key-1' });
  assert.equal(first.replayed, false);
  assert.equal(first.project.name, 'demo');

  const second = await store.createProject({ name: '另一个名字', requestKey: 'key-1' });
  assert.equal(second.replayed, true);
  assert.equal(second.project.id, first.project.id);
  assert.equal(second.project.name, 'demo', '幂等重放应返回首次创建的内容');

  const list = await store.listProjects({ limit: 10, offset: 0 });
  assert.equal(list.total, 1);
  assert.equal(list.items.length, 1);
});

test('内存存储：素材 objectKey 幂等与上传状态更新', async () => {
  const store = createMemoryStore();
  const created = await store.createAsset({
    projectId: '1',
    objectKey: 'assets/1/2026/12/a.jpg',
    fileName: 'a.jpg',
    contentType: 'image/jpeg',
    sizeBytes: 3,
  });
  assert.equal(created.replayed, false);

  const again = await store.createAsset({
    projectId: '1',
    objectKey: 'assets/1/2026/12/a.jpg',
    fileName: 'a.jpg',
  });
  assert.equal(again.replayed, true);
  assert.equal(again.asset.id, created.asset.id);

  const uploaded = await store.markAssetUploaded(created.asset.id, 123);
  assert.equal(uploaded.status, 'uploaded');
  assert.equal(uploaded.sizeBytes, '123');

  const missing = await store.markAssetUploaded('999', 1);
  assert.equal(missing, null);
});

test('内存存储：容量上限返回 503 而不是无限增长', async () => {
  const store = createMemoryStore({ maxProjects: 1, maxAssets: 1 });
  await store.createProject({ name: 'first' });
  await assert.rejects(
    () => store.createProject({ name: 'second' }),
    (err) => err instanceof ServiceUnavailableError && err.code === 'MEMORY_LIMIT_REACHED',
  );

  await store.createAsset({
    projectId: '1',
    objectKey: 'assets/1/2026/12/one.jpg',
    fileName: 'one.jpg',
  });
  await assert.rejects(
    () =>
      store.createAsset({
        projectId: '1',
        objectKey: 'assets/1/2026/12/two.jpg',
        fileName: 'two.jpg',
      }),
    (err) => err instanceof ServiceUnavailableError && err.code === 'MEMORY_LIMIT_REACHED',
  );
});

test('内存存储：列表按 id 倒序并支持分页', async () => {
  const store = createMemoryStore();
  for (let i = 1; i <= 5; i += 1) {
    await store.createProject({ name: `p${i}` });
  }
  const page = await store.listProjects({ limit: 2, offset: 1 });
  assert.equal(page.total, 5);
  assert.deepEqual(
    page.items.map((item) => item.name),
    ['p4', 'p3'],
  );
});
