'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {
  retry,
  withTimeout,
  computeBackoffDelay,
  TimeoutError,
} = require('../src/utils/retry');

test('computeBackoffDelay：指数增长且不超过上限', () => {
  assert.equal(computeBackoffDelay(1, 100, 5000, 0), 100);
  assert.equal(computeBackoffDelay(2, 100, 5000, 0), 200);
  assert.equal(computeBackoffDelay(3, 100, 5000, 0), 400);
  assert.equal(computeBackoffDelay(10, 100, 5000, 0), 5000);
  const jittered = computeBackoffDelay(1, 100, 5000, 1);
  assert.ok(jittered >= 100 && jittered <= 200, `抖动范围异常：${jittered}`);
});

test('retry：瞬时失败后成功，且只重试必要次数', async () => {
  let attempts = 0;
  const result = await retry(
    async () => {
      attempts += 1;
      if (attempts < 3) {
        const err = new Error('连接被重置');
        err.code = 'ECONNRESET';
        throw err;
      }
      return 'ok';
    },
    { attempts: 5, baseDelayMs: 1, maxDelayMs: 5, jitterRatio: 0 },
  );
  assert.equal(result, 'ok');
  assert.equal(attempts, 3);
});

test('retry：shouldRetry=false 时立即抛出原始错误', async () => {
  let attempts = 0;
  await assert.rejects(
    () =>
      retry(
        async () => {
          attempts += 1;
          const err = new Error('鉴权失败');
          err.code = 'ER_ACCESS_DENIED_ERROR';
          throw err;
        },
        {
          attempts: 5,
          baseDelayMs: 1,
          shouldRetry: (err) => err.code !== 'ER_ACCESS_DENIED_ERROR',
        },
      ),
    /鉴权失败/,
  );
  assert.equal(attempts, 1);
});

test('retry：达到尝试上限后抛出最后一次错误', async () => {
  let attempts = 0;
  await assert.rejects(
    () =>
      retry(
        async () => {
          attempts += 1;
          throw new Error('boom');
        },
        { attempts: 3, baseDelayMs: 1, maxDelayMs: 2, jitterRatio: 0 },
      ),
    /boom/,
  );
  assert.equal(attempts, 3);
});

test('withTimeout：超时抛出 TimeoutError', async () => {
  await assert.rejects(
    () => withTimeout(() => new Promise(() => {}), { timeoutMs: 20, label: '测试操作' }),
    (err) => err instanceof TimeoutError || err.name === 'TimeoutError',
  );
});

test('withTimeout：外部 AbortSignal 可取消', async () => {
  const controller = new AbortController();
  const promise = withTimeout(() => new Promise(() => {}), {
    timeoutMs: 1000,
    signal: controller.signal,
    label: '测试操作',
  });
  controller.abort(new Error('客户端断开'));
  await assert.rejects(promise, /客户端断开/);
});

test('sleep：已取消的 signal 立即失败', async () => {
  const controller = new AbortController();
  controller.abort();
  const { sleep } = require('../src/utils/retry');
  await assert.rejects(() => sleep(10, controller.signal));
});
