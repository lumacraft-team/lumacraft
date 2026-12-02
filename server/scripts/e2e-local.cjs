/**
 * 真实端到端测试（L4）：需要本机已启动真实 MySQL、Redis 与后端服务。
 *
 * 前置：
 *   - MySQL 127.0.0.1:3307，库 lumacraft（见 docs/testing.md）
 *   - Redis  127.0.0.1:6380
 *   - 后端 127.0.0.1:18081，且 ALLOW_MEMORY_FALLBACK=false
 *
 * 运行：node scripts/e2e-local.cjs
 */
'use strict';

const mysql = require('mysql2/promise');
const Redis = require('ioredis');

const BASE = process.env.E2E_BASE || 'http://127.0.0.1:18081';
const MYSQL = {
  host: process.env.MYSQL_HOST || '127.0.0.1',
  port: Number(process.env.MYSQL_PORT || 3307),
  user: process.env.MYSQL_USER || 'root',
  password: process.env.MYSQL_PASSWORD || '',
  database: process.env.MYSQL_DATABASE || 'lumacraft',
};
const REDIS = {
  host: process.env.REDIS_HOST || '127.0.0.1',
  port: Number(process.env.REDIS_PORT || 6380),
  password: process.env.REDIS_PASSWORD || undefined,
};

function assert(cond, message) {
  if (!cond) throw new Error('ASSERT FAILED: ' + message);
  console.log('  ok -', message);
}

async function main() {
  console.log('1) /health 真实依赖');
  const healthRes = await fetch(BASE + '/health');
  const health = await healthRes.json();
  assert(healthRes.status === 200, 'health HTTP 200');
  assert(health.status === 'ok', 'health status=ok（非降级）');
  assert(health.checks.mysql.status === 'up', 'MySQL 状态 up');
  assert(health.checks.redis.status === 'up', 'Redis 状态 up');
  assert(health.fallback.active === false, '未启用内存降级');

  console.log('2) POST /api/v1/projects 写入 MySQL');
  const name = 'E2E 验证 ' + Date.now();
  const postRes = await fetch(BASE + '/api/v1/projects', {
    method: 'POST',
    headers: { 'content-type': 'application/json', 'idempotency-key': 'e2e-' + Date.now() },
    body: JSON.stringify({ name, description: '真实数据库端到端测试' }),
  });
  const post = await postRes.json();
  assert(postRes.status === 201, 'POST 返回 201');
  assert(post.project && Number(post.project.id) > 0, '返回 project.id');
  const id = post.project.id;

  console.log('3) GET /api/v1/projects 列表');
  const listRes = await fetch(BASE + '/api/v1/projects?limit=100');
  const list = await listRes.json();
  assert(listRes.status === 200, '列表 HTTP 200');
  assert(Array.isArray(list.items), 'items 是数组');
  assert(list.items.some((x) => String(x.id) === String(id)), '列表包含新项目');

  console.log('4) 直连 MySQL 校验持久化');
  const conn = await mysql.createConnection(MYSQL);
  try {
    const [rows] = await conn.query('SELECT id, name FROM projects WHERE id = ?', [id]);
    assert(rows.length === 1, 'projects 表存在该行');
    assert(rows[0].name === name, '数据库名称一致');
    const [tables] = await conn.query('SHOW TABLES');
    assert(tables.length >= 3, 'schema 已创建多张表');
  } finally {
    await conn.end();
  }

  console.log('5) 直连 Redis 校验缓存');
  const redis = new Redis(REDIS);
  try {
    const keys = await redis.keys('*');
    assert(keys.length > 0, 'Redis 存在缓存键');
    console.log('  keys =', keys.slice(0, 8));
    const listRes2 = await fetch(BASE + '/api/v1/projects?limit=100');
    const list2 = await listRes2.json();
    assert(list2.cached === true, '第二次列表命中 Redis 缓存');
  } finally {
    await redis.quit();
  }

  console.log('\nE2E PASS');
  console.log(JSON.stringify({ projectId: id, name, health: health.status }, null, 2));
}

main().catch((err) => {
  console.error('\nE2E FAIL');
  console.error(err && err.stack ? err.stack : err);
  process.exit(1);
});
