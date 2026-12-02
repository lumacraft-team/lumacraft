import { image } from '@kit.ImageKit';
import { common } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { deviceInfo } from '@kit.BasicServicesKit';
import { formatError, withTimeout } from './SafeAsync';
import { Logger } from './Log';

const TAG: string = 'CaptureMetadata';

/**
 * 从已拍摄 JPEG 的 EXIF 中读出的常用参数。
 * Camera Kit 12 不返回本次拍照的 ISO/快门等 CaptureResult 数据，只能读取相机写入的 EXIF；
 * 缺失字段保持 0，UI 用“—”展示，不猜测、不伪造。
 */
export class ExifSnapshot {
  iso: number = 0;
  shutterNs: number = 0;
  aperture: number = 0;
  focalLengthMm: number = 0;
  width: number = 0;
  height: number = 0;
}

/**
 * 本地自动优化参数快照（旁车 JSON 的一部分）。
 *
 * 字段全部有默认值；旧版本旁车没有 `autoOptimizeParameters`，读取方忽略即可。
 * `sourceLabels` 记录每个参数的来源（EXIF/默认/场景分析），`skippedStages` 明确记录
 * Harmony 缺失能力而跳过的阶段（镜头畸变、COLOR_CORRECTION_GAINS 等），避免“假装执行”。
 */
export class AutoOptimizeParameters {
  sourceLabels: string[] = [];
  skippedStages: string[] = [];
  scene: string = '';
  iso: number = 0;
  shutterSeconds: number = 0;
  aperture: number = 0;
  focalLengthMm: number = 0;
  focalLength35mm: number = 0;
  exposureBiasEv: number = 0;
  whiteBalanceExif: number = -1;
  flashFired: boolean = false;
  sceneCaptureType: number = -1;
  subjectDistance: number = 0;
  lensModel: string = '';
  orientation: number = 0;
  noiseSigma: number = 0;
  denoiseStrength: number = 0;
  toneExposureEv: number = 0;
  highlightKnee: number = 0;
  highlightP98: number = 0;
  whiteBalanceSource: string = '';
  gainR: number = 1;
  gainG: number = 1;
  gainB: number = 1;
  sharpenAmount: number = 0;
  rollDegrees: number = 0;
  rollCorrectionDegrees: number = 0;
  rollSource: string = '';
  rollApplied: boolean = false;
  pixelBudget: number = 0;
  sourceWidth: number = 0;
  sourceHeight: number = 0;
  outputWidth: number = 0;
  outputHeight: number = 0;
  quality: number = 0;
  durationMs: number = 0;
  /** AI 增强链是否参与本次输出。 */
  aiEnhance: boolean = false;
  /** 自然饱和度 / 清晰度强度（仅 AI）。 */
  vibrance: number = 0;
  clarity: number = 0;
  /** 最终应用/跳过的场景 LUT。 */
  lutPreset: string = '';
  lutStrength: number = 0;
}

/**
 * 拍摄信息模型，字段名与 Android `CaptureMetadata` / LC_META 对齐（docs 13.5）。
 *
 * HarmonyOS 媒体库不允许普通应用回写任意 EXIF，因此这里序列化为应用沙箱旁车
 * `${filesDir}/LumaCraft/meta/<baseName>.meta.json`；相册首版无法直接读取，
 * 后续通过分享/导出交给 CV 或跨端流程使用，UI 不暴露私有绝对路径。
 */
export class CaptureMetadata {
  version: number = 1;
  capturedAt: number = 0;
  device: string = '';
  lens: string = '';
  width: number = 0;
  height: number = 0;
  orientation: number = 0;
  flash: boolean = false;
  flatProfile: boolean = false;
  app: string = 'LumaCraft HarmonyOS 1.0';
  iso?: number;
  shutterNs?: number;
  aperture?: number;
  focalLengthMm?: number;
  zoomRatio?: number;
  whiteBalanceKelvin?: number;
  exposureCompensation?: number;
  focusDistance?: number;
  lut?: string;
  gyroCsv?: string;
  /** 本地自动优化是否成功生成了 `_AUTO` 副本；旧版本旁车没有该字段。 */
  autoOptimizeApplied?: boolean;
  /** 自动优化结果说明（成功/取消/失败原因），原图始终保留。 */
  autoOptimizeNotes?: string;
  /** 自动优化参数快照、来源标签与跳过阶段。 */
  autoOptimizeParameters?: AutoOptimizeParameters;
  /** AI 自动滤镜是否成功生成 `_AI` 增强副本。 */
  aiEnhanceApplied?: boolean;
  /** AI 增强结果说明（成功/取消/失败原因），原图始终保留。 */
  aiEnhanceNotes?: string;
  /** AI 增强参数快照、场景与 LUT。 */
  aiEnhanceParameters?: AutoOptimizeParameters;

  constructor(capturedAt: number, width: number, height: number) {
    this.capturedAt = capturedAt;
    this.width = width;
    this.height = height;
    this.device = CaptureMetadata.readDeviceName();
  }

  toJsonString(): string {
    return JSON.stringify(this);
  }

  /** 快门格式化：≥1 s 用秒，否则 1/x s；未知返回“—”。 */
  static formatShutter(shutterNs: number): string {
    if (!Number.isFinite(shutterNs) || shutterNs <= 0) {
      return '—';
    }
    if (shutterNs >= 1000000000) {
      return `${(shutterNs / 1000000000).toFixed(1)} s`;
    }
    const denominator: number = Math.round(1000000000 / shutterNs);
    return denominator > 0 ? `1/${denominator} s` : '—';
  }

  /** 读取 JPEG EXIF；整段失败只记录日志，返回空快照，不影响照片保存。 */
  static async readExif(jpeg: ArrayBuffer): Promise<ExifSnapshot> {
    const snapshot: ExifSnapshot = new ExifSnapshot();
    if (jpeg === undefined || jpeg.byteLength === 0) {
      return snapshot;
    }
    let source: image.ImageSource | undefined = undefined;
    try {
      source = image.createImageSource(jpeg);
      if (source === undefined) {
        return snapshot;
      }
      const isoText: string = await CaptureMetadata.readProperty(source, image.PropertyKey.ISO_SPEED_RATINGS);
      const iso: number = CaptureMetadata.parseIntSafe(isoText);
      if (iso > 0) {
        snapshot.iso = iso;
      }
      const shutterText: string = await CaptureMetadata.readProperty(source, image.PropertyKey.EXPOSURE_TIME);
      snapshot.shutterNs = CaptureMetadata.parseShutterNs(shutterText);
      const apertureText: string = await CaptureMetadata.readProperty(source, image.PropertyKey.F_NUMBER);
      const aperture: number = CaptureMetadata.parseFloatSafe(apertureText);
      if (aperture > 0) {
        snapshot.aperture = aperture;
      }
      const focalText: string = await CaptureMetadata.readProperty(source, image.PropertyKey.FOCAL_LENGTH);
      const focalLength: number = CaptureMetadata.parseFloatSafe(focalText);
      if (focalLength > 0) {
        snapshot.focalLengthMm = focalLength;
      }
      const widthText: string = await CaptureMetadata.readProperty(source, image.PropertyKey.IMAGE_WIDTH);
      const heightText: string = await CaptureMetadata.readProperty(source, image.PropertyKey.IMAGE_LENGTH);
      const width: number = CaptureMetadata.parseIntSafe(widthText);
      const height: number = CaptureMetadata.parseIntSafe(heightText);
      if (width > 0 && height > 0) {
        snapshot.width = width;
        snapshot.height = height;
      }
    } catch (error) {
      Logger.warn(TAG, `读取 EXIF 失败：${formatError(error as Object)}`);
    } finally {
      if (source !== undefined) {
        try {
          await source.release();
        } catch (error) {
          Logger.warn(TAG, `释放 EXIF ImageSource 失败：${formatError(error as Object)}`);
        }
      }
    }
    return snapshot;
  }

  /**
   * 写入拍摄信息旁车。失败只记录日志并返回空字符串，不阻塞原图/LUT 副本保存。
   * @returns 旁车文件名（不含路径），供 UI/后续分享使用。
   */
  static async writeSidecar(context: common.Context, baseName: string, metadata: CaptureMetadata): Promise<string> {
    try {
      const rootDir: string = `${context.filesDir}/LumaCraft/meta`;
      await CaptureMetadata.ensureDir(`${context.filesDir}/LumaCraft`);
      await CaptureMetadata.ensureDir(rootDir);
      const fileName: string = `${CaptureMetadata.sanitizeName(baseName)}.meta.json`;
      const path: string = `${rootDir}/${fileName}`;
      const file: fileIo.File = await fileIo.open(path,
        fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC);
      try {
        const json: string = metadata.toJsonString();
        const written: number = await withTimeout(fileIo.write(file.fd, json), 3000, '写入拍摄信息');
        if (written < json.length) {
          Logger.warn(TAG, `拍摄信息写入不完整：${written}/${json.length}`);
        }
      } finally {
        try {
          await fileIo.close(file);
        } catch (error) {
          Logger.warn(TAG, `关闭拍摄信息文件失败：${formatError(error as Object)}`);
        }
      }
      return fileName;
    } catch (error) {
      Logger.warn(TAG, `写入拍摄信息旁车失败：${formatError(error as Object)}`);
      return '';
    }
  }

  private static async readProperty(source: image.ImageSource, key: image.PropertyKey): Promise<string> {
    try {
      const value: string = await withTimeout(source.getImageProperty(key), 2000, '读取 EXIF 字段');
      return value ? value : '';
    } catch (error) {
      // 相机未写入该字段时系统会抛 62980123 等错误；单字段缺失不影响其他字段。
      return '';
    }
  }

  private static parseShutterNs(raw: string): number {
    if (raw === undefined || raw.length === 0) {
      return 0;
    }
    const text: string = raw.trim();
    let seconds: number = 0;
    const slash: number = text.indexOf('/');
    if (slash > 0) {
      const numerator: number = CaptureMetadata.parseFloatSafe(text.substring(0, slash));
      const denominator: number = CaptureMetadata.parseFloatSafe(text.substring(slash + 1));
      if (numerator > 0 && denominator > 0) {
        seconds = numerator / denominator;
      }
    } else {
      seconds = CaptureMetadata.parseFloatSafe(text);
    }
    if (!Number.isFinite(seconds) || seconds <= 0) {
      return 0;
    }
    return Math.max(1, Math.round(seconds * 1000000000));
  }

  /**
   * EXIF 厂商格式不统一（`1.8`、`f/1.8`、`5.4 mm` 等）；从首个数字/符号开始解析，
   * 避免前缀字符导致整体 parseFloat 变成 NaN。
   */
  private static parseFloatSafe(raw: string): number {
    if (raw === undefined || raw.length === 0) {
      return 0;
    }
    let start: number = -1;
    for (let i = 0; i < raw.length; i++) {
      const ch: string = raw.charAt(i);
      if ((ch >= '0' && ch <= '9') || ch === '.' || ch === '-' || ch === '+') {
        start = i;
        break;
      }
    }
    if (start < 0) {
      return 0;
    }
    const value: number = parseFloat(raw.substring(start));
    return Number.isFinite(value) ? value : 0;
  }

  private static parseIntSafe(raw: string): number {
    return Math.round(CaptureMetadata.parseFloatSafe(raw));
  }

  private static readDeviceName(): string {
    try {
      const manufacturer: string = deviceInfo.manufacture ? deviceInfo.manufacture : '';
      const model: string = deviceInfo.productModel ? deviceInfo.productModel : '';
      const name: string = `${manufacturer} ${model}`.trim();
      if (name.length > 0) {
        return name.substring(0, 160);
      }
    } catch (error) {
    }
    return 'HarmonyOS';
  }

  private static async ensureDir(dir: string): Promise<void> {
    try {
      if (await fileIo.access(dir)) {
        return;
      }
    } catch (error) {
    }
    try {
      await fileIo.mkdir(dir);
    } catch (error) {
      try {
        if (await fileIo.access(dir)) {
          return;
        }
      } catch (inner) {
      }
      throw error as Error;
    }
  }

  private static sanitizeName(raw: string): string {
    let result: string = '';
    if (raw !== undefined) {
      for (let i = 0; i < raw.length; i++) {
        const ch: string = raw.charAt(i);
        if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') ||
          ch === '_' || ch === '-') {
          result += ch;
        }
        if (result.length >= 80) {
          break;
        }
      }
    }
    return result.length > 0 ? result : `LumaCraft_${Date.now()}`;
  }
}
