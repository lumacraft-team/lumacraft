'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const { splitSql, SCHEMA_PATH } = require('../src/db/migrations');

test('splitSql：去除行注释/块注释并按分号切分', () => {
  const sql = `
    -- 注释行
    CREATE TABLE a (id INT);
    /* 块注释; 内含分号 */
    CREATE TABLE b (id INT);
  `;
  const statements = splitSql(sql);
  assert.equal(statements.length, 2);
  assert.match(statements[0], /^CREATE TABLE a/);
  assert.match(statements[1], /^CREATE TABLE b/);
});

test('splitSql：空输入与非字符串输入', () => {
  assert.deepEqual(splitSql('   \n -- nothing \n '), []);
  assert.throws(() => splitSql(null), TypeError);
});

test('schema.sql：包含 users/projects/assets 三张幂等建表语句', async () => {
  const sql = await fs.readFile(SCHEMA_PATH, 'utf8');
  const statements = splitSql(sql);
  assert.equal(statements.length, 3);
  assert.match(statements[0], /CREATE TABLE IF NOT EXISTS users/);
  assert.match(statements[1], /CREATE TABLE IF NOT EXISTS projects/);
  assert.match(statements[2], /CREATE TABLE IF NOT EXISTS assets/);
});
