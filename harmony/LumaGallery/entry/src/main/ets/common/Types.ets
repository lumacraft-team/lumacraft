/**
 * 相册领域模型。
 * 与 Android shared/organize/OrganizeModels 的字段语义保持对齐：
 * 时间统一用毫秒，哈希/模糊分数只在扫描过程中使用，不写入缓存。
 */

/** 单条媒体（照片或视频）的轻量元数据，不持有 PixelMap。 */
export interface MediaEntry {
  uri: string;
  displayName: string;
  isVideo: boolean;
  /** 加入媒体库时间，毫秒；系统返回秒时会由 MediaLib 归一化。 */
  dateAdded: number;
  /** 媒体元数据最后修改时间，毫秒；用于增量扫描发现变化照片（可能缺失）。 */
  dateModified?: number;
  /** 视频时长，毫秒；图片为 0。 */
  duration: number;
  width: number;
  height: number;
  isFavorite: boolean;
  sizeBytes: number;
  /** 媒体库通常不暴露 GPS；保留字段供后续读取 EXIF 时填充。 */
  latitude?: number;
  longitude?: number;
}

export enum AlbumKind {
  /** 通过 PhotoAccessHelper.getAlbums 获取的用户/系统相册。 */
  ALBUM = 'album',
  FAVORITE = 'favorite',
  VIDEO = 'video',
  SCREENSHOT = 'screenshot',
  EVENT = 'event',
  DUPLICATE = 'duplicate',
  /** 模糊废片（清晰度评分低于阈值）。 */
  BLURRY = 'blurry',
  /** 人物 / 实验性人脸聚类相册。 */
  PEOPLE = 'people',
  /** 花鸟/自然启发式相册。 */
  NATURE = 'nature',
  /** 夜景启发式相册。 */
  NIGHT = 'night',
  /** 美食启发式相册。 */
  FOOD = 'food',
  /** 文档/白板启发式相册（高亮背景 + 低饱和）。 */
  DOCUMENT = 'document'
}

/** 相册页卡片：相册来自 getAlbums，albumUri/类型用于后续查询相册内媒体。 */
export interface AlbumEntry {
  id: string;
  name: string;
  kind: AlbumKind;
  coverUri: string;
  count: number;
  albumUri?: string;
  albumType?: number;
  albumSubtype?: number;
  startMs?: number;
  endMs?: number;
}

export enum MediaFilterKind {
  ALL = 'all',
  IMAGES = 'images',
  VIDEOS = 'videos',
  ALBUM = 'album',
  FAVORITE = 'favorite',
  TIME_RANGE = 'time_range'
}

export interface MediaFilter {
  kind: MediaFilterKind;
  /** ALBUM：目标相册 URI 与类型；通过 getAlbums + Album.getAssets 查询。 */
  albumUri?: string;
  albumType?: number;
  albumSubtype?: number;
  startMs?: number;
  endMs?: number;
}

export enum CleanupReason {
  DUPLICATE = 'duplicate',
  BLURRY = 'blurry',
  OLD_SCREENSHOT = 'old_screenshot',
  LARGE_VIDEO = 'large_video'
}

/** 清理建议。score 语义随 reason 变化（模糊为 Laplacian 方差，重复为汉明距离）。 */
export interface CleanupSuggestion {
  uri: string;
  displayName: string;
  reason: CleanupReason;
  detail: string;
  score: number;
  dateAdded: number;
  sizeBytes: number;
  isVideo: boolean;
}

export interface DuplicateGroup {
  id: string;
  uris: string[];
  bestUri: string;
}

export interface SmartAlbum {
  id: string;
  title: string;
  kind: AlbumKind;
  count: number;
  coverUri: string;
  /** 持久人物相册对应的稳定 personId；非人物相册为空。 */
  personId?: number;
  /**
   * 智能相册内的媒体 URI（有上限，默认 5000，与 Android MAX_ALBUM_IDS 对齐）。
   * 人物/场景/截图/文档/重复/模糊等相册依靠它进入相册详情；
   * 视频/收藏类相册仍走系统筛选，不依赖该字段。
   */
  uris?: string[];
  /** 人物与场景相册为实验性启发式结果，UI 需明确标注。 */
  experimental?: boolean;
}

export interface EventGroup {
  id: string;
  title: string;
  startMs: number;
  endMs: number;
  count: number;
  coverUri: string;
}

export const SCAN_MODE_QUICK: string = 'quick';
export const SCAN_MODE_DEEP: string = 'deep';
/** 快速增量：只分析新增/变化照片的轻量信息，不做人脸检测。 */
export const SCAN_MODE_QUICK_INCREMENTAL: string = 'quick_incremental';
/** 深度增量：只对新增/变化照片做人脸检测并合并到持久人物库。 */
export const SCAN_MODE_INCREMENTAL: string = 'incremental';

export function isQuickScanMode(mode: string): boolean {
  return mode === SCAN_MODE_QUICK || mode === SCAN_MODE_QUICK_INCREMENTAL;
}

export function isIncrementalScanMode(mode: string): boolean {
  return mode === SCAN_MODE_QUICK_INCREMENTAL || mode === SCAN_MODE_INCREMENTAL;
}

/** 人脸/场景分析状态，用于向 UI 明确说明能力与降级情况。 */
export const FACE_STATUS_OK: string = 'ok';
export const FACE_STATUS_PARTIAL: string = 'partial';
export const FACE_STATUS_UNAVAILABLE: string = 'unavailable';
export const FACE_STATUS_SKIPPED: string = 'skipped';

/** 整理结果，同时作为 filesDir/organizer_cache.json 的序列化结构（version=4）。 */
export interface OrganizeResult {
  version: number;
  scannedAt: number;
  scannedCount: number;
  totalCount: number;
  truncated: boolean;
  failedCount: number;
  /** quick / deep；旧缓存按 deep 处理。 */
  scanMode: string;
  /** 人脸分析状态：ok / partial / unavailable / skipped。 */
  faceStatus: string;
  smartAlbums: SmartAlbum[];
  duplicateGroups: DuplicateGroup[];
  cleanup: CleanupSuggestion[];
  events: EventGroup[];
}

export interface ScanOptions {
  /** quick / deep；快速模式只分析少量图片并跳过人脸/场景。 */
  mode: string;
  /** 单次扫描最多分析的媒体数量（防止超大图库长时间占用资源）。 */
  maxItems: number;
  /** 哈希/模糊分析时的解码最长边，避免大图 OOM。 */
  analysisMaxDim: number;
  /** Laplacian 方差低于该值判定模糊；TODO 需按真机标定。 */
  blurThreshold: number;
  /** dHash 汉明距离阈值，架构约定 ≤5 视为近重复。 */
  duplicateDistance: number;
  /** 超过多少天的截图视为“旧截图”。 */
  oldScreenshotDays: number;
  /** 事件聚类时间间隔，默认 6 小时。 */
  eventGapMs: number;
  /** 事件聚类 GPS 距离阈值（公里）；无 GPS 时退化为纯时间聚类。 */
  gpsDistanceKm: number;
  /** 大视频阈值（字节）。 */
  largeVideoBytes: number;
}

export function defaultScanOptions(): ScanOptions {
  const options: ScanOptions = {
    mode: SCAN_MODE_DEEP,
    maxItems: 50000,
    analysisMaxDim: 384,
    blurThreshold: 80.0,
    duplicateDistance: 5,
    oldScreenshotDays: 30,
    eventGapMs: 6 * 60 * 60 * 1000,
    gpsDistanceKm: 5.0,
    largeVideoBytes: 200 * 1024 * 1024
  };
  return options;
}

/**
 * 扫描模式参数（与 Android OrganizerScanMode 对齐）：
 * - quick：完整快速扫描（快速增量回退用），最多 5 万张，跳过人脸与场景；
 * - deep：完整深度重扫，最多 5 万张，启用人脸与场景；
 * - quick_incremental：快速增量，只分析新增/变化照片；
 * - incremental：深度增量，只对新照片做人脸检测并合并持久人物库。
 */
export function scanOptionsForMode(mode: string): ScanOptions {
  const quick = isQuickScanMode(mode);
  let safeMode = SCAN_MODE_DEEP;
  if (mode === SCAN_MODE_QUICK) {
    safeMode = SCAN_MODE_QUICK;
  } else if (mode === SCAN_MODE_QUICK_INCREMENTAL) {
    safeMode = SCAN_MODE_QUICK_INCREMENTAL;
  } else if (mode === SCAN_MODE_INCREMENTAL) {
    safeMode = SCAN_MODE_INCREMENTAL;
  }
  const options: ScanOptions = {
    mode: safeMode,
    maxItems: 50000,
    analysisMaxDim: quick ? 256 : 384,
    blurThreshold: 80.0,
    duplicateDistance: 5,
    oldScreenshotDays: 30,
    eventGapMs: 6 * 60 * 60 * 1000,
    gpsDistanceKm: 5.0,
    largeVideoBytes: 200 * 1024 * 1024
  };
  return options;
}

export interface ScanProgress {
  phase: string;
  processed: number;
  total: number;
  /** 面向用户的状态/回退说明（例如增量水位不可靠时回退完整扫描）。 */
  message?: string;
}

export interface DeleteResult {
  success: boolean;
  deletedCount: number;
  message: string;
}

export interface AlbumRouteParams {
  title: string;
  kind: string;
  albumUri?: string;
  albumType?: number;
  albumSubtype?: number;
  startMs?: number;
  endMs?: number;
  /** 智能相册的显式媒体 URI 列表（受上限保护）。 */
  uris?: string[];
  /** 人物/场景等实验性相册，详情页需要标注。 */
  experimental?: boolean;
}

export interface ViewerRouteParams {
  uri: string;
  displayName?: string;
}

export interface EditorRouteParams {
  uri: string;
  displayName?: string;
}
