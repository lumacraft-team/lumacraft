'use strict';

/**
 * 项目接口：
 * - GET  /api/v1/projects      列表（Redis 缓存 60s，版本号失效策略）
 * - POST /api/v1/projects      创建（MySQL 持久化；支持 Idempotency-Key 幂等重试）
 * - GET  /api/v1/projects/:id  详情
 */

const express = require('express');
const config = require('../config');
const db = require('../db/mysql');
const cache = require('../cache/redis');
const logger = require('../utils/logger');
const {
  assertAllowedKeys,
  readString,
  readOptionalString,
  readInt,
  parsePositiveId,
  readHeader,
} = require('../middleware/validate');
const { NotFoundError } = require('../utils/errors');

const router = express.Router();

const LIST_NAMESPACE = 'projects:list';
const IDEMPOTENCY_KEY_PATTERN = /^[A-Za-z0-9._:-]+$/;

/** Redis 未配置且未启用内存降级时无需尝试缓存，避免每个请求都产生异常与日志。 */
function isCacheCandidate() {
  return config.redis.configured || config.allowMemoryFallback;
}

router.get('/', async (req, res, next) => {
  try {
    const limit = readInt(req.query.limit, { field: 'limit', min: 1, max: 100, default: 20 });
    const offset = readInt(req.query.offset, {
      field: 'offset',
      min: 0,
      max: 1000000,
      default: 0,
    });

    let cacheKey = null;
    if (isCacheCandidate()) {
      try {
        const version = await cache.getNamespaceVersion(LIST_NAMESPACE);
        cacheKey = `${LIST_NAMESPACE}:v${version}:${limit}:${offset}`;
        const cachedRaw = await cache.get(cacheKey);
        if (cachedRaw) {
          try {
            const cached = JSON.parse(cachedRaw);
            if (cached && Array.isArray(cached.items) && Number.isInteger(cached.total)) {
              return res.json({
                items: cached.items,
                total: cached.total,
                limit,
                offset,
                cached: true,
              });
            }
            logger.warn('缓存内容结构不合法，已丢弃并回源数据库', { requestId: req.id });
          } catch (parseErr) {
            logger.warn('缓存内容不是合法 JSON，已丢弃并回源数据库', {
              requestId: req.id,
              error: parseErr,
            });
          }
        }
      } catch (err) {
        // 缓存是可选加速层：Redis 故障时记录并回退 MySQL，不阻断读取。
        logger.warn('读取 Redis 缓存失败，回退到 MySQL', { requestId: req.id, error: err });
        cacheKey = null;
      }
    }

    const { items, total } = await db.listProjects({ limit, offset });

    if (cacheKey) {
      // 异步写缓存，不阻塞响应；失败只记录日志。
      void cache
        .set(cacheKey, JSON.stringify({ items, total }), config.cacheTtlSeconds)
        .catch((err) =>
          logger.warn('写入 Redis 缓存失败', { requestId: req.id, error: err }),
        );
    }

    res.json({ items, total, limit, offset, cached: false });
  } catch (err) {
    next(err);
  }
});

router.post('/', async (req, res, next) => {
  try {
    const body = assertAllowedKeys(req.body, ['name', 'description'], '体');
    const name = readString(body.name, { field: 'name', min: 1, max: 200 });
    const description = readOptionalString(body.description, {
      field: 'description',
      min: 1,
      max: 2000,
    });
    const requestKey = readHeader(req.get('idempotency-key'), {
      field: 'Idempotency-Key',
      min: 8,
      max: 128,
      pattern: IDEMPOTENCY_KEY_PATTERN,
    });

    const { project, replayed } = await db.createProject({
      name,
      description,
      requestKey,
    });

    // 写操作必须让列表缓存失效：递增命名空间版本号（旧键在 TTL 60s 内自然过期）。
    if (isCacheCandidate()) {
      try {
        await cache.bumpNamespaceVersion(LIST_NAMESPACE);
      } catch (err) {
        // Redis 故障不能让已成功写入 MySQL 的创建请求失败，但要留下明确日志。
        logger.warn('项目已写入数据库，但缓存版本递增失败；列表可能在 60s 内返回旧数据', {
          requestId: req.id,
          projectId: project.id,
          error: err,
        });
      }
    }

    if (replayed) res.set('Idempotent-Replayed', 'true');
    else res.location(`/api/v1/projects/${project.id}`);
    res.status(replayed ? 200 : 201).json({ project, replayed });
  } catch (err) {
    next(err);
  }
});

router.get('/:id', async (req, res, next) => {
  try {
    const id = parsePositiveId(req.params.id, 'id');
    const project = await db.getProject(id);
    if (!project) throw new NotFoundError('项目不存在');
    res.json({ project });
  } catch (err) {
    next(err);
  }
});

module.exports = router;
