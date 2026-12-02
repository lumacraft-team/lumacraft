'use strict';

/**
 * 启动迁移：读取 deploy/schema.sql 并逐条执行。
 *
 * 为什么不用 ORM 迁移框架：本项目只需幂等建表（CREATE TABLE IF NOT EXISTS），
 * 保持零额外依赖、SQL 可直接在 RDS/DAS 控制台执行，部署与排障更简单。
 *
 * 注意：schema.sql 中不得包含存储过程等依赖分号分隔的复杂语句；
 * 当前文件仅含建表语句，因此用简单的分号切分器即可。
 */

const fs = require('node:fs/promises');
const path = require('node:path');
const logger = require('../utils/logger');
const { retry, isTransientError } = require('../utils/retry');

const SCHEMA_PATH = path.resolve(__dirname, '..', '..', 'deploy', 'schema.sql');

/**
 * 将 SQL 文本切分为单条语句：去除块注释与 `--` 行注释，再按分号切分。
 * @param {string} sql
 * @returns {string[]}
 */
function splitSql(sql) {
  if (typeof sql !== 'string') {
    throw new TypeError('schema SQL 必须是字符串');
  }
  const withoutBlockComments = sql.replace(/\/\*[\s\S]*?\*\//g, '');
  const withoutLineComments = withoutBlockComments
    .split(/\r?\n/)
    .map((line) => line.replace(/--.*$/, ''))
    .join('\n');
  return withoutLineComments
    .split(';')
    .map((statement) => statement.trim())
    .filter((statement) => statement.length > 0);
}

/**
 * 幂等执行数据库迁移。建表语句可安全重复执行，因此失败重试是幂等的。
 * @param {{ query: (sql: string, params?: unknown[]) => Promise<unknown> }} pool
 * @param {{ warn: Function, info: Function, error: Function }} [log]
 * @returns {Promise<{ statements: number }>}
 */
async function runMigrations(pool, log = logger) {
  if (!pool || typeof pool.query !== 'function') {
    throw new TypeError('runMigrations 需要有效的 MySQL 连接池');
  }
  const sql = await fs.readFile(SCHEMA_PATH, 'utf8');
  const statements = splitSql(sql);

  for (const statement of statements) {
    await retry(
      async () => {
        await pool.query(statement);
      },
      {
        attempts: 3,
        baseDelayMs: 200,
        maxDelayMs: 2000,
        shouldRetry: isTransientError,
        onRetry: ({ attempt, delayMs, error }) => {
          log.warn('执行建表语句失败，准备重试', {
            attempt,
            delayMs,
            errorCode: error && error.code,
          });
        },
      },
    );
  }

  log.info('数据库迁移完成', { statements: statements.length });
  return { statements: statements.length };
}

module.exports = { runMigrations, splitSql, SCHEMA_PATH };
