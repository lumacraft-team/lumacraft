import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo, fileUri } from '@kit.CoreFileKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { withTimeout } from './Async';
import { Logger } from './Logger';
import { sanitizeUploadFilename } from './SyncProtocol';

/**
 * 电脑处理结果保存到系统相册（PhotoAccessHelper）。
 *
 * HarmonyOS 没有公开“直接写入指定相册目录”的 API：
 * - 优先使用 createAsset + 写入（需要 WRITE_IMAGEVIDEO；受限权限未开通时会被拒绝）；
 * - 被拒绝时回退系统“创建媒体资产”确认弹窗（showAssetsCreationDialog），
 *   由用户在系统相册 UI 中确认目标相册（可选择 LumaCraft）。
 *
 * 原图不会被删除或移动；结果以新资产保存。
 * 除处理结果图片外，电脑相册下载的常见视频（mp4/mov/m4v/webm）也走同一入口。
 */

export enum PcSaveStatus {
  OK = 0,
  NEED_DIALOG = 1,
  FAILED = 2
}

export class PcSaveAttempt {
  status: PcSaveStatus = PcSaveStatus.FAILED;
  reason: string = '';
  savedUri: string = '';
}

export class PcSaveItem {
  path: string = '';
  name: string = '';

  constructor(path: string = '', name: string = '') {
    this.path = path;
    this.name = name;
  }
}

export class PcBatchSaveOutcome {
  saved: number = 0;
  cancelled: boolean = false;
  failedItems: PcSaveItem[] = [];
}

const SAVE_DIALOG_TIMEOUT_MS: number = 180000;

export class PcGallerySaver {
  private readonly context: common.UIAbilityContext;
  private readonly helper: photoAccessHelper.PhotoAccessHelper;

  constructor(context: common.UIAbilityContext) {
    this.context = context;
    this.helper = photoAccessHelper.getPhotoAccessHelper(context);
  }

  /**
   * 尝试直接创建媒体资产并写入。权限不足时返回 NEED_DIALOG，由调用方统一弹一次
   * 批量确认对话框，避免每张图都打断用户。
   */
  async saveOne(sourcePath: string, displayName: string): Promise<PcSaveAttempt> {
    const attempt = new PcSaveAttempt();
    if (sourcePath.length === 0) {
      attempt.status = PcSaveStatus.FAILED;
      attempt.reason = '结果文件为空';
      return attempt;
    }
    const safeName = sanitizeUploadFilename(displayName);
    const extension = harmonyExtension(extensionOf(safeName));
    const isImage = isSupportedImageExtension(extension);
    const isVideo = isSupportedVideoExtension(extension);
    if (!isImage && !isVideo) {
      attempt.status = PcSaveStatus.FAILED;
      attempt.reason = '不支持的图片/视频格式';
      return attempt;
    }
    const title = baseNameOf(safeName);
    let assetUri = '';
    try {
      const options: photoAccessHelper.CreateOptions = { title: title };
      if (isImage) {
        assetUri = await this.helper.createAsset(photoAccessHelper.PhotoType.IMAGE,
          extension, options);
      } else {
        assetUri = await this.helper.createAsset(photoAccessHelper.PhotoType.VIDEO,
          extension, options);
      }
      await copyFileToUri(sourcePath, assetUri);
      attempt.status = PcSaveStatus.OK;
      attempt.savedUri = assetUri;
      Logger.info('电脑处理结果已保存到系统相册');
      return attempt;
    } catch (err) {
      if (assetUri.length > 0) {
        await this.deleteAssetQuietly(assetUri);
      }
      if (isPermissionDenied(err as BusinessError)) {
        attempt.status = PcSaveStatus.NEED_DIALOG;
        attempt.reason = '需要系统确认保存到相册';
        return attempt;
      }
      attempt.status = PcSaveStatus.FAILED;
      attempt.reason = saveReason(err as Error);
      return attempt;
    }
  }

  /**
   * 批量保存：一次系统“创建媒体资产”确认，把多个沙箱文件复制到用户确认的媒体 URI。
   * 用户取消时 cancelled=true；部分成功时 failedItems 返回未保存项。
   */
  async saveBatch(items: PcSaveItem[]): Promise<PcBatchSaveOutcome> {
    const outcome = new PcBatchSaveOutcome();
    if (items.length === 0) {
      return outcome;
    }
    if (items.length > 50) {
      for (let i = 0; i < items.length; i++) {
        outcome.failedItems.push(items[i]);
      }
      return outcome;
    }
    const uris: string[] = [];
    const configs: photoAccessHelper.PhotoCreationConfig[] = [];
    const validItems: PcSaveItem[] = [];
    for (let i = 0; i < items.length; i++) {
      const item = items[i];
      const safeName = sanitizeUploadFilename(item.name);
      const extension = harmonyExtension(extensionOf(safeName));
      const isImage = isSupportedImageExtension(extension);
      const isVideo = isSupportedVideoExtension(extension);
      if ((!isImage && !isVideo) || item.path.length === 0) {
        outcome.failedItems.push(item);
        continue;
      }
      uris.push(fileUri.getUriFromPath(item.path));
      const config: photoAccessHelper.PhotoCreationConfig = {
        title: baseNameOf(safeName),
        fileNameExtension: extension,
        photoType: isImage ? photoAccessHelper.PhotoType.IMAGE
          : photoAccessHelper.PhotoType.VIDEO
      };
      configs.push(config);
      validItems.push(item);
    }
    if (uris.length === 0) {
      return outcome;
    }
    let destUris: string[] = [];
    try {
      destUris = await withTimeout(
        this.helper.showAssetsCreationDialog(uris, configs),
        SAVE_DIALOG_TIMEOUT_MS,
        '保存确认等待超时'
      );
    } catch (err) {
      const message = (err as Error).message;
      if (message !== undefined && message.indexOf('取消') >= 0) {
        outcome.cancelled = true;
        for (let i = 0; i < validItems.length; i++) {
          outcome.failedItems.push(validItems[i]);
        }
        return outcome;
      }
      throw err as Error;
    }
    if (destUris === undefined || destUris === null || destUris.length === 0) {
      outcome.cancelled = true;
      for (let i = 0; i < validItems.length; i++) {
        outcome.failedItems.push(validItems[i]);
      }
      return outcome;
    }
    for (let i = 0; i < validItems.length; i++) {
      const destUri = i < destUris.length ? destUris[i] : '';
      if (destUri === undefined || destUri === null || destUri.length === 0) {
        outcome.failedItems.push(validItems[i]);
        continue;
      }
      try {
        await copyFileToUri(validItems[i].path, destUri);
        outcome.saved++;
      } catch (err) {
        outcome.failedItems.push(validItems[i]);
      }
    }
    return outcome;
  }

  private async deleteAssetQuietly(uri: string): Promise<void> {
    try {
      await photoAccessHelper.MediaAssetChangeRequest.deleteAssets(
        this.context, [uri]);
    } catch (err) {
      // 清理占位资产失败不覆盖原始错误
    }
  }
}

async function copyFileToUri(sourcePath: string, destUri: string): Promise<void> {
  const source = await fileIo.open(sourcePath, fileIo.OpenMode.READ_ONLY);
  try {
    const dest = await fileIo.open(destUri, fileIo.OpenMode.WRITE_ONLY);
    try {
      await fileIo.copyFile(source.fd, dest.fd);
    } finally {
      try {
        await fileIo.close(dest);
      } catch (err) {
        // 目标句柄可能已失效
      }
    }
  } finally {
    try {
      await fileIo.close(source);
    } catch (err) {
      // 源句柄可能已失效
    }
  }
}

function extensionOf(name: string): string {
  const dot = name.lastIndexOf('.');
  if (dot < 0 || dot >= name.length - 1) {
    return '';
  }
  return name.substring(dot + 1).toLowerCase();
}

function baseNameOf(name: string): string {
  const dot = name.lastIndexOf('.');
  const base = dot > 0 ? name.substring(0, dot) : name;
  return base.length > 0 ? base : 'LumaCraft_pc';
}

/** PhotoAccessHelper 常见扩展名为 jpg/png/webp；jpeg 归一为 jpg。 */
function harmonyExtension(extension: string): string {
  return extension === 'jpeg' ? 'jpg' : extension;
}

function isSupportedImageExtension(extension: string): boolean {
  return extension === 'png' || extension === 'jpg' || extension === 'jpeg' ||
    extension === 'webp' || extension === 'heic' || extension === 'heif' ||
    extension === 'gif' || extension === 'bmp';
}

/** 系统相册可直接写入的视频扩展名；mkv/avi 等由电脑端 Thumb/相册返回时会提示不支持。 */
function isSupportedVideoExtension(extension: string): boolean {
  return extension === 'mp4' || extension === 'mov' || extension === 'm4v' ||
    extension === 'webm';
}

function isPermissionDenied(err: BusinessError): boolean {
  if (err === undefined || err === null) {
    return false;
  }
  return err.code === 13900012 || err.code === 201;
}

function saveReason(err: Error): string {
  const be = err as BusinessError;
  if (be !== undefined && be !== null && typeof be.message === 'string' &&
    be.message.length > 0) {
    if (typeof be.code === 'number' && be.code > 0) {
      return `保存到相册失败：${be.message}（错误码 ${be.code}）`;
    }
    return `保存到相册失败：${be.message}`;
  }
  return '保存到相册失败';
}
