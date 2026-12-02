'use strict';

/**
 * 内存存储降级实现（仅限本地开发）。
 *
 * 使用场景：未安装 MySQL 或临时断网时，配合 ALLOW_MEMORY_FALLBACK=true 让接口可联调。
 * 限制（必须明确）：
 * - 进程重启后数据全部丢失；
 * - 单进程内有效，多实例之间不共享；
 * - 有容量上限，超限返回 503，防止无界内存增长导致 OOM。
 */

const { ServiceUnavailableError } = require('../utils/errors');

const DEFAULT_MAX_PROJECTS = 10000;
const DEFAULT_MAX_ASSETS = 50000;

function nowIso() {
  return new Date().toISOString();
}

function copyProject(project) {
  return project ? { ...project } : null;
}

function copyAsset(asset) {
  return asset ? { ...asset } : null;
}

/**
 * @param {{ maxProjects?: number, maxAssets?: number }} [options]
 */
function createMemoryStore(options = {}) {
  const maxProjects = options.maxProjects || DEFAULT_MAX_PROJECTS;
  const maxAssets = options.maxAssets || DEFAULT_MAX_ASSETS;

  const projects = new Map();
  const assets = new Map();
  const projectIdByRequestKey = new Map();
  const assetIdByObjectKey = new Map();
  let projectSeq = 0;
  let assetSeq = 0;

  return {
    kind: 'memory',

    async listProjects({ limit, offset }) {
      const sorted = [...projects.values()].sort((a, b) => {
        const diff = BigInt(b.id) - BigInt(a.id);
        return diff > 0n ? 1 : diff < 0n ? -1 : 0;
      });
      return {
        items: sorted.slice(offset, offset + limit).map(copyProject),
        total: sorted.length,
      };
    },

    async createProject({ name, description, requestKey }) {
      if (requestKey) {
        const existingId = projectIdByRequestKey.get(requestKey);
        if (existingId !== undefined && projects.has(existingId)) {
          return { project: copyProject(projects.get(existingId)), replayed: true };
        }
      }
      if (projects.size >= maxProjects) {
        throw new ServiceUnavailableError(
          '内存降级模式项目数已达上限，请配置 MySQL 后重试',
          'MEMORY_LIMIT_REACHED',
        );
      }
      projectSeq += 1;
      const id = String(projectSeq);
      const timestamp = nowIso();
      const row = {
        id,
        userId: null,
        name,
        description: description === undefined ? null : description,
        status: 'active',
        createdAt: timestamp,
        updatedAt: timestamp,
      };
      projects.set(id, row);
      if (requestKey) projectIdByRequestKey.set(requestKey, id);
      return { project: copyProject(row), replayed: false };
    },

    async getProject(id) {
      return copyProject(projects.get(String(id)) || null);
    },

    async createAsset({ projectId, objectKey, fileName, contentType, sizeBytes }) {
      const existingId = assetIdByObjectKey.get(objectKey);
      if (existingId !== undefined && assets.has(existingId)) {
        return { asset: copyAsset(assets.get(existingId)), replayed: true };
      }
      if (assets.size >= maxAssets) {
        throw new ServiceUnavailableError(
          '内存降级模式素材数已达上限，请配置 MySQL 后重试',
          'MEMORY_LIMIT_REACHED',
        );
      }
      assetSeq += 1;
      const id = String(assetSeq);
      const timestamp = nowIso();
      const row = {
        id,
        projectId: String(projectId),
        objectKey,
        fileName,
        contentType: contentType === undefined ? null : contentType,
        sizeBytes: sizeBytes === undefined || sizeBytes === null ? null : String(sizeBytes),
        status: 'pending',
        createdAt: timestamp,
        updatedAt: timestamp,
      };
      assets.set(id, row);
      assetIdByObjectKey.set(objectKey, id);
      return { asset: copyAsset(row), replayed: false };
    },

    async markAssetUploaded(assetId, sizeBytes) {
      const id = String(assetId);
      const asset = assets.get(id);
      if (!asset) return null;
      asset.status = 'uploaded';
      if (sizeBytes !== undefined && sizeBytes !== null) asset.sizeBytes = String(sizeBytes);
      asset.updatedAt = nowIso();
      return copyAsset(asset);
    },

    async listAssets({ projectId, limit, offset }) {
      const filtered = [...assets.values()]
        .filter((asset) => asset.projectId === String(projectId))
        .sort((a, b) => {
          const diff = BigInt(b.id) - BigInt(a.id);
          return diff > 0n ? 1 : diff < 0n ? -1 : 0;
        });
      return {
        items: filtered.slice(offset, offset + limit).map(copyAsset),
        total: filtered.length,
      };
    },

    async close() {
      // 内存实现无需释放资源；保留接口与其他后端一致。
    },

    getUsage() {
      return {
        projects: projects.size,
        assets: assets.size,
        projectLimit: maxProjects,
        assetLimit: maxAssets,
      };
    },
  };
}

module.exports = { createMemoryStore };
