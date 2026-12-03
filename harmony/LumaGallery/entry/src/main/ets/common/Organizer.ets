import { common } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { image } from '@kit.ImageKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { faceDetector } from '@kit.CoreVisionKit';
import { CancelToken, delay, describeError, isCancelledError, withTimeout } from './Async';
import { FaceAnalyzer } from './FaceAnalyzer';
import {
  FaceFeature,
  FacePerson,
  FacePersonSnapshot,
  FacePersonStore,
  FaceScanWatermark,
  ObservedFace,
  watermarkHasValue
} from './FacePersonStore';
import { Logger } from './Logger';
import { MediaLib } from './MediaLib';
import {
  AlbumKind,
  CleanupReason,
  CleanupSuggestion,
  DuplicateGroup,
  EventGroup,
  FACE_STATUS_OK,
  FACE_STATUS_PARTIAL,
  FACE_STATUS_SKIPPED,
  FACE_STATUS_UNAVAILABLE,
  MediaEntry,
  MediaFilterKind,
  OrganizeResult,
  SCAN_MODE_DEEP,
  SCAN_MODE_INCREMENTAL,
  SCAN_MODE_QUICK,
  SCAN_MODE_QUICK_INCREMENTAL,
  ScanOptions,
  ScanProgress,
  SmartAlbum,
  defaultScanOptions,
  isIncrementalScanMode,
  isQuickScanMode,
  scanOptionsForMode
} from './Types';

/** 缓存版本：持久人物库/增量扫描/人物相册 id/场景分类变化后递增。 */
const CACHE_VERSION: number = 4;
const CACHE_FILENAME: string = 'organizer_cache.json';
const CACHE_MAX_BYTES: number = 16 * 1024 * 1024;
/** 与 Android AutoOrganizer.MAX_CLEANUP_ITEMS 对齐；重复组不再另设数量上限。 */
const MAX_CLEANUP_ITEMS: number = 2000;
const MAX_EVENTS: number = 100;
const DAY_MS: number = 24 * 60 * 60 * 1000;
const DUPLICATE_YIELD_INTERVAL: number = 150;

/** 全量/增量查询上限（与 Android 一致：全量最多 5 万张图片）。 */
const MAX_IMAGES: number = 50000;
const MAX_VIDEOS: number = 5000;

/** 端侧人脸检测：初始化看门狗、连续失败上限与观测上限。 */
const FACE_INIT_TIMEOUT_MS: number = 5000;
const MAX_FACE_FAILURES: number = 5;
const MAX_FACE_OBSERVATIONS: number = 50000;
/** 人脸检测专用采样最长边：真实正脸在 768 以下容易漏检，取 1024。 */
const FACE_DETECTION_MAX_DIM: number = 1024;

/** 增量水位可靠性：大量已分析照片再次出现时回退全量。 */
const INCREMENTAL_FALLBACK_MIN_ALREADY_ANALYZED: number = 200;
const INCREMENTAL_FALLBACK_ALREADY_PERCENT: number = 30;
/** 超过该数量时跳过“已删除成员”校验，避免只验证一部分 URI 后误删其余成员。 */
const MAX_VERIFY_KNOWN_URIS: number = 20000;

/** 单个智能相册最多保存的 URI 数量，与 Android AutoOrganizer.MAX_ALBUM_IDS 对齐。 */
const MAX_ALBUM_URIS: number = 5000;
const MAX_PERSON_ALBUM_URIS: number = 100;
const MAX_SMART_ALBUMS: number = 120;

/**
 * 截图兜底判定：常见手机/平板屏幕长宽比（长边/短边）。
 * 与 Android MediaClassifier.SCREEN_ASPECT_RATIOS 对齐，仅在文件名/路径未命中、
 * 且确认没有相机 EXIF 时使用，避免把普通相机照片误判为截图。
 */
const SCREEN_ASPECT_TOLERANCE: number = 0.05;
const SCREEN_ASPECT_RATIOS: number[] = [
  16.0 / 9.0,
  16.0 / 10.0,
  18.0 / 9.0,
  18.5 / 9.0,
  19.0 / 9.0,
  19.5 / 9.0,
  20.0 / 9.0,
  21.0 / 9.0,
  4.0 / 3.0,
  3.0 / 2.0
];
/** 相机默认文件名前缀：EXIF 被剥离时作为第二道保守信号。 */
const CAMERA_FILE_PREFIXES: string[] = [
  'img_', 'img-', 'dsc', 'dscf', 'dscn', 'pxl_', 'mvimg_', 'vid_',
  'pano_', 'gopr', 'g0', 'dji_', 'photo_'
];

/** 场景启发式阈值（与 Android MediaClassifier/AutoOrganizer 对齐，仅作实验性分类）。 */
const NATURE_MIN_GREEN_RATIO: number = 0.30;
const NATURE_MIN_SATURATION: number = 0.28;
const NATURE_MIN_LUMA: number = 0.25;
const NIGHT_MAX_LUMA: number = 0.22;
const NIGHT_MIN_DARK_RATIO: number = 0.55;
const FOOD_MIN_WARM_RATIO: number = 0.45;
const FOOD_MIN_SATURATION: number = 0.30;
const FOOD_MIN_LUMA: number = 0.25;
const FOOD_MAX_LUMA: number = 0.80;
const CITY_MIN_EDGE_DENSITY: number = 0.12;
const CITY_MIN_LUMA: number = 0.20;
const CITY_MAX_DARK_RATIO: number = 0.55;
const SUNSET_MIN_WARM_RATIO: number = 0.28;
const SUNSET_MIN_HIGH_LUMA_RATIO: number = 0.10;
const SUNSET_MIN_SKY_RATIO: number = 0.12;
const SNOW_MIN_LUMA: number = 0.68;
const SNOW_MAX_SATURATION: number = 0.14;
const SNOW_MIN_HIGH_LUMA_RATIO: number = 0.45;
const SNOW_MIN_EDGE_DENSITY: number = 0.04;
/** 文档/白板：高亮背景 + 低饱和（与 Android MediaClassifier 常量一致）。 */
const DOCUMENT_MIN_LUMA: number = 0.72;
const DOCUMENT_MIN_HIGH_LUMA_RATIO: number = 0.45;
const DOCUMENT_MAX_SATURATION: number = 0.12;

/** 单张图片的像素统计（0..1），只用于实验性场景/文档相册。 */
interface ImageStats {
  valid: boolean;
  meanLuma: number;
  meanSaturation: number;
  highLumaRatio: number;
  greenRatio: number;
  warmRatio: number;
  darkRatio: number;
  /** 采样点右侧亮度差超过阈值的比例（城市/建筑启发式）。 */
  edgeDensity: number;
  /** 上三分之一天空蓝像素比例（日落启发式）。 */
  skyRatio: number;
}

/** 扫描期间的单条图片分析结果，不写入缓存。 */
interface HashRecord {
  hash: Uint8Array;
  blurScore: number;
  width: number;
  height: number;
  sizeBytes: number;
  stats: ImageStats;
  /** 文件名/屏幕比例+无相机 EXIF 判定出的截图；供场景相册排除截图。 */
  screenshot: boolean;
}

interface ImageAnalyzeOutcome {
  record: HashRecord;
  faceFailed: boolean;
  features: FaceFeature[];
}

interface AnalyzeBatchResult {
  records: Map<string, HashRecord>;
  observations: ObservedFace[];
  failedCount: number;
  faceFailures: number;
  faceDetectedPhotos: number;
  faceDisabled: boolean;
}

function popcount8(value: number): number {
  let v = value & 0xff;
  v = v - ((v >> 1) & 0x55);
  v = (v & 0x33) + ((v >> 2) & 0x33);
  return (v + (v >> 4)) & 0x0f;
}

function emptyStats(): ImageStats {
  const stats: ImageStats = {
    valid: false,
    meanLuma: 0,
    meanSaturation: 0,
    highLumaRatio: 0,
    greenRatio: 0,
    warmRatio: 0,
    darkRatio: 0,
    edgeDensity: 0,
    skyRatio: 0
  };
  return stats;
}

function setToArray(source: Set<string>): string[] {
  const result: string[] = [];
  source.forEach((value: string) => {
    result.push(value);
  });
  return result;
}

function maxDateAdded(entries: MediaEntry[]): number {
  let max = 0;
  for (let i = 0; i < entries.length; i++) {
    if (entries[i].dateAdded > max) {
      max = entries[i].dateAdded;
    }
  }
  return max;
}

function maxDateModified(entries: MediaEntry[]): number {
  let max = 0;
  for (let i = 0; i < entries.length; i++) {
    const value = entries[i].dateModified ?? 0;
    if (value > max) {
      max = value;
    }
  }
  return max;
}

/**
 * 端侧自动整理算法（与 Android shared/organize 语义对齐）：
 * - 全量/快速增量/深度增量/完整重扫四种模式；
 * - 持久人物库（FacePersonStore）保存稳定人物 id、名称、手动归属与扫描水位；
 * - 深度模式用 CoreVisionKit faceDetector + 16×16 embedding 匹配持久人物；
 * - 场景相册仍由像素统计启发式生成，人物/场景均标注实验性。
 *
 * 所有耗时步骤都按条目/行批次检查 CancelToken，扫描可随时取消。
 */
export class Organizer {
  // ---------------- 纯算法 ----------------

  /** dHash：缩放到 9×8 灰度，比较每行相邻像素，得到 64bit（存 8 字节）。 */
  static dHash(gray: Uint8Array, width: number, height: number): Uint8Array {
    if (!Number.isInteger(width) || !Number.isInteger(height) || width < 2 || height < 1) {
      throw new Error('dHash 输入尺寸非法');
    }
    if (gray.length < width * height) {
      throw new Error('dHash 灰度缓冲区过小');
    }
    const small = Organizer.resizeGray(gray, width, height, 9, 8);
    const hash = new Uint8Array(8);
    for (let y = 0; y < 8; y++) {
      for (let x = 0; x < 8; x++) {
        const left = small[y * 9 + x];
        const right = small[y * 9 + x + 1];
        if (left > right) {
          const bitIndex = y * 8 + x;
          hash[bitIndex >> 3] = hash[bitIndex >> 3] | (1 << (bitIndex & 7));
        }
      }
    }
    return hash;
  }

  /** 汉明距离；长度不一致视为不可比较（返回 64）。 */
  static hamming(a: Uint8Array, b: Uint8Array): number {
    if (a.length !== b.length || a.length === 0) {
      return 64;
    }
    let distance = 0;
    for (let i = 0; i < a.length; i++) {
      distance += popcount8(a[i] ^ b[i]);
    }
    return distance;
  }

  /** RGBA8888 → 灰度（整数权重，避免浮点误差）。 */
  static grayscale(buffer: ArrayBuffer, width: number, height: number): Uint8Array {
    if (!Number.isInteger(width) || !Number.isInteger(height) || width <= 0 || height <= 0) {
      throw new Error('灰度转换尺寸非法');
    }
    const bytes = new Uint8Array(buffer);
    if (bytes.length < width * height * 4) {
      throw new Error('RGBA 缓冲区大小不足');
    }
    const gray = new Uint8Array(width * height);
    for (let i = 0; i < width * height; i++) {
      const offset = i * 4;
      gray[i] = (77 * bytes[offset] + 150 * bytes[offset + 1] + 29 * bytes[offset + 2]) >> 8;
    }
    return gray;
  }

  /** Laplacian 方差：值越低越模糊。返回 0 表示图像过小或无法评估。 */
  static laplacianVariance(gray: Uint8Array, width: number, height: number): number {
    if (!Number.isInteger(width) || !Number.isInteger(height) || width < 3 || height < 3) {
      return 0;
    }
    if (gray.length < width * height) {
      return 0;
    }
    let sum = 0;
    let sumSquares = 0;
    let count = 0;
    for (let y = 1; y < height - 1; y++) {
      const row = y * width;
      for (let x = 1; x < width - 1; x++) {
        const index = row + x;
        const lap = 4 * gray[index] - gray[index - 1] - gray[index + 1] -
          gray[index - width] - gray[index + width];
        sum += lap;
        sumSquares += lap * lap;
        count++;
      }
    }
    if (count === 0) {
      return 0;
    }
    const mean = sum / count;
    const variance = sumSquares / count - mean * mean;
    return variance > 0 ? variance : 0;
  }

  /**
   * 截图判定（同步部分）：文件名包含 screenshot / 截屏 / 截图，视频不参与。
   * HarmonyOS Stage 模型不暴露 relative_path/bucket 名，因此路径信号退化为 displayName；
   * 屏幕比例兜底需要读取 EXIF，见 detectScreenshot。
   */
  static isScreenshot(entry: MediaEntry): boolean {
    if (entry.isVideo) {
      return false;
    }
    const name = entry.displayName.toLowerCase();
    const hints: string[] = ['screenshot', 'screen_shot', '截屏', '截图', '录屏', 'game', '游戏', 'xbox', 'steam'];
    for (let i = 0; i < hints.length; i++) {
      if (name.indexOf(hints[i]) >= 0) {
        return true;
      }
    }
    return false;
  }

  /**
   * 人脸扫描专用：游戏截图/录屏常为屏幕比例且没有相机文件名前缀。
   * 这类图不参与人物归类，避免游戏角色/CG 被归入真实人物。
   */
  static isLikelyScreenOrGameForFace(entry: MediaEntry, width: number, height: number): boolean {
    if (entry.isVideo || Organizer.isScreenshot(entry)) {
      return true;
    }
    return Organizer.matchesScreenAspect(width, height) &&
      !Organizer.hasCameraLikeFileName(entry.displayName);
  }

  /** 长边/短边是否接近常见手机/平板屏幕比例。 */
  static matchesScreenAspect(width: number, height: number): boolean {
    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) {
      return false;
    }
    const ratio = Math.max(width, height) / Math.min(width, height);
    for (let i = 0; i < SCREEN_ASPECT_RATIOS.length; i++) {
      if (Math.abs(ratio - SCREEN_ASPECT_RATIOS[i]) <= SCREEN_ASPECT_TOLERANCE) {
        return true;
      }
    }
    return false;
  }

  /**
   * 相机默认文件名（IMG_/DSC/PXL_ 等）视为“像相机拍摄”的保守信号。
   * 这类文件即使 EXIF 被剥离、比例恰好接近屏幕，也不走屏幕比例兜底。
   */
  private static hasCameraLikeFileName(name: string): boolean {
    const lower = name.toLowerCase();
    for (let i = 0; i < CAMERA_FILE_PREFIXES.length; i++) {
      if (lower.indexOf(CAMERA_FILE_PREFIXES[i]) === 0) {
        return true;
      }
    }
    return false;
  }

  /**
   * 截图判定（分析阶段）：文件名命中，或“屏幕比例 + 无相机 EXIF”兜底。
   * Harmony 媒体库不暴露 EXIF 相机标记，需逐张读取 Make/Model/曝光等字段；
   * 读取失败/未知时按“可能是相机照片”处理，宁可漏报也不误判普通照片。
   */
  private static async detectScreenshot(lib: MediaLib, entry: MediaEntry,
    width: number, height: number): Promise<boolean> {
    if (Organizer.isScreenshot(entry)) {
      return true;
    }
    if (entry.isVideo || !Organizer.matchesScreenAspect(width, height)) {
      return false;
    }
    if (Organizer.hasCameraLikeFileName(entry.displayName)) {
      return false;
    }
    try {
      const hasCameraExif = await lib.hasCameraExif(entry.uri);
      return !hasCameraExif;
    } catch (err) {
      // EXIF 未读取成功时保持保守：不把这张照片标记为截图。
      return false;
    }
  }

  /** 分析结果存在时使用 EXIF 增强判定；未分析到的图片退回文件名启发式。 */
  private static isScreenshotFor(entry: MediaEntry, records: Map<string, HashRecord>): boolean {
    const record = records.get(entry.uri);
    if (record !== undefined) {
      return record.screenshot;
    }
    return Organizer.isScreenshot(entry);
  }

  /**
   * 像素统计启发式：亮度/饱和度/绿色占比/暖色占比/暗部占比/边缘密度/天空占比。
   * 与 Android MediaClassifier.computeStats 对齐，超大图按固定步长抽样。
   */
  static computeStats(buffer: ArrayBuffer, width: number, height: number): ImageStats {
    if (!Number.isInteger(width) || !Number.isInteger(height) || width <= 0 || height <= 0) {
      return emptyStats();
    }
    const bytes = new Uint8Array(buffer);
    const total = width * height;
    if (bytes.length < total * 4) {
      return emptyStats();
    }
    const step = Math.max(1, Math.floor(total / 200000));
    const topThird = Math.floor(height / 3);
    let count = 0;
    let lumaSum = 0;
    let saturationSum = 0;
    let highLumaCount = 0;
    let greenCount = 0;
    let warmCount = 0;
    let darkCount = 0;
    let edgeCount = 0;
    let edgeSamples = 0;
    let skyCount = 0;
    let skySamples = 0;
    for (let index = 0; index < total; index += step) {
      const offset = index * 4;
      const r = bytes[offset] / 255;
      const g = bytes[offset + 1] / 255;
      const b = bytes[offset + 2] / 255;
      const luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
      lumaSum += luma;
      if (luma >= 0.80) {
        highLumaCount++;
      }
      if (luma < 0.25) {
        darkCount++;
      }
      const maxChannel = Math.max(r, Math.max(g, b));
      const minChannel = Math.min(r, Math.min(g, b));
      const saturation = maxChannel <= 0 ? 0 : (maxChannel - minChannel) / maxChannel;
      saturationSum += saturation;
      if (g > 0.18 && g > r * 1.12 && g > b * 1.12) {
        greenCount++;
      }
      if (r > 0.25 && r > b * 1.15 && r >= g * 1.02) {
        warmCount++;
      }
      // 天空：只看上三分之一，蓝色明显占优且不过暗（日落/晚霞启发式）。
      const x = index % width;
      const y = Math.floor(index / width);
      if (y < topThird) {
        skySamples++;
        if (b > 0.35 && b > r * 1.05 && b > g * 0.95 && luma > 0.30) {
          skyCount++;
        }
      }
      // 边缘密度：与右侧下一个采样点亮度差超过阈值（城市/建筑启发式）。
      const rightIndex = index + step;
      if (x + step < width && rightIndex < total) {
        const rightOffset = rightIndex * 4;
        const rr = bytes[rightOffset] / 255;
        const rg = bytes[rightOffset + 1] / 255;
        const rb = bytes[rightOffset + 2] / 255;
        const rightLuma = 0.2126 * rr + 0.7152 * rg + 0.0722 * rb;
        if (Math.abs(luma - rightLuma) > 0.12) {
          edgeCount++;
        }
        edgeSamples++;
      }
      count++;
    }
    if (count === 0) {
      return emptyStats();
    }
    const stats: ImageStats = {
      valid: true,
      meanLuma: lumaSum / count,
      meanSaturation: saturationSum / count,
      highLumaRatio: highLumaCount / count,
      greenRatio: greenCount / count,
      warmRatio: warmCount / count,
      darkRatio: darkCount / count,
      edgeDensity: edgeSamples > 0 ? edgeCount / edgeSamples : 0,
      skyRatio: skySamples > 0 ? skyCount / skySamples : 0
    };
    return stats;
  }

  /** 文档/白板启发式：高亮背景 + 低饱和；截图命中时优先按截图归类。 */
  private static isDocumentLike(stats: ImageStats): boolean {
    return stats.valid && stats.meanLuma >= DOCUMENT_MIN_LUMA &&
      stats.highLumaRatio >= DOCUMENT_MIN_HIGH_LUMA_RATIO &&
      stats.meanSaturation <= DOCUMENT_MAX_SATURATION;
  }

  /** 事件聚类：按时间排序；时间间隔或（有 GPS 时）与最近一个 GPS 点的距离超阈值时切分。 */
  static clusterEvents(entries: MediaEntry[], options: ScanOptions): EventGroup[] {
    const gapMs = options.eventGapMs > 0 ? options.eventGapMs : 6 * 60 * 60 * 1000;
    const gpsKm = options.gpsDistanceKm > 0 ? options.gpsDistanceKm : 5;
    const sorted: MediaEntry[] = entries.slice(0);
    sorted.sort((a: MediaEntry, b: MediaEntry): number => a.dateAdded - b.dateAdded);

    const groups: EventGroup[] = [];
    let current: MediaEntry[] = [];
    let lastGpsLat: number | undefined = undefined;
    let lastGpsLon: number | undefined = undefined;

    for (let i = 0; i < sorted.length; i++) {
      const entry = sorted[i];
      if (entry.dateAdded <= 0) {
        continue;
      }
      if (current.length === 0) {
        current.push(entry);
        if (Organizer.hasGps(entry)) {
          lastGpsLat = entry.latitude;
          lastGpsLon = entry.longitude;
        }
        continue;
      }
      const prev = current[current.length - 1];
      const gap = entry.dateAdded - prev.dateAdded;
      let split = gap < 0 || gap > gapMs;
      if (!split && Organizer.hasGps(entry) && lastGpsLat !== undefined && lastGpsLon !== undefined) {
        const lat = entry.latitude ?? 0;
        const lon = entry.longitude ?? 0;
        if (Organizer.distanceKm(lastGpsLat, lastGpsLon, lat, lon) > gpsKm) {
          split = true;
        }
      }
      if (split) {
        Organizer.pushEvent(groups, current);
        current = [entry];
        lastGpsLat = undefined;
        lastGpsLon = undefined;
      } else {
        current.push(entry);
      }
      if (Organizer.hasGps(entry)) {
        lastGpsLat = entry.latitude;
        lastGpsLon = entry.longitude;
      }
    }
    Organizer.pushEvent(groups, current);

    groups.sort((a: EventGroup, b: EventGroup): number => b.startMs - a.startMs);
    return groups.length > MAX_EVENTS ? groups.slice(0, MAX_EVENTS) : groups;
  }

  // ---------------- 扫描入口 ----------------

  /**
   * 扫描媒体库并生成整理结果。
   *
   * mode:
   * - quick：完整快速扫描（快速增量回退用）；
   * - deep：完整深度重扫；
   * - quick_incremental：只处理新增/变化照片，不检测人脸；
   * - incremental：只对新照片检测人脸并合并持久人物库。
   *
   * 增量没有有效水位/缓存损坏/大量已分析照片重复出现时自动回退全量，并在进度中提示。
   */
  static async scan(lib: MediaLib, context: common.UIAbilityContext, options: ScanOptions,
    token: CancelToken,
    onProgress?: (progress: ScanProgress) => void): Promise<OrganizeResult> {
    const safe = Organizer.sanitizeOptions(options);
    const store = FacePersonStore.forContext(context);
    if (isIncrementalScanMode(safe.mode)) {
      const quick = safe.mode === SCAN_MODE_QUICK_INCREMENTAL;
      const cached = await Organizer.loadCache(context);
      const snapshot = await store.snapshot();
      const fallbackMode = quick ? SCAN_MODE_QUICK : SCAN_MODE_DEEP;
      if (cached === undefined) {
        const reason = `整理缓存不可用，已回退${quick ? '快速' : '深度'}扫描`;
        Organizer.report(onProgress, 'querying', 0, 0, reason);
        return Organizer.runFullScan(
          lib, context, store, scanOptionsForMode(fallbackMode), token, onProgress
        );
      }
      if (!watermarkHasValue(snapshot.watermark)) {
        const reason = `缺少扫描水位，已回退${quick ? '快速' : '深度'}扫描`;
        Organizer.report(onProgress, 'querying', 0, 0, reason);
        return Organizer.runFullScan(
          lib, context, store, scanOptionsForMode(fallbackMode), token, onProgress
        );
      }
      if (safe.mode === SCAN_MODE_INCREMENTAL && !snapshot.fullScanCompleted) {
        const reason = '首次深度续扫缺少人脸基线，已回退深度扫描';
        Organizer.report(onProgress, 'querying', 0, 0, reason);
        return Organizer.runFullScan(
          lib, context, store, scanOptionsForMode(SCAN_MODE_DEEP), token, onProgress
        );
      }
      return Organizer.runIncrementalScan(
        lib, context, store, safe, token, onProgress, cached, snapshot
      );
    }
    return Organizer.runFullScan(lib, context, store, safe, token, onProgress);
  }

  // ---------------- 完整扫描 ----------------

  private static async runFullScan(lib: MediaLib, context: common.UIAbilityContext,
    store: FacePersonStore, safe: ScanOptions, token: CancelToken,
    onProgress?: (progress: ScanProgress) => void): Promise<OrganizeResult> {
    const quick = isQuickScanMode(safe.mode);
    const startedAt = Date.now();
    let totalCount = 0;
    try {
      totalCount = await lib.countMedia();
    } catch (err) {
      Logger.warn(`统计媒体总数失败，将按上限扫描: ${describeError(err as Error)}`);
      totalCount = 0;
    }
    token.throwIfCancelled();

    const seenUris: Set<string> = new Set<string>();
    const images = await Organizer.collectMedia(
      lib, MediaFilterKind.IMAGES, safe.maxItems, token, onProgress, seenUris
    );
    token.throwIfCancelled();
    const videos = await Organizer.collectMedia(
      lib, MediaFilterKind.VIDEOS, MAX_VIDEOS, token, onProgress, seenUris
    );
    token.throwIfCancelled();

    let faceInitialized = false;
    if (!quick) {
      faceInitialized = await Organizer.initFaceService();
    }
    let batch: AnalyzeBatchResult;
    try {
      batch = await Organizer.analyzeImages(
        lib, images, safe.analysisMaxDim, faceInitialized, token, onProgress
      );
    } finally {
      if (faceInitialized) {
        await Organizer.releaseFaceService();
      }
    }
    token.throwIfCancelled();

    const imageUris: string[] = [];
    const imageUriSet: Set<string> = new Set<string>();
    for (let i = 0; i < images.length; i++) {
      imageUris.push(images[i].uri);
      imageUriSet.add(images[i].uri);
    }
    const observedAdded = maxDateAdded(images);
    const observedModified = maxDateModified(images);
    const scannedEntryCount = images.length + videos.length;
    const scanTruncated = totalCount > scannedEntryCount ||
      (totalCount <= 0 && (images.length >= safe.maxItems || videos.length >= MAX_VIDEOS));
    // 图库超过 5 万张上限时无法确认未扫描照片是否仍存在；此时不做删除清理，
    // 避免把未扫描到的手动人物成员误删。完整重扫仍会重建已扫描范围内的自动分组。
    const existingForMerge = scanTruncated ? undefined : imageUriSet;
    if (images.length > 0) {
      if (quick) {
        // 快速全量不做人脸匹配，但推进水位/已分析集合，供之后的增量扫描使用。
        await store.mergeScan([], false, undefined, imageUris, true,
          observedAdded, observedModified, startedAt);
      } else if (faceInitialized && !batch.faceDisabled) {
        // 完整重扫：清空自动成员并用本次观测重建，保留名称/手动成员/外部照片。
        await store.mergeScan(batch.observations, true, existingForMerge, imageUris, true,
          observedAdded, observedModified, startedAt);
      } else {
        // 人脸服务不可用或连续失败时不做破坏性重建，仅清理已删除媒体并推进水位。
        await store.mergeScan([], false, existingForMerge, imageUris, true,
          observedAdded, observedModified, startedAt);
      }
    }
    const people = (await store.snapshot()).persons;

    Organizer.report(onProgress, 'grouping', images.length, Math.max(1, images.length));
    const duplicateGroups = await Organizer.findDuplicateGroups(
      token, batch.records, safe.duplicateDistance
    );
    token.throwIfCancelled();
    const entries: MediaEntry[] = images.concat(videos);
    const events = Organizer.clusterEvents(entries, safe);
    const smartAlbums = Organizer.buildSmartAlbums(
      entries, batch.records, duplicateGroups, events, safe, people
    );
    const cleanup = Organizer.buildCleanup(entries, batch.records, duplicateGroups, safe, startedAt);
    const scannedCount = entries.length;

    const result: OrganizeResult = {
      version: CACHE_VERSION,
      scannedAt: startedAt,
      scannedCount: scannedCount,
      totalCount: totalCount,
      truncated: scanTruncated,
      failedCount: batch.failedCount,
      scanMode: safe.mode,
      faceStatus: Organizer.faceStatusFor(quick, faceInitialized, batch),
      smartAlbums: smartAlbums,
      duplicateGroups: duplicateGroups,
      cleanup: cleanup,
      events: events
    };
    await Organizer.saveCache(context, result);
    Organizer.report(onProgress, 'done', scannedCount, Math.max(1, scannedCount),
      quick ? '快速扫描完成' : '深度扫描完成');
    return result;
  }

  // ---------------- 增量扫描 ----------------

  private static async runIncrementalScan(lib: MediaLib, context: common.UIAbilityContext,
    store: FacePersonStore, safe: ScanOptions, token: CancelToken,
    onProgress: ((progress: ScanProgress) => void) | undefined,
    cached: OrganizeResult, snapshotBefore: FacePersonSnapshot): Promise<OrganizeResult> {
    const quick = safe.mode === SCAN_MODE_QUICK_INCREMENTAL;
    const startedAt = Date.now();
    const watermark = snapshotBefore.watermark;
    const analyzedBefore: Set<string> = new Set<string>(snapshotBefore.analyzedUris);
    Organizer.report(onProgress, 'querying', 0, 0,
      `正在查找上次扫描后的新增/变化照片（${quick ? '快速扫描' : '深度续扫'}）`);

    const newImages = await Organizer.collectIncrementalImages(
      lib, watermark, analyzedBefore, safe.maxItems, token, onProgress
    );
    token.throwIfCancelled();

    let alreadyAnalyzed = 0;
    for (let i = 0; i < newImages.length; i++) {
      if (analyzedBefore.has(newImages[i].uri)) {
        alreadyAnalyzed++;
      }
    }
    if (alreadyAnalyzed >= INCREMENTAL_FALLBACK_MIN_ALREADY_ANALYZED &&
      alreadyAnalyzed * 100 >= newImages.length * INCREMENTAL_FALLBACK_ALREADY_PERCENT) {
      const reason = '检测到大量已分析照片发生变化，扫描水位不可靠，已回退' +
        (quick ? '快速' : '深度') + '扫描';
      Organizer.report(onProgress, 'querying', 0, 0, reason);
      return Organizer.runFullScan(
        lib, context, store, scanOptionsForMode(quick ? SCAN_MODE_QUICK : SCAN_MODE_DEEP),
        token, onProgress
      );
    }

    let faceInitialized = false;
    if (!quick) {
      faceInitialized = await Organizer.initFaceService();
    }
    let batch: AnalyzeBatchResult;
    try {
      batch = await Organizer.analyzeImages(
        lib, newImages, safe.analysisMaxDim, faceInitialized, token, onProgress
      );
    } finally {
      if (faceInitialized) {
        await Organizer.releaseFaceService();
      }
    }
    token.throwIfCancelled();

    const newUris: string[] = [];
    for (let i = 0; i < newImages.length; i++) {
      newUris.push(newImages[i].uri);
    }
    const newUriSet: Set<string> = new Set<string>(newUris);
    const knownUris = await store.allKnownUris();
    let verified: Set<string> | undefined = undefined;
    if (knownUris.size > 0 && knownUris.size <= MAX_VERIFY_KNOWN_URIS) {
      try {
        verified = await lib.queryExistingUris(setToArray(knownUris));
      } catch (err) {
        Logger.warn(`增量校验人物成员失败，保留原归属: ${describeError(err as Error)}`);
        verified = undefined;
      }
      if (verified !== undefined && verified.size === 0) {
        const knownArray = setToArray(knownUris);
        let sampleExists = false;
        const sampleCount = Math.min(3, knownArray.length);
        for (let s = 0; s < sampleCount; s++) {
          try {
            const sample = await lib.queryEntryByUri(knownArray[s]);
            if (sample !== undefined) {
              sampleExists = true;
              break;
            }
          } catch (err) {
            // 单条查询失败按不存在处理，继续抽样其余 URI
          }
        }
        if (sampleExists) {
          // in 谓词在该设备不可靠：不要执行删除清理。
          verified = undefined;
        } else {
          let libraryTotal = 0;
          try {
            libraryTotal = await lib.countMedia();
          } catch (err) {
            libraryTotal = 0;
          }
          if (libraryTotal <= 0) {
            Organizer.report(onProgress, 'done', 0, 0,
              '媒体库状态不可用，本次续扫未写入；请稍后重试或使用深度扫描');
            return cached;
          }
        }
      }
    }
    let existingUris: Set<string> | undefined = undefined;
    if (verified !== undefined) {
      const mergedExisting: Set<string> = new Set<string>();
      verified.forEach((uri: string) => {
        mergedExisting.add(uri);
      });
      newUriSet.forEach((uri: string) => {
        mergedExisting.add(uri);
      });
      existingUris = mergedExisting;
    }
    const observedAdded = newImages.length > 0
      ? maxDateAdded(newImages) : watermark.addedAfterMs;
    const observedModified = newImages.length > 0
      ? maxDateModified(newImages) : watermark.modifiedAfterMs;
    await store.mergeScan(
      quick ? [] : batch.observations,
      false,
      existingUris,
      newUris,
      false,
      observedAdded,
      observedModified,
      startedAt
    );
    const people = (await store.snapshot()).persons;

    const mergedAlbums = Organizer.mergeIncrementalAlbums(
      cached.smartAlbums, batch.records, newImages, quick, people, safe.blurThreshold
    );
    const mergedCleanup = Organizer.mergeIncrementalCleanup(
      cached.cleanup, batch.records, newImages, safe, startedAt
    );
    const result: OrganizeResult = {
      version: CACHE_VERSION,
      scannedAt: startedAt,
      scannedCount: newImages.length,
      totalCount: cached.totalCount,
      truncated: false,
      failedCount: cached.failedCount + batch.failedCount,
      scanMode: safe.mode,
      faceStatus: Organizer.faceStatusFor(quick, faceInitialized, batch),
      smartAlbums: mergedAlbums,
      duplicateGroups: cached.duplicateGroups,
      cleanup: mergedCleanup,
      events: cached.events
    };
    await Organizer.saveCache(context, result);
    Organizer.report(onProgress, 'done', newImages.length, Math.max(1, newImages.length),
      `${quick ? '快速扫描完成' : '深度续扫完成'}：新增/变化 ${newImages.length} 张`);
    return result;
  }

  /**
   * 增量查询：HarmonyOS 的谓词不支持日期大于/小于，只能按时间倒序分页后按水位截断。
   * 分别扫描 DATE_ADDED 与 DATE_MODIFIED 两路，合并去重，尽可能覆盖新增与修改的照片。
   */
  private static async collectIncrementalImages(lib: MediaLib,
    watermark: FaceScanWatermark, analyzedBefore: Set<string>, cap: number,
    token: CancelToken,
    onProgress: ((progress: ScanProgress) => void) | undefined): Promise<MediaEntry[]> {
    const target = Math.max(1, Math.min(MAX_IMAGES, Math.floor(cap)));
    const result: MediaEntry[] = [];
    const seen: Set<string> = new Set<string>();
    await Organizer.collectIncrementalPass(
      lib, photoAccessHelper.PhotoKeys.DATE_ADDED, watermark, analyzedBefore,
      target, token, seen, result, onProgress
    );
    token.throwIfCancelled();
    try {
      await Organizer.collectIncrementalPass(
        lib, photoAccessHelper.PhotoKeys.DATE_MODIFIED, watermark, analyzedBefore,
        target, token, seen, result, onProgress
      );
    } catch (err) {
      const e = err as Error;
      if (isCancelledError(e)) {
        throw e;
      }
      // 部分设备/媒体库不支持按 DATE_MODIFIED 排序；此时只依赖新增水位，
      // 旧照片的“修改”可能无法被增量发现，完整重扫可校正。
      Logger.warn(`按修改时间查询增量照片失败: ${describeError(err as Error)}`);
    }
    return result;
  }

  private static async collectIncrementalPass(lib: MediaLib, orderField: string,
    watermark: FaceScanWatermark, analyzedBefore: Set<string>, cap: number,
    token: CancelToken, seen: Set<string>, result: MediaEntry[],
    onProgress: ((progress: ScanProgress) => void) | undefined): Promise<void> {
    const pageSize = 100;
    let offset = 0;
    while (result.length < cap) {
      token.throwIfCancelled();
      const page = await lib.queryImagesByOrder(offset, pageSize, orderField);
      if (page.length === 0) {
        break;
      }
      const threshold = orderField === photoAccessHelper.PhotoKeys.DATE_MODIFIED
        ? watermark.modifiedAfterMs : watermark.addedAfterMs;
      let allBelowWatermark = true;
      for (let i = 0; i < page.length && result.length < cap; i++) {
        const entry = page[i];
        const orderValue = orderField === photoAccessHelper.PhotoKeys.DATE_MODIFIED
          ? (entry.dateModified ?? 0) : entry.dateAdded;
        if (threshold > 0 && orderValue >= threshold) {
          allBelowWatermark = false;
        }
        // 同秒新增/修改用“尚未分析过的 URI”兜底；Harmony 没有数字 _ID 可用于水位并列项。
        const addedNew = entry.dateAdded > watermark.addedAfterMs ||
          (entry.dateAdded === watermark.addedAfterMs && !analyzedBefore.has(entry.uri));
        const modifiedNew = (entry.dateModified ?? 0) > watermark.modifiedAfterMs ||
          ((entry.dateModified ?? 0) === watermark.modifiedAfterMs && !analyzedBefore.has(entry.uri));
        if (addedNew || modifiedNew) {
          if (!seen.has(entry.uri)) {
            seen.add(entry.uri);
            result.push(entry);
          }
        }
      }
      Organizer.report(onProgress, 'querying', result.length, cap,
        `已发现 ${result.length} 张新增/变化照片`);
      if (allBelowWatermark || page.length < pageSize) {
        break;
      }
      offset += page.length;
      await delay(0);
    }
  }

  // ---------------- 媒体查询 ----------------

  private static async collectMedia(lib: MediaLib, kind: MediaFilterKind, cap: number,
    token: CancelToken, onProgress: ((progress: ScanProgress) => void) | undefined,
    seenUris: Set<string>): Promise<MediaEntry[]> {
    const safeCap = Math.max(1, Math.min(MAX_IMAGES, Math.floor(cap)));
    const result: MediaEntry[] = [];
    const pageSize = 100;
    let offset = 0;
    Organizer.report(onProgress, 'querying', 0, safeCap);
    while (result.length < safeCap) {
      token.throwIfCancelled();
      const need = Math.min(pageSize, safeCap - result.length);
      const page = await lib.queryPhotos(offset, need, { kind: kind });
      if (page.length === 0) {
        break;
      }
      let added = 0;
      for (let i = 0; i < page.length && result.length < safeCap; i++) {
        const entry = page[i];
        if (seenUris.has(entry.uri)) {
          continue;
        }
        seenUris.add(entry.uri);
        result.push(entry);
        added++;
      }
      offset += page.length;
      Organizer.report(onProgress, 'querying', result.length, safeCap);
      if (page.length < need) {
        break;
      }
      if (added === 0) {
        break;
      }
      await delay(0);
    }
    return result;
  }

  // ---------------- 单张分析 / 人脸 ----------------

  private static async analyzeImages(lib: MediaLib, images: MediaEntry[], maxDim: number,
    detectFaces: boolean, token: CancelToken,
    onProgress: ((progress: ScanProgress) => void) | undefined): Promise<AnalyzeBatchResult> {
    const records: Map<string, HashRecord> = new Map<string, HashRecord>();
    const observations: ObservedFace[] = [];
    let failedCount = 0;
    let faceFailures = 0;
    let faceDetectedPhotos = 0;
    let detect = detectFaces;
    let faceDisabled = false;
    const target = Math.max(1, images.length);
    Organizer.report(onProgress, 'analyzing', 0, target);

    for (let i = 0; i < images.length; i++) {
      token.throwIfCancelled();
      const entry = images[i];
      const useFaces = detect && observations.length < MAX_FACE_OBSERVATIONS;
      try {
        const outcome = await Organizer.analyzeImage(lib, entry, maxDim, useFaces);
        records.set(entry.uri, outcome.record);
        if (outcome.faceFailed) {
          faceFailures++;
          if (faceFailures >= MAX_FACE_FAILURES) {
            if (detect) {
              Logger.warn('人脸检测连续失败，本次扫描后续跳过人脸分析');
            }
            detect = false;
            faceDisabled = true;
          }
        }
        if (outcome.features.length > 0) {
          faceDetectedPhotos++;
        }
        for (let f = 0; f < outcome.features.length; f++) {
          if (observations.length >= MAX_FACE_OBSERVATIONS) {
            break;
          }
          observations.push({ uri: entry.uri, feature: outcome.features[f] });
        }
      } catch (err) {
        const e = err as Error;
        if (isCancelledError(e)) {
          throw e;
        }
        failedCount++;
        Logger.warn(`分析图片失败（累计 ${failedCount}）: ${describeError(e)}`);
      }
      const processed = i + 1;
      if (processed % 5 === 0 || processed === images.length) {
        Organizer.report(onProgress, 'analyzing', processed, target);
      }
      if (processed % 10 === 0) {
        await delay(0);
      }
    }

    const result: AnalyzeBatchResult = {
      records: records,
      observations: observations,
      failedCount: failedCount,
      faceFailures: faceFailures,
      faceDetectedPhotos: faceDetectedPhotos,
      faceDisabled: faceDisabled
    };
    return result;
  }

  /**
   * 单张图：
   * 1) 采样解码 → dHash/模糊/场景统计；
   * 2) 深度模式再按最长边 1024 采样，专门用于人脸检测；
   * 3) 人脸特征经严格真伪校验后返回。
   */
  private static async analyzeImage(lib: MediaLib, entry: MediaEntry, maxDim: number,
    detectFaces: boolean): Promise<ImageAnalyzeOutcome> {
    let pixelMap: image.PixelMap | undefined = undefined;
    let analysisRecord: HashRecord | undefined = undefined;
    try {
      pixelMap = await lib.loadSampledPixelMap(entry.uri, maxDim);
      const info = await pixelMap.getImageInfo();
      const width = Math.floor(info.size.width);
      const height = Math.floor(info.size.height);
      if (!Number.isFinite(width) || !Number.isFinite(height) || width < 2 || height < 2) {
        throw new Error('采样后的图片尺寸无效');
      }
      if (width * height > maxDim * maxDim * 2) {
        throw new Error('采样图片超出预期尺寸');
      }
      const buffer = new ArrayBuffer(width * height * 4);
      await pixelMap.readPixelsToBuffer(buffer);
      const gray = Organizer.grayscale(buffer, width, height);
      const stats = Organizer.computeStats(buffer, width, height);
      analysisRecord = {
        hash: Organizer.dHash(gray, width, height),
        blurScore: Organizer.laplacianVariance(gray, width, height),
        width: width,
        height: height,
        sizeBytes: entry.sizeBytes,
        stats: stats,
        screenshot: await Organizer.detectScreenshot(lib, entry, width, height)
      };
    } finally {
      if (pixelMap !== undefined) {
        try {
          pixelMap.release().catch((releaseErr: BusinessError) => {
            // 释放失败不覆盖原始异常
          });
        } catch (err) {
          // 释放失败不覆盖原始异常
        }
      }
    }
    if (analysisRecord === undefined) {
      throw new Error('图片分析失败');
    }

    let features: FaceFeature[] = [];
    let faceFailed = false;
    // 截图/聊天记录/文档截图通常包含人脸图片或文字，跳过可降低误检与耗时。
    if (detectFaces && !analysisRecord.screenshot &&
      !Organizer.isLikelyScreenOrGameForFace(entry, analysisRecord.width, analysisRecord.height) &&
      !Organizer.isDocumentLike(analysisRecord.stats)) {
      let faceMap: image.PixelMap | undefined = undefined;
      try {
        faceMap = await lib.loadSampledPixelMap(entry.uri, FACE_DETECTION_MAX_DIM);
        // 不额外包裹超时：超时后释放 PixelMap 可能与仍运行的原生检测冲突，
        // faceDetector 内部已有 200 运行超时错误码。
        features = await FaceAnalyzer.detectFeatures(faceMap);
      } catch (err) {
        faceFailed = true;
        Logger.warn(`图片人脸检测失败: ${describeError(err as Error)}`);
      } finally {
        if (faceMap !== undefined) {
          try {
            faceMap.release().catch((releaseErr: BusinessError) => {
              // 释放失败不影响结果
            });
          } catch (err) {
            // 释放失败不影响结果
          }
        }
      }
    }
    const outcome: ImageAnalyzeOutcome = {
      record: analysisRecord,
      faceFailed: faceFailed,
      features: features
    };
    return outcome;
  }

  private static async initFaceService(): Promise<boolean> {
    try {
      return await withTimeout(faceDetector.init(), FACE_INIT_TIMEOUT_MS, '端侧人脸服务初始化超时');
    } catch (err) {
      Logger.warn(`端侧人脸检测不可用，人物分组降级: ${describeError(err as Error)}`);
      return false;
    }
  }

  private static async releaseFaceService(): Promise<void> {
    try {
      await withTimeout(faceDetector.release(), 2000, '端侧人脸服务释放超时');
    } catch (err) {
      // 释放失败不影响扫描结果
    }
  }

  private static faceStatusFor(quick: boolean, faceInitialized: boolean,
    batch: AnalyzeBatchResult): string {
    if (quick) {
      return FACE_STATUS_SKIPPED;
    }
    if (!faceInitialized) {
      return FACE_STATUS_UNAVAILABLE;
    }
    if (batch.faceFailures >= MAX_FACE_FAILURES && batch.faceDetectedPhotos === 0) {
      return FACE_STATUS_UNAVAILABLE;
    }
    if (batch.faceFailures > 0 || batch.faceDisabled) {
      return FACE_STATUS_PARTIAL;
    }
    return FACE_STATUS_OK;
  }

  // ---------------- 重复 / 清理 ----------------

  private static async findDuplicateGroups(token: CancelToken, records: Map<string, HashRecord>,
    maxDistance: number): Promise<DuplicateGroup[]> {
    const uris: string[] = [];
    const hashes: Uint8Array[] = [];
    records.forEach((record: HashRecord, uri: string) => {
      uris.push(uri);
      hashes.push(record.hash);
    });
    const count = uris.length;
    if (count < 2) {
      return [];
    }
    const distance = Math.max(0, Math.min(32, Math.floor(maxDistance)));
    const parent: number[] = [];
    for (let i = 0; i < count; i++) {
      parent.push(i);
    }

    for (let i = 0; i < count; i++) {
      if (i % DUPLICATE_YIELD_INTERVAL === 0) {
        token.throwIfCancelled();
        if (i > 0) {
          await delay(0);
        }
      }
      for (let j = i + 1; j < count; j++) {
        if (Organizer.hamming(hashes[i], hashes[j]) <= distance) {
          Organizer.union(parent, i, j);
        }
      }
    }

    const grouped: Map<number, number[]> = new Map<number, number[]>();
    for (let i = 0; i < count; i++) {
      const root = Organizer.findRoot(parent, i);
      let list = grouped.get(root);
      if (list === undefined) {
        list = [];
        grouped.set(root, list);
      }
      list.push(i);
    }

    const groups: DuplicateGroup[] = [];
    grouped.forEach((indices: number[]) => {
      if (indices.length < 2) {
        return;
      }
      let bestIndex = indices[0];
      for (let k = 1; k < indices.length; k++) {
        if (Organizer.isBetterPhoto(records, uris, indices[k], bestIndex)) {
          bestIndex = indices[k];
        }
      }
      const groupUris: string[] = [];
      for (let k = 0; k < indices.length; k++) {
        groupUris.push(uris[indices[k]]);
      }
      const group: DuplicateGroup = {
        id: `dup_${groups.length + 1}`,
        uris: groupUris,
        bestUri: uris[bestIndex]
      };
      groups.push(group);
    });

    groups.sort((a: DuplicateGroup, b: DuplicateGroup): number => b.uris.length - a.uris.length);
    // 与 Android 对齐：展示所有重复组，不做数量截断（受 5 万张扫描上限约束）。
    return groups;
  }

  private static isBetterPhoto(records: Map<string, HashRecord>, uris: string[],
    candidateIndex: number, bestIndex: number): boolean {
    const candidate = records.get(uris[candidateIndex]);
    const best = records.get(uris[bestIndex]);
    if (candidate === undefined) {
      return false;
    }
    if (best === undefined) {
      return true;
    }
    if (candidate.blurScore !== best.blurScore) {
      return candidate.blurScore > best.blurScore;
    }
    const candidateArea = candidate.width * candidate.height;
    const bestArea = best.width * best.height;
    if (candidateArea !== bestArea) {
      return candidateArea > bestArea;
    }
    return candidate.sizeBytes > best.sizeBytes;
  }

  private static findRoot(parent: number[], x: number): number {
    let root = x;
    while (parent[root] !== root) {
      root = parent[root];
    }
    let current = x;
    while (parent[current] !== current) {
      const next = parent[current];
      parent[current] = root;
      current = next;
    }
    return root;
  }

  private static union(parent: number[], a: number, b: number): void {
    const rootA = Organizer.findRoot(parent, a);
    const rootB = Organizer.findRoot(parent, b);
    if (rootA !== rootB) {
      parent[rootA] = rootB;
    }
  }

  private static buildCleanup(entries: MediaEntry[], records: Map<string, HashRecord>,
    groups: DuplicateGroup[], options: ScanOptions, now: number): CleanupSuggestion[] {
    const cleanup: CleanupSuggestion[] = [];
    const used: Set<string> = new Set<string>();
    const entryMap: Map<string, MediaEntry> = new Map<string, MediaEntry>();
    entries.forEach((entry: MediaEntry) => {
      entryMap.set(entry.uri, entry);
    });

    for (let g = 0; g < groups.length; g++) {
      const group = groups[g];
      const bestEntry = entryMap.get(group.bestUri);
      const bestRecord = records.get(group.bestUri);
      const bestName = bestEntry !== undefined ? bestEntry.displayName : '最佳照片';
      for (let i = 0; i < group.uris.length; i++) {
        const uri = group.uris[i];
        if (uri === group.bestUri || used.has(uri)) {
          continue;
        }
        const entry = entryMap.get(uri);
        if (entry === undefined) {
          continue;
        }
        const record = records.get(uri);
        let score = 0;
        if (record !== undefined && bestRecord !== undefined) {
          score = Organizer.hamming(record.hash, bestRecord.hash);
        }
        used.add(uri);
        cleanup.push({
          uri: uri,
          displayName: entry.displayName,
          reason: CleanupReason.DUPLICATE,
          detail: `与「${bestName}」相似（保留最佳照片）`,
          score: score,
          dateAdded: entry.dateAdded,
          sizeBytes: entry.sizeBytes,
          isVideo: false
        });
      }
    }

    for (let i = 0; i < entries.length; i++) {
      const entry = entries[i];
      if (entry.isVideo || used.has(entry.uri)) {
        continue;
      }
      const record = records.get(entry.uri);
      if (record !== undefined && record.blurScore < options.blurThreshold) {
        used.add(entry.uri);
        cleanup.push({
          uri: entry.uri,
          displayName: entry.displayName,
          reason: CleanupReason.BLURRY,
          detail: `清晰度评分 ${record.blurScore.toFixed(1)}，低于阈值 ${options.blurThreshold.toFixed(1)}`,
          score: record.blurScore,
          dateAdded: entry.dateAdded,
          sizeBytes: entry.sizeBytes,
          isVideo: false
        });
      }
    }

    const oldThresholdMs = options.oldScreenshotDays * DAY_MS;
    for (let i = 0; i < entries.length; i++) {
      const entry = entries[i];
      if (used.has(entry.uri) || entry.dateAdded <= 0 ||
        !Organizer.isScreenshotFor(entry, records)) {
        continue;
      }
      const age = now - entry.dateAdded;
      if (age > oldThresholdMs) {
        const ageDays = Math.floor(age / DAY_MS);
        used.add(entry.uri);
        cleanup.push({
          uri: entry.uri,
          displayName: entry.displayName,
          reason: CleanupReason.OLD_SCREENSHOT,
          detail: `${ageDays} 天前的截图`,
          score: ageDays,
          dateAdded: entry.dateAdded,
          sizeBytes: entry.sizeBytes,
          isVideo: false
        });
      }
    }

    for (let i = 0; i < entries.length; i++) {
      const entry = entries[i];
      if (used.has(entry.uri) || !entry.isVideo) {
        continue;
      }
      if (entry.sizeBytes > options.largeVideoBytes) {
        used.add(entry.uri);
        cleanup.push({
          uri: entry.uri,
          displayName: entry.displayName,
          reason: CleanupReason.LARGE_VIDEO,
          detail: `视频体积 ${(entry.sizeBytes / 1024 / 1024).toFixed(0)} MB`,
          score: entry.sizeBytes,
          dateAdded: entry.dateAdded,
          sizeBytes: entry.sizeBytes,
          isVideo: true
        });
      }
    }

    return cleanup.length > MAX_CLEANUP_ITEMS ? cleanup.slice(0, MAX_CLEANUP_ITEMS) : cleanup;
  }

  // ---------------- 智能相册 / 人物相册 ----------------

  private static buildSmartAlbums(entries: MediaEntry[], records: Map<string, HashRecord>,
    groups: DuplicateGroup[], events: EventGroup[], options: ScanOptions,
    people: FacePerson[]): SmartAlbum[] {
    const quick = isQuickScanMode(options.mode);
    const screenshots: string[] = [];
    const documents: string[] = [];
    const videos: string[] = [];
    const favorites: string[] = [];
    const blurry: string[] = [];
    const nature: string[] = [];
    const night: string[] = [];
    const food: string[] = [];
    const city: string[] = [];
    const sunset: string[] = [];
    const snow: string[] = [];
    const duplicateUris: string[] = [];
    const analyzedUris: Set<string> = new Set<string>();

    for (let g = 0; g < groups.length; g++) {
      for (let i = 0; i < groups[g].uris.length; i++) {
        duplicateUris.push(groups[g].uris[i]);
      }
    }

    // 已分析图片：截图优先于文档，文档/截图不再进入场景相册（与 Android classify 对齐）。
    records.forEach((record: HashRecord, uri: string) => {
      analyzedUris.add(uri);
      if (record.blurScore < options.blurThreshold) {
        blurry.push(uri);
      }
      if (record.screenshot) {
        screenshots.push(uri);
        return;
      }
      if (!record.stats.valid) {
        return;
      }
      if (Organizer.isDocumentLike(record.stats)) {
        documents.push(uri);
        return;
      }
      if (quick) {
        return;
      }
      const stats = record.stats;
      if (stats.greenRatio >= NATURE_MIN_GREEN_RATIO &&
        stats.meanSaturation >= NATURE_MIN_SATURATION &&
        stats.meanLuma >= NATURE_MIN_LUMA) {
        nature.push(uri);
      }
      if (stats.meanLuma <= NIGHT_MAX_LUMA && stats.darkRatio >= NIGHT_MIN_DARK_RATIO) {
        night.push(uri);
      }
      if (stats.warmRatio >= FOOD_MIN_WARM_RATIO &&
        stats.meanSaturation >= FOOD_MIN_SATURATION &&
        stats.meanLuma >= FOOD_MIN_LUMA &&
        stats.meanLuma <= FOOD_MAX_LUMA) {
        food.push(uri);
      }
      if (stats.edgeDensity >= CITY_MIN_EDGE_DENSITY &&
        stats.meanLuma >= CITY_MIN_LUMA &&
        stats.darkRatio <= CITY_MAX_DARK_RATIO) {
        city.push(uri);
      }
      if (stats.warmRatio >= SUNSET_MIN_WARM_RATIO &&
        stats.highLumaRatio >= SUNSET_MIN_HIGH_LUMA_RATIO &&
        stats.skyRatio >= SUNSET_MIN_SKY_RATIO) {
        sunset.push(uri);
      }
      if (stats.meanLuma >= SNOW_MIN_LUMA &&
        stats.meanSaturation <= SNOW_MAX_SATURATION &&
        stats.highLumaRatio >= SNOW_MIN_HIGH_LUMA_RATIO &&
        stats.edgeDensity >= SNOW_MIN_EDGE_DENSITY) {
        snow.push(uri);
      }
    });

    // 未进入分析上限/解码失败的照片仍可按文件名识别截图与收藏（与 Android 一致）。
    for (let i = 0; i < entries.length; i++) {
      const entry = entries[i];
      if (entry.isVideo) {
        videos.push(entry.uri);
      }
      if (entry.isFavorite) {
        favorites.push(entry.uri);
      }
      if (!entry.isVideo && !analyzedUris.has(entry.uri) && Organizer.isScreenshot(entry)) {
        screenshots.push(entry.uri);
      }
    }

    const albums: SmartAlbum[] = [];
    Organizer.pushSmartAlbum(albums, 'smart_screenshots', '截图', AlbumKind.SCREENSHOT, screenshots, false);
    Organizer.pushSmartAlbum(albums, 'smart_documents', '文档', AlbumKind.DOCUMENT, documents, false);
    Organizer.pushSmartAlbum(albums, 'smart_videos', '视频', AlbumKind.VIDEO, videos, false);
    Organizer.pushSmartAlbum(albums, 'smart_favorites', '收藏', AlbumKind.FAVORITE, favorites, false);
    Organizer.pushSmartAlbum(albums, 'smart_duplicates', '重复照片', AlbumKind.DUPLICATE, duplicateUris, false);
    Organizer.pushSmartAlbum(albums, 'smart_blurry', '模糊照片', AlbumKind.BLURRY, blurry, false);
    if (!quick) {
      Organizer.pushSmartAlbum(albums, 'smart_nature', '花鸟', AlbumKind.NATURE, nature, true);
      Organizer.pushSmartAlbum(albums, 'smart_night', '夜景', AlbumKind.NIGHT, night, true);
      Organizer.pushSmartAlbum(albums, 'smart_food', '美食', AlbumKind.FOOD, food, true);
      Organizer.pushSmartAlbum(albums, 'smart_city', '城市/建筑', AlbumKind.NATURE, city, true);
      Organizer.pushSmartAlbum(albums, 'smart_sunset', '日落/晚霞', AlbumKind.NATURE, sunset, true);
      Organizer.pushSmartAlbum(albums, 'smart_snow', '雪景', AlbumKind.NATURE, snow, true);
    }
    // 持久人物小类：人物聚合 + 每个稳定人物一个子相册；快速扫描也沿用已有结果。
    Organizer.addPersonAlbums(albums, people);

    if (events.length > 0 && albums.length < MAX_SMART_ALBUMS) {
      const eventAlbum: SmartAlbum = {
        id: 'smart_events',
        title: '事件',
        kind: AlbumKind.EVENT,
        count: events.length,
        coverUri: events[0].coverUri,
        experimental: false
      };
      albums.push(eventAlbum);
    }
    return albums.length > MAX_SMART_ALBUMS ? albums.slice(0, MAX_SMART_ALBUMS) : albums;
  }

  /** 追加非空智能相册；count 为完整数量，uris 截断到 MAX_ALBUM_URIS 供详情页使用。 */
  private static pushSmartAlbum(albums: SmartAlbum[], id: string, title: string,
    kind: AlbumKind, uris: string[], experimental: boolean): void {
    if (uris.length === 0 || albums.length >= MAX_SMART_ALBUMS) {
      return;
    }
    const limited = Organizer.distinctTake(uris, MAX_ALBUM_URIS);
    if (limited.length === 0) {
      return;
    }
    const album: SmartAlbum = {
      id: id,
      title: title,
      kind: kind,
      count: uris.length,
      coverUri: limited[0],
      uris: limited,
      experimental: experimental
    };
    albums.push(album);
  }

  /**
   * 持久人物相册：
   * - “人物”聚合相册包含所有人物媒体照片；
   * - “person-{id}”子相册使用稳定 personId 与用户名称，重命名/重扫后保持稳定。
   * 单个人物相册只缓存前 100 个 URI 作为预览，人物详情页始终读取人物库全量。
   */
  private static addPersonAlbums(albums: SmartAlbum[], people: FacePerson[]): void {
    const sorted = people.slice(0);
    sorted.sort((a: FacePerson, b: FacePerson): number => a.id - b.id);
    const allUris: string[] = [];
    for (let i = 0; i < sorted.length; i++) {
      for (let j = 0; j < sorted[i].mediaUris.length; j++) {
        allUris.push(sorted[i].mediaUris[j]);
      }
    }
    if (allUris.length > 0 && albums.length < MAX_SMART_ALBUMS) {
      const limited = Organizer.distinctTake(allUris, MAX_ALBUM_URIS);
      const aggregate: SmartAlbum = {
        id: 'people',
        title: '人物',
        kind: AlbumKind.PEOPLE,
        count: allUris.length,
        coverUri: limited[0],
        uris: limited,
        experimental: true
      };
      albums.push(aggregate);
    }
    for (let i = 0; i < sorted.length && albums.length < MAX_SMART_ALBUMS; i++) {
      const person = sorted[i];
      if (person.mediaUris.length === 0) {
        continue;
      }
      const preview = Organizer.distinctTake(person.mediaUris, MAX_PERSON_ALBUM_URIS);
      if (preview.length === 0) {
        continue;
      }
      const album: SmartAlbum = {
        id: `person-${person.id}`,
        title: person.name,
        kind: AlbumKind.PEOPLE,
        count: person.mediaUris.length,
        coverUri: preview[0],
        uris: preview,
        experimental: true,
        personId: person.id
      };
      albums.push(album);
    }
  }

  private static isPersonAlbum(album: SmartAlbum): boolean {
    return album.kind === AlbumKind.PEOPLE || album.id === 'people' ||
      album.id === 'smart_people' || album.id.indexOf('person-') === 0 ||
      album.id.indexOf('face_') === 0;
  }

  /** 用持久人物库替换缓存中的人物相册，保留其他智能相册。 */
  static replacePersonAlbums(albums: SmartAlbum[], people: FacePerson[]): SmartAlbum[] {
    const others: SmartAlbum[] = [];
    for (let i = 0; i < albums.length; i++) {
      if (!Organizer.isPersonAlbum(albums[i])) {
        others.push(albums[i]);
      }
    }
    const personAlbums: SmartAlbum[] = [];
    Organizer.addPersonAlbums(personAlbums, people);
    return others.concat(personAlbums);
  }

  /** 手动改名/改派后同步缓存中的人物相册，相册页无需重新扫描即可看到结果。 */
  static async refreshCachedPersonAlbums(context: common.UIAbilityContext):
    Promise<OrganizeResult | undefined> {
    const cached = await Organizer.loadCache(context);
    if (cached === undefined) {
      return undefined;
    }
    const people = (await FacePersonStore.forContext(context).snapshot()).persons;
    const updated: OrganizeResult = {
      version: cached.version,
      scannedAt: cached.scannedAt,
      scannedCount: cached.scannedCount,
      totalCount: cached.totalCount,
      truncated: cached.truncated,
      failedCount: cached.failedCount,
      scanMode: cached.scanMode,
      faceStatus: cached.faceStatus,
      smartAlbums: Organizer.replacePersonAlbums(cached.smartAlbums, people),
      duplicateGroups: cached.duplicateGroups,
      cleanup: cached.cleanup,
      events: cached.events
    };
    await Organizer.saveCache(context, updated);
    return updated;
  }

  private static incrementalAlbumMeta(albumId: string): SmartAlbum | undefined {
    let album: SmartAlbum | undefined = undefined;
    if (albumId === 'smart_screenshots') {
      album = {
        id: albumId, title: '截图', kind: AlbumKind.SCREENSHOT, count: 0, coverUri: '',
        uris: [], experimental: false
      };
    } else if (albumId === 'smart_blurry') {
      album = {
        id: albumId, title: '模糊照片', kind: AlbumKind.BLURRY, count: 0, coverUri: '',
        uris: [], experimental: false
      };
    } else if (albumId === 'smart_favorites') {
      album = {
        id: albumId, title: '收藏', kind: AlbumKind.FAVORITE, count: 0, coverUri: '',
        uris: [], experimental: false
      };
    } else if (albumId === 'smart_nature') {
      album = {
        id: albumId, title: '花鸟', kind: AlbumKind.NATURE, count: 0, coverUri: '',
        uris: [], experimental: true
      };
    } else if (albumId === 'smart_night') {
      album = {
        id: albumId, title: '夜景', kind: AlbumKind.NIGHT, count: 0, coverUri: '',
        uris: [], experimental: true
      };
    } else if (albumId === 'smart_food') {
      album = {
        id: albumId, title: '美食', kind: AlbumKind.FOOD, count: 0, coverUri: '',
        uris: [], experimental: true
      };
    } else if (albumId === 'smart_documents') {
      album = {
        id: albumId, title: '文档', kind: AlbumKind.DOCUMENT, count: 0, coverUri: '',
        uris: [], experimental: false
      };
    } else if (albumId === 'smart_city') {
      album = {
        id: albumId, title: '城市/建筑', kind: AlbumKind.NATURE, count: 0, coverUri: '',
        uris: [], experimental: true
      };
    } else if (albumId === 'smart_sunset') {
      album = {
        id: albumId, title: '日落/晚霞', kind: AlbumKind.NATURE, count: 0, coverUri: '',
        uris: [], experimental: true
      };
    } else if (albumId === 'smart_snow') {
      album = {
        id: albumId, title: '雪景', kind: AlbumKind.NATURE, count: 0, coverUri: '',
        uris: [], experimental: true
      };
    }
    return album;
  }

  /**
   * 增量扫描只做“追加”：把新照片并入旧缓存的分类相册，不重新计算重复组/事件；
   * 人物相册始终用持久人物库替换，保证改名/手动归属立即生效。
   */
  private static mergeIncrementalAlbums(cachedAlbums: SmartAlbum[],
    records: Map<string, HashRecord>, newEntries: MediaEntry[], quick: boolean,
    people: FacePerson[], blurThreshold: number): SmartAlbum[] {
    const entryMap: Map<string, MediaEntry> = new Map<string, MediaEntry>();
    for (let i = 0; i < newEntries.length; i++) {
      entryMap.set(newEntries[i].uri, newEntries[i]);
    }
    const additions: Map<string, string[]> = new Map<string, string[]>();
    const add = (albumId: string, uri: string): void => {
      let list = additions.get(albumId);
      if (list === undefined) {
        list = [];
        additions.set(albumId, list);
      }
      if (list.indexOf(uri) < 0) {
        list.push(uri);
      }
    };
    records.forEach((record: HashRecord, uri: string) => {
      const entry = entryMap.get(uri);
      if (entry === undefined) {
        return;
      }
      if (record.blurScore < blurThreshold) {
        add('smart_blurry', uri);
      }
      if (record.screenshot) {
        add('smart_screenshots', uri);
        return;
      }
      if (!record.stats.valid) {
        return;
      }
      if (Organizer.isDocumentLike(record.stats)) {
        add('smart_documents', uri);
        return;
      }
      const stats = record.stats;
      if (stats.greenRatio >= NATURE_MIN_GREEN_RATIO &&
        stats.meanSaturation >= NATURE_MIN_SATURATION &&
        stats.meanLuma >= NATURE_MIN_LUMA) {
        add('smart_nature', uri);
      }
      if (stats.meanLuma <= NIGHT_MAX_LUMA && stats.darkRatio >= NIGHT_MIN_DARK_RATIO) {
        add('smart_night', uri);
      }
      if (stats.warmRatio >= FOOD_MIN_WARM_RATIO &&
        stats.meanSaturation >= FOOD_MIN_SATURATION &&
        stats.meanLuma >= FOOD_MIN_LUMA &&
        stats.meanLuma <= FOOD_MAX_LUMA) {
        add('smart_food', uri);
      }
      if (!quick) {
        if (stats.edgeDensity >= CITY_MIN_EDGE_DENSITY &&
          stats.meanLuma >= CITY_MIN_LUMA &&
          stats.darkRatio <= CITY_MAX_DARK_RATIO) {
          add('smart_city', uri);
        }
        if (stats.warmRatio >= SUNSET_MIN_WARM_RATIO &&
          stats.highLumaRatio >= SUNSET_MIN_HIGH_LUMA_RATIO &&
          stats.skyRatio >= SUNSET_MIN_SKY_RATIO) {
          add('smart_sunset', uri);
        }
        if (stats.meanLuma >= SNOW_MIN_LUMA &&
          stats.meanSaturation <= SNOW_MAX_SATURATION &&
          stats.highLumaRatio >= SNOW_MIN_HIGH_LUMA_RATIO &&
          stats.edgeDensity >= SNOW_MIN_EDGE_DENSITY) {
          add('smart_snow', uri);
        }
      }
    });
    for (let i = 0; i < newEntries.length; i++) {
      const entry = newEntries[i];
      if (entry.isFavorite) {
        add('smart_favorites', entry.uri);
      }
      // 未进入分析上限/解码失败的照片仍可按文件名识别截图。
      if (!entry.isVideo && records.get(entry.uri) === undefined && Organizer.isScreenshot(entry)) {
        add('smart_screenshots', entry.uri);
      }
    }

    const existingIds: Set<string> = new Set<string>();
    const result: SmartAlbum[] = [];
    for (let i = 0; i < cachedAlbums.length; i++) {
      const album = cachedAlbums[i];
      if (Organizer.isPersonAlbum(album)) {
        continue;
      }
      existingIds.add(album.id);
      const extra = additions.get(album.id);
      if (extra === undefined || extra.length === 0) {
        result.push(album);
        continue;
      }
      const baseUris = album.uris === undefined ? [] : album.uris;
      const mergedUris: string[] = [];
      const seenUris: Set<string> = new Set<string>();
      for (let j = 0; j < baseUris.length && mergedUris.length < MAX_ALBUM_URIS; j++) {
        if (!seenUris.has(baseUris[j])) {
          seenUris.add(baseUris[j]);
          mergedUris.push(baseUris[j]);
        }
      }
      let addedCount = 0;
      for (let j = 0; j < extra.length && mergedUris.length < MAX_ALBUM_URIS; j++) {
        if (!seenUris.has(extra[j])) {
          seenUris.add(extra[j]);
          mergedUris.push(extra[j]);
          addedCount++;
        }
      }
      if (mergedUris.length === 0) {
        result.push(album);
        continue;
      }
      const nextAlbum: SmartAlbum = {
        id: album.id,
        title: album.title,
        kind: album.kind,
        count: album.count + addedCount,
        coverUri: album.coverUri.length > 0 ? album.coverUri : mergedUris[0],
        uris: mergedUris,
        experimental: album.experimental === true,
        personId: album.personId
      };
      result.push(nextAlbum);
    }

    const baseIds: string[] = quick
      ? ['smart_screenshots', 'smart_documents', 'smart_blurry', 'smart_favorites']
      : ['smart_screenshots', 'smart_documents', 'smart_blurry', 'smart_favorites',
        'smart_nature', 'smart_night', 'smart_food',
        'smart_city', 'smart_sunset', 'smart_snow'];
    for (let i = 0; i < baseIds.length && result.length < MAX_SMART_ALBUMS; i++) {
      const albumId = baseIds[i];
      if (existingIds.has(albumId)) {
        continue;
      }
      const extra = additions.get(albumId);
      if (extra === undefined || extra.length === 0) {
        continue;
      }
      const meta = Organizer.incrementalAlbumMeta(albumId);
      if (meta === undefined) {
        continue;
      }
      const limited = Organizer.distinctTake(extra, MAX_ALBUM_URIS);
      const created: SmartAlbum = {
        id: meta.id,
        title: meta.title,
        kind: meta.kind,
        count: extra.length,
        coverUri: limited[0],
        uris: limited,
        experimental: meta.experimental === true
      };
      result.push(created);
    }
    Organizer.addPersonAlbums(result, people);
    return result.length > MAX_SMART_ALBUMS ? result.slice(0, MAX_SMART_ALBUMS) : result;
  }

  private static mergeIncrementalCleanup(cached: CleanupSuggestion[],
    records: Map<string, HashRecord>, newEntries: MediaEntry[], options: ScanOptions,
    now: number): CleanupSuggestion[] {
    const byUri: Map<string, CleanupSuggestion> = new Map<string, CleanupSuggestion>();
    for (let i = 0; i < cached.length; i++) {
      byUri.set(cached[i].uri, cached[i]);
    }
    const entryMap: Map<string, MediaEntry> = new Map<string, MediaEntry>();
    for (let i = 0; i < newEntries.length; i++) {
      entryMap.set(newEntries[i].uri, newEntries[i]);
    }
    records.forEach((record: HashRecord, uri: string) => {
      if (record.blurScore < options.blurThreshold && !byUri.has(uri)) {
        const entry = entryMap.get(uri);
        if (entry !== undefined) {
          byUri.set(uri, {
            uri: uri,
            displayName: entry.displayName,
            reason: CleanupReason.BLURRY,
            detail: `清晰度评分 ${record.blurScore.toFixed(1)}，低于阈值 ${options.blurThreshold.toFixed(1)}`,
            score: record.blurScore,
            dateAdded: entry.dateAdded,
            sizeBytes: entry.sizeBytes,
            isVideo: false
          });
        }
      }
    });
    const oldThresholdMs = options.oldScreenshotDays * DAY_MS;
    for (let i = 0; i < newEntries.length; i++) {
      const entry = newEntries[i];
      if (entry.isVideo || entry.dateAdded <= 0 || byUri.has(entry.uri) ||
        !Organizer.isScreenshotFor(entry, records)) {
        continue;
      }
      const age = now - entry.dateAdded;
      if (age > oldThresholdMs) {
        byUri.set(entry.uri, {
          uri: entry.uri,
          displayName: entry.displayName,
          reason: CleanupReason.OLD_SCREENSHOT,
          detail: `${Math.floor(age / DAY_MS)} 天前的截图`,
          score: Math.floor(age / DAY_MS),
          dateAdded: entry.dateAdded,
          sizeBytes: entry.sizeBytes,
          isVideo: false
        });
      }
    }
    const values: CleanupSuggestion[] = [];
    byUri.forEach((value: CleanupSuggestion) => {
      values.push(value);
    });
    values.sort((a: CleanupSuggestion, b: CleanupSuggestion): number => {
      const rankA = Organizer.cleanupRank(a.reason);
      const rankB = Organizer.cleanupRank(b.reason);
      if (rankA !== rankB) {
        return rankA - rankB;
      }
      return b.score - a.score;
    });
    return values.length > MAX_CLEANUP_ITEMS ? values.slice(0, MAX_CLEANUP_ITEMS) : values;
  }

  private static cleanupRank(reason: CleanupReason): number {
    if (reason === CleanupReason.DUPLICATE) {
      return 0;
    }
    if (reason === CleanupReason.BLURRY) {
      return 1;
    }
    if (reason === CleanupReason.OLD_SCREENSHOT) {
      return 2;
    }
    if (reason === CleanupReason.LARGE_VIDEO) {
      return 3;
    }
    return 4;
  }

  private static distinctTake(uris: string[], max: number): string[] {
    const seen: Set<string> = new Set<string>();
    const result: string[] = [];
    for (let i = 0; i < uris.length && result.length < max; i++) {
      const uri = uris[i];
      if (!uri || seen.has(uri)) {
        continue;
      }
      seen.add(uri);
      result.push(uri);
    }
    return result;
  }

  private static pushEvent(groups: EventGroup[], items: MediaEntry[]): void {
    if (items.length < 2) {
      return;
    }
    const startMs = items[0].dateAdded;
    const endMs = items[items.length - 1].dateAdded;
    const event: EventGroup = {
      id: `event_${startMs}`,
      title: Organizer.eventTitle(startMs, endMs),
      startMs: startMs,
      endMs: endMs,
      count: items.length,
      coverUri: items[0].uri
    };
    groups.push(event);
  }

  private static eventTitle(startMs: number, endMs: number): string {
    try {
      const start = new Date(startMs);
      const end = new Date(endMs);
      const sameDay = start.getFullYear() === end.getFullYear() &&
        start.getMonth() === end.getMonth() && start.getDate() === end.getDate();
      if (sameDay) {
        return `${start.getFullYear()}年${start.getMonth() + 1}月${start.getDate()}日`;
      }
      return `${start.getFullYear()}年${start.getMonth() + 1}月${start.getDate()}日 - ${end.getMonth() + 1}月${end.getDate()}日`;
    } catch (err) {
      return '照片事件';
    }
  }

  private static hasGps(entry: MediaEntry): boolean {
    if (entry.latitude === undefined || entry.longitude === undefined) {
      return false;
    }
    const lat = entry.latitude;
    const lon = entry.longitude;
    return Number.isFinite(lat) && Number.isFinite(lon) && lat >= -90 && lat <= 90 && lon >= -180 && lon <= 180;
  }

  private static distanceKm(lat1: number, lon1: number, lat2: number, lon2: number): number {
    const rad = Math.PI / 180;
    const dLat = (lat2 - lat1) * rad;
    const dLon = (lon2 - lon1) * rad;
    const a = Math.sin(dLat / 2) * Math.sin(dLat / 2) +
      Math.cos(lat1 * rad) * Math.cos(lat2 * rad) * Math.sin(dLon / 2) * Math.sin(dLon / 2);
    const clamped = Math.min(1, Math.max(0, a));
    const c = 2 * Math.atan2(Math.sqrt(clamped), Math.sqrt(1 - clamped));
    return 6371 * c;
  }

  /** 灰度盒式重采样，用于 dHash 的 9×8 输入。 */
  private static resizeGray(src: Uint8Array, srcWidth: number, srcHeight: number,
    dstWidth: number, dstHeight: number): Uint8Array {
    const out = new Uint8Array(dstWidth * dstHeight);
    for (let dy = 0; dy < dstHeight; dy++) {
      const y0 = Math.floor(dy * srcHeight / dstHeight);
      let y1 = Math.floor((dy + 1) * srcHeight / dstHeight);
      if (y1 <= y0) {
        y1 = y0 + 1;
      }
      for (let dx = 0; dx < dstWidth; dx++) {
        const x0 = Math.floor(dx * srcWidth / dstWidth);
        let x1 = Math.floor((dx + 1) * srcWidth / dstWidth);
        if (x1 <= x0) {
          x1 = x0 + 1;
        }
        let sum = 0;
        let count = 0;
        for (let sy = y0; sy < y1 && sy < srcHeight; sy++) {
          const rowOffset = sy * srcWidth;
          for (let sx = x0; sx < x1 && sx < srcWidth; sx++) {
            sum += src[rowOffset + sx];
            count++;
          }
        }
        out[dy * dstWidth + dx] = count > 0 ? Math.round(sum / count) : 0;
      }
    }
    return out;
  }

  // ---------------- 缓存 ----------------

  static async loadCache(context: common.UIAbilityContext): Promise<OrganizeResult | undefined> {
    const cachePath = `${context.filesDir}/${CACHE_FILENAME}`;
    try {
      const stat = await fileIo.stat(cachePath);
      if (stat.size <= 0 || stat.size > CACHE_MAX_BYTES) {
        return undefined;
      }
      const text = await fileIo.readText(cachePath);
      return Organizer.parseCacheText(text);
    } catch (err) {
      Logger.info('未找到可用的整理缓存或读取失败');
      return undefined;
    }
  }

  static async saveCache(context: common.UIAbilityContext, result: OrganizeResult): Promise<boolean> {
    const cachePath = `${context.filesDir}/${CACHE_FILENAME}`;
    const tempPath = `${cachePath}.tmp`;
    try {
      let text = JSON.stringify(result);
      if (!text || text.length > CACHE_MAX_BYTES) {
        text = JSON.stringify(Organizer.trimForCache(result));
      }
      if (!text || text.length > CACHE_MAX_BYTES) {
        Logger.warn('整理缓存过大，跳过写入');
        return false;
      }
      const file = await fileIo.open(
        tempPath,
        fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC
      );
      try {
        await fileIo.write(file.fd, text);
      } finally {
        try {
          await fileIo.close(file);
        } catch (err) {
          // 已关闭
        }
      }
      try {
        await fileIo.unlink(cachePath);
      } catch (err) {
        // 首次写入没有旧文件
      }
      await fileIo.rename(tempPath, cachePath);
      return true;
    } catch (err) {
      const e = err as BusinessError;
      Logger.warn(`写入整理缓存失败: ${describeError(e)}`);
      try {
        await fileIo.unlink(tempPath);
      } catch (cleanupErr) {
        // 临时文件可能不存在
      }
      return false;
    }
  }

  private static parseCacheText(text: string): OrganizeResult | undefined {
    if (!text || text.length === 0) {
      return undefined;
    }
    let parsed: OrganizeResult;
    try {
      parsed = JSON.parse(text) as OrganizeResult;
    } catch (err) {
      return undefined;
    }
    if (!parsed || parsed.version !== CACHE_VERSION) {
      return undefined;
    }

    const result: OrganizeResult = {
      version: CACHE_VERSION,
      scannedAt: Organizer.safeNumber(parsed.scannedAt, 0),
      scannedCount: Organizer.safeNumber(parsed.scannedCount, 0),
      totalCount: Organizer.safeNumber(parsed.totalCount, 0),
      truncated: parsed.truncated === true,
      failedCount: Organizer.safeNumber(parsed.failedCount, 0),
      scanMode: Organizer.safeScanMode(parsed.scanMode),
      faceStatus: Organizer.safeFaceStatus(parsed.faceStatus),
      smartAlbums: [],
      duplicateGroups: [],
      cleanup: [],
      events: []
    };

    try {
      if (Array.isArray(parsed.smartAlbums)) {
        for (let i = 0; i < parsed.smartAlbums.length && result.smartAlbums.length < MAX_SMART_ALBUMS; i++) {
          try {
            const item = parsed.smartAlbums[i];
            if (item === null || item === undefined) {
              continue;
            }
            if (typeof item.id !== 'string' || typeof item.title !== 'string' ||
              typeof item.kind !== 'string') {
              continue;
            }
            const uris: string[] = [];
            const cachedUris = item.uris;
            if (Array.isArray(cachedUris)) {
              for (let j = 0; j < cachedUris.length && uris.length < MAX_ALBUM_URIS; j++) {
                const uri = cachedUris[j];
                if (typeof uri === 'string' && uri.length > 0 && uri.length <= 4096) {
                  uris.push(uri);
                }
              }
            }
            result.smartAlbums.push({
              id: item.id,
              title: item.title,
              kind: item.kind as AlbumKind,
              count: Organizer.safeNumber(item.count, uris.length),
              coverUri: typeof item.coverUri === 'string' ? item.coverUri : (uris.length > 0 ? uris[0] : ''),
              uris: uris,
              experimental: item.experimental === true,
              personId: typeof item.personId === 'number' && Number.isFinite(item.personId)
                ? item.personId : undefined
            });
          } catch (itemErr) {
            // 单条损坏不影响整体
          }
        }
      }
    } catch (err) {
      // 忽略损坏字段
    }

    try {
      if (Array.isArray(parsed.duplicateGroups)) {
        for (let i = 0; i < parsed.duplicateGroups.length; i++) {
          try {
            const item = parsed.duplicateGroups[i];
            if (item === null || item === undefined || !Array.isArray(item.uris) ||
              typeof item.bestUri !== 'string') {
              continue;
            }
            const uris: string[] = [];
            for (let j = 0; j < item.uris.length; j++) {
              if (typeof item.uris[j] === 'string' && item.uris[j].length > 0) {
                uris.push(item.uris[j]);
              }
            }
            if (uris.length < 2) {
              continue;
            }
            result.duplicateGroups.push({
              id: typeof item.id === 'string' ? item.id : `dup_${i + 1}`,
              uris: uris,
              bestUri: item.bestUri
            });
          } catch (itemErr) {
            // 单组损坏跳过
          }
        }
      }
    } catch (err) {
      // 忽略
    }

    try {
      if (Array.isArray(parsed.cleanup)) {
        for (let i = 0; i < parsed.cleanup.length; i++) {
          try {
            const item = parsed.cleanup[i];
            if (item === null || item === undefined || typeof item.uri !== 'string' ||
              typeof item.reason !== 'string' || typeof item.displayName !== 'string') {
              continue;
            }
            result.cleanup.push({
              uri: item.uri,
              displayName: item.displayName,
              reason: item.reason as CleanupReason,
              detail: typeof item.detail === 'string' ? item.detail : '',
              score: Organizer.safeNumber(item.score, 0),
              dateAdded: Organizer.safeNumber(item.dateAdded, 0),
              sizeBytes: Organizer.safeNumber(item.sizeBytes, 0),
              isVideo: item.isVideo === true
            });
          } catch (itemErr) {
            // 单条损坏跳过
          }
        }
      }
    } catch (err) {
      // 忽略
    }

    try {
      if (Array.isArray(parsed.events)) {
        for (let i = 0; i < parsed.events.length; i++) {
          try {
            const item = parsed.events[i];
            if (item === null || item === undefined || typeof item.id !== 'string' ||
              typeof item.title !== 'string' || typeof item.coverUri !== 'string') {
              continue;
            }
            const startMs = Organizer.safeNumber(item.startMs, 0);
            const endMs = Organizer.safeNumber(item.endMs, 0);
            if (startMs <= 0 || endMs < startMs) {
              continue;
            }
            result.events.push({
              id: item.id,
              title: item.title,
              startMs: startMs,
              endMs: endMs,
              count: Organizer.safeNumber(item.count, 0),
              coverUri: item.coverUri
            });
          } catch (itemErr) {
            // 单条损坏跳过
          }
        }
      }
    } catch (err) {
      // 忽略
    }

    return result;
  }

  /**
   * 缓存过大时的兜底：不再把清理建议/重复组悄悄截到远低于 Android 的数量。
   * 内存结果本身已受 MAX_CLEANUP_ITEMS / MAX_ALBUM_URIS 等上限约束；若仍超过 16MB，
   * saveCache 会跳过写入并记录日志（与 Android 行为一致），而不是保存一份被二次截断的缓存。
   */
  private static trimForCache(source: OrganizeResult): OrganizeResult {
    const trimmed: OrganizeResult = {
      version: CACHE_VERSION,
      scannedAt: source.scannedAt,
      scannedCount: source.scannedCount,
      totalCount: source.totalCount,
      truncated: source.truncated,
      failedCount: source.failedCount,
      scanMode: source.scanMode,
      faceStatus: source.faceStatus,
      smartAlbums: source.smartAlbums,
      duplicateGroups: source.duplicateGroups,
      cleanup: source.cleanup,
      events: source.events
    };
    return trimmed;
  }

  private static sanitizeOptions(options: ScanOptions): ScanOptions {
    const fallback = defaultScanOptions();
    let mode = SCAN_MODE_DEEP;
    if (options.mode === SCAN_MODE_QUICK) {
      mode = SCAN_MODE_QUICK;
    } else if (options.mode === SCAN_MODE_QUICK_INCREMENTAL) {
      mode = SCAN_MODE_QUICK_INCREMENTAL;
    } else if (options.mode === SCAN_MODE_INCREMENTAL) {
      mode = SCAN_MODE_INCREMENTAL;
    }
    const safe: ScanOptions = {
      mode: mode,
      maxItems: Organizer.clampValue(options.maxItems, 1, MAX_IMAGES, fallback.maxItems),
      analysisMaxDim: Organizer.clampValue(options.analysisMaxDim, 64, 1024, fallback.analysisMaxDim),
      blurThreshold: Organizer.clampValue(options.blurThreshold, 0.1, 10000, fallback.blurThreshold),
      duplicateDistance: Organizer.clampValue(options.duplicateDistance, 0, 32, fallback.duplicateDistance),
      oldScreenshotDays: Organizer.clampValue(options.oldScreenshotDays, 1, 3650, fallback.oldScreenshotDays),
      eventGapMs: Organizer.clampValue(options.eventGapMs, 60 * 1000, 7 * DAY_MS, fallback.eventGapMs),
      gpsDistanceKm: Organizer.clampValue(options.gpsDistanceKm, 0.1, 1000, fallback.gpsDistanceKm),
      largeVideoBytes: Organizer.clampValue(options.largeVideoBytes, 1024 * 1024, 10 * 1024 * 1024 * 1024,
        fallback.largeVideoBytes)
    };
    return safe;
  }

  private static clampValue(value: number, min: number, max: number, fallback: number): number {
    if (!Number.isFinite(value)) {
      return fallback;
    }
    return Math.min(max, Math.max(min, value));
  }

  private static safeNumber(value: number, fallback: number): number {
    if (typeof value === 'number' && Number.isFinite(value)) {
      return value;
    }
    return fallback;
  }

  private static safeScanMode(value: string): string {
    if (value === SCAN_MODE_QUICK || value === SCAN_MODE_DEEP ||
      value === SCAN_MODE_QUICK_INCREMENTAL || value === SCAN_MODE_INCREMENTAL) {
      return value;
    }
    return SCAN_MODE_DEEP;
  }

  private static safeFaceStatus(value: string): string {
    if (value === FACE_STATUS_OK || value === FACE_STATUS_PARTIAL ||
      value === FACE_STATUS_UNAVAILABLE || value === FACE_STATUS_SKIPPED) {
      return value;
    }
    return FACE_STATUS_UNAVAILABLE;
  }

  private static report(callback: ((progress: ScanProgress) => void) | undefined,
    phase: string, processed: number, total: number, message?: string): void {
    if (callback === undefined) {
      return;
    }
    try {
      const progress: ScanProgress = {
        phase: phase,
        processed: processed,
        total: total
      };
      if (message !== undefined && message.length > 0) {
        progress.message = message;
      }
      callback(progress);
    } catch (err) {
      // UI 回调异常不应中断扫描
    }
  }
}
