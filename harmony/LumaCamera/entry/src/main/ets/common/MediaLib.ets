import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { image } from '@kit.ImageKit';
import { fileIo, fileUri } from '@kit.CoreFileKit';
import { dataSharePredicates } from '@kit.ArkData';
import { camera } from '@kit.CameraKit';
import { common } from '@kit.AbilityKit';
import { formatError, LumacraftError, withTimeout } from './SafeAsync';
import { Logger } from './Log';

/**
 * 系统媒体库（PhotoAccessHelper）访问封装。
 *
 * 保存策略（重要）：
 * 1. 首选「相机拍照保存」路径：MediaAssetChangeRequest + addResource + saveCameraPhoto + applyChanges。
 *    这是 Camera Kit 官方样例使用的路径，系统会把照片归属为相机拍摄，通常无需声明
 *    ohos.permission.WRITE_IMAGEVIDEO（普通应用也难以获得该受限权限）。
 * 2. 若设备/系统拒绝直接保存，则降级为：先写入应用沙箱缓存，再调用
 *    showAssetsCreationDialog 让用户确认保存，并把数据复制到返回的媒体 URI。
 *    该弹窗是系统授权流程，需要在 module.json5 的 abilities 中配置 label/icon（本项目已配置）。
 * 3. 任何一条路径失败都抛出可读错误，绝不静默吞掉；临时文件一定在 finally 中删除。
 *
 * 读取策略：拍照回调中的 `camera.Photo.main` 通过 getComponent(JPEG) 取出数据后，
 * 由调用方负责 release；相册缩略图查询需要 READ_IMAGEVIDEO 权限，权限被拒时返回 undefined。
 */
const TAG: string = 'MediaLib';

export class MediaLib {
  /** 从相机 Photo 中取出 JPEG 数据；调用方负责在完成后释放 photo.main。 */
  static async getPhotoJpeg(photo: camera.Photo, timeoutMs: number): Promise<ArrayBuffer> {
    if (photo === undefined || photo.main === undefined) {
      throw new LumacraftError('相机返回的照片为空');
    }
    const component: image.Component =
      await withTimeout(photo.main.getComponent(image.ComponentType.JPEG), timeoutMs, '读取照片数据');
    if (component === undefined || component.byteBuffer === undefined || component.byteBuffer.byteLength === 0) {
      throw new LumacraftError('相机返回的 JPEG 数据为空');
    }
    return component.byteBuffer;
  }

  /** 复制 ArrayBuffer，避免相机 Photo 释放后底层内存失效。 */
  static copyBuffer(source: ArrayBuffer): ArrayBuffer {
    const view = new Uint8Array(source);
    const copy = new Uint8Array(view.byteLength);
    copy.set(view);
    return copy.buffer;
  }

  /** 将 JPEG 解码为 PixelMap，并限制最长边，避免缩略图阶段占用过多内存。 */
  static async decodeJpeg(jpeg: ArrayBuffer, maxEdge: number): Promise<image.PixelMap> {
    if (jpeg === undefined || jpeg.byteLength === 0) {
      throw new LumacraftError('JPEG 数据为空');
    }
    const source: image.ImageSource | undefined = image.createImageSource(jpeg);
    if (source === undefined) {
      throw new LumacraftError('无法解析 JPEG 数据');
    }
    try {
      const info: image.ImageInfo = await withTimeout(source.getImageInfo(), 5000, '读取图片信息');
      const desired: image.Size = MediaLib.fitEdge(info.size.width, info.size.height, maxEdge);
      const options: image.DecodingOptions = {
        desiredSize: desired,
        desiredPixelFormat: image.PixelMapFormat.RGBA_8888,
        editable: true
      };
      const pixelMap: image.PixelMap | undefined =
        await withTimeout(source.createPixelMap(options), 8000, '解码照片');
      if (pixelMap === undefined) {
        throw new LumacraftError('解码照片失败');
      }
      return pixelMap;
    } finally {
      try {
        await source.release();
      } catch (error) {
        Logger.warn(TAG, `ImageSource 释放失败：${formatError(error as Object)}`);
      }
    }
  }

  /**
   * 查询相册最新一张图片并生成缩略图。
   * 需要 ohos.permission.READ_IMAGEVIDEO；未授权或查询失败时返回 undefined，不抛给 UI。
   */
  static async getLatestThumbnail(context: common.Context, size: image.Size): Promise<image.PixelMap | undefined> {
    const helper: photoAccessHelper.PhotoAccessHelper | null =
      photoAccessHelper.getPhotoAccessHelper(context);
    if (helper === null || helper === undefined) {
      Logger.warn(TAG, 'PhotoAccessHelper 不可用，跳过缩略图');
      return undefined;
    }
    let result: photoAccessHelper.FetchResult<photoAccessHelper.PhotoAsset> | undefined = undefined;
    try {
      const predicates = new dataSharePredicates.DataSharePredicates();
      predicates.orderByDesc(photoAccessHelper.PhotoKeys.DATE_ADDED);
      predicates.limit(1, 0);
      const options: photoAccessHelper.FetchOptions = {
        fetchColumns: [],
        predicates: predicates
      };
      result = await withTimeout(helper.getAssets(options), 5000, '查询相册');
      if (result === undefined || result.getCount() <= 0) {
        return undefined;
      }
      const asset: photoAccessHelper.PhotoAsset =
        await withTimeout(result.getFirstObject(), 5000, '读取相册资源');
      const thumbnail: image.PixelMap = await withTimeout(asset.getThumbnail(size), 5000, '生成相册缩略图');
      return thumbnail;
    } catch (error) {
      Logger.warn(TAG, `读取相册缩略图失败：${formatError(error as Object)}`);
      return undefined;
    } finally {
      if (result !== undefined) {
        try {
          result.close();
        } catch (error) {
        }
      }
      try {
        await helper.release();
      } catch (error) {
      }
    }
  }

  /**
   * 将 JPEG ArrayBuffer 保存为系统相册图片。
   * @returns 媒体库中的照片 URI
   */
  static async saveImageBuffer(context: common.Context, jpeg: ArrayBuffer, title: string): Promise<string> {
    if (jpeg === undefined || jpeg.byteLength === 0) {
      throw new LumacraftError('待保存的图片数据为空');
    }
    const safeTitle: string = MediaLib.sanitizeTitle(title);
    const helper: photoAccessHelper.PhotoAccessHelper | null =
      photoAccessHelper.getPhotoAccessHelper(context);
    if (helper === null || helper === undefined) {
      throw new LumacraftError('系统相册服务不可用');
    }
    try {
      // 路径一：相机拍照保存（多数设备可用，且不需要 WRITE_IMAGEVIDEO）
      try {
        const options: photoAccessHelper.CreateOptions = { title: safeTitle };
        const request: photoAccessHelper.MediaAssetChangeRequest =
          photoAccessHelper.MediaAssetChangeRequest.createAssetRequest(
            context, photoAccessHelper.PhotoType.IMAGE, 'jpg', options);
        request.addResource(photoAccessHelper.ResourceType.IMAGE_RESOURCE, jpeg);
        request.saveCameraPhoto();
        await withTimeout(helper.applyChanges(request), 10000, '保存照片到相册');
        const asset: photoAccessHelper.PhotoAsset | null = request.getAsset();
        if (asset !== null && asset !== undefined) {
          return asset.uri;
        }
        throw new LumacraftError('相册未返回照片信息');
      } catch (directError) {
        Logger.warn(TAG, `直接保存失败，降级为授权弹窗：${formatError(directError as Object)}`);
      }

      // 路径二：沙箱临时文件 + 系统授权弹窗
      const tempPath: string = MediaLib.buildTempPath(context);
      await MediaLib.writeFile(tempPath, jpeg);
      try {
        const config: photoAccessHelper.PhotoCreationConfig = {
          title: safeTitle,
          fileNameExtension: 'jpg',
          photoType: photoAccessHelper.PhotoType.IMAGE
        };
        const destUris: Array<string> =
          await helper.showAssetsCreationDialog([fileUri.getUriFromPath(tempPath)], [config]);
        if (destUris === undefined || destUris.length === 0) {
          throw new LumacraftError('用户取消了保存');
        }
        await MediaLib.copyFileToUri(tempPath, destUris[0]);
        return destUris[0];
      } finally {
        await MediaLib.deleteFileQuietly(tempPath);
      }
    } finally {
      try {
        await helper.release();
      } catch (error) {
      }
    }
  }

  /** 媒体库文件名只允许字母、数字、下划线与连字符，避免相册拒绝。 */
  static sanitizeTitle(title: string): string {
    let result: string = '';
    if (title !== undefined) {
      for (let i = 0; i < title.length; i++) {
        const ch: string = title.charAt(i);
        if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') ||
          ch === '_' || ch === '-') {
          result += ch;
        }
        if (result.length >= 200) {
          break;
        }
      }
    }
    if (result.length === 0) {
      result = `LumaCraft_${Date.now()}`;
    }
    return result;
  }

  private static fitEdge(width: number, height: number, maxEdge: number): image.Size {
    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) {
      throw new LumacraftError('图片尺寸非法');
    }
    if (width <= maxEdge && height <= maxEdge) {
      const same: image.Size = { width: Math.floor(width), height: Math.floor(height) };
      return same;
    }
    const scale: number = Math.min(maxEdge / width, maxEdge / height);
    const scaled: image.Size = {
      width: Math.max(1, Math.floor(width * scale)),
      height: Math.max(1, Math.floor(height * scale))
    };
    return scaled;
  }

  private static buildTempPath(context: common.Context): string {
    const suffix: number = Math.floor(Math.random() * 100000);
    return `${context.cacheDir}/lumacraft_${Date.now()}_${suffix}.jpg`;
  }

  private static async writeFile(path: string, data: ArrayBuffer): Promise<void> {
    const file = await fileIo.open(path, fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC);
    try {
      const written: number = await fileIo.write(file.fd, data);
      if (written !== data.byteLength) {
        throw new LumacraftError(`缓存文件写入不完整：${written}/${data.byteLength}`);
      }
    } finally {
      await fileIo.close(file);
    }
  }

  private static async copyFileToUri(sourcePath: string, destUri: string): Promise<void> {
    const source = await fileIo.open(sourcePath, fileIo.OpenMode.READ_ONLY);
    try {
      const dest = await fileIo.open(destUri, fileIo.OpenMode.WRITE_ONLY);
      try {
        await fileIo.copyFile(source.fd, dest.fd);
      } finally {
        await fileIo.close(dest);
      }
    } finally {
      await fileIo.close(source);
    }
  }

  private static async deleteFileQuietly(path: string): Promise<void> {
    try {
      await fileIo.unlink(path);
    } catch (error) {
      // 缓存清理失败不影响保存结果
    }
  }
}
