'use strict';

/**
 * 素材接口：
 * - POST /api/v1/assets/presign             申请上传地址（OBS 预签名；未配置 OBS 时开发环境走本地磁盘）
 * - PUT  /api/v1/assets/local-upload/:token 本地上传通道（仅开发环境，令牌带 HMAC 与过期时间）
 * - GET  /api/v1/assets?projectId=...       素材列表
 *
 * 说明：OBS 上传完成由客户端直接 PUT 到对象存储，当前未实现服务端回调/HEAD 校验，
 * 因此 OBS 模式的素材状态停留在 pending；TODO: 接入真实 OBS 后增加确认接口或 HEAD 校验。
 */

const express = require('express');
const config = require('../config');
const db = require('../db/mysql');
const storage = require('../storage/obs');
const logger = require('../utils/logger');
const {
  assertAllowedKeys,
  readString,
  readOptionalString,
  readInt,
  parsePositiveId,
} = require('../middleware/validate');
const { AppError, ValidationError, NotFoundError } = require('../utils/errors');

const router = express.Router();

const CONTENT_TYPE_PATTERN =
  /^[A-Za-z0-9][A-Za-z0-9!#$&^_.+*-]{0,63}\/[A-Za-z0-9][A-Za-z0-9!#$&^_.+*-]{0,63}(?:;\s*[A-Za-z0-9=._\- ]{1,64})?$/;

function readProjectId(value) {
  const text = typeof value === 'number' ? String(value) : value;
  if (
    typeof text !== 'string' ||
    !/^[1-9]\d{0,19}$/.test(text) ||
    BigInt(text) > 18446744073709551615n
  ) {
    throw new ValidationError('字段 projectId 必须是正整数');
  }
  return text;
}

router.post('/presign', async (req, res, next) => {
  try {
    const body = assertAllowedKeys(
      req.body,
      ['projectId', 'fileName', 'contentType', 'sizeBytes'],
      '体',
    );
    const projectId = readProjectId(body.projectId);
    const fileName = readString(body.fileName, { field: 'fileName', min: 1, max: 255 });
    if (/[\u0000-\u001f\u007f]/.test(fileName)) {
      throw new ValidationError('字段 fileName 不能包含控制字符');
    }

    let contentType;
    if (body.contentType !== undefined && body.contentType !== null && body.contentType !== '') {
      contentType = readOptionalString(body.contentType, {
        field: 'contentType',
        min: 3,
        max: 128,
      });
      if (!contentType || !CONTENT_TYPE_PATTERN.test(contentType)) {
        throw new ValidationError('字段 contentType 必须是合法的 MIME 类型');
      }
    }

    let sizeBytes;
    if (body.sizeBytes !== undefined && body.sizeBytes !== null) {
      sizeBytes = readInt(body.sizeBytes, {
        field: 'sizeBytes',
        min: 1,
        max: 10 * 1024 * 1024 * 1024,
      });
    }

    // 本地磁盘是开发降级路径，提前拒绝超过本地存储上限的请求，避免签发无效令牌。
    if (!config.obs.configured && sizeBytes && sizeBytes > config.storage.localMaxBytes) {
      throw new AppError(413, 'PAYLOAD_TOO_LARGE', '上传大小超过本地存储上限');
    }

    const project = await db.getProject(projectId);
    if (!project) throw new NotFoundError('项目不存在');

    const objectKey = storage.objectKeyFor(projectId, fileName);
    const { asset } = await db.createAsset({
      projectId,
      objectKey,
      fileName,
      contentType,
      sizeBytes,
    });

    // 若签发失败，素材记录会保持 pending；不会伪造上传地址，客户端可重试。
    const descriptor = await storage.createUpload({
      assetId: asset.id,
      projectId,
      objectKey,
      contentType,
      expiresSeconds: undefined,
    });

    res.status(201).json({
      asset,
      storage: { mode: descriptor.mode, objectKey: descriptor.objectKey },
      upload: descriptor.upload,
      note:
        descriptor.mode === 'local'
          ? '本地磁盘模式仅用于开发，生产环境必须配置 OBS'
          : undefined,
    });
  } catch (err) {
    next(err);
  }
});

function loadLocalUploadClaims(req, res, next) {
  try {
    // 在任何大体积请求体读取之前校验令牌，避免无效请求白白占用内存与带宽。
    req.localUploadClaims = storage.verifyLocalUploadToken(req.params.token);
    next();
  } catch (err) {
    // 请求体尚未读取，关闭连接避免 keep-alive 上残留未消费的数据。
    res.set('Connection', 'close');
    next(err);
  }
}

router.put(
  '/local-upload/:token',
  (req, res, next) => {
    // 全局 JSON 解析器已消费 JSON 流；本通道只接受二进制内容，提前给出明确错误。
    if (req.is('json')) {
      next(new AppError(415, 'UNSUPPORTED_MEDIA_TYPE', '本地上传不接受 JSON 请求体'));
      return;
    }
    next();
  },
  loadLocalUploadClaims,
  express.raw({ type: () => true, limit: config.storage.localMaxBytes }),
  async (req, res, next) => {
    try {
      const claims = req.localUploadClaims;
      if (!Buffer.isBuffer(req.body) || req.body.length === 0) {
        throw new ValidationError('上传内容为空');
      }

      const result = await storage.writeLocalObject(claims.objectKey, req.body);

      let metadataSynced = true;
      let warning;
      try {
        const updated = await db.markAssetUploaded(claims.assetId, result.sizeBytes);
        if (!updated) {
          // 例如内存降级模式下进程重启导致素材记录丢失，如实告知而不是假装同步成功。
          metadataSynced = false;
          warning = '文件已写入，但未找到对应素材记录（可能已被清理或服务重启）';
          logger.warn('本地上传后未找到素材记录', {
            requestId: req.id,
            assetId: claims.assetId,
          });
        }
      } catch (err) {
        // 文件已经落盘，元数据同步失败时如实告知，而不是让客户端误以为整体失败。
        metadataSynced = false;
        warning = '文件已写入，但素材元数据更新失败，请稍后重试';
        logger.warn('本地上传后更新素材元数据失败', {
          requestId: req.id,
          assetId: claims.assetId,
          error: err,
        });
      }

      res.json({
        assetId: claims.assetId,
        objectKey: claims.objectKey,
        sizeBytes: result.sizeBytes,
        status: 'uploaded',
        metadataSynced,
        warning,
      });
    } catch (err) {
      next(err);
    }
  },
);

router.get('/', async (req, res, next) => {
  try {
    const projectId = parsePositiveId(String(req.query.projectId || ''), 'projectId');
    const limit = readInt(req.query.limit, { field: 'limit', min: 1, max: 100, default: 20 });
    const offset = readInt(req.query.offset, {
      field: 'offset',
      min: 0,
      max: 1000000,
      default: 0,
    });

    const project = await db.getProject(projectId);
    if (!project) throw new NotFoundError('项目不存在');

    const { items, total } = await db.listAssets({ projectId, limit, offset });
    res.json({ items, total, limit, offset });
  } catch (err) {
    next(err);
  }
});

module.exports = router;
