'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const {
  readString,
  readOptionalString,
  readInt,
  parsePositiveId,
  readHttpUrl,
  readHeader,
  assertAllowedKeys,
} = require('../src/middleware/validate');
const { ValidationError } = require('../src/utils/errors');

test('readString：去空格、长度校验、必填校验', () => {
  assert.equal(readString('  hello  ', { field: 'name' }), 'hello');
  assert.equal(readString('a'.repeat(200), { field: 'name', max: 200 }), 'a'.repeat(200));
  assert.throws(() => readString('', { field: 'name' }), ValidationError);
  assert.throws(() => readString('   ', { field: 'name' }), ValidationError);
  assert.throws(() => readString('x'.repeat(201), { field: 'name', max: 200 }), ValidationError);
  assert.throws(() => readString(123, { field: 'name' }), ValidationError);
});

test('readOptionalString：缺省返回 undefined，非空仍校验', () => {
  assert.equal(readOptionalString(undefined, { field: 'description', max: 10 }), undefined);
  assert.equal(readOptionalString('abc', { field: 'description', max: 10 }), 'abc');
});

test('readInt：默认值、范围、数组与非法值', () => {
  assert.equal(readInt(undefined, { field: 'limit', default: 20 }), 20);
  assert.equal(readInt('5', { field: 'limit', min: 1, max: 100 }), 5);
  assert.throws(() => readInt('0', { field: 'limit', min: 1 }), ValidationError);
  assert.throws(() => readInt('1.5', { field: 'limit' }), ValidationError);
  assert.throws(() => readInt(['1', '2'], { field: 'limit' }), ValidationError);
  assert.throws(() => readInt(undefined, { field: 'limit' }), ValidationError);
});

test('parsePositiveId：拒绝 0、负数、小数与超大值', () => {
  assert.equal(parsePositiveId('42'), '42');
  assert.equal(parsePositiveId('18446744073709551615'), '18446744073709551615');
  for (const value of ['0', '-1', '1.5', 'abc', '', '18446744073709551616']) {
    assert.throws(() => parsePositiveId(value), ValidationError, `应拒绝：${value}`);
  }
});

test('readHttpUrl：协议与内嵌凭据校验', () => {
  assert.equal(readHttpUrl('https://example.com/a', { field: 'imageUrl' }), 'https://example.com/a');
  assert.throws(() => readHttpUrl('file:///etc/passwd', { field: 'imageUrl' }), ValidationError);
  assert.throws(
    () => readHttpUrl('https://user:pass@example.com/a', { field: 'imageUrl' }),
    ValidationError,
  );
});

test('readHeader：可选请求头校验', () => {
  assert.equal(readHeader(undefined, { field: 'Idempotency-Key' }), undefined);
  assert.equal(
    readHeader('abcdefgh-1234', {
      field: 'Idempotency-Key',
      min: 8,
      max: 128,
      pattern: /^[A-Za-z0-9._:-]+$/,
    }),
    'abcdefgh-1234',
  );
  assert.throws(
    () => readHeader('bad key!', { field: 'Idempotency-Key', pattern: /^[A-Za-z0-9._:-]+$/ }),
    ValidationError,
  );
});

test('assertAllowedKeys：拒绝非对象与未知字段', () => {
  const body = { name: 'demo' };
  assert.equal(assertAllowedKeys(body, ['name']), body);
  assert.throws(() => assertAllowedKeys(null, ['name']), ValidationError);
  assert.throws(() => assertAllowedKeys(['name'], ['name']), ValidationError);
  assert.throws(() => assertAllowedKeys({ name: 'x', extra: 1 }, ['name']), (err) => {
    assert.ok(err instanceof ValidationError);
    assert.deepEqual(err.details.unknownFields, ['extra']);
    return true;
  });
});
