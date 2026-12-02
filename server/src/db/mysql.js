'use strict';

/**
 * MySQL（华为云 RDS for MySQL）访问层。
 *
 * 设计要点：
 * - mysql2/promise 连接池，所有 SQL 使用占位符参数化，杜绝注入；
 * - 启动时指数退避重试（最多 RETRY_MAX_ATTEMPTS 次，带抖动），失败不拖垮进程；
 * - 启动即执行幂等建表迁移；
 * - 健康检查带独立超时，每次可探测恢复情况；
 * - ALLOW_MEMORY_FALLBACK=true 时（仅开发）可降级到内存存储，且降级决定在进程生命周期内固定，
 *   避免同一进程一半写 MySQL、一半写内存造成数据不一致。
 */

const mysql = require('mysql2/promise');
const config = require('../config');
const logger = require('../utils/logger');
const { retry, withTimeout, isTransientError } = require('../utils/retry');
const { AppError, ServiceUnavailableError } = require('../utils/errors');
const { runMigrations } = require('./migrations');
const { createMemoryStore } = require('./memory');

const state = {
  configured: config.mysql.configured,
  pool: null,
  connected: false,
  migrated: false,
  fallbackActive: false,
  lastError: null,
  lastCheckAt: null,
  latencyMs: null,
};

let memory = null;
let initPromise = null;
let migrationPromise = null;

const PROJECT_COLUMNS = 'id, user_id, name, description, status, created_at, updated_at';
const ASSET_COLUMNS =
  'id, project_id, object_key, file_name, content_type, size_bytes, status, created_at, updated_at';

function createPool() {
  const pool = mysql.createPool({
    host: config.mysql.host,
    port: config.mysql.port,
    user: config.mysql.user,
    password: config.mysql.password,
    database: config.mysql.database,
    waitForConnections: true,
    connectionLimit: config.mysql.connectionLimit,
    maxIdle: config.mysql.connectionLimit,
    idleTimeout: 60000,
    queueLimit: 0,
    connectTimeout: config.mysql.connectTimeoutMs,
    charset: 'utf8mb4',
    timezone: 'Z',
    multipleStatements: false,
    supportBigNumbers: true,
    bigNumberStrings: true,
    enableKeepAlive: true,
    keepAliveInitialDelay: 10000,
  });

  // 兜底监听连接池错误，避免底层 EventEmitter 'error' 未被处理导致进程退出。
  pool.on('error', (err) => {
    logger.warn('MySQL 连接池错误', { error: err });
  });

  // DATETIME 不带时区，必须把会话时区固定为 UTC，避免 RDS 默认 +08:00 导致返回时间偏移。
  pool.on('connection', (connection) => {
    try {
      connection.query("SET time_zone = '+00:00'", (err) => {
        if (err) {
          logger.warn('设置 MySQL 会话时区为 UTC 失败，时间字段可能偏移', { error: err });
        }
      });
    } catch (err) {
      logger.warn('设置 MySQL 会话时区时发生异常', { error: err });
    }
  });

  return pool;
}

/**
 * 执行 SQL 并返回结果（SELECT 返回行数组，DML 返回 ResultSetHeader）。
 * 超时/取消时主动销毁底层连接，避免挂起查询长期占用连接池（mysql2 本身不支持取消）。
 */
async function rawQuery(sql, params = [], timeoutMs = config.mysql.queryTimeoutMs) {
  const pool = state.pool;
  if (!pool) {
    throw new ServiceUnavailableError('MySQL 连接池未就绪', 'MYSQL_UNAVAILABLE');
  }
  return withTimeout(
    async (signal) => {
      const connection = await pool.getConnection();
      const onAbort = () => {
        try {
          connection.destroy();
        } catch (err) {
          logger.warn('取消 MySQL 查询时销毁连接失败', { error: err });
        }
      };
      if (signal.aborted) {
        onAbort();
        throw signal.reason || new Error('MySQL 查询已取消');
      }
      signal.addEventListener('abort', onAbort, { once: true });
      try {
        const [result] = await connection.query(sql, params);
        return result;
      } finally {
        signal.removeEventListener('abort', onAbort);
        try {
          connection.release();
        } catch (ignored) {
          // 连接已因超时被销毁时 release 会失败，忽略即可。
        }
      }
    },
    { timeoutMs, label: 'MySQL 查询' },
  );
}

async function probe(timeoutMs) {
  await rawQuery('SELECT 1 AS ok', [], timeoutMs);
}

function describeError(err) {
  if (!err) return null;
  return `${err.code || err.name || 'ERROR'}: ${err.message || String(err)}`;
}

function toIso(value) {
  if (value === null || value === undefined) return null;
  if (value instanceof Date) return value.toISOString();
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? String(value) : date.toISOString();
}

function toProject(row) {
  return {
    id: String(row.id),
    userId: row.user_id === null || row.user_id === undefined ? null : String(row.user_id),
    name: row.name,
    description: row.description === undefined ? null : row.description,
    status: row.status,
    createdAt: toIso(row.created_at),
    updatedAt: toIso(row.updated_at),
  };
}

function toAsset(row) {
  return {
    id: String(row.id),
    projectId: String(row.project_id),
    objectKey: row.object_key,
    fileName: row.file_name,
    contentType: row.content_type === undefined ? null : row.content_type,
    sizeBytes:
      row.size_bytes === null || row.size_bytes === undefined ? null : String(row.size_bytes),
    status: row.status,
    createdAt: toIso(row.created_at),
    updatedAt: toIso(row.updated_at),
  };
}

/** 将底层 MySQL 错误转换为对外安全的 AppError，完整错误只写日志。 */
function mapDbError(err) {
  if (err instanceof AppError) return err;
  const code = err && err.code;
  logger.error('MySQL 操作失败', { error: err });
  if (
    isTransientError(err) ||
    code === 'ER_NO_SUCH_TABLE' ||
    code === 'ER_BAD_DB_ERROR' ||
    code === 'ER_ACCESS_DENIED_ERROR' ||
    code === 'ER_TABLEACCESS_DENIED_ERROR'
  ) {
    return new ServiceUnavailableError('数据库服务暂不可用，请稍后重试', 'MYSQL_UNAVAILABLE');
  }
  return new AppError(500, 'DB_QUERY_FAILED', '数据库操作失败');
}

/** 获取或创建 MySQL 迁移执行锁，避免并发重复建表。 */
function ensureSchema() {
  if (state.migrated) return Promise.resolve({ statements: 0 });
  if (!migrationPromise) {
    migrationPromise = runMigrations(state.pool, logger)
      .then((result) => {
        state.migrated = true;
        return result;
      })
      .finally(() => {
        migrationPromise = null;
      });
  }
  return migrationPromise;
}

async function doInit() {
  memory = createMemoryStore();

  if (!state.configured) {
    if (config.allowMemoryFallback) {
      state.fallbackActive = true;
      logger.warn('MySQL 未配置，已启用内存存储降级（仅开发，重启后数据丢失）');
    } else {
      logger.warn('MySQL 未配置（缺少 MYSQL_HOST/MYSQL_USER/MYSQL_DATABASE），依赖检查将返回 503');
    }
    return getState();
  }

  state.pool = createPool();
  const started = Date.now();
  try {
    await retry(
      async () => {
        await probe(config.mysql.connectTimeoutMs);
      },
      {
        attempts: config.retry.attempts,
        baseDelayMs: config.retry.baseDelayMs,
        maxDelayMs: config.retry.maxDelayMs,
        shouldRetry: isTransientError,
        onRetry: ({ attempt, delayMs, error }) => {
          logger.warn('MySQL 连接失败，准备重试', {
            attempt,
            delayMs,
            errorCode: error && error.code,
          });
        },
      },
    );

    state.connected = true;
    state.latencyMs = Date.now() - started;
    state.lastError = null;
    if (config.mysql.autoMigrate) {
      await ensureSchema();
    } else {
      state.migrated = true;
      logger.info('MYSQL_AUTO_MIGRATE=false，已跳过启动迁移（需确保表已由 DBA 创建）');
    }
    logger.info('MySQL 连接成功，数据结构已就绪', {
      host: config.mysql.host,
      port: config.mysql.port,
      database: config.mysql.database,
      latencyMs: state.latencyMs,
    });
  } catch (err) {
    state.connected = false;
    state.latencyMs = Date.now() - started;
    state.lastError = describeError(err);
    if (config.allowMemoryFallback) {
      state.fallbackActive = true;
      logger.warn('MySQL 不可用，已降级到内存存储（仅开发，重启后数据丢失）', { error: err });
    } else {
      logger.error('MySQL 不可用且未允许内存降级，依赖检查与数据接口将返回 503', { error: err });
    }
  }

  return getState();
}

/** 幂等初始化；重复调用返回同一 Promise。 */
function init() {
  if (!initPromise) initPromise = doInit();
  return initPromise;
}

/**
 * 健康检查（带短超时）。返回结构化状态，不抛出异常。
 * fallbackActive 时仍探测真实 MySQL，方便运维观察，但业务继续使用内存存储。
 */
async function healthCheck() {
  state.lastCheckAt = new Date().toISOString();

  if (!state.configured) {
    if (state.fallbackActive) {
      return {
        status: 'fallback',
        mode: 'memory',
        upstream: 'not_configured',
        memoryUsage: memory ? memory.getUsage() : null,
        message: 'MySQL 未配置，使用内存存储（仅开发）',
      };
    }
    return { status: 'not_configured', mode: 'none', message: 'MySQL 未配置' };
  }

  if (!state.pool) {
    if (state.fallbackActive) {
      return {
        status: 'fallback',
        mode: 'memory',
        upstream: 'down',
        message: 'MySQL 连接池未初始化，使用内存存储（仅开发）',
      };
    }
    return { status: 'down', mode: 'mysql', message: 'MySQL 连接池未初始化' };
  }

  const started = Date.now();
  let failure = null;
  try {
    await probe(config.health.timeoutMs);
    state.connected = true;
    // 迁移失败（例如账号无 DDL 权限）同样视为依赖未就绪。
    if (!state.migrated) {
      if (config.mysql.autoMigrate) await ensureSchema();
      else state.migrated = true;
    }
    state.latencyMs = Date.now() - started;
    state.lastError = null;
  } catch (err) {
    state.connected = false;
    state.latencyMs = Date.now() - started;
    state.lastError = describeError(err);
    failure = err;
  }

  if (state.fallbackActive) {
    return {
      status: 'fallback',
      mode: 'memory',
      upstream: failure ? 'down' : 'up',
      latencyMs: state.latencyMs,
      errorCode: failure ? failure.code || failure.name : undefined,
      memoryUsage: memory ? memory.getUsage() : null,
      message: '内存存储降级中（仅开发，重启后数据丢失）',
    };
  }

  if (failure) {
    return {
      status: 'down',
      mode: 'mysql',
      latencyMs: state.latencyMs,
      errorCode: failure.code || failure.name,
      message: 'MySQL 不可用',
    };
  }

  return { status: 'up', mode: 'mysql', latencyMs: state.latencyMs };
}

function getState() {
  return {
    kind: state.fallbackActive ? 'memory' : 'mysql',
    configured: state.configured,
    connected: state.connected,
    migrated: state.migrated,
    fallbackActive: state.fallbackActive,
    lastError: state.lastError,
    lastCheckAt: state.lastCheckAt,
    latencyMs: state.latencyMs,
    memoryUsage: state.fallbackActive && memory ? memory.getUsage() : null,
  };
}

// ---------------- MySQL 存储实现 ----------------

const mysqlStore = {
  kind: 'mysql',

  async listProjects({ limit, offset }) {
    try {
      const rows = await rawQuery(
        `SELECT ${PROJECT_COLUMNS} FROM projects ORDER BY id DESC LIMIT ? OFFSET ?`,
        [limit, offset],
      );
      const countRows = await rawQuery('SELECT COUNT(*) AS total FROM projects');
      return {
        items: rows.map(toProject),
        total: Number(countRows[0] ? countRows[0].total : 0),
      };
    } catch (err) {
      throw mapDbError(err);
    }
  },

  async createProject({ name, description, requestKey }) {
    try {
      const result = await rawQuery(
        'INSERT INTO projects (name, description, request_key) VALUES (?, ?, ?)',
        [name, description === undefined ? null : description, requestKey || null],
      );
      const rows = await rawQuery(`SELECT ${PROJECT_COLUMNS} FROM projects WHERE id = ? LIMIT 1`, [
        String(result.insertId),
      ]);
      if (!rows.length) throw new Error('写入项目后无法读取记录');
      return { project: toProject(rows[0]), replayed: false };
    } catch (err) {
      // 幂等键冲突：返回首次创建的结果，而不是报错。
      if (err && err.code === 'ER_DUP_ENTRY' && requestKey) {
        try {
          const rows = await rawQuery(
            `SELECT ${PROJECT_COLUMNS} FROM projects WHERE request_key = ? LIMIT 1`,
            [requestKey],
          );
          if (rows.length) return { project: toProject(rows[0]), replayed: true };
        } catch (queryErr) {
          throw mapDbError(queryErr);
        }
      }
      throw mapDbError(err);
    }
  },

  async getProject(id) {
    try {
      const rows = await rawQuery(`SELECT ${PROJECT_COLUMNS} FROM projects WHERE id = ? LIMIT 1`, [
        String(id),
      ]);
      return rows.length ? toProject(rows[0]) : null;
    } catch (err) {
      throw mapDbError(err);
    }
  },

  async createAsset({ projectId, objectKey, fileName, contentType, sizeBytes }) {
    try {
      // object_key 唯一：重复请求复用同一条记录（幂等）。
      const result = await rawQuery(
        `INSERT INTO assets (project_id, object_key, file_name, content_type, size_bytes, status)
         VALUES (?, ?, ?, ?, ?, 'pending')
         ON DUPLICATE KEY UPDATE id = LAST_INSERT_ID(id), updated_at = CURRENT_TIMESTAMP(3)`,
        [
          String(projectId),
          objectKey,
          fileName,
          contentType === undefined ? null : contentType,
          sizeBytes === undefined ? null : sizeBytes,
        ],
      );
      let rows = [];
      if (result.insertId) {
        rows = await rawQuery(`SELECT ${ASSET_COLUMNS} FROM assets WHERE id = ? LIMIT 1`, [
          String(result.insertId),
        ]);
      }
      if (!rows.length) {
        rows = await rawQuery(`SELECT ${ASSET_COLUMNS} FROM assets WHERE object_key = ? LIMIT 1`, [
          objectKey,
        ]);
      }
      if (!rows.length) throw new Error('写入素材记录后无法读取记录');
      return { asset: toAsset(rows[0]), replayed: result.affectedRows !== 1 };
    } catch (err) {
      throw mapDbError(err);
    }
  },

  async markAssetUploaded(assetId, sizeBytes) {
    try {
      await rawQuery(
        `UPDATE assets
         SET status = 'uploaded',
             size_bytes = COALESCE(?, size_bytes),
             updated_at = CURRENT_TIMESTAMP(3)
         WHERE id = ?`,
        [sizeBytes === undefined ? null : sizeBytes, String(assetId)],
      );
      const rows = await rawQuery(`SELECT ${ASSET_COLUMNS} FROM assets WHERE id = ? LIMIT 1`, [
        String(assetId),
      ]);
      return rows.length ? toAsset(rows[0]) : null;
    } catch (err) {
      throw mapDbError(err);
    }
  },

  async listAssets({ projectId, limit, offset }) {
    try {
      const rows = await rawQuery(
        `SELECT ${ASSET_COLUMNS} FROM assets WHERE project_id = ? ORDER BY id DESC LIMIT ? OFFSET ?`,
        [String(projectId), limit, offset],
      );
      const countRows = await rawQuery(
        'SELECT COUNT(*) AS total FROM assets WHERE project_id = ?',
        [String(projectId)],
      );
      return {
        items: rows.map(toAsset),
        total: Number(countRows[0] ? countRows[0].total : 0),
      };
    } catch (err) {
      throw mapDbError(err);
    }
  },

  async close() {
    // MySQL 池由模块级 close() 统一关闭。
  },
};

/** 选择当前后端；降级决定是粘性的，避免同进程内存储混用。 */
function activeStore() {
  if (state.fallbackActive) {
    if (!memory) memory = createMemoryStore();
    return memory;
  }
  if (!state.configured || !state.pool) {
    throw new ServiceUnavailableError(
      '数据库服务未配置或未就绪，请稍后重试或联系管理员',
      'MYSQL_UNAVAILABLE',
    );
  }
  return mysqlStore;
}

async function listProjects(params) {
  return activeStore().listProjects(params);
}

async function createProject(params) {
  return activeStore().createProject(params);
}

async function getProject(id) {
  return activeStore().getProject(id);
}

async function createAsset(params) {
  return activeStore().createAsset(params);
}

async function markAssetUploaded(assetId, sizeBytes) {
  return activeStore().markAssetUploaded(assetId, sizeBytes);
}

async function listAssets(params) {
  return activeStore().listAssets(params);
}

async function close() {
  const pool = state.pool;
  state.pool = null;
  state.connected = false;
  if (!pool) return;
  try {
    await withTimeout(
      async () => {
        await pool.end();
      },
      { timeoutMs: 5000, label: '关闭 MySQL 连接池' },
    );
  } catch (err) {
    logger.warn('关闭 MySQL 连接池失败或超时，连接将随进程退出释放', { error: err });
  }
}

module.exports = {
  init,
  healthCheck,
  getState,
  listProjects,
  createProject,
  getProject,
  createAsset,
  markAssetUploaded,
  listAssets,
  close,
};
