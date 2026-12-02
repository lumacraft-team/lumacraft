import { abilityAccessCtrl, common, Permissions } from '@kit.AbilityKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { dataSharePredicates } from '@kit.ArkData';
import { fileIo, fileUri } from '@kit.CoreFileKit';
import { image } from '@kit.ImageKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { CancelToken, delay, describeError } from './Async';
import { Logger } from './Logger';
import {
  AlbumEntry,
  AlbumKind,
  DeleteResult,
  MediaEntry,
  MediaFilter,
  MediaFilterKind
} from './Types';

/** 查询/删除的看门狗时间；删除包含系统确认弹窗，给足用户操作时间。 */
const QUERY_TIMEOUT_MS: number = 15000;
const DECODE_TIMEOUT_MS: number = 20000;
const EXIF_TIMEOUT_MS: number = 6000;
const DELETE_TIMEOUT_MS: number = 120000;
const MAX_PAGE_SIZE: number = 500;
const MAX_DELETE_BATCH: number = 300;
const MAX_URI_LENGTH: number = 4096;

/** 权限错误码：13900012 媒体库权限不足；201 通用权限拒绝。 */
export function isPermissionDenied(err: BusinessError): boolean {
  return err.code === 13900012 || err.code === 201;
}

/**
 * PhotoAccessHelper 封装。
 *
 * 设计要点：
 * - 所有查询分页（limit/offset），避免一次性把整个图库读入内存；
 * - 所有解码按 desiredSize 采样，杜绝原图直出导致 OOM；
 * - 查询/解码/删除有看门狗超时；删除额外依赖系统确认弹窗；
 * - URI 直接交 fileIo.open，不转沙箱路径（architecture 5 约束）。
 */
export class MediaLib {
  private readonly context: common.UIAbilityContext;
  private readonly helper: photoAccessHelper.PhotoAccessHelper;
  private disposed: boolean = false;

  private static readonly FETCH_COLUMNS: string[] = [
    photoAccessHelper.PhotoKeys.URI,
    photoAccessHelper.PhotoKeys.DISPLAY_NAME,
    photoAccessHelper.PhotoKeys.PHOTO_TYPE,
    photoAccessHelper.PhotoKeys.SIZE,
    photoAccessHelper.PhotoKeys.DATE_ADDED,
    photoAccessHelper.PhotoKeys.DATE_MODIFIED,
    photoAccessHelper.PhotoKeys.DURATION,
    photoAccessHelper.PhotoKeys.WIDTH,
    photoAccessHelper.PhotoKeys.HEIGHT,
    // HarmonyOS 的 FAVORITE 枚举值为 'is_favorite'
    photoAccessHelper.PhotoKeys.FAVORITE
  ];

  constructor(context: common.UIAbilityContext) {
    this.context = context;
    this.helper = photoAccessHelper.getPhotoAccessHelper(context);
  }

  /**
   * 释放 PhotoAccessHelper 系统代理（页面销毁时调用，幂等）。
   * 已取消但尚未结束的系统查询可能因此失败，调用方均已捕获或忽略结果。
   */
  dispose(): void {
    if (this.disposed) {
      return;
    }
    this.disposed = true;
    try {
      // Promise.resolve 兼容 release 返回 void 或 Promise<void> 的 API 版本差异
      Promise.resolve(this.helper.release()).catch((releaseErr: BusinessError) => {
        // 释放失败不抛出
      });
    } catch (err) {
      // release 可能同步抛错
    }
  }

  // ---------------- 权限 ----------------

  /**
   * 请求读取媒体权限。已授权时系统不会重复弹窗；
   * 被拒绝（包括“禁止后不再询问”）时返回 false，由引导页提示用户去系统设置手动开启。
   */
  async requestReadPermission(): Promise<boolean> {
    try {
      const atManager = abilityAccessCtrl.createAtManager();
      const permission: Permissions = 'ohos.permission.READ_IMAGEVIDEO';
      const result = await atManager.requestPermissionsFromUser(this.context, [permission]);
      if (!result || !result.authResults || result.authResults.length === 0) {
        return false;
      }
      const granted = result.authResults[0] === 0;
      Logger.info(`READ_IMAGEVIDEO 授权结果: ${granted ? 'granted' : 'denied'}`);
      return granted;
    } catch (err) {
      const e = err as BusinessError;
      Logger.error(`请求媒体权限失败: ${describeError(e)}`);
      return false;
    }
  }

  /**
   * 删除媒体时按需申请写入权限。
   * WRITE_IMAGEVIDEO 属于受限/用户授权权限；若签名 ACL 未开通，requestPermissionsFromUser
   * 可能直接失败，删除会返回可读错误而不会崩溃。
   */
  async requestWritePermission(): Promise<boolean> {
    try {
      const atManager = abilityAccessCtrl.createAtManager();
      const permission: Permissions = 'ohos.permission.WRITE_IMAGEVIDEO';
      const result = await atManager.requestPermissionsFromUser(this.context, [permission]);
      if (!result || !result.authResults || result.authResults.length === 0) {
        return false;
      }
      const granted = result.authResults[0] === 0;
      Logger.info(`WRITE_IMAGEVIDEO 授权结果: ${granted ? 'granted' : 'denied'}`);
      return granted;
    } catch (err) {
      const e = err as BusinessError;
      Logger.error(`请求写入权限失败: ${describeError(e)}`);
      return false;
    }
  }

  // ---------------- 查询 ----------------

  /** 分页查询媒体；offset 从 0 开始。失败抛错，由页面展示重试入口。 */
  async queryPhotos(offset: number, limit: number, filter?: MediaFilter): Promise<MediaEntry[]> {
    const safeOffset = Math.max(0, Math.floor(Number.isFinite(offset) ? offset : 0));
    const safeLimit = Math.min(MAX_PAGE_SIZE, Math.max(1, Math.floor(Number.isFinite(limit) ? limit : 100)));
    const effectiveFilter: MediaFilter = filter ?? { kind: MediaFilterKind.ALL };
    if (effectiveFilter.kind === MediaFilterKind.ALBUM) {
      return this.queryAlbumAssets(effectiveFilter, safeOffset, safeLimit);
    }
    const predicates = this.buildPredicates(effectiveFilter, safeLimit, safeOffset);
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: MediaLib.FETCH_COLUMNS,
      predicates: predicates
    };
    const result = await this.getAssetsWithRetry(options);
    try {
      const count = result.getCount();
      const take = Math.min(count, safeLimit);
      const entries: MediaEntry[] = [];
      for (let i = 0; i < take; i++) {
        try {
          const asset = await result.getObjectByPosition(i);
          entries.push(MediaLib.toEntry(asset));
        } catch (err) {
          const e = err as BusinessError;
          Logger.warn(`读取第 ${i} 个媒体对象失败: ${describeError(e)}`);
        }
      }
      return entries;
    } finally {
      MediaLib.closeQuietly(result);
    }
  }

  /** 统计数量，不读取对象主体，用于相册角标与扫描进度估算。 */
  async countMedia(filter?: MediaFilter): Promise<number> {
    const effectiveFilter: MediaFilter = filter ?? { kind: MediaFilterKind.ALL };
    if (effectiveFilter.kind === MediaFilterKind.ALBUM) {
      const album = await this.findAlbum(effectiveFilter);
      return album !== undefined && Number.isFinite(album.count) && album.count > 0
        ? Math.floor(album.count) : 0;
    }
    const predicates = this.buildPredicates(effectiveFilter, 0, 0);
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: [photoAccessHelper.PhotoKeys.URI],
      predicates: predicates
    };
    const result = await this.getAssetsWithRetry(options);
    try {
      return result.getCount();
    } finally {
      MediaLib.closeQuietly(result);
    }
  }

  /**
   * 按指定字段倒序查询图片页，用于增量扫描：
   * HarmonyOS 的 DataSharePredicates 不支持大于/小于日期谓词，只能按时间倒序分页后
   * 在调用方按水位截断。
   */
  async queryImagesByOrder(offset: number, limit: number, orderField: string): Promise<MediaEntry[]> {
    const safeOffset = Math.max(0, Math.floor(Number.isFinite(offset) ? offset : 0));
    const safeLimit = Math.min(MAX_PAGE_SIZE, Math.max(1, Math.floor(Number.isFinite(limit) ? limit : 100)));
    const safeOrder = orderField === photoAccessHelper.PhotoKeys.DATE_MODIFIED
      ? photoAccessHelper.PhotoKeys.DATE_MODIFIED
      : photoAccessHelper.PhotoKeys.DATE_ADDED;
    const predicates = new dataSharePredicates.DataSharePredicates();
    predicates.equalTo(photoAccessHelper.PhotoKeys.PHOTO_TYPE, photoAccessHelper.PhotoType.IMAGE);
    predicates.orderByDesc(safeOrder);
    predicates.limit(safeLimit, safeOffset);
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: MediaLib.FETCH_COLUMNS,
      predicates: predicates
    };
    const result = await this.getAssetsWithRetry(options);
    try {
      const count = result.getCount();
      const take = Math.min(count, safeLimit);
      const entries: MediaEntry[] = [];
      for (let i = 0; i < take; i++) {
        try {
          const asset = await result.getObjectByPosition(i);
          entries.push(MediaLib.toEntry(asset));
        } catch (err) {
          Logger.warn(`读取增量媒体对象失败: ${describeError(err as Error)}`);
        }
      }
      return entries;
    } finally {
      MediaLib.closeQuietly(result);
    }
  }

  /**
   * 校验一批 URI 是否仍存在；使用 DataSharePredicates.in 分块查询。
   * 谓词不支持/权限异常时抛错，调用方应保留原人物归属而不是误删。
   */
  async queryExistingUris(uris: string[]): Promise<Set<string>> {
    const existing: Set<string> = new Set<string>();
    const valid: string[] = [];
    const seen: Set<string> = new Set<string>();
    for (let i = 0; i < uris.length && valid.length < 20000; i++) {
      const uri = uris[i];
      if (typeof uri === 'string' && uri.length > 0 && uri.length <= MAX_URI_LENGTH &&
        !seen.has(uri)) {
        seen.add(uri);
        valid.push(uri);
      }
    }
    const chunkSize = 300;
    for (let start = 0; start < valid.length; start += chunkSize) {
      const end = Math.min(valid.length, start + chunkSize);
      const chunk = valid.slice(start, end);
      const predicates = new dataSharePredicates.DataSharePredicates();
      predicates.in(photoAccessHelper.PhotoKeys.URI, chunk);
      predicates.limit(chunk.length, 0);
      const options: photoAccessHelper.FetchOptions = {
        fetchColumns: [photoAccessHelper.PhotoKeys.URI],
        predicates: predicates
      };
      const result = await this.getAssetsWithRetry(options);
      try {
        const count = result.getCount();
        for (let i = 0; i < count; i++) {
          try {
            const asset = await result.getObjectByPosition(i);
            const uri = asset.uri;
            if (typeof uri === 'string' && uri.length > 0) {
              existing.add(uri);
            }
          } catch (err) {
            // 单条读取失败不影响其他 URI
          }
        }
      } finally {
        MediaLib.closeQuietly(result);
      }
    }
    return existing;
  }

  /** 按 URI 查单条元数据；媒体库不支持 URI 谓词时返回 undefined（调用方使用兜底数据）。 */
  async queryEntryByUri(uri: string): Promise<MediaEntry | undefined> {
    if (!uri || uri.length > MAX_URI_LENGTH) {
      return undefined;
    }
    try {
      const predicates = new dataSharePredicates.DataSharePredicates();
      predicates.equalTo(photoAccessHelper.PhotoKeys.URI, uri);
      predicates.limit(1, 0);
      const options: photoAccessHelper.FetchOptions = {
        fetchColumns: MediaLib.FETCH_COLUMNS,
        predicates: predicates
      };
      const result = await this.getAssetsWithRetry(options);
      try {
        if (result.getCount() <= 0) {
          return undefined;
        }
        const asset = await result.getFirstObject();
        return MediaLib.toEntry(asset);
      } finally {
        MediaLib.closeQuietly(result);
      }
    } catch (err) {
      const e = err as BusinessError;
      Logger.warn(`按 URI 查询媒体失败: ${describeError(e)}`);
      return undefined;
    }
  }

  /** 取某个筛选条件下的首张封面；失败返回空串。 */
  async queryFirstCover(filter?: MediaFilter): Promise<string> {
    try {
      const page = await this.queryPhotos(0, 1, filter);
      return page.length > 0 ? page[0].uri : '';
    } catch (err) {
      return '';
    }
  }

  /**
   * 通过 PhotoAccessHelper.getAlbums 加载用户相册 + 系统相册。
   *
   * HarmonyOS Stage 模型的 PhotoKeys 不暴露 bucket_id/relative_path，
   * 因此不能像 Android MediaStore 那样按目录聚合；getAlbums 是官方支持的相册入口：
   * - USER + USER_GENERIC：用户自建相册；
   * - SYSTEM + ANY：收藏/视频/全部照片等系统相册。
   * 每个 Album 的 albumUri/albumType/albumSubtype 会被保存，供相册详情查询。
   */
  async loadAlbums(token: CancelToken): Promise<AlbumEntry[]> {
    const albums: AlbumEntry[] = [];
    const seenUris: Set<string> = new Set<string>();
    try {
      const userAlbums = await this.fetchAlbums(
        photoAccessHelper.AlbumType.USER,
        photoAccessHelper.AlbumSubtype.USER_GENERIC,
        token
      );
      for (let i = 0; i < userAlbums.length; i++) {
        const uri = userAlbums[i].albumUri ?? '';
        if (uri.length > 0 && !seenUris.has(uri)) {
          seenUris.add(uri);
          albums.push(userAlbums[i]);
        }
      }
    } catch (err) {
      if (token.isCancelled()) {
        throw err as Error;
      }
      const be = err as BusinessError;
      if (isPermissionDenied(be)) {
        throw err as Error;
      }
      Logger.warn(`加载用户相册失败，继续系统相册: ${describeError(err as Error)}`);
    }
    token.throwIfCancelled();
    try {
      const systemAlbums = await this.fetchAlbums(
        photoAccessHelper.AlbumType.SYSTEM,
        photoAccessHelper.AlbumSubtype.ANY,
        token
      );
      for (let i = 0; i < systemAlbums.length; i++) {
        const uri = systemAlbums[i].albumUri ?? '';
        if (uri.length > 0 && !seenUris.has(uri)) {
          seenUris.add(uri);
          albums.push(systemAlbums[i]);
        }
      }
    } catch (err) {
      if (token.isCancelled()) {
        throw err as Error;
      }
      const be = err as BusinessError;
      if (isPermissionDenied(be)) {
        throw err as Error;
      }
      Logger.warn(`加载系统相册失败: ${describeError(err as Error)}`);
    }
    albums.sort((a: AlbumEntry, b: AlbumEntry): number => b.count - a.count);
    return albums;
  }

  private async fetchAlbums(type: photoAccessHelper.AlbumType,
    subtype: photoAccessHelper.AlbumSubtype,
    token: CancelToken): Promise<AlbumEntry[]> {
    const predicates = new dataSharePredicates.DataSharePredicates();
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: [],
      predicates: predicates
    };
    const result = await this.awaitWithTimeout(
      this.helper.getAlbums(type, subtype, options),
      QUERY_TIMEOUT_MS,
      '查询相册超时'
    );
    const albums: AlbumEntry[] = [];
    try {
      const count = result.getCount();
      for (let i = 0; i < count; i++) {
        token.throwIfCancelled();
        try {
          const album = await result.getObjectByPosition(i);
          if (album === undefined || album === null || !album.albumUri) {
            continue;
          }
          if (!Number.isFinite(album.albumType) || !Number.isFinite(album.albumSubtype)) {
            continue;
          }
          const albumCount = Number.isFinite(album.count) && album.count > 0
            ? Math.floor(album.count) : 0;
          if (albumCount <= 0) {
            continue;
          }
          const entry: AlbumEntry = {
            id: `album_${type}_${subtype}_${i}`,
            name: MediaLib.albumDisplayName(album),
            kind: AlbumKind.ALBUM,
            coverUri: album.coverUri !== undefined && album.coverUri !== null ? album.coverUri : '',
            count: albumCount,
            albumUri: album.albumUri,
            albumType: album.albumType,
            albumSubtype: album.albumSubtype
          };
          albums.push(entry);
        } catch (err) {
          Logger.warn(`读取相册对象失败: ${describeError(err as Error)}`);
        }
      }
    } finally {
      MediaLib.closeAlbumResult(result);
    }
    return albums;
  }

  private static albumDisplayName(album: photoAccessHelper.Album): string {
    if (album.albumSubtype === photoAccessHelper.AlbumSubtype.FAVORITE) {
      return '收藏';
    }
    if (album.albumSubtype === photoAccessHelper.AlbumSubtype.VIDEO) {
      return '视频';
    }
    if (album.albumSubtype === photoAccessHelper.AlbumSubtype.IMAGE) {
      return '全部照片';
    }
    return album.albumName && album.albumName.length > 0 ? album.albumName : '相册';
  }

  /** 在用户/系统相册列表中按 albumUri 找到目标相册（统一用 USER_GENERIC / ANY 枚举）。 */
  private async findAlbum(filter: MediaFilter): Promise<photoAccessHelper.Album | undefined> {
    const typeValue = filter.albumType;
    if (typeValue === undefined || !Number.isFinite(typeValue) ||
      filter.albumUri === undefined || filter.albumUri.length === 0 ||
      filter.albumUri.length > MAX_URI_LENGTH) {
      return undefined;
    }
    let type: photoAccessHelper.AlbumType = photoAccessHelper.AlbumType.USER;
    if (typeValue === photoAccessHelper.AlbumType.SYSTEM) {
      type = photoAccessHelper.AlbumType.SYSTEM;
    } else if (typeValue !== photoAccessHelper.AlbumType.USER) {
      return undefined;
    }
    // 系统相册统一按 ANY 查询后按 albumUri 匹配，避免依赖设备差异较大的具体子类型
    const subtype: photoAccessHelper.AlbumSubtype = type === photoAccessHelper.AlbumType.SYSTEM
      ? photoAccessHelper.AlbumSubtype.ANY
      : photoAccessHelper.AlbumSubtype.USER_GENERIC;
    const predicates = new dataSharePredicates.DataSharePredicates();
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: [],
      predicates: predicates
    };
    const result = await this.awaitWithTimeout(
      this.helper.getAlbums(type, subtype, options),
      QUERY_TIMEOUT_MS,
      '查询相册超时'
    );
    try {
      const count = result.getCount();
      for (let i = 0; i < count; i++) {
        try {
          const album = await result.getObjectByPosition(i);
          if (album !== undefined && album !== null && album.albumUri === filter.albumUri) {
            return album;
          }
        } catch (err) {
          // 单个相册读取失败继续
        }
      }
      return undefined;
    } finally {
      MediaLib.closeAlbumResult(result);
    }
  }

  /** 查询某个相册内的媒体（分页）。 */
  private async queryAlbumAssets(filter: MediaFilter, offset: number, limit: number): Promise<MediaEntry[]> {
    const album = await this.findAlbum(filter);
    if (album === undefined) {
      throw new Error('目标相册不存在或已被删除');
    }
    const predicates = new dataSharePredicates.DataSharePredicates();
    predicates.orderByDesc(photoAccessHelper.PhotoKeys.DATE_ADDED);
    predicates.limit(limit, offset);
    const options: photoAccessHelper.FetchOptions = {
      fetchColumns: MediaLib.FETCH_COLUMNS,
      predicates: predicates
    };
    const result = await this.awaitWithTimeout(
      album.getAssets(options),
      QUERY_TIMEOUT_MS,
      '查询相册媒体超时'
    );
    try {
      const count = result.getCount();
      const take = Math.min(count, limit);
      const entries: MediaEntry[] = [];
      for (let i = 0; i < take; i++) {
        try {
          const asset = await result.getObjectByPosition(i);
          entries.push(MediaLib.toEntry(asset));
        } catch (err) {
          Logger.warn(`读取相册媒体失败: ${describeError(err as Error)}`);
        }
      }
      return entries;
    } finally {
      MediaLib.closeQuietly(result);
    }
  }

  private static closeAlbumResult(result: photoAccessHelper.FetchResult<photoAccessHelper.Album>): void {
    try {
      result.close();
    } catch (err) {
      // 已关闭
    }
  }

  // ---------------- 解码与保存 ----------------

  /**
   * 采样解码为 PixelMap。
   * 通过 DecodingOptions.desiredSize 让解码器直接输出缩小后的图，
   * 而不是先解全图再缩放，这是防 OOM 的关键。
   */
  async loadSampledPixelMap(uri: string, maxDimension: number): Promise<image.PixelMap> {
    if (!uri || uri.length === 0 || uri.length > MAX_URI_LENGTH) {
      throw new Error('图片 URI 非法');
    }
    if (!Number.isFinite(maxDimension)) {
      throw new Error('图片采样尺寸非法');
    }
    const maxDim = Math.floor(maxDimension);
    if (maxDim < 32 || maxDim > 4096) {
      throw new Error(`图片采样尺寸需在 32..4096 之间，实际为 ${maxDim}`);
    }

    // 异步打开/关闭，避免在 UI 线程执行同步文件系统调用（规范 12.4）。
    const file = await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
    try {
      const source = image.createImageSource(file.fd);
      try {
        const info = await this.awaitWithTimeout(source.getImageInfo(), DECODE_TIMEOUT_MS, '读取图片信息超时');
        const sourceWidth = info.size.width;
        const sourceHeight = info.size.height;
        if (!Number.isFinite(sourceWidth) || !Number.isFinite(sourceHeight) ||
          sourceWidth <= 0 || sourceHeight <= 0) {
          throw new Error('图片尺寸无效');
        }
        const scale = Math.min(1, maxDim / Math.max(sourceWidth, sourceHeight));
        const targetWidth = Math.max(1, Math.round(sourceWidth * scale));
        const targetHeight = Math.max(1, Math.round(sourceHeight * scale));
        const options: image.DecodingOptions = {
          desiredPixelFormat: image.PixelMapFormat.RGBA_8888,
          desiredSize: { width: targetWidth, height: targetHeight }
        };
        return await this.awaitWithTimeout(
          source.createPixelMap(options),
          DECODE_TIMEOUT_MS,
          '图片解码超时'
        );
      } finally {
        try {
          source.release().catch((releaseErr: BusinessError) => {
            // 释放失败不影响已创建的 PixelMap
          });
        } catch (err) {
          // 释放失败不影响已创建的 PixelMap
        }
      }
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 文件描述符可能已被系统关闭
      }
    }
  }

  /**
   * 读取图片 EXIF，判断是否包含相机拍摄特征（Make/Model/曝光/ISO/光圈/焦距）。
   *
   * 仅用于截图兜底判定：文件名未命中且宽高比接近屏幕时，才需要确认“没有相机元数据”。
   * 读取失败、格式不支持或超时都返回 true（保守地按相机照片处理），
   * 避免把 EXIF 被剥离的普通照片误判为截图；与 Android MediaClassifier 的保守策略一致。
   */
  async hasCameraExif(uri: string): Promise<boolean> {
    if (!uri || uri.length === 0 || uri.length > MAX_URI_LENGTH) {
      return true;
    }
    try {
      return await this.awaitWithTimeout(
        this.readCameraExif(uri),
        EXIF_TIMEOUT_MS,
        '读取 EXIF 相机信息超时'
      );
    } catch (err) {
      return true;
    }
  }

  private async readCameraExif(uri: string): Promise<boolean> {
    const file = await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
    try {
      const source = image.createImageSource(file.fd);
      try {
        const keys: image.PropertyKey[] = [
          image.PropertyKey.MAKE,
          image.PropertyKey.MODEL,
          image.PropertyKey.EXPOSURE_TIME,
          image.PropertyKey.F_NUMBER,
          image.PropertyKey.ISO_SPEED_RATINGS,
          image.PropertyKey.FOCAL_LENGTH
        ];
        for (let i = 0; i < keys.length; i++) {
          try {
            const value = await source.getImageProperty(keys[i]);
            if (MediaLib.hasMeaningfulExifValue(value)) {
              return true;
            }
          } catch (err) {
            // 缺少该 EXIF 字段或格式不支持：继续检查其余字段
          }
        }
        return false;
      } finally {
        try {
          source.release().catch((releaseErr: BusinessError) => {
            // 释放失败不影响判定
          });
        } catch (err) {
          // 释放失败不影响判定
        }
      }
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 文件描述符可能已被系统关闭
      }
    }
  }

  private static hasMeaningfulExifValue(value: string): boolean {
    if (typeof value !== 'string') {
      return false;
    }
    const trimmed = value.trim();
    if (trimmed.length === 0) {
      return false;
    }
    const lower = trimmed.toLowerCase();
    return lower !== '0' && lower !== '0/1' && lower !== 'unknown' &&
      lower !== 'undefined' && lower !== 'null';
  }

  /** PixelMap 编码为 JPEG（兼容旧调用）。 */
  async encodePixelMapToJpeg(pixelMap: image.PixelMap, quality: number): Promise<ArrayBuffer> {
    return this.encodePixelMapToFormat(pixelMap, 'jpeg', quality);
  }

  /** PixelMap 编码为 JPEG/PNG/WebP；PNG 时忽略质量参数。调用方负责释放 PixelMap。 */
  async encodePixelMapToFormat(pixelMap: image.PixelMap, format: string,
    quality: number): Promise<ArrayBuffer> {
    if (pixelMap === undefined || pixelMap === null) {
      throw new Error('缺少待编码的图片');
    }
    let mime = 'image/jpeg';
    if (format === 'png') {
      mime = 'image/png';
    } else if (format === 'webp') {
      mime = 'image/webp';
    }
    const safeQuality = Math.round(Math.min(100, Math.max(1, Number.isFinite(quality) ? quality : 92)));
    const packer = image.createImagePacker();
    try {
      const options: image.PackingOption = {
        format: mime,
        quality: safeQuality
      };
      return await this.awaitWithTimeout(packer.packing(pixelMap, options), DECODE_TIMEOUT_MS, '图片编码超时');
    } finally {
      try {
        packer.release().catch((releaseErr: BusinessError) => {
          // 释放失败可忽略
        });
      } catch (err) {
        // 释放失败可忽略
      }
    }
  }

  /** 把 JPEG 数据写入应用沙箱目录（filesDir），返回临时文件绝对路径。 */
  writeTempJpeg(buffer: ArrayBuffer, fileName: string): Promise<string> {
    return this.writeTempFile(buffer, fileName, this.context.filesDir);
  }

  /**
   * 把编码数据异步写入指定沙箱目录；目录不存在时尝试创建。返回绝对路径。
   * 使用 fileIo 异步 API，避免在 UI 事件线程执行 openSync/writeSync 导致掉帧。
   */
  async writeTempFile(buffer: ArrayBuffer, fileName: string, dirPath: string): Promise<string> {
    const safeName = MediaLib.sanitizeFileNameWithExt(fileName);
    const dir = dirPath && dirPath.length > 0 ? dirPath : this.context.filesDir;
    try {
      await fileIo.mkdir(dir, true);
    } catch (err) {
      // 目录已存在或无权限；后续 open 会给出可读错误
    }
    const tempPath = `${dir}/${safeName}`;
    const file = await fileIo.open(
      tempPath,
      fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC
    );
    let success = false;
    try {
      // 分块写入并在块间 await，避免一次性大缓冲长时间占用 IO / 阻塞事件循环。
      const chunkSize: number = 1024 * 1024;
      let offset: number = 0;
      while (offset < buffer.byteLength) {
        const end: number = Math.min(buffer.byteLength, offset + chunkSize);
        const chunk: ArrayBuffer = buffer.slice(offset, end);
        const written = await fileIo.write(file.fd, chunk);
        if (!Number.isFinite(written) || written <= 0) {
          throw new Error(`临时文件写入失败：已写入 ${offset}/${buffer.byteLength} 字节`);
        }
        offset += written;
      }
      if (offset !== buffer.byteLength) {
        throw new Error(`临时文件写入不完整：${offset}/${buffer.byteLength} 字节`);
      }
      success = true;
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 已关闭
      }
      if (!success) {
        // 写失败时立即清理不完整文件，避免残留
        try {
          await fileIo.unlink(tempPath);
        } catch (err) {
          // 文件可能不存在
        }
      }
    }
    return tempPath;
  }

  /** 删除沙箱临时文件（幂等，异步执行，不阻塞 UI 线程）。 */
  async removeFileIfExists(path: string): Promise<void> {
    if (!path || path.length === 0) {
      return;
    }
    try {
      await fileIo.unlink(path);
    } catch (err) {
      // 文件不存在或已被清理
    }
  }

  /**
   * 把缓存文件保存为媒体库新资产（保存副本，不覆盖原图）。
   *
   * 重要：该写入依赖安全控件 SaveButton 的临时授权，
   * 必须由 SaveButton 的点击回调直接触发；普通按钮调用通常会被拒绝（13900012）。
   */
  /**
   * 把缓存文件保存为媒体库新资产（保存副本，不覆盖原图）。
   *
   * 重要：`createImageAssetRequest` 的参数是**应用沙箱内的 file URI**（不是显示名），
   * 且必须由安全控件 SaveButton 的点击回调直接触发；授权窗口约 10 秒。
   * 参考官方 SaveButton 保存媒体资产示例；applyChanges 成功后返回新资产 URI。
   */
  async saveImageToMediaLibrary(sourcePath: string): Promise<string> {
    if (!sourcePath || sourcePath.length === 0) {
      throw new Error('临时文件路径为空');
    }
    const sandboxUri = fileUri.getUriFromPath(sourcePath);
    const request = photoAccessHelper.MediaAssetChangeRequest.createImageAssetRequest(
      this.context,
      sandboxUri
    );
    await this.awaitWithTimeout(
      this.helper.applyChanges(request),
      QUERY_TIMEOUT_MS,
      '保存到系统相册超时'
    );
    const asset = request.getAsset();
    if (asset === undefined || asset === null || !asset.uri) {
      throw new Error('保存成功但未返回媒体 URI');
    }
    Logger.info('已保存 LUT 副本到系统相册');
    return asset.uri;
  }

  /**
   * 保存副本的降级路径：系统「创建媒体资产」确认弹窗。
   * 当 SaveButton 临时授权不可用或 applyChanges 被拒绝时，可由调用方在失败后尝试：
   * 让用户在系统弹窗中选择目标相册/确认创建，再把临时文件复制到返回的媒体 URI。
   * 该路径不依赖 WRITE_IMAGEVIDEO；abilities 已在 module.json5 配置 label/icon。
   */
  async saveImageViaCreationDialog(sourcePath: string, displayName: string): Promise<string> {
    if (!sourcePath || sourcePath.length === 0) {
      throw new Error('临时文件路径为空');
    }
    const safeName = MediaLib.sanitizeFileName(displayName);
    const dot = safeName.toLowerCase().lastIndexOf('.jpg');
    const title = dot > 0 ? safeName.substring(0, dot) : safeName;
    const config: photoAccessHelper.PhotoCreationConfig = {
      title: title,
      fileNameExtension: 'jpg',
      photoType: photoAccessHelper.PhotoType.IMAGE
    };
    const destUris = await this.awaitWithTimeout(
      this.helper.showAssetsCreationDialog([fileUri.getUriFromPath(sourcePath)], [config]),
      60000,
      '保存确认等待超时'
    );
    if (!destUris || destUris.length === 0 || !destUris[0]) {
      throw new Error('用户取消了保存');
    }
    const destUri = destUris[0];
    const source = await fileIo.open(sourcePath, fileIo.OpenMode.READ_ONLY);
    try {
      const dest = await fileIo.open(destUri, fileIo.OpenMode.WRITE_ONLY);
      try {
        await fileIo.copyFile(source.fd, dest.fd);
      } finally {
        try {
          await fileIo.close(dest);
        } catch (err) {
          // 目标文件句柄可能已失效
        }
      }
    } finally {
      try {
        await fileIo.close(source);
      } catch (err) {
        // 源文件句柄可能已失效
      }
    }
    return destUri;
  }

  /**
   * 批量保存副本：一次系统“创建媒体资产”确认，把多个沙箱文件复制到用户确认的媒体 URI。
   * 返回成功保存数量；用户取消或返回数量不匹配时抛出可读错误。
   * 第一版单次最多 50 个，避免系统弹窗承载过多文件；调用方按 50 个分组。
   */
  async saveBatchViaCreationDialog(sourcePaths: string[], displayNames: string[]): Promise<number> {
    if (sourcePaths.length === 0 || sourcePaths.length !== displayNames.length) {
      throw new Error('批量保存参数不一致');
    }
    if (sourcePaths.length > 50) {
      throw new Error('单次批量保存最多 50 项');
    }
    const uris: string[] = [];
    const configs: photoAccessHelper.PhotoCreationConfig[] = [];
    for (let i = 0; i < sourcePaths.length; i++) {
      const safeName = MediaLib.sanitizeFileNameWithExt(displayNames[i]);
      const dot = safeName.lastIndexOf('.');
      const title = dot > 0 ? safeName.substring(0, dot) : safeName;
      const ext = dot > 0 ? safeName.substring(dot + 1).toLowerCase() : 'jpg';
      uris.push(fileUri.getUriFromPath(sourcePaths[i]));
      const config: photoAccessHelper.PhotoCreationConfig = {
        title: title,
        fileNameExtension: ext,
        photoType: photoAccessHelper.PhotoType.IMAGE
      };
      configs.push(config);
    }
    const destUris = await this.awaitWithTimeout(
      this.helper.showAssetsCreationDialog(uris, configs),
      180000,
      '批量保存确认等待超时'
    );
    if (!destUris || destUris.length === 0) {
      throw new Error('用户取消了保存');
    }
    if (destUris.length !== sourcePaths.length) {
      throw new Error('系统返回的保存目标数量不一致，已保存部分文件');
    }
    let saved = 0;
    for (let i = 0; i < destUris.length; i++) {
      const destUri = destUris[i];
      if (!destUri) {
        continue;
      }
      try {
        const source = await fileIo.open(sourcePaths[i], fileIo.OpenMode.READ_ONLY);
        try {
          const dest = await fileIo.open(destUri, fileIo.OpenMode.WRITE_ONLY);
          try {
            await fileIo.copyFile(source.fd, dest.fd);
            saved++;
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
      } catch (err) {
        Logger.warn(`批量保存第 ${i + 1} 项失败: ${describeError(err as Error)}`);
      }
    }
    return saved;
  }

  /**
   * 批量删除：使用 MediaAssetChangeRequest.deleteAssets 移入系统回收站。
   * 权限不足时会按需申请 WRITE_IMAGEVIDEO；用户取消/拒绝/ACL 未开通时返回失败而不是崩溃。
   * 单批上限 300（系统 API 限制）。
   */
  async deleteAssets(uris: string[]): Promise<DeleteResult> {
    const valid: string[] = [];
    if (uris !== undefined && uris !== null) {
      for (let i = 0; i < uris.length; i++) {
        const uri = uris[i];
        if (uri && uri.length > 0 && uri.length <= MAX_URI_LENGTH && uri.indexOf('file://') === 0) {
          valid.push(uri);
        }
      }
    }
    if (valid.length === 0) {
      return { success: false, deletedCount: 0, message: '没有选中可删除的媒体' };
    }
    if (valid.length > MAX_DELETE_BATCH) {
      return { success: false, deletedCount: 0, message: `一次最多删除 ${MAX_DELETE_BATCH} 项，请分批操作` };
    }
    try {
      await this.performDelete(valid);
      return { success: true, deletedCount: valid.length, message: `已删除 ${valid.length} 项（移入系统回收站）` };
    } catch (err) {
      const e = err as BusinessError;
      Logger.error(`删除媒体失败: ${describeError(e)}`);
      if (isPermissionDenied(e)) {
        // WRITE_IMAGEVIDEO 按需申请一次；若 ACL 未开通/用户拒绝，返回可读错误
        const granted = await this.requestWritePermission();
        if (granted) {
          try {
            await this.performDelete(valid);
            return { success: true, deletedCount: valid.length, message: `已删除 ${valid.length} 项（移入系统回收站）` };
          } catch (retryErr) {
            const retryError = retryErr as BusinessError;
            Logger.error(`授权后删除仍失败: ${describeError(retryError)}`);
            return {
              success: false,
              deletedCount: 0,
              message: `删除失败：${describeError(retryError)}`
            };
          }
        }
        return {
          success: false,
          deletedCount: 0,
          message: '删除需要照片写入权限（WRITE_IMAGEVIDEO），请在系统授权或设置中开启后重试'
        };
      }
      return { success: false, deletedCount: 0, message: `删除失败：${describeError(e)}` };
    }
  }

  /** 使用 API 11+ 的 MediaAssetChangeRequest.deleteAssets；媒体会移入系统回收站。 */
  private async performDelete(uris: string[]): Promise<void> {
    await this.awaitWithTimeout(
      photoAccessHelper.MediaAssetChangeRequest.deleteAssets(this.context, uris),
      DELETE_TIMEOUT_MS,
      '删除操作等待超时'
    );
  }

  /** 供查看器/深链兜底的最小媒体对象。 */
  static fallbackEntry(uri: string, displayName?: string): MediaEntry {
    const name = displayName && displayName.length > 0 ? displayName : '照片';
    const entry: MediaEntry = {
      uri: uri,
      displayName: name,
      isVideo: false,
      dateAdded: 0,
      duration: 0,
      width: 0,
      height: 0,
      isFavorite: false,
      sizeBytes: 0
    };
    return entry;
  }

  // ---------------- 内部实现 ----------------

  /**
   * 幂等查询重试：仅重试一次，带指数退避起点与抖动；权限错误不重试。
   * 为什么只重试一次：媒体库是本地服务，持续失败通常是权限/系统状态问题，
   * 无限重试只会放大卡顿；UI 另有手动“重试”入口。
   */
  private async getAssetsWithRetry(options: photoAccessHelper.FetchOptions):
    Promise<photoAccessHelper.FetchResult<photoAccessHelper.PhotoAsset>> {
    try {
      return await this.getAssetsWithTimeout(options);
    } catch (err) {
      const be = err as BusinessError;
      if (isPermissionDenied(be)) {
        throw err as Error;
      }
      const error = err as Error;
      Logger.warn(`媒体查询失败，退避后重试一次: ${describeError(error)}`);
      const backoffMs = 250 + Math.floor(Math.random() * 150);
      await delay(backoffMs);
      return this.getAssetsWithTimeout(options);
    }
  }

  /** 带超时的 getAssets；超时后若系统结果迟到，立即 close 防止原生资源泄漏。 */
  private getAssetsWithTimeout(options: photoAccessHelper.FetchOptions):
    Promise<photoAccessHelper.FetchResult<photoAccessHelper.PhotoAsset>> {
    return new Promise<photoAccessHelper.FetchResult<photoAccessHelper.PhotoAsset>>((resolve, reject) => {
      let settled: boolean = false;
      const timer: number = setTimeout(() => {
        if (settled) {
          return;
        }
        settled = true;
        reject(new Error('查询媒体库超时'));
      }, QUERY_TIMEOUT_MS);
      this.helper.getAssets(options).then((result: photoAccessHelper.FetchResult<photoAccessHelper.PhotoAsset>) => {
        if (settled) {
          MediaLib.closeQuietly(result);
          return;
        }
        settled = true;
        clearTimeout(timer);
        resolve(result);
      }, (reason: Error) => {
        if (settled) {
          return;
        }
        settled = true;
        clearTimeout(timer);
        reject(reason);
      });
    });
  }

  /** 系统 API 没有取消参数，统一用看门狗限制等待时间。 */
  private awaitWithTimeout<T>(task: Promise<T>, timeoutMs: number, message: string): Promise<T> {
    return new Promise<T>((resolve, reject) => {
      let settled: boolean = false;
      const timer: number = setTimeout(() => {
        if (settled) {
          return;
        }
        settled = true;
        reject(new Error(message));
      }, Math.max(1, timeoutMs));
      task.then((value: T) => {
        if (settled) {
          return;
        }
        settled = true;
        clearTimeout(timer);
        resolve(value);
      }, (reason: Error) => {
        if (settled) {
          return;
        }
        settled = true;
        clearTimeout(timer);
        reject(reason);
      });
    });
  }

  private buildPredicates(filter: MediaFilter, limit: number,
    offset: number): dataSharePredicates.DataSharePredicates {
    const predicates = new dataSharePredicates.DataSharePredicates();
    switch (filter.kind) {
      case MediaFilterKind.IMAGES:
        predicates.equalTo(photoAccessHelper.PhotoKeys.PHOTO_TYPE, photoAccessHelper.PhotoType.IMAGE);
        break;
      case MediaFilterKind.VIDEOS:
        predicates.equalTo(photoAccessHelper.PhotoKeys.PHOTO_TYPE, photoAccessHelper.PhotoType.VIDEO);
        break;
      case MediaFilterKind.FAVORITE:
        predicates.equalTo(photoAccessHelper.PhotoKeys.FAVORITE, 1);
        break;
      case MediaFilterKind.TIME_RANGE: {
        const startMs = filter.startMs ?? 0;
        const endMs = filter.endMs ?? 0;
        // API 12 的 DataSharePredicates 未导出 greaterThanOrEqualTo/lessThanOrEqualTo；
        // 时间范围在查询结果后由上层过滤，避免使用不存在的 API。

        break;
      }
      default:
        break;
    }
    predicates.orderByDesc(photoAccessHelper.PhotoKeys.DATE_ADDED);
    if (limit > 0) {
      predicates.limit(Math.min(limit, MAX_PAGE_SIZE), Math.max(0, offset));
    }
    return predicates;
  }

  private static closeQuietly(result: photoAccessHelper.FetchResult<photoAccessHelper.PhotoAsset>): void {
    try {
      result.close();
    } catch (err) {
      // 已关闭
    }
  }

  private static toEntry(asset: photoAccessHelper.PhotoAsset): MediaEntry {
    const uri = asset.uri;
    if (!uri || uri.length === 0) {
      throw new Error('媒体对象缺少 URI');
    }
    const photoType = MediaLib.readNumber(
      asset,
      photoAccessHelper.PhotoKeys.PHOTO_TYPE,
      photoAccessHelper.PhotoType.IMAGE
    );
    const rawDate = MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.DATE_ADDED, 0);
    const rawWidth = MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.WIDTH, 0);
    const rawHeight = MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.HEIGHT, 0);
    const rawSize = MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.SIZE, 0);
    const rawDuration = MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.DURATION, 0);
    const rawFavorite = MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.FAVORITE, 0);

    const entry: MediaEntry = {
      uri: uri,
      displayName: MediaLib.readString(
        asset,
        photoAccessHelper.PhotoKeys.DISPLAY_NAME,
        '未命名'
      ),
      isVideo: photoType === photoAccessHelper.PhotoType.VIDEO,
      dateAdded: MediaLib.normalizeTimeMs(rawDate),
      dateModified: MediaLib.normalizeTimeMs(
        MediaLib.readNumber(asset, photoAccessHelper.PhotoKeys.DATE_MODIFIED, 0)
      ),
      duration: rawDuration > 0 ? rawDuration : 0,
      width: rawWidth > 0 ? rawWidth : 0,
      height: rawHeight > 0 ? rawHeight : 0,
      isFavorite: rawFavorite === 1,
      sizeBytes: rawSize > 0 ? rawSize : 0
    };
    return entry;
  }

  private static readNumber(asset: photoAccessHelper.PhotoAsset, key: string, fallback: number): number {
    try {
      const value = asset.get(key);
      if (typeof value === 'number') {
        return Number.isFinite(value) ? value : fallback;
      }
      if (typeof value === 'string') {
        const parsed = Number(value);
        return Number.isFinite(parsed) ? parsed : fallback;
      }
      return fallback;
    } catch (err) {
      return fallback;
    }
  }

  private static readString(asset: photoAccessHelper.PhotoAsset, key: string, fallback: string): string {
    try {
      const value = asset.get(key);
      if (typeof value === 'string') {
        return value;
      }
      if (typeof value === 'number') {
        return `${value}`;
      }
      return fallback;
    } catch (err) {
      return fallback;
    }
  }

  /** 兼容秒/毫秒两种 date_added 单位。 */
  private static normalizeTimeMs(value: number): number {
    if (!Number.isFinite(value) || value <= 0) {
      return 0;
    }
    return value < 100000000000 ? Math.round(value * 1000) : Math.round(value);
  }

  /** 清理文件名：保留 jpg/png/webp 后缀；未知后缀按 .jpg 处理。 */
  private static sanitizeFileNameWithExt(name: string): string {
    const base = MediaLib.sanitizeFileName(name);
    if (base.toLowerCase().lastIndexOf('.png') === base.length - 4) {
      return base;
    }
    if (base.toLowerCase().lastIndexOf('.webp') === base.length - 5) {
      return base;
    }
    if (base.toLowerCase().lastIndexOf('.jpg') === base.length - 4 ||
      base.toLowerCase().lastIndexOf('.jpeg') === base.length - 5) {
      return base;
    }
    return `${base}.jpg`;
  }

  /** 清理文件名：去掉路径分隔符/控制字符，限制长度，确保 .jpg 后缀。 */
  private static sanitizeFileName(name: string): string {
    let base = '';
    if (name && name.length > 0) {
      for (let i = 0; i < name.length; i++) {
        const ch = name.charAt(i);
        if (ch === '\\' || ch === '/' || ch === ':' || ch === '*' || ch === '?' ||
          ch === '"' || ch === '<' || ch === '>' || ch === '|' || ch === '\n' || ch === '\r') {
          base += '_';
        } else {
          base += ch;
        }
      }
    }
    if (base.length === 0) {
      base = `LumaCraft_${Date.now()}`;
    }
    if (base.length > 80) {
      base = base.substring(base.length - 80);
    }
    const lower = base.toLowerCase();
    const hasKnownExt = lower.lastIndexOf('.jpg') === lower.length - 4 ||
      lower.lastIndexOf('.jpeg') === lower.length - 5 ||
      lower.lastIndexOf('.png') === lower.length - 4 ||
      lower.lastIndexOf('.webp') === lower.length - 5;
    if (!hasKnownExt) {
      base = `${base}.jpg`;
    }
    return base;
  }
}
