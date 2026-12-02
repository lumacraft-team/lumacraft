import { common, Want, wantConstant } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { router } from '@kit.ArkUI';
import { image } from '@kit.ImageKit';
import { dataSharePredicates, preferences, uniformTypeDescriptor as utd } from '@kit.ArkData';
import { fileIo, fileUri } from '@kit.CoreFileKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { systemShare } from '@kit.ShareKit';
import { clamp, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Interop } from '../common/Interop';
import { Logger } from '../common/Logger';
import { MediaEntry, ViewerRouteParams } from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';

const MAX_ZOOM_SCALE: number = 6;
const DOUBLE_TAP_SCALE: number = 2.5;
const MAX_META_CHARS: number = 16 * 1024;
const MAX_META_BYTES: number = 64 * 1024;
const SHARE_ACTION_SEND_DATA: string = 'ohos.want.action.sendData';
const LOCAL_FAVORITE_STORE: string = 'lumagallery_local_favorites_v1';
const LOCAL_FAVORITE_KEY: string = 'uris';
const LOCAL_FAVORITE_LIMIT: number = 2000;
const FAVORITE_OK: number = 0;
const FAVORITE_UNSUPPORTED: number = 1;
const FAVORITE_FAILED: number = 2;

/** LumaCamera 旁车 / Android LC_META 的公共 JSON 字段（缺失即 undefined）。 */
interface LcMetaJson {
  version?: number;
  app?: string;
  capturedAt?: number;
  device?: string;
  lens?: string;
  iso?: number;
  shutterNs?: number;
  aperture?: number;
  focalLengthMm?: number;
  zoomRatio?: number;
  whiteBalanceKelvin?: number;
  exposureCompensation?: number;
  focusDistance?: number;
  flash?: boolean;
  flatProfile?: boolean;
  lut?: string;
  width?: number;
  height?: number;
}

/**
 * `MediaAssetChangeRequest.setFavorite` 截至 HarmonyOS 5.x 未进入公开 SDK；
 * 用结构化类型做运行时能力探测：新系统上存在时调用，缺失时降级为应用内收藏。
 */
interface FavoriteCapableChangeRequest {
  getAsset(): photoAccessHelper.PhotoAsset;
  setFavorite?: (favorite: boolean) => void;
}

/** 查看器拍摄信息：EXIF 与旁车/LC_META 合并后的展示模型。 */
class ShotInfo {
  hasExif: boolean = false;
  hasSidecar: boolean = false;
  capturedAt: number = 0;
  make: string = '';
  model: string = '';
  device: string = '';
  lens: string = '';
  iso: number = 0;
  shutterNs: number = 0;
  aperture: number = 0;
  focalLengthMm: number = 0;
  zoomRatio: number = 0;
  whiteBalanceKelvin: number = 0;
  exposureCompensation: number = 0;
  hasExposureCompensation: boolean = false;
  focusDistance: number = 0;
  /** -1 未知、0 关闭、1 开启。 */
  flash: number = -1;
  /** -1 未知、0 否、1 是。 */
  flatProfile: number = -1;
  lut: string = '';
  orientation: number = 0;
  gpsLatitude: number = 0;
  gpsLongitude: number = 0;
  hasGps: boolean = false;
  pixelWidth: number = 0;
  pixelHeight: number = 0;
}

/** EXIF 与旁车读取；任何字段缺失/解析失败都返回空值，不抛异常影响看图。 */
class ShotInfoReader {
  static async read(context: common.UIAbilityContext, uri: string, displayName: string): Promise<ShotInfo> {
    const info: ShotInfo = new ShotInfo();
    await ShotInfoReader.readExif(uri, info);
    const meta = await ShotInfoReader.readSidecar(context, uri, displayName);
    if (meta !== undefined) {
      ShotInfoReader.mergeMeta(info, meta, true);
    }
    return info;
  }

  private static async readExif(uri: string, info: ShotInfo): Promise<void> {
    let file: fileIo.File | undefined = undefined;
    let source: image.ImageSource | undefined = undefined;
    try {
      file = await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
      source = image.createImageSource(file.fd);
      if (source === undefined) {
        return;
      }
      info.make = await ShotInfoReader.prop(source, image.PropertyKey.MAKE);
      info.model = await ShotInfoReader.prop(source, image.PropertyKey.MODEL);
      info.iso = ShotInfoReader.parseInt(await ShotInfoReader.prop(source, image.PropertyKey.ISO_SPEED_RATINGS));
      info.shutterNs = ShotInfoReader.parseShutterNs(
        await ShotInfoReader.prop(source, image.PropertyKey.EXPOSURE_TIME)
      );
      info.aperture = ShotInfoReader.parseFloat(
        await ShotInfoReader.prop(source, image.PropertyKey.F_NUMBER)
      );
      info.focalLengthMm = ShotInfoReader.parseFloat(
        await ShotInfoReader.prop(source, image.PropertyKey.FOCAL_LENGTH)
      );
      info.orientation = ShotInfoReader.parseInt(
        await ShotInfoReader.prop(source, image.PropertyKey.ORIENTATION)
      );
      info.capturedAt = ShotInfoReader.parseExifDate(
        await ShotInfoReader.prop(source, image.PropertyKey.DATE_TIME_ORIGINAL)
      );
      info.pixelWidth = ShotInfoReader.parseInt(
        await ShotInfoReader.prop(source, image.PropertyKey.PIXEL_X_DIMENSION)
      );
      info.pixelHeight = ShotInfoReader.parseInt(
        await ShotInfoReader.prop(source, image.PropertyKey.PIXEL_Y_DIMENSION)
      );
      const flashText = await ShotInfoReader.prop(source, image.PropertyKey.FLASH);
      if (flashText.length > 0) {
        info.flash = ShotInfoReader.parseInt(flashText) > 0 ? 1 : 0;
      }
      const evText = await ShotInfoReader.prop(source, image.PropertyKey.EXPOSURE_BIAS_VALUE);
      if (evText.length > 0) {
        const ev = ShotInfoReader.parseRational(evText);
        if (Number.isFinite(ev) && Math.abs(ev) < 100) {
          info.exposureCompensation = ev;
          info.hasExposureCompensation = true;
        }
      }
      const lat = ShotInfoReader.parseGps(
        await ShotInfoReader.prop(source, image.PropertyKey.GPS_LATITUDE),
        await ShotInfoReader.prop(source, image.PropertyKey.GPS_LATITUDE_REF)
      );
      const lon = ShotInfoReader.parseGps(
        await ShotInfoReader.prop(source, image.PropertyKey.GPS_LONGITUDE),
        await ShotInfoReader.prop(source, image.PropertyKey.GPS_LONGITUDE_REF)
      );
      if (Number.isFinite(lat) && Number.isFinite(lon) && Math.abs(lat) <= 90 && Math.abs(lon) <= 180) {
        info.gpsLatitude = lat;
        info.gpsLongitude = lon;
        info.hasGps = true;
      }
      const comment = await ShotInfoReader.prop(source, image.PropertyKey.USER_COMMENT);
      const meta = ShotInfoReader.extractLcMeta(comment);
      if (meta !== undefined) {
        ShotInfoReader.mergeMeta(info, meta, false);
        info.hasSidecar = true;
      }
      info.hasExif = info.make.length > 0 || info.model.length > 0 || info.iso > 0 ||
        info.shutterNs > 0 || info.aperture > 0 || info.focalLengthMm > 0 ||
        info.capturedAt > 0 || info.hasGps;
    } catch (err) {
      Logger.warn(`查看器读取 EXIF 失败: ${describeError(err as Error)}`);
    } finally {
      if (source !== undefined) {
        try {
          await source.release();
        } catch (err) {
          // 释放失败不影响展示
        }
      }
      if (file !== undefined) {
        try {
          await fileIo.close(file);
        } catch (err) {
          // 已关闭
        }
      }
    }
  }

  /**
   * 读取旁车 JSON。HarmonyOS 相机把旁车写在 LumaCamera 自己的 filesDir，
   * 跨应用沙箱不可直接读取；这里覆盖：
   * - 媒体 URI 为普通文件路径时，同目录同名 `.meta.json`；
   * - 本应用 filesDir/cacheDir 下的 LumaCraft/meta（导出/导入流程可能复制）；
   * - EXIF UserComment 中的 LC_META（Android 相机照片）由 readExif 解析。
   */
  private static async readSidecar(context: common.UIAbilityContext, uri: string,
    displayName: string): Promise<LcMetaJson | undefined> {
    const dirs: string[] = [];
    const names: string[] = [];
    const displayBase = ShotInfoReader.sanitizeName(ShotInfoReader.stripExtension(displayName));
    if (displayBase.length > 0) {
      names.push(`${displayBase}.meta.json`);
    }
    let uriBase = '';
    try {
      if (uri.indexOf('file://') === 0 && uri.indexOf('file://media/') !== 0) {
        const path = new fileUri.FileUri(uri).path;
        const slash = path.lastIndexOf('/');
        if (slash > 0) {
          dirs.push(path.substring(0, slash));
          uriBase = ShotInfoReader.stripExtension(path.substring(slash + 1));
        }
      }
    } catch (err) {
      // 非本地文件路径时跳过同目录候选
    }
    if (uriBase.length > 0) {
      const safeUriBase = ShotInfoReader.sanitizeName(uriBase);
      if (safeUriBase.length > 0 && names.indexOf(`${safeUriBase}.meta.json`) < 0) {
        names.push(`${safeUriBase}.meta.json`);
      }
    }
    dirs.push(`${context.filesDir}/LumaCraft/meta`);
    dirs.push(`${context.cacheDir}/LumaCraft/meta`);
    for (let d = 0; d < dirs.length; d++) {
      for (let n = 0; n < names.length; n++) {
        const full = `${dirs[d]}/${names[n]}`;
        try {
          const stat = await fileIo.stat(full);
          if (stat.size <= 0 || stat.size > MAX_META_BYTES) {
            continue;
          }
          const text = await fileIo.readText(full);
          if (text.length === 0 || text.length > MAX_META_CHARS) {
            continue;
          }
          const parsed = JSON.parse(text) as LcMetaJson;
          if (parsed !== null && parsed !== undefined) {
            return parsed;
          }
        } catch (err) {
          // 文件不存在或无权限，继续下一个候选
        }
      }
    }
    return undefined;
  }

  private static mergeMeta(info: ShotInfo, meta: LcMetaJson, fromSidecar: boolean): void {
    if (typeof meta.capturedAt === 'number' && Number.isFinite(meta.capturedAt) && meta.capturedAt > 0) {
      info.capturedAt = meta.capturedAt;
    }
    if (typeof meta.device === 'string' && meta.device.length > 0) {
      info.device = meta.device.substring(0, 160);
    }
    if (typeof meta.lens === 'string' && meta.lens.length > 0) {
      info.lens = meta.lens.substring(0, 80);
    }
    if (typeof meta.iso === 'number' && Number.isFinite(meta.iso) && meta.iso > 0) {
      info.iso = Math.round(meta.iso);
    }
    if (typeof meta.shutterNs === 'number' && Number.isFinite(meta.shutterNs) && meta.shutterNs > 0) {
      info.shutterNs = Math.round(meta.shutterNs);
    }
    if (typeof meta.aperture === 'number' && Number.isFinite(meta.aperture) && meta.aperture > 0) {
      info.aperture = meta.aperture;
    }
    if (typeof meta.focalLengthMm === 'number' && Number.isFinite(meta.focalLengthMm) &&
      meta.focalLengthMm > 0) {
      info.focalLengthMm = meta.focalLengthMm;
    }
    if (typeof meta.zoomRatio === 'number' && Number.isFinite(meta.zoomRatio) && meta.zoomRatio > 0) {
      info.zoomRatio = meta.zoomRatio;
    }
    if (typeof meta.whiteBalanceKelvin === 'number' && Number.isFinite(meta.whiteBalanceKelvin) &&
      meta.whiteBalanceKelvin > 0) {
      info.whiteBalanceKelvin = Math.round(meta.whiteBalanceKelvin);
    }
    if (typeof meta.exposureCompensation === 'number' && Number.isFinite(meta.exposureCompensation)) {
      info.exposureCompensation = meta.exposureCompensation;
      info.hasExposureCompensation = true;
    }
    if (typeof meta.focusDistance === 'number' && Number.isFinite(meta.focusDistance) &&
      meta.focusDistance > 0) {
      info.focusDistance = meta.focusDistance;
    }
    if (typeof meta.flash === 'boolean') {
      info.flash = meta.flash ? 1 : 0;
    }
    if (typeof meta.flatProfile === 'boolean') {
      info.flatProfile = meta.flatProfile ? 1 : 0;
    }
    if (typeof meta.lut === 'string' && meta.lut.length > 0) {
      info.lut = meta.lut.substring(0, 120);
    }
    if (typeof meta.width === 'number' && Number.isFinite(meta.width) && meta.width > 0) {
      info.pixelWidth = Math.round(meta.width);
    }
    if (typeof meta.height === 'number' && Number.isFinite(meta.height) && meta.height > 0) {
      info.pixelHeight = Math.round(meta.height);
    }
    if (fromSidecar) {
      info.hasSidecar = true;
    }
  }

  private static extractLcMeta(raw: string): LcMetaJson | undefined {
    if (!raw || raw.length === 0) {
      return undefined;
    }
    let payload = '';
    const marker = raw.indexOf('LC_META:');
    if (marker >= 0) {
      const start = raw.indexOf('{', marker);
      const end = raw.lastIndexOf('}');
      if (start >= 0 && end > start) {
        payload = raw.substring(start, end + 1);
      }
    } else {
      const start = raw.indexOf('{');
      const end = raw.lastIndexOf('}');
      if (start >= 0 && end > start) {
        payload = raw.substring(start, end + 1);
      }
    }
    if (payload.length === 0 || payload.length > MAX_META_CHARS) {
      return undefined;
    }
    try {
      return JSON.parse(payload) as LcMetaJson;
    } catch (err) {
      return undefined;
    }
  }

  private static prop(source: image.ImageSource, key: image.PropertyKey): Promise<string> {
    return new Promise<string>((resolve: (value: string) => void) => {
      try {
        source.getImageProperty(key).then((value: string) => {
          resolve(value !== undefined && value !== null ? value : '');
        }, (reason: Error) => {
          resolve('');
        });
      } catch (err) {
        // 不支持的 EXIF 字段可能同步抛错，单字段失败不影响其他字段。
        resolve('');
      }
    });
  }

  private static stripExtension(name: string): string {
    if (!name) {
      return '';
    }
    const dot = name.lastIndexOf('.');
    return dot > 0 ? name.substring(0, dot) : name;
  }

  private static sanitizeName(raw: string): string {
    let result = '';
    if (raw) {
      for (let i = 0; i < raw.length && result.length < 80; i++) {
        const ch = raw.charAt(i);
        if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
          (ch >= '0' && ch <= '9') || ch === '_' || ch === '-') {
          result += ch;
        }
      }
    }
    return result;
  }

  private static parseFloat(raw: string): number {
    if (!raw) {
      return 0;
    }
    let start = -1;
    for (let i = 0; i < raw.length; i++) {
      const ch = raw.charAt(i);
      if ((ch >= '0' && ch <= '9') || ch === '.' || ch === '-' || ch === '+') {
        start = i;
        break;
      }
    }
    if (start < 0) {
      return 0;
    }
    const value = parseFloat(raw.substring(start));
    return Number.isFinite(value) ? value : 0;
  }

  private static parseInt(raw: string): number {
    const value = ShotInfoReader.parseFloat(raw);
    return Number.isFinite(value) ? Math.round(value) : 0;
  }

  private static parseRational(raw: string): number {
    if (!raw) {
      return 0;
    }
    const slash = raw.indexOf('/');
    if (slash > 0) {
      const numerator = ShotInfoReader.parseFloat(raw.substring(0, slash));
      const denominator = ShotInfoReader.parseFloat(raw.substring(slash + 1));
      return denominator !== 0 ? numerator / denominator : 0;
    }
    return ShotInfoReader.parseFloat(raw);
  }

  private static parseShutterNs(raw: string): number {
    if (!raw) {
      return 0;
    }
    const text = raw.trim();
    let seconds = 0;
    const slash = text.indexOf('/');
    if (slash > 0) {
      const numerator = ShotInfoReader.parseFloat(text.substring(0, slash));
      const denominator = ShotInfoReader.parseFloat(text.substring(slash + 1));
      if (numerator > 0 && denominator > 0) {
        seconds = numerator / denominator;
      }
    } else {
      seconds = ShotInfoReader.parseFloat(text);
    }
    if (!Number.isFinite(seconds) || seconds <= 0) {
      return 0;
    }
    return Math.max(1, Math.round(seconds * 1000000000));
  }

  private static parseExifDate(raw: string): number {
    if (!raw) {
      return 0;
    }
    let text = raw.trim();
    if (text.length >= 10 && text.charAt(4) === ':' && text.charAt(7) === ':') {
      text = `${text.substring(0, 4)}-${text.substring(5, 7)}-${text.substring(8)}`;
    }
    const ms = Date.parse(text);
    return Number.isFinite(ms) ? ms : 0;
  }

  /** EXIF GPS 可能是 `31/1 121/1 30/1`、`31,121,30` 或十进制度。 */
  private static parseGps(raw: string, ref: string): number {
    if (!raw) {
      return Number.NaN;
    }
    const parts: string[] = [];
    let token = '';
    for (let i = 0; i < raw.length; i++) {
      const ch = raw.charAt(i);
      if (ch === ',' || ch === ' ' || ch === ';' || ch === '\t') {
        if (token.length > 0) {
          parts.push(token);
          token = '';
        }
      } else {
        token += ch;
      }
    }
    if (token.length > 0) {
      parts.push(token);
    }
    if (parts.length === 0) {
      return Number.NaN;
    }
    let value = 0;
    if (parts.length >= 3) {
      const degree = ShotInfoReader.parseRational(parts[0]);
      const minute = ShotInfoReader.parseRational(parts[1]);
      const second = ShotInfoReader.parseRational(parts[2]);
      value = degree + minute / 60 + second / 3600;
    } else {
      value = ShotInfoReader.parseRational(parts[0]);
    }
    if (!Number.isFinite(value)) {
      return Number.NaN;
    }
    const upper = ref ? ref.trim().toUpperCase() : '';
    if (upper === 'S' || upper === 'W') {
      value = -value;
    }
    return value;
  }
}

/**
 * 查看器：
 * - 查看时按最长边 2048 采样解码，避免 48MP/108MP 原图直接 OOM；
 * - 双指缩放、双击切换、缩放后拖动、水平滑动切换相邻照片；
 * - 信息面板、编辑入口、删除（系统确认）；
 * - 视频首版显示占位并尝试交给系统播放器（TODO 真机验证隐式 want）。
 */
@Entry
@Component
struct ViewerPage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;

  @State entry: MediaEntry | null = null;
  @State pixelMap: image.PixelMap | null = null;
  /** 采样解码失败或 PixelMap 渲染失败时，退回系统直接读 URI 的显示路径。 */
  @State fallbackUri: string = '';
  @State loading: boolean = true;
  @State errorMessage: string = '';
  @State showInfo: boolean = false;
  @State currentIndex: number = 0;
  @State totalCount: number = 0;
  @State zoomScale: number = 1;
  @State offsetX: number = 0;
  @State offsetY: number = 0;
  @State deleting: boolean = false;
  @State sharing: boolean = false;
  @State favoriteBusy: boolean = false;
  @State localFavorite: boolean = false;
  @State shotInfo: ShotInfo = new ShotInfo();
  @State viewWidth: number = 0;
  @State viewHeight: number = 0;
  @State imageWidth: number = 0;
  @State imageHeight: number = 0;

  private entries: MediaEntry[] = [];
  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private alive: boolean = true;
  private jobToken: number = 0;
  private startScale: number = 1;
  private startOffsetX: number = 0;
  private startOffsetY: number = 0;
  private shareController: systemShare.ShareController | null = null;

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.prepare();
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.jobToken++;
    this.releasePixelMap();
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
    ViewerBridge.clear();
  }

  private prepare(): void {
    let params: ViewerRouteParams | undefined = undefined;
    try {
      params = router.getParams() as ViewerRouteParams;
    } catch (err) {
      params = undefined;
    }
    let routeUri = '';
    let routeName = '';
    if (params !== undefined && params !== null) {
      if (typeof params.uri === 'string') {
        routeUri = params.uri;
      }
      if (typeof params.displayName === 'string') {
        routeName = params.displayName;
      }
    }
    if (routeUri.length === 0 || routeUri.length > 4096 || routeUri.indexOf('file://') !== 0) {
      this.loading = false;
      this.errorMessage = '未收到有效的照片地址';
      return;
    }

    const bridgeCurrent = ViewerBridge.current();
    if (bridgeCurrent !== undefined && bridgeCurrent.uri === routeUri) {
      this.entries = ViewerBridge.getAll();
      this.currentIndex = ViewerBridge.getIndex();
      this.entry = bridgeCurrent;
    } else {
      const fallback = MediaLib.fallbackEntry(routeUri, routeName);
      this.entries = [fallback];
      this.currentIndex = 0;
      this.entry = fallback;
      ViewerBridge.set(this.entries, 0);
    }
    this.totalCount = this.entries.length;
    this.loadCurrent();
  }

  private async loadCurrent(): Promise<void> {
    this.jobToken++;
    const token = this.jobToken;
    this.releasePixelMap();
    this.fallbackUri = '';
    this.zoomScale = 1;
    this.offsetX = 0;
    this.offsetY = 0;
    this.errorMessage = '';
    this.shotInfo = new ShotInfo();
    this.localFavorite = false;
    const current = this.entry;
    if (current === null) {
      this.loading = false;
      return;
    }
    this.imageWidth = current.width > 0 ? current.width : 0;
    this.imageHeight = current.height > 0 ? current.height : 0;
    this.loadShotInfo(current.uri, current.displayName, token);
    this.loadLocalFavorite(current.uri, token);
    if (current.isVideo) {
      this.loading = false;
      this.refreshEntryInfo(current.uri, token);
      return;
    }
    const lib = this.lib;
    if (lib === undefined) {
      this.loading = false;
      this.errorMessage = '媒体库尚未初始化';
      return;
    }
    this.loading = true;
    try {
      const loaded = await lib.loadSampledPixelMap(current.uri, 2048);
      if (!this.alive || token !== this.jobToken) {
        try {
          loaded.release().catch((releaseErr: BusinessError) => {
            // 过期结果直接释放
          });
        } catch (err) {
          // 过期结果直接释放
        }
        return;
      }
      this.pixelMap = loaded;
      this.fallbackUri = '';
      this.loading = false;
      this.capturePixelSize(loaded, token);
      this.refreshEntryInfo(current.uri, token);
    } catch (err) {
      if (!this.alive || token !== this.jobToken) {
        return;
      }
      const error = err as Error;
      if (isCancelledError(error)) {
        return;
      }
      const be = error as BusinessError;
      if (isPermissionDenied(be)) {
        this.errorMessage = '相册权限不可用，请返回首页重新授权';
        this.loading = false;
      } else {
        // 采样解码失败时退回系统直接解码 URI，避免查看器黑屏/只显示错误。
        Logger.warn(`查看器采样解码失败，尝试系统解码: ${describeError(error)}`);
        this.enableFallback();
      }
    }
  }

  /** 采样后的 PixelMap 仍保持原图宽高比，用它计算真实可平移边界。 */
  private async capturePixelSize(map: image.PixelMap, token: number): Promise<void> {
    try {
      const info = await map.getImageInfo();
      if (!this.alive || token !== this.jobToken) {
        return;
      }
      if (info.size.width > 0 && info.size.height > 0) {
        this.imageWidth = info.size.width;
        this.imageHeight = info.size.height;
        this.clampOffsets();
      }
    } catch (err) {
      // 取不到尺寸时退回媒体库宽高或视口近似
    }
  }

  private async loadShotInfo(uri: string, displayName: string, token: number): Promise<void> {
    const context = this.context;
    if (context === undefined) {
      return;
    }
    try {
      const info = await ShotInfoReader.read(context, uri, displayName);
      if (!this.alive || token !== this.jobToken) {
        return;
      }
      this.shotInfo = info;
    } catch (err) {
      // 拍摄信息是增强项，失败不影响看图
    }
  }

  /** 优先保证能看到图：PixelMap 路径失败后改用 Image(uri) 系统解码。 */
  private enableFallback(): void {
    const current = this.entry;
    if (current === null || current.isVideo) {
      this.loading = false;
      return;
    }
    this.releasePixelMap();
    this.fallbackUri = current.uri;
    this.errorMessage = '';
    this.loading = false;
    // 系统解码路径仍然补齐文件名/分辨率等元数据，信息面板不至于为空。
    this.refreshEntryInfo(current.uri, this.jobToken);
  }

  private onFallbackError(): void {
    this.fallbackUri = '';
    this.errorMessage = '图片加载失败：设备无法解码该格式，或媒体已被移动/删除。';
  }

  private async refreshEntryInfo(uri: string, token: number): Promise<void> {
    const lib = this.lib;
    if (lib === undefined) {
      return;
    }
    try {
      const info = await lib.queryEntryByUri(uri);
      if (!this.alive || token !== this.jobToken || info === undefined) {
        return;
      }
      this.entry = info;
      if (this.currentIndex >= 0 && this.currentIndex < this.entries.length) {
        this.entries[this.currentIndex] = info;
      }
      if (info.width > 0 && info.height > 0) {
        this.imageWidth = info.width;
        this.imageHeight = info.height;
        this.clampOffsets();
      }
    } catch (err) {
      // 元数据缺失不影响看图
    }
  }

  private releasePixelMap(): void {
    const old = this.pixelMap;
    this.pixelMap = null;
    if (old !== null) {
      // 等一帧让 Image 解除引用后再释放，降低释放正在渲染资源的风险
      setTimeout(() => {
        old.release().catch((releaseErr: BusinessError) => {
          // 已释放
        });
      }, 100);
    }
  }

  private async switchTo(index: number): Promise<void> {
    if (index < 0 || index >= this.entries.length || index === this.currentIndex) {
      return;
    }
    this.currentIndex = index;
    this.entry = this.entries[index];
    ViewerBridge.setIndex(index);
    this.showInfo = false;
    await this.loadCurrent();
  }

  private resetTransform(): void {
    this.zoomScale = 1;
    this.offsetX = 0;
    this.offsetY = 0;
  }

  private clampOffsets(): void {
    if (this.zoomScale <= 1.001) {
      this.offsetX = 0;
      this.offsetY = 0;
      return;
    }
    const viewW = this.viewWidth > 0 ? this.viewWidth : 360;
    const viewH = this.viewHeight > 0 ? this.viewHeight : 640;
    let contentW = viewW;
    let contentH = viewH;
    if (this.imageWidth > 0 && this.imageHeight > 0) {
      // ImageFit.Contain 下图片适配视口后的真实显示尺寸
      const baseScale = Math.min(viewW / this.imageWidth, viewH / this.imageHeight);
      contentW = this.imageWidth * baseScale;
      contentH = this.imageHeight * baseScale;
    }
    const scaledW = contentW * this.zoomScale;
    const scaledH = contentH * this.zoomScale;
    const maxX = Math.max(0, (scaledW - viewW) / 2);
    const maxY = Math.max(0, (scaledH - viewH) / 2);
    this.offsetX = clamp(this.offsetX, -maxX, maxX, 0);
    this.offsetY = clamp(this.offsetY, -maxY, maxY, 0);
  }

  private confirmDelete(): void {
    if (this.entry === null || this.deleting) {
      return;
    }
    AlertDialog.show({
      title: '删除照片',
      message: '将从系统相册删除该项并移入回收站。是否继续？',
      autoCancel: true,
      alignment: DialogAlignment.Center,
      primaryButton: {
        value: '取消',
        fontColor: Theme.TEXT_SECONDARY,
        action: () => {
        }
      },
      secondaryButton: {
        value: '删除',
        fontColor: Theme.DANGER,
        action: () => {
          this.performDelete();
        }
      }
    });
  }

  private async performDelete(): Promise<void> {
    const current = this.entry;
    const lib = this.lib;
    if (current === null || lib === undefined || this.deleting) {
      return;
    }
    const uri = current.uri;
    this.deleting = true;
    try {
      const outcome = await lib.deleteAssets([uri]);
      if (outcome.success) {
        ViewerBridge.removeByUri(uri);
        // 即使页面已销毁，也要通知索引页刷新媒体库
        if (this.context !== undefined) {
          Interop.emitMediaChanged(this.context);
        }
        if (this.alive) {
          Toast.show(outcome.message);
          router.back();
        }
      } else if (this.alive) {
        Toast.show(outcome.message);
      }
    } catch (err) {
      const error = err as Error;
      Toast.show(Format.friendlyError(describeError(error)));
      Logger.error(`查看器删除失败: ${describeError(error)}`);
    } finally {
      if (this.alive) {
        this.deleting = false;
      }
    }
  }

  private openEditor(): void {
    const current = this.entry;
    if (current === null || current.isVideo) {
      return;
    }
    router.pushUrl({
      url: 'pages/EditorPage',
      params: { uri: current.uri, displayName: current.displayName }
    }).catch((err: BusinessError) => {
      Logger.warn(`打开编辑器失败: ${describeError(err)}`);
      Toast.show('打开编辑器失败');
    });
  }

  private async openVideoExternally(): Promise<void> {
    const current = this.entry;
    if (current === null || this.context === undefined) {
      return;
    }
    const opened = await Interop.tryOpenVideoExternally(this.context, current.uri);
    Toast.show(opened ? '已交给系统播放器' : '当前设备无法用系统播放器打开该视频');
  }

  // ---------------- 分享 / 收藏 ----------------

  private utdForEntry(entry: MediaEntry): string {
    if (entry.isVideo) {
      return utd.UniformDataType.VIDEO;
    }
    const lower = entry.displayName.toLowerCase();
    if (lower.endsWith('.png')) {
      return utd.UniformDataType.PNG;
    }
    return utd.UniformDataType.IMAGE;
  }

  private async shareCurrent(): Promise<void> {
    const current = this.entry;
    const context = this.context;
    if (current === null || context === undefined || this.sharing) {
      return;
    }
    this.sharing = true;
    try {
      const data = new systemShare.SharedData({
        utd: this.utdForEntry(current),
        uri: current.uri,
        title: current.displayName
      });
      const controller = new systemShare.ShareController(data);
      this.shareController = controller;
      await controller.show(context, {
        selectionMode: systemShare.SelectionMode.SINGLE,
        previewMode: systemShare.SharePreviewMode.DEFAULT
      });
    } catch (err) {
      Logger.warn(`系统分享失败，尝试隐式 Want: ${describeError(err as Error)}`);
      const opened = await this.shareViaWant(current);
      if (!opened) {
        Toast.show('无法打开系统分享');
      }
    } finally {
      this.shareController = null;
      if (this.alive) {
        this.sharing = false;
      }
    }
  }

  /** ShareKit 不可用时的回退：OpenHarmony sendData + 跨应用文件 URI 授权。 */
  private async shareViaWant(entry: MediaEntry): Promise<boolean> {
    const context = this.context;
    if (context === undefined) {
      return false;
    }
    const parameters: Record<string, Object> = {};
    parameters[wantConstant.Params.PARAMS_STREAM] = [entry.uri];
    const want: Want = {
      action: SHARE_ACTION_SEND_DATA,
      type: entry.isVideo ? 'video/*' : 'image/*',
      parameters: parameters,
      flags: wantConstant.Flags.FLAG_AUTH_READ_URI_PERMISSION
    };
    try {
      await context.startAbility(want);
      return true;
    } catch (err) {
      Logger.warn(`隐式分享失败: ${describeError(err as Error)}`);
      return false;
    }
  }

  private isFavoriteActive(): boolean {
    return (this.entry !== null && this.entry.isFavorite) || this.localFavorite;
  }

  private favoriteLabel(): string {
    if (this.entry !== null && this.entry.isFavorite) {
      return '是（系统）';
    }
    if (this.localFavorite) {
      return '是（应用内）';
    }
    return '否';
  }

  private async toggleFavorite(): Promise<void> {
    const current = this.entry;
    if (current === null || this.favoriteBusy) {
      return;
    }
    const target = !this.isFavoriteActive();
    this.favoriteBusy = true;
    try {
      const result = await this.trySetSystemFavorite(current.uri, target);
      if (result === FAVORITE_OK) {
        this.applySystemFavorite(current.uri, target);
        Toast.show(target ? '已收藏' : '已取消收藏');
        if (this.context !== undefined) {
          // 收藏筛选来自系统相册，通知照片页刷新。
          Interop.emitMediaChanged(this.context);
        }
        return;
      }
      if (result === FAVORITE_UNSUPPORTED) {
        if (!target && current.isFavorite) {
          // 系统收藏只读：不能把“系统已收藏”伪装成已取消。
          Toast.show('系统收藏为只读，当前系统版本无法取消');
          return;
        }
        // Android 11+ 的系统收藏在 HarmonyOS 5.x 没有公开写入 API，
        // 降级为应用内收藏并在面板中明确标注，不伪造系统状态。
        await this.toggleLocalFavorite(current.uri, target);
        Toast.show(target ? '已加入应用内收藏（系统暂不支持写入收藏）' : '已取消应用内收藏');
        return;
      }
      Toast.show('更新收藏失败：系统拒绝写入');
    } catch (err) {
      Toast.show(`更新收藏失败：${Format.friendlyError(describeError(err as Error))}`);
    } finally {
      if (this.alive) {
        this.favoriteBusy = false;
      }
    }
  }

  /**
   * 尝试系统收藏写入。HarmonyOS 5.x 公开 SDK 无 setFavorite，运行时缺失时返回 UNSUPPORTED；
   * 新系统（已提供该接口）则走 MediaAssetChangeRequest + applyChanges。
   */
  private async trySetSystemFavorite(uri: string, favorite: boolean): Promise<number> {
    const context = this.context;
    if (context === undefined) {
      return FAVORITE_FAILED;
    }
    let helper: photoAccessHelper.PhotoAccessHelper | undefined = undefined;
    try {
      helper = photoAccessHelper.getPhotoAccessHelper(context);
      const predicates = new dataSharePredicates.DataSharePredicates();
      predicates.equalTo(photoAccessHelper.PhotoKeys.URI, uri);
      predicates.limit(1, 0);
      const options: photoAccessHelper.FetchOptions = {
        fetchColumns: [photoAccessHelper.PhotoKeys.URI, photoAccessHelper.PhotoKeys.FAVORITE],
        predicates: predicates
      };
      const result = await helper.getAssets(options);
      try {
        if (result.getCount() <= 0) {
          return FAVORITE_FAILED;
        }
        const asset = await result.getFirstObject();
        const request = new photoAccessHelper.MediaAssetChangeRequest(asset);
        const capable = request as FavoriteCapableChangeRequest;
        if (capable.setFavorite === undefined) {
          return FAVORITE_UNSUPPORTED;
        }
        try {
          capable.setFavorite(favorite);
          await helper.applyChanges(request);
          return FAVORITE_OK;
        } catch (err) {
          const be = err as BusinessError;
          if (isPermissionDenied(be)) {
            const lib = this.lib;
            if (lib !== undefined && await lib.requestWritePermission()) {
              capable.setFavorite(favorite);
              await helper.applyChanges(request);
              return FAVORITE_OK;
            }
          }
          Logger.warn(`系统收藏写入失败: ${describeError(be)}`);
          return FAVORITE_FAILED;
        }
      } finally {
        try {
          result.close();
        } catch (err) {
          // 已关闭
        }
      }
    } catch (err) {
      Logger.warn(`查询收藏状态失败: ${describeError(err as Error)}`);
      return FAVORITE_FAILED;
    } finally {
      if (helper !== undefined) {
        try {
          Promise.resolve(helper.release()).catch((releaseErr: BusinessError) => {
            // 释放失败忽略
          });
        } catch (err) {
          // 释放失败忽略
        }
      }
    }
  }

  private applySystemFavorite(uri: string, favorite: boolean): void {
    const current = this.entry;
    if (current === null || current.uri !== uri) {
      return;
    }
    const next: MediaEntry = {
      uri: current.uri,
      displayName: current.displayName,
      isVideo: current.isVideo,
      dateAdded: current.dateAdded,
      dateModified: current.dateModified,
      duration: current.duration,
      width: current.width,
      height: current.height,
      isFavorite: favorite,
      sizeBytes: current.sizeBytes,
      latitude: current.latitude,
      longitude: current.longitude
    };
    this.entry = next;
    if (this.currentIndex >= 0 && this.currentIndex < this.entries.length) {
      this.entries[this.currentIndex] = next;
    }
    this.localFavorite = false;
  }

  private async loadLocalFavorite(uri: string, token: number): Promise<void> {
    const context = this.context;
    if (context === undefined) {
      return;
    }
    try {
      const store = await preferences.getPreferences(context, LOCAL_FAVORITE_STORE);
      const raw = await store.get(LOCAL_FAVORITE_KEY, '[]');
      const list = typeof raw === 'string' ? JSON.parse(raw) as string[] : [];
      const active = Array.isArray(list) && list.indexOf(uri) >= 0;
      if (!this.alive || token !== this.jobToken || this.entry === null || this.entry.uri !== uri) {
        return;
      }
      this.localFavorite = active;
    } catch (err) {
      // 本地收藏读取失败按未收藏处理
    }
  }

  private async toggleLocalFavorite(uri: string, favorite: boolean): Promise<void> {
    const context = this.context;
    if (context === undefined) {
      return;
    }
    const store = await preferences.getPreferences(context, LOCAL_FAVORITE_STORE);
    const raw = await store.get(LOCAL_FAVORITE_KEY, '[]');
    const existing = typeof raw === 'string' ? JSON.parse(raw) as string[] : [];
    const next: string[] = [];
    if (Array.isArray(existing)) {
      for (let i = 0; i < existing.length; i++) {
        const value = existing[i];
        if (typeof value === 'string' && value.length > 0 && value !== uri) {
          next.push(value);
        }
      }
    }
    if (favorite) {
      next.push(uri);
    }
    while (next.length > LOCAL_FAVORITE_LIMIT) {
      next.shift();
    }
    await store.put(LOCAL_FAVORITE_KEY, JSON.stringify(next));
    await store.flush();
    if (this.entry !== null && this.entry.uri === uri) {
      this.localFavorite = favorite;
    }
  }

  // ---------------- 信息格式化 ----------------

  private formatShutterNs(shutterNs: number): string {
    if (!Number.isFinite(shutterNs) || shutterNs <= 0) {
      return '—';
    }
    if (shutterNs >= 1000000000) {
      return `${(shutterNs / 1000000000).toFixed(1)} s`;
    }
    const denominator = Math.round(1000000000 / shutterNs);
    return denominator > 0 ? `1/${denominator} s` : '—';
  }

  private formatAperture(value: number): string {
    return Number.isFinite(value) && value > 0 ? `f/${value.toFixed(1)}` : '—';
  }

  private formatFocalLength(value: number): string {
    return Number.isFinite(value) && value > 0 ? `${value.toFixed(1)} mm` : '—';
  }

  private formatZoom(value: number): string {
    if (!Number.isFinite(value) || value <= 0 || Math.abs(value - 1) <= 0.001) {
      return '—';
    }
    return `${value.toFixed(2)}×`;
  }

  private formatEv(): string {
    const info = this.shotInfo;
    if (!info.hasExposureCompensation || !Number.isFinite(info.exposureCompensation)) {
      return '—';
    }
    const ev = info.exposureCompensation;
    return `${ev >= 0 ? '+' : ''}${ev.toFixed(1)} EV`;
  }

  private cameraLabel(): string {
    const info = this.shotInfo;
    const make = info.make.trim();
    const model = info.model.trim();
    if (make.length > 0 && model.length > 0) {
      return `${make} ${model}`;
    }
    if (make.length > 0) {
      return make;
    }
    if (model.length > 0) {
      return model;
    }
    return info.device.length > 0 ? info.device : '—';
  }

  private resolutionLabel(): string {
    const current = this.entry;
    if (current !== null && current.width > 0 && current.height > 0) {
      return `${current.width} × ${current.height}`;
    }
    if (this.shotInfo.pixelWidth > 0 && this.shotInfo.pixelHeight > 0) {
      return `${this.shotInfo.pixelWidth} × ${this.shotInfo.pixelHeight}`;
    }
    return '—';
  }

  // ---------------- UI ----------------

  @Builder
  TopBar() {
    Row({ space: 4 }) {
      Text('返回')
        .fontSize(13)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 12, right: 10, top: 8, bottom: 8 })
        .onClick(() => {
          router.back();
        })

      Text(this.entry !== null ? this.entry.displayName : '查看器')
        .fontSize(14)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
        .layoutWeight(1)

      Text('分享')
        .fontSize(12)
        .fontColor(this.sharing ? Theme.TEXT_MUTED : Theme.ACCENT_CYAN)
        .padding({ left: 6, right: 6, top: 8, bottom: 8 })
        .accessibilityText('分享当前照片')
        .onClick(() => {
          if (!this.sharing) {
            this.shareCurrent();
          }
        })
      Text(this.isFavoriteActive() ? '♥' : '♡')
        .fontSize(18)
        .fontColor(this.isFavoriteActive() ? Theme.RECORD : Theme.TEXT_SECONDARY)
        .padding({ left: 6, right: 6, top: 4, bottom: 4 })
        .accessibilityText(this.isFavoriteActive() ? '取消收藏' : '收藏')
        .onClick(() => {
          if (!this.favoriteBusy) {
            this.toggleFavorite();
          }
        })
      if (this.entry !== null && !this.entry.isVideo) {
        Text('编辑')
          .fontSize(12)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ left: 6, right: 6, top: 8, bottom: 8 })
          .onClick(() => {
            this.openEditor();
          })
      }
      Text('信息')
        .fontSize(12)
        .fontColor(this.showInfo ? Theme.ACCENT_PURPLE : Theme.TEXT_SECONDARY)
        .padding({ left: 6, right: 6, top: 8, bottom: 8 })
        .onClick(() => {
          this.showInfo = !this.showInfo;
        })
      Text('删除')
        .fontSize(12)
        .fontColor(Theme.DANGER)
        .padding({ left: 6, right: 8, top: 8, bottom: 8 })
        .onClick(() => {
          this.confirmDelete();
        })
    }
    .width('100%')
    .height(54 + this.safeTop)
    .padding({ left: 4 + this.safeLeft, right: 4 + this.safeRight, top: this.safeTop })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  VideoPlaceholder() {
    Column({ space: 12 }) {
      Stack({ alignContent: Alignment.Center }) {
        Circle({ width: 74, height: 74 })
          .fill(Theme.SURFACE_HIGH)
          .stroke(Theme.BORDER)
          .strokeWidth(1)
        Path({ width: 22, height: 28, commands: 'M0 0 L0 28 L22 14 Z' })
          .fill(Theme.ACCENT_CYAN)
      }
      Text('视频')
        .fontSize(18)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
      if (this.entry !== null && this.entry.duration > 0) {
        Text(`时长 ${Format.duration(this.entry.duration)}`)
          .fontSize(12)
          .fontColor(Theme.TEXT_SECONDARY)
      }
      Text('首版查看器以内置图片浏览为主；视频可尝试交给系统播放器。')
        .fontSize(11)
        .fontColor(Theme.TEXT_MUTED)
        .textAlign(TextAlign.Center)
        .lineHeight(17)
        .padding({ left: 24, right: 24 })
      Button('用系统播放器打开')
        .type(ButtonType.Capsule)
        .fontSize(13)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .height(38)
        .padding({ left: 18, right: 18 })
        .onClick(() => {
          this.openVideoExternally();
        })
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
  }

  @Builder
  InfoSectionTitle(title: string) {
    Text(title)
      .fontSize(11)
      .fontWeight(FontWeight.Medium)
      .fontColor(Theme.ACCENT_CYAN)
      .width('100%')
      .margin({ top: 8, bottom: 2 })
  }

  @Builder
  InfoRow(label: string, value: string) {
    Row() {
      Text(label)
        .fontSize(11)
        .fontColor(Theme.TEXT_MUTED)
        .width(72)
      Text(value)
        .fontSize(12)
        .fontColor(Theme.TEXT)
        .layoutWeight(1)
        .maxLines(2)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
    }
    .width('100%')
    .padding({ top: 4, bottom: 4 })
  }

  @Builder
  InfoPanel() {
    Scroll() {
      Column({ space: 2 }) {
        this.InfoSectionTitle('文件')
        this.InfoRow('文件名', this.entry !== null && this.entry.displayName.length > 0
          ? this.entry.displayName : '—')
        this.InfoRow('类型', this.entry !== null && this.entry.isVideo ? '视频' : '照片')
        this.InfoRow('分辨率', this.resolutionLabel())
        this.InfoRow('文件大小', this.entry !== null && this.entry.sizeBytes > 0
          ? Format.bytes(this.entry.sizeBytes) : '—')
        this.InfoRow('加入时间', this.entry !== null && this.entry.dateAdded > 0
          ? Format.dateTime(this.entry.dateAdded) : '—')
        this.InfoRow('拍摄时间', this.shotInfo.capturedAt > 0
          ? Format.dateTime(this.shotInfo.capturedAt) : '—')

        this.InfoSectionTitle('拍摄')
        this.InfoRow('相机', this.cameraLabel())
        this.InfoRow('镜头', this.shotInfo.lens.length > 0 ? this.shotInfo.lens : '—')
        this.InfoRow('ISO', this.shotInfo.iso > 0 ? `${this.shotInfo.iso}` : '—')
        this.InfoRow('快门', this.formatShutterNs(this.shotInfo.shutterNs))
        this.InfoRow('光圈', this.formatAperture(this.shotInfo.aperture))
        this.InfoRow('焦距', this.formatFocalLength(this.shotInfo.focalLengthMm))
        this.InfoRow('变焦', this.formatZoom(this.shotInfo.zoomRatio))
        this.InfoRow('曝光补偿', this.formatEv())
        this.InfoRow('白平衡', this.shotInfo.whiteBalanceKelvin > 0
          ? `${this.shotInfo.whiteBalanceKelvin}K` : '—')
        this.InfoRow('闪光灯', this.shotInfo.flash < 0 ? '—' : (this.shotInfo.flash === 1 ? '开启' : '关闭'))
        this.InfoRow('对焦距离', this.shotInfo.focusDistance > 0
          ? `${this.shotInfo.focusDistance.toFixed(2)} m` : '—')
        this.InfoRow('LUT', this.shotInfo.lut.length > 0 ? this.shotInfo.lut : '—')
        this.InfoRow('平化 Profile', this.shotInfo.flatProfile < 0
          ? '—' : (this.shotInfo.flatProfile === 1 ? '是' : '否'))

        this.InfoSectionTitle('其他')
        this.InfoRow('方向', this.shotInfo.orientation > 0 ? `${this.shotInfo.orientation}` : '—')
        this.InfoRow('GPS', this.shotInfo.hasGps
          ? `${this.shotInfo.gpsLatitude.toFixed(5)}, ${this.shotInfo.gpsLongitude.toFixed(5)}` : '—')
        this.InfoRow('收藏', this.favoriteLabel())
        this.InfoRow('拍摄信息', this.shotInfo.hasSidecar ? '旁车 / LC_META 已读取' : '未找到旁车（仅 EXIF）')
        Text('提示：大图按最长边 2048 采样显示；LumaCamera 的沙箱旁车受系统隔离，' +
          '相册仅能读取 EXIF UserComment 中的 LC_META 或可访问的同名 .meta.json。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
          .margin({ top: 6 })
      }
      .width('100%')
      .alignItems(HorizontalAlign.Start)
      .padding({ left: 16 + this.safeLeft, right: 16 + this.safeRight, top: 8, bottom: this.safeBottom + 12 })
    }
    .width('100%')
    .constraintSize({ maxHeight: 340 })
    .scrollBar(BarState.Auto)
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  ContentArea() {
    Stack() {
      if (this.pixelMap !== null) {
        Image(this.pixelMap)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Contain)
          .scale({ x: this.zoomScale, y: this.zoomScale })
          .translate({ x: this.offsetX, y: this.offsetY })
          .onError(() => {
            this.enableFallback();
          })
      } else if (this.fallbackUri.length > 0) {
        Image(this.fallbackUri)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Contain)
          .scale({ x: this.zoomScale, y: this.zoomScale })
          .translate({ x: this.offsetX, y: this.offsetY })
          .draggable(false)
          .onError(() => {
            this.onFallbackError();
          })
      } else if (this.entry !== null && this.entry.isVideo) {
        this.VideoPlaceholder()
      } else if (!this.loading && this.errorMessage.length === 0) {
        Text('无法显示该图片')
          .fontSize(13)
          .fontColor(Theme.TEXT_SECONDARY)
      }

      if (this.loading) {
        Column({ space: 10 }) {
          LoadingProgress()
            .width(34)
            .height(34)
            .color(Theme.ACCENT_CYAN)
          Text('加载大图中…')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
      }

      if (this.errorMessage.length > 0) {
        Column({ space: 12 }) {
          Text('图片加载失败')
            .fontSize(15)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text(this.errorMessage)
            .fontSize(12)
            .fontColor(Theme.TEXT_SECONDARY)
            .textAlign(TextAlign.Center)
            .lineHeight(18)
          Button('重试')
            .type(ButtonType.Capsule)
            .fontSize(13)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .height(36)
            .onClick(() => {
              this.loadCurrent();
            })
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .padding(24)
      }

      if (this.totalCount > 1) {
        Column() {
          Row({ space: 8 }) {
            Text(`${this.currentIndex + 1} / ${this.totalCount}`)
              .fontSize(10)
              .fontColor(Theme.TEXT)
              .backgroundColor('#99000000')
              .borderRadius(9)
              .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            Text('左右滑动切换 · 双击缩放')
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
          }
          .padding({ bottom: 10 })
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.End)
        .hitTestBehavior(HitTestMode.Transparent)
      }
    }
    .width('100%')
    .height('100%')
    .clip(true)
    .backgroundColor('#08090C')
    .onAreaChange((oldValue: Area, newValue: Area) => {
      if (typeof newValue.width === 'number' && typeof newValue.height === 'number') {
        this.viewWidth = newValue.width;
        this.viewHeight = newValue.height;
        this.clampOffsets();
      }
    })
    .gesture(
      GestureGroup(GestureMode.Parallel,
        PinchGesture({ fingers: 2 })
          .onActionStart(() => {
            this.startScale = this.zoomScale;
          })
          .onActionUpdate((event: GestureEvent) => {
            this.zoomScale = clamp(this.startScale * event.scale, 1, MAX_ZOOM_SCALE, 1);
            this.clampOffsets();
          })
          .onActionEnd(() => {
            if (this.zoomScale <= 1.05) {
              this.resetTransform();
            } else {
              this.clampOffsets();
            }
          }),
        PanGesture({ fingers: 1, direction: PanDirection.All, distance: 6 })
          .onActionStart(() => {
            this.startOffsetX = this.offsetX;
            this.startOffsetY = this.offsetY;
          })
          .onActionUpdate((event: GestureEvent) => {
            if (this.zoomScale > 1.02) {
              this.offsetX = this.startOffsetX + event.offsetX;
              this.offsetY = this.startOffsetY + event.offsetY;
              this.clampOffsets();
            }
          })
          .onActionEnd((event: GestureEvent) => {
            if (this.zoomScale <= 1.02) {
              if (event.offsetX <= -80 && this.currentIndex + 1 < this.entries.length) {
                this.switchTo(this.currentIndex + 1);
              } else if (event.offsetX >= 80 && this.currentIndex > 0) {
                this.switchTo(this.currentIndex - 1);
              }
            } else {
              this.clampOffsets();
            }
          }),
        TapGesture({ count: 2 })
          .onAction(() => {
            if (this.pixelMap === null && this.fallbackUri.length === 0) {
              return;
            }
            if (this.zoomScale > 1.05) {
              this.resetTransform();
            } else {
              this.zoomScale = DOUBLE_TAP_SCALE;
              this.offsetX = 0;
              this.offsetY = 0;
              this.clampOffsets();
            }
          })
      )
    )
  }

  build() {
    Column() {
      this.TopBar()
      Column() {
        this.ContentArea()
      }
      .width('100%')
      .layoutWeight(1)
      if (this.showInfo) {
        this.InfoPanel()
      }

      if (this.deleting) {
        Row({ space: 10 }) {
          LoadingProgress()
            .width(16)
            .height(16)
            .color(Theme.ACCENT_CYAN)
          Text('正在移入回收站…')
            .fontSize(11)
            .fontColor(Theme.TEXT)
        }
        .width('100%')
        .height(40)
        .justifyContent(FlexAlign.Center)
        .backgroundColor(Theme.SURFACE)
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}
