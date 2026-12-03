import { image } from '@kit.ImageKit';
import { common } from '@kit.AbilityKit';
import { sensor } from '@kit.SensorServiceKit';
import { AutoOptimizeParameters } from './CaptureMetadata';
import { Lut3D } from './Lut';
import { MediaLib } from './MediaLib';
import { SceneAnalyzer, SceneResult, SceneType, sceneLabel } from './SceneAnalyzer';
import {
  CancelToken,
  ERR_CANCELLED,
  formatError,
  hasErrorCode,
  LumacraftError,
  withTimeout
} from './SafeAsync';
import { Logger } from './Log';

/**
 * HarmonyOS 本地照片自动优化（拍摄后另存 `_AUTO` 副本，原图只读）。
 *
 * 与 Android 设计稿（docs/photo-auto-optimize.md）对齐的可用链：
 *   3.2 噪声模型 → 边缘感知降噪
 *   3.3 高光保护色调映射
 *   3.4 白平衡（EXIF 白平衡/手动色温/灰世界 + 肤色约束）
 *   3.5 光圈/ISO 自适应锐化 + 过冲限幅
 *   3.6 小角度横滚校正 + 最大内接裁剪
 *
 * 明确跳过并记录：
 *   - 3.1 镜头畸变校正：Camera Kit 无公开内参/畸变系数，不猜测；
 *   - COLOR_CORRECTION_GAINS：Harmony 无公开白平衡增益 API；
 *   - 镜头 MTF/传感器尺寸精算：无公开传感器尺寸，只用 EXIF 光圈/ISO 近似。
 *
 * 性能与安全：
 *   - 最长边 ≤ 4096 且像素数 ≤ 2.5MP（与现有 LUT 副本预算一致，取更严格者）；
 *   - 解码后立即释放 ImageSource/PixelMap，逐行分块处理并让出 UI 线程；
 *   - 支持 CancelToken；任何失败都返回结构化结果，不抛给 UI；
 *   - 输出 JPEG 质量 95，经 MediaLib 保存为独立资产，绝不覆盖原图。
 */
const TAG: string = 'PhotoOptimizer';

/** 自动优化副本的最大像素数，与入口 LUT 副本的 2.5MP 预算一致。 */
export const MAX_AUTO_PIXELS: number = 2500000;
/** 自动优化副本的最大长边（设计稿要求 4096）。 */
export const MAX_AUTO_EDGE: number = 4096;
/** 自动优化副本 JPEG 质量（设计稿 3.7）。 */
const AUTO_JPEG_QUALITY: number = 95;
/** 每处理约 12 万像素让出一次 UI 线程。 */
const PIXELS_PER_CHUNK: number = 120000;
/** 小于该角度视为无需校正，避免无意义的裁剪。 */
const MIN_ROLL_APPLY_DEG: number = 0.3;
/** 超过该角度提示重拍，不强行拉直（设计稿 3.6）。 */
const MAX_ROLL_APPLY_DEG: number = 5.0;
/** 灰世界/色温增益的限幅范围（设计稿 3.4）。 */
const WB_MIN_GAIN: number = 0.75;
const WB_MAX_GAIN: number = 1.35;
/** EXIF 读取单字段超时；缺失字段通常立即抛错，串行也不会明显变慢。 */
const EXIF_TIMEOUT_MS: number = 1200;

function clamp(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) {
    return min;
  }
  if (value < min) {
    return min;
  }
  return value > max ? max : value;
}

function clamp01(value: number): number {
  return clamp(value, 0, 1);
}

function clampByte(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  if (value <= 0) {
    return 0;
  }
  return value >= 255 ? 255 : Math.round(value);
}

function lumaOf(r: number, g: number, b: number): number {
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function maxChannelOf(r: number, g: number, b: number): number {
  return Math.max(r, Math.max(g, b));
}

function minChannelOf(r: number, g: number, b: number): number {
  return Math.min(r, Math.min(g, b));
}

function srgbToLinear(value: number): number {
  const v: number = clamp01(value);
  return v <= 0.04045 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
}

function linearToSrgb(value: number): number {
  const v: number = clamp01(value);
  return v <= 0.0031308 ? v * 12.92 : 1.055 * Math.pow(v, 1 / 2.4) - 0.055;
}

/** 每个阶段完成后通过该函数上报 0..1 全局进度。 */
function report(onProgress: ((ratio: number) => void) | undefined, ratio: number): void {
  if (onProgress === undefined) {
    return;
  }
  onProgress(clamp01(ratio));
}

function yieldToUi(): Promise<void> {
  return new Promise<void>((resolve) => {
    setTimeout(() => {
      resolve();
    }, 0);
  });
}

/**
 * 拍摄时横滚采样器（加速度计）。
 *
 * 与水平仪 LevelOverlay 使用同一重力方向公式；只在小角度（≤5°）用于 `_AUTO` 副本。
 * 订阅失败、手机平放（屏幕平面内重力接近 0）或没有采样时返回 NaN，由优化器跳过并记录。
 * 采样不阻塞快门，stop() 后立即退订；多次调用 start/stop 安全。
 */
export class CaptureRollProbe {
  private active: boolean = false;
  private valid: boolean = false;
  private smoothX: number = 0;
  private smoothY: number = 0;
  private hasSmoothing: boolean = false;

  private onData = (data: sensor.AccelerometerResponse): void => {
    const ax: number = Number(data.x);
    const ay: number = Number(data.y);
    if (!Number.isFinite(ax) || !Number.isFinite(ay)) {
      return;
    }
    if (!this.hasSmoothing) {
      this.smoothX = ax;
      this.smoothY = ay;
      this.hasSmoothing = true;
    } else {
      // 约 20ms 采样；轻度平滑抑制手抖噪声，不改变拍摄瞬间的整体姿态。
      this.smoothX = this.smoothX * 0.8 + ax * 0.2;
      this.smoothY = this.smoothY * 0.8 + ay * 0.2;
    }
    // 平放桌面时重力几乎不在屏幕平面内，角度不可信。
    this.valid = this.smoothX * this.smoothX + this.smoothY * this.smoothY >= 1;
  };

  start(): void {
    if (this.active) {
      return;
    }
    this.valid = false;
    this.hasSmoothing = false;
    this.smoothX = 0;
    this.smoothY = 0;
    try {
      sensor.on(sensor.SensorId.ACCELEROMETER, this.onData, { interval: 20000000 });
      this.active = true;
    } catch (error) {
      this.active = false;
      Logger.warn(TAG, `自动优化横滚采样订阅失败：${formatError(error as Object)}`);
    }
  }

  /** 停止采样并返回拍摄窗口内的横滚角（度，折叠到 [-90, 90]）；不可用返回 NaN。 */
  stop(): number {
    if (!this.active) {
      return Number.NaN;
    }
    try {
      sensor.off(sensor.SensorId.ACCELEROMETER, this.onData);
    } catch (error) {
      // 部分设备/SDK 在退订时抛错；不影响已采集数据。
    }
    this.active = false;
    if (!this.valid) {
      return Number.NaN;
    }
    let raw: number = Math.atan2(this.smoothX, this.smoothY) * 180 / Math.PI;
    // 水平线旋转 180° 视觉等价，折叠到 [-90, 90]，与 LevelOverlay 一致。
    while (raw > 90) {
      raw -= 180;
    }
    while (raw < -90) {
      raw += 180;
    }
    return raw;
  }

  cancel(): void {
    if (this.active) {
      try {
        sensor.off(sensor.SensorId.ACCELEROMETER, this.onData);
      } catch (error) {
      }
    }
    this.active = false;
    this.valid = false;
    this.hasSmoothing = false;
  }
}

/** 从成片 JPEG EXIF 中读出的自动优化参数；全部字段可选，缺失保持 0/-1/NaN。 */
export class AutoExifSnapshot {
  iso: number = 0;
  shutterSeconds: number = 0;
  aperture: number = 0;
  focalLengthMm: number = 0;
  focalLength35mm: number = 0;
  exposureBiasEv: number = 0;
  /** 0=自动，1=手动，-1=未知（EXIF WhiteBalance）。 */
  whiteBalance: number = -1;
  flashFired: boolean = false;
  flashKnown: boolean = false;
  /** 0=标准，1=风光，2=人像，3=夜景，-1=未知。 */
  sceneCaptureType: number = -1;
  subjectDistance: number = 0;
  width: number = 0;
  height: number = 0;
  orientation: number = 0;
  lensModel: string = '';
  /** 华为扩展 EXIF HwMnoteRollAngle（度）；不可用为 NaN。 */
  rollAngleDeg: number = Number.NaN;
  /** 0=未知，1=日光，2=荧光，3=白炽灯，4=闪光，…（EXIF LightSource）。 */
  lightSource: number = -1;
  /** 成功读取到的 EXIF 标签说明，用于旁车/UI 追溯。 */
  sourceLabels: string[] = [];
}

/** 单次优化的可选输入。 */
export class PhotoOptimizeOptions {
  /** 拍摄窗口内加速度计横滚角（度）；NaN 表示不可用。 */
  rollDegrees: number = Number.NaN;
  /** 横滚来源说明（例如“加速度计（拍摄时）”）。 */
  rollSource: string = '';
  /** 手动色温（K）；0 表示未手动设置。当前 UI 未暴露逐档 Kelvin。 */
  manualKelvin: number = 0;
  /** 副本后缀：自动优化 `_AUTO`，AI 增强 `_AI`。 */
  outputSuffix: string = '_AUTO';
  /** 是否启用 AI 增强链（场景调参 + 输出曲线 + 自然饱和度 + 清晰度 + 场景 LUT）。 */
  aiEnhance: boolean = false;
  /**
   * 动态 AI LUT（1.3.0）：LUT 由成片统计生成，已包含曝光/对比/饱和度/色温，
   * 为 true 时不再叠加固定的 AI 曝光/输出曲线/自然饱和度，避免重复调色。
   */
  dynamicAiLut: boolean = false;
  /**
   * AI 场景 LUT 选择器。PhotoOptimizer 在成片场景分析后回调；
   * 返回 undefined 表示该场景不套 LUT（仍然执行完整自动修补）。
   */
  aiLutProvider?: (scene: SceneResult) => AiLutSelection | undefined = undefined;
}

/** 优化结果；失败/取消也返回该对象，绝不把异常抛给 UI。 */
export class PhotoOptimizeResult {
  ok: boolean = false;
  cancelled: boolean = false;
  uri: string = '';
  error: string = '';
  /** 可直接展示的中文提示（成功/取消/失败均包含原图保留说明）。 */
  note: string = '';
  /** 写入旁车的参数快照（成功和失败都带来源/跳过阶段）。 */
  parameters: AutoOptimizeParameters = new AutoOptimizeParameters();
}

class RgbaBufferResult {
  readonly buffer: ArrayBuffer;
  readonly width: number;
  readonly height: number;

  constructor(buffer: ArrayBuffer, width: number, height: number) {
    this.buffer = buffer;
    this.width = width;
    this.height = height;
  }
}

class WhiteBalancePlan {
  readonly gainR: number;
  readonly gainG: number;
  readonly gainB: number;
  readonly source: string;
  readonly note: string;

  constructor(gainR: number, gainG: number, gainB: number, source: string, note: string) {
    this.gainR = gainR;
    this.gainG = gainG;
    this.gainB = gainB;
    this.source = source;
    this.note = note;
  }
}

/** 调用方提供的场景 LUT 选择（与 Android SceneLutMapper 的结果对齐）。 */
export class AiLutSelection {
  readonly lut: Lut3D;
  readonly strength: number;
  readonly presetId: string;
  readonly presetName: string;

  constructor(lut: Lut3D, strength: number, presetId: string, presetName: string) {
    this.lut = lut;
    this.strength = clamp01(strength);
    this.presetId = presetId;
    this.presetName = presetName;
  }
}

/**
 * AI 增强场景调参（与 Android `AiEnhanceProfile` 数值保持一致）。
 * 数值保守：AI 副本要明显优于原图，但不能变成重口味滤镜。
 */
class AiSceneTuning {
  readonly denoiseScale: number;
  readonly toneEvBias: number;
  readonly highlightScale: number;
  readonly whiteBalanceBlend: number;
  readonly sharpenScale: number;
  readonly vibrance: number;
  readonly clarity: number;
  readonly contrast: number;
  readonly shadowLift: number;
  readonly skinProtection: number;

  constructor(denoiseScale: number, toneEvBias: number, highlightScale: number,
    whiteBalanceBlend: number, sharpenScale: number, vibrance: number, clarity: number,
    contrast: number, shadowLift: number, skinProtection: number) {
    this.denoiseScale = denoiseScale;
    this.toneEvBias = toneEvBias;
    this.highlightScale = highlightScale;
    this.whiteBalanceBlend = whiteBalanceBlend;
    this.sharpenScale = sharpenScale;
    this.vibrance = vibrance;
    this.clarity = clarity;
    this.contrast = contrast;
    this.shadowLift = shadowLift;
    this.skinProtection = skinProtection;
  }
}

/** 输出端 256 项 S 曲线（与 Android `AiEnhanceProfile.buildOutputCurve` 同构）。 */
class OutputCurve {
  readonly values: Uint8Array = new Uint8Array(256);
  readonly applied: boolean = false;

  constructor(blackPoint: number, whitePoint: number, contrast: number,
    shadowLift: number, highlightRolloff: number) {
    const black: number = clamp(blackPoint, 0, 0.20);
    const white: number = clamp(whitePoint, black + 0.25, 1);
    const safeContrast: number = clamp(contrast, -0.30, 0.35);
    const lift: number = clamp(shadowLift, 0, 0.30);
    const rolloff: number = clamp(highlightRolloff, 0, 0.5);
    const invRange: number = 1 / (white - black);
    let previous: number = 0;
    let changed: boolean = false;
    for (let index = 0; index < 256; index++) {
      const x: number = index / 255;
      let y: number = clamp((x - black) * invRange, 0, 1);
      if (lift > 0.0001) {
        y = 1 - Math.pow(1 - y, 1 + lift);
        changed = true;
      }
      if (rolloff > 0.0001) {
        y = y / (1 + rolloff * y * (1 - y));
        changed = true;
      }
      if (Math.abs(safeContrast) > 0.0001) {
        const smooth: number = y * y * (3 - 2 * y);
        y = y + safeContrast * (smooth - y);
        changed = true;
      }
      const quantized: number = clampByte(y * 255);
      const monotonic: number = Math.max(previous, quantized);
      this.values[index] = monotonic;
      previous = monotonic;
    }
    this.applied = changed || black > 0.0001 || white < 0.9999;
  }
}

/**
 * HarmonyOS 本地自动优化器。
 *
 * 所有阶段在 RGBA_8888 像素缓冲上完成；输出通过 MediaLib 保存为 `_AUTO` 独立资产。
 * 不读取 Camera Kit 内参（无公开 API），因此镜头畸变校正固定跳过并在参数快照中记录。
 */
export class PhotoOptimizer {
  /**
   * 读取 EXIF。全部字段独立 try/catch；不可用字段保持默认值，不影响后续处理。
   * 使用 ImageSource.getImageProperty（Harmony 唯一公开的 EXIF 读取入口）。
   */
  static async readExif(jpeg: ArrayBuffer): Promise<AutoExifSnapshot> {
    const snapshot: AutoExifSnapshot = new AutoExifSnapshot();
    if (jpeg === undefined || jpeg.byteLength === 0) {
      return snapshot;
    }
    let source: image.ImageSource | undefined = undefined;
    try {
      source = image.createImageSource(jpeg);
      if (source === undefined) {
        return snapshot;
      }
      return await PhotoOptimizer.readExifFromSource(source);
    } catch (error) {
      Logger.warn(TAG, `读取自动优化 EXIF 失败：${formatError(error as Object)}`);
      return snapshot;
    } finally {
      if (source !== undefined) {
        try {
          await source.release();
        } catch (error) {
        }
      }
    }
  }

  /**
   * 执行完整优化链并保存 `_AUTO` 副本。
   * @param context 用于 MediaLib 保存
   * @param jpeg 相机返回的 JPEG 数据
   * @param baseTitle 原始照片标题（不含扩展名）
   * @param options 拍摄时横滚等外部参数
   * @param token 协作式取消令牌
   * @param onProgress 0..1 进度回调
   */
  static async optimize(context: common.Context, jpeg: ArrayBuffer, baseTitle: string,
    options: PhotoOptimizeOptions, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<PhotoOptimizeResult> {
    const result: PhotoOptimizeResult = new PhotoOptimizeResult();
    const parameters: AutoOptimizeParameters = result.parameters;
    const startedAt: number = Date.now();
    let source: image.ImageSource | undefined = undefined;
    let decoded: image.PixelMap | undefined = undefined;
    let outputPixelMap: image.PixelMap | undefined = undefined;
    let packer: image.ImagePacker | undefined = undefined;

    // 固定跳过的阶段：必须明确记录，不能静默假装执行（设计稿原则 2/3）。
    parameters.skippedStages.push('镜头畸变校正（Harmony Camera Kit 无公开内参/畸变系数，不猜测）');
    parameters.skippedStages.push('COLOR_CORRECTION_GAINS 白平衡增益（Harmony 无公开 API，改用 EXIF/灰世界）');
    parameters.skippedStages.push('镜头 MTF/传感器尺寸精算（无公开传感器尺寸，锐化仅按 EXIF 光圈/ISO 近似）');

    try {
      if (jpeg === undefined || jpeg.byteLength === 0) {
        throw new LumacraftError('待优化的 JPEG 数据为空');
      }
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      report(onProgress, 0.01);
      source = image.createImageSource(jpeg);
      if (source === undefined) {
        throw new LumacraftError('无法解析照片数据');
      }
      const exif: AutoExifSnapshot = await PhotoOptimizer.readExifFromSource(source);
      const info: image.ImageInfo = await withTimeout(source.getImageInfo(), 5000, '读取照片信息');
      const sourceWidth: number = Math.floor(info.size.width);
      const sourceHeight: number = Math.floor(info.size.height);
      if (sourceWidth <= 0 || sourceHeight <= 0) {
        throw new LumacraftError('照片尺寸非法');
      }
      parameters.sourceWidth = sourceWidth;
      parameters.sourceHeight = sourceHeight;
      parameters.pixelBudget = MAX_AUTO_PIXELS;
      parameters.quality = AUTO_JPEG_QUALITY;

      const desired: image.Size = PhotoOptimizer.fitBudget(sourceWidth, sourceHeight);
      const decodingOptions: image.DecodingOptions = {
        desiredSize: desired,
        desiredPixelFormat: image.PixelMapFormat.RGBA_8888,
        editable: true
      };
      decoded = await withTimeout(source.createPixelMap(decodingOptions), 12000, '解码照片');
      if (decoded === undefined) {
        throw new LumacraftError('解码照片失败');
      }
      const decodedInfo: image.ImageInfo = await decoded.getImageInfo();
      const width: number = Math.floor(decodedInfo.size.width);
      const height: number = Math.floor(decodedInfo.size.height);
      if (width <= 0 || height <= 0) {
        throw new LumacraftError('解码照片尺寸非法');
      }
      const pixelCount: number = width * height;
      const buffer = new ArrayBuffer(pixelCount * 4);
      await withTimeout(decoded.readPixelsToBuffer(buffer), 5000, '读取照片像素');
      const pixels = new Uint8Array(buffer);
      await PhotoOptimizer.releasePixelMap(decoded);
      decoded = undefined;
      await PhotoOptimizer.releaseSource(source);
      source = undefined;
      report(onProgress, 0.10);
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }

      // 复用现有场景/肤色统计：只用于调整强度与肤色保护，不改动原图。
      const scene: SceneResult = SceneAnalyzer.analyzeRgba(buffer, width, height);
      parameters.scene = sceneLabel(scene.scene);
      const profile: AutoOptimizeParameters = parameters;
      PhotoOptimizer.buildParameterProfile(profile, exif, scene, options, width, height);
      const aiTuning: AiSceneTuning | undefined = options.aiEnhance ?
        PhotoOptimizer.aiTuningFor(scene.scene) : undefined;
      let aiLut: AiLutSelection | undefined = undefined;
      if (options.aiEnhance && options.aiLutProvider !== undefined) {
        aiLut = options.aiLutProvider(scene);
        if (aiLut !== undefined) {
          parameters.sourceLabels.push(`AI 场景 LUT：${aiLut.presetName}（${aiLut.presetId}）` +
            ` · 强度 ${aiLut.strength.toFixed(2)}`);
        }
      }
      let aiPercentiles: number[] = [0, 0.5, 1];
      if (aiTuning !== undefined) {
        // 与 Android 一样在降噪/色调/WB 之前统计，避免处理链改变分位。
        aiPercentiles = PhotoOptimizer.estimatePercentiles(pixels, width, height);
        profile.aiEnhance = true;
        profile.vibrance = aiTuning.vibrance;
        profile.clarity = aiTuning.clarity;
        parameters.sourceLabels.push(`AI 场景调参：降噪×${aiTuning.denoiseScale.toFixed(2)} · ` +
          `锐化×${aiTuning.sharpenScale.toFixed(2)} · 自然饱和度 ${aiTuning.vibrance.toFixed(2)} · ` +
          `清晰度 ${aiTuning.clarity.toFixed(2)}`);
      }

      // 3.2 噪声模型：sigma 为 8-bit 码值；用 16 码值作为强度归一化参考。
      const sigma8: number = PhotoOptimizer.noiseSigma8(profile.iso, profile.shutterSeconds);
      let denoiseStrength: number = clamp(0.15 + 0.55 * clamp01(sigma8 / 16), 0, 0.9);
      if (profile.iso <= 200 && profile.shutterSeconds <= (1 / 30)) {
        // 低 ISO 且快门不慢：噪声很小，进一步降低强度保护细节。
        denoiseStrength *= 0.75;
      }
      if (exif.sceneCaptureType === 3 || scene.scene === SceneType.NIGHT) {
        denoiseStrength *= 1.1;
      }
      if (aiTuning !== undefined) {
        denoiseStrength *= aiTuning.denoiseScale;
      }
      profile.noiseSigma = sigma8;
      profile.denoiseStrength = clamp(denoiseStrength, 0, 0.9);
      parameters.sourceLabels.push(`噪声模型 sigma=${sigma8.toFixed(2)}（8-bit）· 降噪强度 ${profile.denoiseStrength.toFixed(2)}`);
      report(onProgress, 0.14);

      const skinMask: Uint8Array | undefined =
        await PhotoOptimizer.buildSkinMaskIfNeeded(pixels, width, height, scene, token,
          (ratio: number): void => {
            report(onProgress, 0.14 + 0.06 * ratio);
          });

      // 3.2 噪声模型 → 边缘感知降噪
      await PhotoOptimizer.denoise(pixels, width, height, profile.denoiseStrength, profile.noiseSigma,
        skinMask, token, (ratio: number): void => {
          report(onProgress, 0.20 + 0.25 * ratio);
        });

      // 3.3 高光保护色调映射（线性光下估计 p98，胶片肩部只在膝点以上生效）
      const p98: number = PhotoOptimizer.estimateP98(pixels, width, height);
      profile.highlightP98 = p98;
      const baseToneEv: number = PhotoOptimizer.computeToneEv(exif, scene);
      const aiExposureBias: number = aiTuning !== undefined && !options.dynamicAiLut ?
        PhotoOptimizer.adaptiveExposureBias(aiPercentiles[1], scene.scene) : 0;
      const aiToneBias: number = aiTuning !== undefined && !options.dynamicAiLut ?
        aiTuning.toneEvBias : 0;
      const toneEv: number = clamp(baseToneEv + aiToneBias + aiExposureBias, -1, 1);
      const baseKnee: number = PhotoOptimizer.highlightKnee(p98);
      const knee: number = aiTuning !== undefined ?
        clamp(baseKnee / aiTuning.highlightScale, 0.55, 0.98) : baseKnee;
      profile.toneExposureEv = toneEv;
      profile.highlightKnee = knee;
      parameters.sourceLabels.push(`色调映射 EV ${(toneEv >= 0 ? '+' : '')}${toneEv.toFixed(2)} · ` +
        `高光膝点 ${knee.toFixed(2)}（EXIF 曝光/ISO + p98）`);
      await PhotoOptimizer.applyToneCurve(pixels, width, height, toneEv, knee, token,
        (ratio: number): void => {
          report(onProgress, 0.45 + 0.10 * ratio);
        });
      // 3.4 白平衡（EXIF 白平衡/手动色温/灰世界 + 肤色掩膜收缩 50%）
      let wb: WhiteBalancePlan = PhotoOptimizer.computeWhiteBalance(pixels, width, height,
        exif, scene, options);
      if (aiTuning !== undefined) {
        // 场景化白平衡：日落/美食保留暖色，文档更中性。
        const blend: number = aiTuning.whiteBalanceBlend;
        wb = new WhiteBalancePlan(
          1 + (wb.gainR - 1) * blend,
          1,
          1 + (wb.gainB - 1) * blend,
          `${wb.source} · AI 场景化`,
          wb.note);
      }
      profile.whiteBalanceSource = wb.source;
      profile.gainR = wb.gainR;
      profile.gainG = wb.gainG;
      profile.gainB = wb.gainB;
      parameters.sourceLabels.push(`白平衡：${wb.source} · ` +
        `增益 R${wb.gainR.toFixed(2)}/G${wb.gainG.toFixed(2)}/B${wb.gainB.toFixed(2)}`);
      if (wb.note.length > 0) {
        parameters.sourceLabels.push(wb.note);
      }
      await PhotoOptimizer.applyWhiteBalance(pixels, width, height, wb, skinMask, token,
        (ratio: number): void => {
          report(onProgress, 0.55 + 0.06 * ratio);
        });

      // AI 输出 S 曲线：黑/白点拉伸、阴影提亮、高光收束与自适应对比。
      // 动态 LUT 已包含这些色调项，不再重复。
      if (aiTuning !== undefined && !options.dynamicAiLut) {
        const blackPoint: number = clamp(aiPercentiles[0], 0, 0.06);
        const whitePoint: number = clamp(aiPercentiles[2], 0.85, 1);
        const curve: OutputCurve = new OutputCurve(
          blackPoint,
          whitePoint,
          PhotoOptimizer.adaptiveContrast(aiTuning.contrast, aiPercentiles[0], aiPercentiles[2]),
          aiTuning.shadowLift,
          0.15);
        if (curve.applied) {
          await PhotoOptimizer.applyOutputCurve(pixels, width, height, curve, token,
            (ratio: number): void => {
              report(onProgress, 0.61 + 0.03 * ratio);
            });
          parameters.sourceLabels.push(`AI 输出曲线：黑点 ${blackPoint.toFixed(2)} · ` +
            `白点 ${whitePoint.toFixed(2)} · 阴影提亮 ${aiTuning.shadowLift.toFixed(2)}`);
        }
      }

      // AI 场景 LUT：放在色调/白平衡/输出曲线之后、自然饱和度与锐化之前，
      // 与 Android `_AI` 的管线顺序一致；锐化只处理亮度细节，不会破坏 LUT 色相。
      if (aiLut !== undefined && aiLut.strength > 0.001) {
        await PhotoOptimizer.applyLutChunked(pixels, width, height, aiLut, token,
          (ratio: number): void => {
            report(onProgress, 0.64 + 0.02 * ratio);
          });
        profile.lutPreset = aiLut.presetId;
        profile.lutStrength = aiLut.strength;
        parameters.sourceLabels.push(`场景 LUT 已应用：${aiLut.presetName} · ${aiLut.strength.toFixed(2)}`);
      } else if (options.aiEnhance) {
        parameters.skippedStages.push('AI 场景 LUT（未识别可靠场景或场景无对应 LUT，仍执行自动修补）');
      }

      // AI 自然饱和度：只提升低饱和像素，肤色按场景保护系数收缩。
      // 动态 LUT 已包含饱和度调整，不再叠加。
      if (aiTuning !== undefined && !options.dynamicAiLut && aiTuning.vibrance > 0.001) {
        await PhotoOptimizer.applyVibrance(pixels, width, height, aiTuning.vibrance,
          aiTuning.skinProtection, skinMask, token, (ratio: number): void => {
            report(onProgress, 0.66 + 0.02 * ratio);
          });
        parameters.sourceLabels.push(`AI 自然饱和度 ${aiTuning.vibrance.toFixed(2)}`);
      }

      // 3.5 锐化（按光圈/ISO 自适应 + 邻域过冲限幅）
      const baseSharpen: number = PhotoOptimizer.computeSharpenAmount(exif, scene);
      profile.sharpenAmount = aiTuning !== undefined ?
        clamp(baseSharpen * aiTuning.sharpenScale, 0.05, 0.95) : baseSharpen;
      parameters.sourceLabels.push(`锐化强度 ${profile.sharpenAmount.toFixed(2)}` +
        `（EXIF 光圈/ISO + 场景${aiTuning !== undefined ? ' + AI' : ''}）`);
      await PhotoOptimizer.sharpen(pixels, width, height, profile.sharpenAmount, skinMask, token,
        (ratio: number): void => {
          report(onProgress, 0.72 + 0.10 * ratio);
        });

      // AI 清晰度：4px 网格低通亮度回加，肤色/极亮极暗保护。
      if (aiTuning !== undefined && aiTuning.clarity > 0.001) {
        await PhotoOptimizer.applyClarity(pixels, width, height, aiTuning.clarity,
          aiTuning.skinProtection, token, (ratio: number): void => {
            report(onProgress, 0.82 + 0.04 * ratio);
          });
        parameters.sourceLabels.push(`AI 清晰度 ${aiTuning.clarity.toFixed(2)}`);
      }

      // 3.6 小角度横滚校正 + 最大内接裁剪（超过 5° 只记录建议重拍）
      let outputBuffer: ArrayBuffer = buffer;
      let outputWidth: number = width;
      let outputHeight: number = height;
      const roll: number = PhotoOptimizer.resolveRoll(exif, options);
      profile.rollDegrees = Number.isFinite(roll) ? roll : 0;
      profile.rollSource = PhotoOptimizer.resolveRollSource(exif, options);
      // 先估算裁剪后尺寸；极端长宽比下横滚裁剪会损失过半画面，此时跳过而非让整次优化失败。
      const rollSin: number = Number.isFinite(roll) ? Math.abs(Math.sin(roll * Math.PI / 180)) : 0;
      const estimatedCropWidth: number = Number.isFinite(roll) ? width - 1.15 * height * rollSin : width;
      const estimatedCropHeight: number = Number.isFinite(roll) ? height - 1.15 * width * rollSin : height;
      const rotationViable: boolean = estimatedCropWidth >= width * 0.5 && estimatedCropHeight >= height * 0.5;
      if (Number.isFinite(roll) && Math.abs(roll) >= MIN_ROLL_APPLY_DEG &&
        Math.abs(roll) <= MAX_ROLL_APPLY_DEG && rotationViable) {
        const rotated: RgbaBufferResult = await PhotoOptimizer.rotateAndCrop(
          pixels, width, height, -roll, token, (ratio: number): void => {
            report(onProgress, 0.87 + 0.04 * ratio);
          });
        outputBuffer = rotated.buffer;
        outputWidth = rotated.width;
        outputHeight = rotated.height;
        profile.rollApplied = true;
        profile.rollCorrectionDegrees = -roll;
        parameters.sourceLabels.push(`横滚 ${roll.toFixed(1)}°（${profile.rollSource}）→ 校正 ${(-roll).toFixed(1)}°，裁剪 ${outputWidth}×${outputHeight}`);
      } else if (Number.isFinite(roll) && Math.abs(roll) >= MIN_ROLL_APPLY_DEG &&
        Math.abs(roll) <= MAX_ROLL_APPLY_DEG && !rotationViable) {
        parameters.skippedStages.push(`横滚校正（${width}×${height} 长宽比下裁剪损失过大，跳过旋转）`);
      } else if (Number.isFinite(roll) && Math.abs(roll) > MAX_ROLL_APPLY_DEG) {
        parameters.skippedStages.push(`横滚校正（测得 ${roll.toFixed(1)}°，超过 5°，建议重拍；不强行拉直）`);
      } else if (Number.isFinite(roll)) {
        parameters.skippedStages.push(`横滚校正（|roll|=${Math.abs(roll).toFixed(1)}° 小于 ${MIN_ROLL_APPLY_DEG}°，无需裁剪）`);
      } else {
        parameters.skippedStages.push('横滚校正（无 EXIF HwMnoteRollAngle 且加速度计不可用）');
      }
      profile.outputWidth = outputWidth;
      profile.outputHeight = outputHeight;

      report(onProgress, 0.98);
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 AI 增强', ERR_CANCELLED);
      }

      // 输出独立 PixelMap 并编码；原图字节从未被改写。
      const initOptions: image.InitializationOptions = {
        size: { width: outputWidth, height: outputHeight },
        pixelFormat: image.PixelMapFormat.RGBA_8888,
        editable: false,
        alphaType: image.AlphaType.OPAQUE
      };
      outputPixelMap = await image.createPixelMap(outputBuffer, initOptions);
      if (outputPixelMap === undefined) {
        throw new LumacraftError('创建优化照片失败');
      }
      packer = image.createImagePacker();
      const packingOptions: image.PackingOption = {
        format: 'image/jpeg',
        quality: AUTO_JPEG_QUALITY
      };
      const baked: ArrayBuffer = await withTimeout(
        packer.packing(outputPixelMap, packingOptions), 20000, '编码自动优化照片');
      const suffix: string = options.outputSuffix.length > 0 ? options.outputSuffix : '_AUTO';
      const title: string = `${baseTitle}${suffix}`;
      const uri: string = await MediaLib.saveImageBuffer(context, baked, title);
      result.uri = uri;
      result.ok = true;
      result.error = '';
      if (options.aiEnhance) {
        result.note = aiLut !== undefined ?
          `AI 增强：${sceneLabel(scene.scene)} · ${aiLut.presetName}，已另存 _AI 副本` :
          `AI 增强：${sceneLabel(scene.scene)}，已另存 _AI 副本`;
      } else {
        result.note = '本地自动优化：已另存 _AUTO 副本';
      }
      profile.durationMs = Date.now() - startedAt;
      report(onProgress, 1.0);
      Logger.info(TAG, `${suffix} 副本已保存：${uri} · ${profile.durationMs}ms`);
      return result;
    } catch (error) {
      if (hasErrorCode(error as Object, ERR_CANCELLED)) {
        result.cancelled = true;
        result.note = '本地自动优化：已取消，原图已保留';
      } else if (formatError(error as Object).indexOf('用户取消') >= 0) {
        result.cancelled = true;
        result.note = '本地自动优化：已取消保存，原图已保留';
      } else {
        result.error = formatError(error as Object);
        result.note = `本地自动优化失败，原图已保留：${result.error}`;
        Logger.warn(TAG, result.note);
      }
      parameters.durationMs = Date.now() - startedAt;
      return result;
    } finally {
      if (packer !== undefined) {
        try {
          await packer.release();
        } catch (error) {
        }
      }
      await PhotoOptimizer.releasePixelMap(outputPixelMap);
      await PhotoOptimizer.releasePixelMap(decoded);
      await PhotoOptimizer.releaseSource(source);
    }
  }

  /** 按最长边 4096 与 2.5MP 双预算取更严格者；不放大。 */
  private static fitBudget(width: number, height: number): image.Size {
    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) {
      throw new LumacraftError('图片尺寸非法');
    }
    const pixels: number = width * height;
    const pixelScale: number = pixels > MAX_AUTO_PIXELS ? Math.sqrt(MAX_AUTO_PIXELS / pixels) : 1;
    const longEdge: number = Math.max(width, height);
    const edgeScale: number = longEdge > MAX_AUTO_EDGE ? MAX_AUTO_EDGE / longEdge : 1;
    const scale: number = Math.min(1, Math.min(pixelScale, edgeScale));
    const size: image.Size = {
      width: Math.max(1, Math.floor(width * scale)),
      height: Math.max(1, Math.floor(height * scale))
    };
    return size;
  }

  private static async releaseSource(source: image.ImageSource | undefined): Promise<void> {
    if (source === undefined) {
      return;
    }
    try {
      await source.release();
    } catch (error) {
    }
  }

  private static async releasePixelMap(pixelMap: image.PixelMap | undefined): Promise<void> {
    if (pixelMap === undefined) {
      return;
    }
    try {
      await pixelMap.release();
    } catch (error) {
    }
  }

  private static async readExifFromSource(source: image.ImageSource): Promise<AutoExifSnapshot> {
    const exif: AutoExifSnapshot = new AutoExifSnapshot();
    const keys: Array<image.PropertyKey> = [
      image.PropertyKey.ISO_SPEED_RATINGS,
      image.PropertyKey.EXPOSURE_TIME,
      image.PropertyKey.F_NUMBER,
      image.PropertyKey.FOCAL_LENGTH,
      image.PropertyKey.FOCAL_LENGTH_IN_35_MM_FILM,
      image.PropertyKey.EXPOSURE_BIAS_VALUE,
      image.PropertyKey.WHITE_BALANCE,
      image.PropertyKey.FLASH,
      image.PropertyKey.SCENE_CAPTURE_TYPE,
      image.PropertyKey.SUBJECT_DISTANCE,
      image.PropertyKey.IMAGE_WIDTH,
      image.PropertyKey.IMAGE_LENGTH,
      image.PropertyKey.ORIENTATION,
      image.PropertyKey.LENS_MODEL,
      image.PropertyKey.ROLL_ANGLE,
      image.PropertyKey.LIGHT_SOURCE
    ];
    const reads: Array<Promise<string>> = [];
    for (let i = 0; i < keys.length; i++) {
      reads.push(PhotoOptimizer.readProperty(source, keys[i]));
    }
    // 每个 readProperty 内部都有超时与 catch，Promise.all 不会因单字段缺失而整体失败。
    const values: Array<string> = await Promise.all(reads);

    const iso: number = Math.round(PhotoOptimizer.parseNumber(values[0]));
    if (iso > 0) {
      exif.iso = iso;
      exif.sourceLabels.push(`ISO ${iso}（EXIF）`);
    }
    const shutter: number = PhotoOptimizer.parseShutterSeconds(values[1]);
    if (shutter > 0) {
      exif.shutterSeconds = shutter;
      exif.sourceLabels.push(`快门 ${PhotoOptimizer.formatShutter(shutter)}（EXIF）`);
    }
    const aperture: number = PhotoOptimizer.parseNumber(values[2]);
    if (aperture > 0) {
      exif.aperture = aperture;
      exif.sourceLabels.push(`光圈 f/${aperture.toFixed(1)}（EXIF）`);
    }
    const focal: number = PhotoOptimizer.parseNumber(values[3]);
    if (focal > 0) {
      exif.focalLengthMm = focal;
      exif.sourceLabels.push(`焦距 ${focal.toFixed(1)}mm（EXIF）`);
    }
    const focal35: number = PhotoOptimizer.parseNumber(values[4]);
    if (focal35 > 0) {
      exif.focalLength35mm = focal35;
      exif.sourceLabels.push(`35mm 等效 ${Math.round(focal35)}mm（EXIF）`);
    } else if (focal > 0) {
      exif.sourceLabels.push('35mm 等效未知（无 EXIF FocalLengthIn35mmFilm）');
    }
    const bias: number = PhotoOptimizer.parseRational(values[5]);
    if (values[5].length > 0) {
      exif.exposureBiasEv = bias;
      exif.sourceLabels.push(`曝光补偿 ${bias >= 0 ? '+' : ''}${bias.toFixed(2)} EV（EXIF）`);
    }
    exif.whiteBalance = PhotoOptimizer.parseWhiteBalance(values[6]);
    if (exif.whiteBalance >= 0) {
      exif.sourceLabels.push(`白平衡 ${exif.whiteBalance === 1 ? '手动' : '自动'}（EXIF）`);
    }
    exif.flashFired = PhotoOptimizer.parseFlashFired(values[7]);
    exif.flashKnown = values[7].length > 0;
    if (exif.flashKnown) {
      exif.sourceLabels.push(`闪光 ${exif.flashFired ? '已触发' : '未触发'}（EXIF）`);
    }
    exif.sceneCaptureType = PhotoOptimizer.parseSceneCapture(values[8]);
    if (exif.sceneCaptureType >= 0) {
      exif.sourceLabels.push(`场景 ${PhotoOptimizer.sceneCaptureLabel(exif.sceneCaptureType)}（EXIF）`);
    }
    const subjectDistance: number = PhotoOptimizer.parseRational(values[9]);
    if (subjectDistance > 0) {
      exif.subjectDistance = subjectDistance;
      exif.sourceLabels.push(`对焦距离 ${subjectDistance.toFixed(2)}m（EXIF SubjectDistance）`);
    }
    exif.width = Math.round(PhotoOptimizer.parseNumber(values[10]));
    exif.height = Math.round(PhotoOptimizer.parseNumber(values[11]));
    exif.orientation = Math.round(PhotoOptimizer.parseNumber(values[12]));
    if (exif.orientation > 0) {
      exif.sourceLabels.push(`方向 ${exif.orientation}（EXIF）`);
    }
    if (values[13].length > 0) {
      const lens: string = values[13].trim();
      if (lens.length > 0) {
        exif.lensModel = lens.substring(0, 80);
        exif.sourceLabels.push(`镜头 ${exif.lensModel}（EXIF LensModel）`);
      }
    }
    if (values[14].length > 0) {
      const roll: number = PhotoOptimizer.parseNumber(values[14]);
      if (Number.isFinite(roll)) {
        exif.rollAngleDeg = roll;
        exif.sourceLabels.push(`EXIF HwMnoteRollAngle ${roll.toFixed(1)}°`);
      }
    }
    const lightSource: number = Math.round(PhotoOptimizer.parseNumber(values[15]));
    if (values[15].length > 0 && lightSource > 0) {
      exif.lightSource = lightSource;
      exif.sourceLabels.push(`光源 ${PhotoOptimizer.lightSourceLabel(lightSource)}（EXIF LightSource）`);
    }
    return exif;
  }

  private static async readProperty(source: image.ImageSource, key: image.PropertyKey): Promise<string> {
    try {
      const value: string = await withTimeout(source.getImageProperty(key), EXIF_TIMEOUT_MS, '读取 EXIF 字段');
      return value === undefined || value === null ? '' : value;
    } catch (error) {
      // 相机未写入该标签时系统会抛错；单字段缺失不影响其他字段。
      return '';
    }
  }

  private static parseNumber(raw: string): number {
    if (raw === undefined || raw === null || raw.length === 0) {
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

  /** 解析 "1/120"、"+0.33"、"1/2 m" 等；单个数字直接返回。 */
  private static parseRational(raw: string): number {
    if (raw === undefined || raw === null || raw.length === 0) {
      return 0;
    }
    const slash: number = raw.indexOf('/');
    if (slash > 0) {
      const numerator: number = PhotoOptimizer.parseNumber(raw.substring(0, slash));
      const denominator: number = PhotoOptimizer.parseNumber(raw.substring(slash + 1));
      if (numerator > 0 && denominator > 0) {
        return numerator / denominator;
      }
    }
    return PhotoOptimizer.parseNumber(raw);
  }

  private static parseShutterSeconds(raw: string): number {
    if (raw === undefined || raw === null || raw.length === 0) {
      return 0;
    }
    const lower: string = raw.toLowerCase();
    if (lower.indexOf('inf') >= 0) {
      return 0;
    }
    const seconds: number = PhotoOptimizer.parseRational(raw);
    if (!Number.isFinite(seconds) || seconds <= 0) {
      return 0;
    }
    return clamp(seconds, 1 / 100000, 60);
  }

  private static parseWhiteBalance(raw: string): number {
    if (raw === undefined || raw === null || raw.length === 0) {
      return -1;
    }
    const lower: string = raw.toLowerCase();
    if (lower.indexOf('manual') >= 0) {
      return 1;
    }
    if (lower.indexOf('auto') >= 0) {
      return 0;
    }
    const value: number = Math.round(PhotoOptimizer.parseNumber(raw));
    return value === 0 || value === 1 ? value : -1;
  }

  private static parseFlashFired(raw: string): boolean {
    if (raw === undefined || raw === null || raw.length === 0) {
      return false;
    }
    const lower: string = raw.toLowerCase();
    if (lower.indexOf('not fired') >= 0 || lower.indexOf('no flash') >= 0 ||
      lower.indexOf('did not fire') >= 0) {
      return false;
    }
    if (lower.indexOf('fired') >= 0) {
      return true;
    }
    const value: number = Math.round(PhotoOptimizer.parseNumber(raw));
    return (value & 1) === 1;
  }

  private static parseSceneCapture(raw: string): number {
    if (raw === undefined || raw === null || raw.length === 0) {
      return -1;
    }
    const lower: string = raw.toLowerCase();
    if (lower.indexOf('portrait') >= 0) {
      return 2;
    }
    if (lower.indexOf('landscape') >= 0) {
      return 1;
    }
    if (lower.indexOf('night') >= 0) {
      return 3;
    }
    if (lower.indexOf('standard') >= 0) {
      return 0;
    }
    const value: number = Math.round(PhotoOptimizer.parseNumber(raw));
    return value >= 0 && value <= 3 ? value : -1;
  }

  private static sceneCaptureLabel(value: number): string {
    if (value === 1) {
      return '风光';
    }
    if (value === 2) {
      return '人像';
    }
    if (value === 3) {
      return '夜景';
    }
    return '标准';
  }

  private static lightSourceLabel(value: number): string {
    if (value === 1) {
      return '日光';
    }
    if (value === 2) {
      return '荧光灯';
    }
    if (value === 3) {
      return '白炽灯';
    }
    if (value === 4) {
      return '闪光灯';
    }
    if (value === 9) {
      return '晴天';
    }
    if (value === 10) {
      return '阴天';
    }
    if (value === 11) {
      return '阴影';
    }
    return `未知(${value})`;
  }

  private static formatShutter(seconds: number): string {
    if (!Number.isFinite(seconds) || seconds <= 0) {
      return '—';
    }
    if (seconds >= 1) {
      return `${seconds.toFixed(1)}s`;
    }
    return `1/${Math.round(1 / seconds)}s`;
  }

  /**
   * 生成参数快照：把 EXIF 可得值、默认回退与场景统计写入旁车。
   * 缺失项使用设计稿约定默认值，并在 sourceLabels 中明确标注，不伪装为真实值。
   */
  private static buildParameterProfile(profile: AutoOptimizeParameters, exif: AutoExifSnapshot,
    scene: SceneResult, options: PhotoOptimizeOptions, width: number, height: number): void {
    profile.iso = exif.iso > 0 ? exif.iso : 100;
    profile.sourceLabels.push(exif.iso > 0 ? `ISO ${exif.iso}（EXIF）` : 'ISO 100（默认，EXIF 缺失）');
    profile.shutterSeconds = exif.shutterSeconds > 0 ? exif.shutterSeconds : (1 / 60);
    profile.sourceLabels.push(exif.shutterSeconds > 0 ?
      `快门 ${PhotoOptimizer.formatShutter(exif.shutterSeconds)}（EXIF）` : '快门 1/60s（默认，EXIF 缺失）');
    profile.aperture = exif.aperture > 0 ? exif.aperture : 1.8;
    profile.sourceLabels.push(exif.aperture > 0 ?
      `光圈 f/${exif.aperture.toFixed(1)}（EXIF）` : '光圈 f/1.8（默认，EXIF 缺失；锐化强度降低）');
    profile.focalLengthMm = exif.focalLengthMm;
    profile.focalLength35mm = exif.focalLength35mm;
    profile.exposureBiasEv = exif.exposureBiasEv;
    profile.whiteBalanceExif = exif.whiteBalance;
    profile.flashFired = exif.flashFired;
    profile.sceneCaptureType = exif.sceneCaptureType;
    profile.subjectDistance = exif.subjectDistance;
    profile.lensModel = exif.lensModel;
    profile.orientation = exif.orientation;
    if (exif.focalLengthMm > 0) {
      profile.sourceLabels.push(`焦距 ${exif.focalLengthMm.toFixed(1)}mm（EXIF）`);
    }
    if (exif.focalLength35mm > 0) {
      profile.sourceLabels.push(`35mm 等效 ${Math.round(exif.focalLength35mm)}mm（EXIF）`);
    } else {
      profile.sourceLabels.push('35mm 等效未知（无 EXIF FocalLengthIn35mmFilm）');
    }
    profile.sourceLabels.push(`曝光补偿 ${exif.exposureBiasEv >= 0 ? '+' : ''}${exif.exposureBiasEv.toFixed(2)} EV` +
      `${exif.exposureBiasEv !== 0 ? '（EXIF）' : '（EXIF/默认 0）'}`);
    if (exif.whiteBalance >= 0) {
      profile.sourceLabels.push(`白平衡 ${exif.whiteBalance === 1 ? '手动' : '自动'}（EXIF）`);
    } else {
      profile.sourceLabels.push('白平衡模式未知（EXIF WhiteBalance 缺失）');
    }
    if (exif.flashKnown) {
      profile.sourceLabels.push(`闪光 ${exif.flashFired ? '已触发' : '未触发'}（EXIF）`);
    } else {
      profile.sourceLabels.push('闪光状态未知（EXIF Flash 缺失）');
    }
    if (exif.sceneCaptureType >= 0) {
      profile.sourceLabels.push(`场景 ${PhotoOptimizer.sceneCaptureLabel(exif.sceneCaptureType)}（EXIF）`);
    }
    if (exif.subjectDistance > 0) {
      profile.sourceLabels.push(`对焦距离 ${exif.subjectDistance.toFixed(2)}m（EXIF SubjectDistance）`);
    }
    if (exif.lensModel.length > 0) {
      profile.sourceLabels.push(`镜头 ${exif.lensModel}（EXIF LensModel）`);
    }
    if (exif.orientation > 0) {
      profile.sourceLabels.push(`EXIF 方向 ${exif.orientation}（相机输出已按方向旋转，不重复旋转）`);
    }
    if (exif.lightSource >= 0) {
      profile.sourceLabels.push(`光源 ${PhotoOptimizer.lightSourceLabel(exif.lightSource)}（EXIF LightSource）`);
    }
    if (options.manualKelvin > 0) {
      profile.sourceLabels.push(`手动色温 ${Math.round(options.manualKelvin)}K（调用方输入）`);
    }
    if (exif.subjectDistance <= 0) {
      profile.skippedStages.push('对焦距离/景深相关调整（无 EXIF SubjectDistance 或 Camera Kit 最近对焦距离）');
    }
    profile.sourceLabels.push(`场景分析 ${sceneLabel(scene.scene)}（肤色占比 ${(scene.stats.skinRatio * 100).toFixed(1)}%）`);
    profile.sourceLabels.push(`像素预算 ${(MAX_AUTO_PIXELS / 1000000).toFixed(1)}MP / 最长边 ${MAX_AUTO_EDGE} · ` +
      `源 ${width}×${height}`);
  }

  /** 噪声标准差近似（8-bit 码值，设计稿 3.2：a=1.2, b=0.8）。 */
  private static noiseSigma8(iso: number, shutterSeconds: number): number {
    const isoFactor: number = Math.max(0, iso / 100);
    const shutterFactor: number = Math.max(0, shutterSeconds / (1 / 60));
    return Math.sqrt(Math.max(0, 1.2 * isoFactor * shutterFactor + 0.8));
  }

  /**
   * 构建肤色掩膜：只复用 SceneAnalyzer 的 YCbCr/RGB 规则，不引入新模型。
   * 肤色占比很低（<0.2%）时返回 undefined，省去一次全图遍历。
   */
  private static async buildSkinMaskIfNeeded(pixels: Uint8Array, width: number, height: number,
    scene: SceneResult, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<Uint8Array | undefined> {
    if (scene.stats.skinRatio < 0.002) {
      return undefined;
    }
    const count: number = width * height;
    const mask = new Uint8Array(count);
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        for (let x = 0; x < width; x++) {
          const index: number = y * width + x;
          const offset: number = index * 4;
          const r: number = pixels[offset] / 255;
          const g: number = pixels[offset + 1] / 255;
          const b: number = pixels[offset + 2] / 255;
          const maxChannel: number = Math.max(r, Math.max(g, b));
          const minChannel: number = Math.min(r, Math.min(g, b));
          const saturation: number = maxChannel > 0 ? (maxChannel - minChannel) / maxChannel : 0;
          mask[index] = SceneAnalyzer.isSkinPixel(r, g, b, saturation) ? 1 : 0;
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
    return mask;
  }

  /**
   * 3×3 边缘感知（双边）降噪。
   * 权重由亮度差查表得到；只对低梯度区域平均，强边缘/肤色区域自动降低强度。
   */
  private static async denoise(pixels: Uint8Array, width: number, height: number,
    strength: number, sigma8: number, skinMask: Uint8Array | undefined, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    if (strength <= 0.02) {
      return;
    }
    const copy = new Uint8Array(pixels.length);
    copy.set(pixels);
    // 亮度差容限：低 ISO 时约 4~5 码值，高 ISO 时更大；查表避免逐像素 exp。
    const range: number = Math.max(4, 2.2 * sigma8 + 12 * strength);
    const weights = new Float32Array(256);
    for (let i = 0; i < 256; i++) {
      weights[i] = Math.exp(-i / range);
    }
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        const yStart: number = y > 0 ? y - 1 : 0;
        const yEnd: number = y < height - 1 ? y + 1 : y;
        for (let x = 0; x < width; x++) {
          const offset: number = (y * width + x) * 4;
          const r: number = copy[offset];
          const g: number = copy[offset + 1];
          const b: number = copy[offset + 2];
          const centerLuma: number = lumaOf(r, g, b);
          const skin: boolean = skinMask !== undefined && skinMask[y * width + x] === 1;
          const localStrength: number = skin ? strength * 0.5 : strength;
          const xStart: number = x > 0 ? x - 1 : 0;
          const xEnd: number = x < width - 1 ? x + 1 : x;
          let weightedR: number = 0;
          let weightedG: number = 0;
          let weightedB: number = 0;
          let weightSum: number = 0;
          for (let yy = yStart; yy <= yEnd; yy++) {
            const rowOffset: number = yy * width;
            for (let xx = xStart; xx <= xEnd; xx++) {
              const neighborOffset: number = (rowOffset + xx) * 4;
              const nr: number = copy[neighborOffset];
              const ng: number = copy[neighborOffset + 1];
              const nb: number = copy[neighborOffset + 2];
              const neighborLuma: number = lumaOf(nr, ng, nb);
              let difference: number = Math.abs(neighborLuma - centerLuma);
              if (difference > 255) {
                difference = 255;
              }
              const weight: number = weights[Math.round(difference)];
              weightedR += nr * weight;
              weightedG += ng * weight;
              weightedB += nb * weight;
              weightSum += weight;
            }
          }
          if (weightSum > 0) {
            const scale: number = localStrength / weightSum;
            pixels[offset] = clampByte(r * (1 - localStrength) + weightedR * scale);
            pixels[offset + 1] = clampByte(g * (1 - localStrength) + weightedG * scale);
            pixels[offset + 2] = clampByte(b * (1 - localStrength) + weightedB * scale);
          }
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /** 线性光亮度 98% 分位；用于决定高光肩部膝点。 */
  private static estimateP98(pixels: Uint8Array, width: number, height: number): number {
    const count: number = width * height;
    const step: number = Math.max(1, Math.floor(count / 200000));
    const histogram = new Uint32Array(256);
    let samples: number = 0;
    for (let index = 0; index < count; index += step) {
      const offset: number = index * 4;
      const luma: number = lumaOf(pixels[offset], pixels[offset + 1], pixels[offset + 2]) / 255;
      const linear: number = srgbToLinear(luma);
      let bin: number = Math.floor(linear * 255);
      if (bin < 0) {
        bin = 0;
      }
      if (bin > 255) {
        bin = 255;
      }
      histogram[bin]++;
      samples++;
    }
    if (samples === 0) {
      return 0.85;
    }
    const target: number = samples * 0.98;
    let cumulative: number = 0;
    for (let bin = 0; bin < 256; bin++) {
      cumulative += histogram[bin];
      if (cumulative >= target) {
        return bin / 255;
      }
    }
    return 1;
  }

  /** 曝光补偿：EXIF EV + 0.15*log2(ISO/100)，限 ±1 EV（设计稿 3.3）。 */
  private static computeToneEv(exif: AutoExifSnapshot, scene: SceneResult): number {
    const iso: number = exif.iso > 0 ? exif.iso : 100;
    let ev: number = exif.exposureBiasEv + 0.15 * Math.log2(Math.max(1, iso / 100));
    // 场景统计只做很小的保护性偏移：夜景避免继续压暗，人像避免过曝。
    if (scene.scene === SceneType.NIGHT) {
      ev += 0.10;
    } else if (scene.scene === SceneType.PORTRAIT) {
      ev -= 0.05;
    }
    return clamp(ev, -1, 1);
  }

  /** p98 越接近 1，膝点越低（更强的高光保护）；不从 8-bit 素材声称恢复已裁切高光。 */
  private static highlightKnee(p98: number): number {
    if (p98 >= 0.95) {
      return 0.72;
    }
    if (p98 >= 0.85) {
      return 0.80;
    }
    return 0.90;
  }

  /** 3.3：sRGB → 线性 → 曝光/肩部 → sRGB，用 256 项查找表完成。 */
  private static async applyToneCurve(pixels: Uint8Array, width: number, height: number,
    ev: number, knee: number, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    const clampedEv: number = clamp(ev, -1, 1);
    const gain: number = Math.pow(2, clampedEv);
    const safeKnee: number = clamp(knee, 0.5, 0.98);
    const curve = new Uint8Array(256);
    for (let i = 0; i < 256; i++) {
      let linear: number = srgbToLinear(i / 255) * gain;
      if (linear > safeKnee) {
        const t: number = (linear - safeKnee) / (1 - safeKnee);
        linear = safeKnee + (1 - safeKnee) * (t / (1 + t));
      }
      curve[i] = clampByte(linearToSrgb(clamp01(linear)) * 255);
    }
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let index = row * width; index < endRow * width; index++) {
        const offset: number = index * 4;
        pixels[offset] = curve[pixels[offset]];
        pixels[offset + 1] = curve[pixels[offset + 1]];
        pixels[offset + 2] = curve[pixels[offset + 2]];
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /**
   * 3.4 白平衡：
   * - EXIF 自动/未知 → 灰世界（排除肤色与过曝/过暗像素），增益限幅 0.75–1.35；
   * - EXIF 手动 → 信任相机白平衡，只做 25% 轻度灰世界；
   * - 调用方提供手动 Kelvin → 与灰世界各占一半（当前 UI 未暴露逐档 Kelvin）；
   * - 闪光场景把暖色增益偏差减半；肤色掩膜内增益向 1 收缩 50%。
   */
  private static computeWhiteBalance(pixels: Uint8Array, width: number, height: number,
    exif: AutoExifSnapshot, scene: SceneResult, options: PhotoOptimizeOptions): WhiteBalancePlan {
    const count: number = width * height;
    const step: number = Math.max(1, Math.floor(count / 150000));
    let sumR: number = 0;
    let sumG: number = 0;
    let sumB: number = 0;
    let samples: number = 0;
    for (let index = 0; index < count; index += step) {
      const offset: number = index * 4;
      const r: number = pixels[offset];
      const g: number = pixels[offset + 1];
      const b: number = pixels[offset + 2];
      const maxChannel: number = Math.max(r, Math.max(g, b));
      const luma: number = lumaOf(r, g, b);
      if (maxChannel >= 250 || luma <= 6) {
        continue;
      }
      const rn: number = r / 255;
      const gn: number = g / 255;
      const bn: number = b / 255;
      const sat: number = maxChannel > 0 ? (maxChannel - Math.min(r, Math.min(g, b))) / maxChannel : 0;
      if (SceneAnalyzer.isSkinPixel(rn, gn, bn, sat)) {
        continue;
      }
      sumR += r;
      sumG += g;
      sumB += b;
      samples++;
    }
    if (samples < 64 || sumR <= 0 || sumG <= 0 || sumB <= 0) {
      return new WhiteBalancePlan(1, 1, 1, '跳过（有效像素不足）', '白平衡：有效采样不足，跳过校正');
    }

    let blend: number = 0.5;
    let source: string = '灰世界（EXIF 白平衡缺失）';
    if (exif.whiteBalance === 0) {
      blend = 0.6;
      source = 'EXIF 白平衡=自动（灰世界+肤色约束）';
    } else if (exif.whiteBalance === 1) {
      blend = 0.25;
      source = 'EXIF 白平衡=手动（信任相机，轻度灰世界）';
    }
    if (scene.scene === SceneType.PORTRAIT) {
      blend *= 0.8;
    }

    let gainR: number = sumG / sumR;
    let gainB: number = sumG / sumB;
    let gainG: number = 1;
    const rawGainR: number = gainR;
    const rawGainB: number = gainB;
    gainR = clamp(gainR, WB_MIN_GAIN, WB_MAX_GAIN);
    gainB = clamp(gainB, WB_MIN_GAIN, WB_MAX_GAIN);

    if (options.manualKelvin > 0) {
      const kelvin: number[] = PhotoOptimizer.kelvinToRgb(options.manualKelvin);
      if (kelvin[1] > 0) {
        const target: number[] = PhotoOptimizer.kelvinToRgb(6500);
        const kelvinR: number = clamp(target[0] / kelvin[0], WB_MIN_GAIN, WB_MAX_GAIN);
        const kelvinG: number = clamp(target[1] / kelvin[1], WB_MIN_GAIN, WB_MAX_GAIN);
        const kelvinB: number = clamp(target[2] / kelvin[2], WB_MIN_GAIN, WB_MAX_GAIN);
        gainR = (gainR + kelvinR / kelvinG) / 2;
        gainB = (gainB + kelvinB / kelvinG) / 2;
        gainG = (gainG + 1) / 2;
      }
      blend = 0.5;
      source = `手动色温 ${Math.round(options.manualKelvin)}K + 灰世界`;
    }

    // 先把偏离量按综合强度收缩，再对闪光/肤色单独处理。
    gainR = 1 + (gainR - 1) * blend;
    gainG = 1 + (gainG - 1) * blend;
    gainB = 1 + (gainB - 1) * blend;
    if (exif.flashFired) {
      gainR = 1 + (gainR - 1) * 0.5;
      source += ' · 闪光降暖';
    }
    // 归一化绿通道，避免整体亮度漂移。
    if (gainG > 0.0001) {
      gainR = gainR / gainG;
      gainB = gainB / gainG;
      gainG = 1;
    }
    gainR = clamp(gainR, WB_MIN_GAIN, WB_MAX_GAIN);
    gainB = clamp(gainB, WB_MIN_GAIN, WB_MAX_GAIN);

    let note: string = '';
    if (rawGainR > WB_MAX_GAIN || rawGainR < WB_MIN_GAIN ||
      rawGainB > WB_MAX_GAIN || rawGainB < WB_MIN_GAIN) {
      note = '白平衡：检测到极端色偏，增益已限幅 0.75–1.35';
    }
    return new WhiteBalancePlan(gainR, gainG, gainB, source, note);
  }

  private static async applyWhiteBalance(pixels: Uint8Array, width: number, height: number,
    plan: WhiteBalancePlan, skinMask: Uint8Array | undefined, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    const unaffected: boolean = Math.abs(plan.gainR - 1) < 0.002 &&
      Math.abs(plan.gainG - 1) < 0.002 && Math.abs(plan.gainB - 1) < 0.002;
    if (unaffected) {
      if (onProgress !== undefined) {
        onProgress(1);
      }
      return;
    }
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        for (let x = 0; x < width; x++) {
          const index: number = y * width + x;
          const offset: number = index * 4;
          // 肤色掩膜内把增益向 1 收缩 50%，避免橙脸/灰脸。
          const skinScale: number = skinMask !== undefined && skinMask[index] === 1 ? 0.5 : 1;
          const gainR: number = 1 + (plan.gainR - 1) * skinScale;
          const gainG: number = 1 + (plan.gainG - 1) * skinScale;
          const gainB: number = 1 + (plan.gainB - 1) * skinScale;
          pixels[offset] = clampByte(pixels[offset] * gainR);
          pixels[offset + 1] = clampByte(pixels[offset + 1] * gainG);
          pixels[offset + 2] = clampByte(pixels[offset + 2] * gainB);
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /** 3.5 锐化强度：光圈/ISO 自适应；缺失光圈时降低 15%；场景/EXIF 场景做温和修正。 */
  private static computeSharpenAmount(exif: AutoExifSnapshot, scene: SceneResult): number {
    const iso: number = exif.iso > 0 ? exif.iso : 100;
    const aperture: number = exif.aperture > 0 ? exif.aperture : 1.8;
    let amount: number = 0.35 + 0.25 * (aperture / 1.8 - 1) - 0.15 * Math.log2(Math.max(1, iso / 100));
    if (exif.aperture <= 0) {
      amount *= 0.85;
    }
    if (scene.scene === SceneType.PORTRAIT) {
      amount *= 0.9;
    } else if (scene.scene === SceneType.NIGHT) {
      amount *= 0.8;
    } else if (scene.scene === SceneType.DOCUMENT) {
      amount *= 1.05;
    }
    if (exif.sceneCaptureType === 3) {
      amount *= 0.85;
    } else if (exif.sceneCaptureType === 1) {
      amount *= 1.05;
    }
    return clamp(amount, 0.1, 0.9);
  }

  /**
   * 3.5：3×3 反锐化（亮度细节加到 RGB，避免放大色噪），
   * 输出夹在邻域 min/max 的 ±8% 内；强边缘和肤色区域自动降强度。
   */
  private static async sharpen(pixels: Uint8Array, width: number, height: number,
    amount: number, skinMask: Uint8Array | undefined, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    if (amount <= 0.05) {
      if (onProgress !== undefined) {
        onProgress(1);
      }
      return;
    }
    const copy = new Uint8Array(pixels.length);
    copy.set(pixels);
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        const yStart: number = y > 0 ? y - 1 : 0;
        const yEnd: number = y < height - 1 ? y + 1 : y;
        for (let x = 0; x < width; x++) {
          const offset: number = (y * width + x) * 4;
          const centerR: number = copy[offset];
          const centerG: number = copy[offset + 1];
          const centerB: number = copy[offset + 2];
          const centerLuma: number = lumaOf(centerR, centerG, centerB);
          const xStart: number = x > 0 ? x - 1 : 0;
          const xEnd: number = x < width - 1 ? x + 1 : x;
          let minR: number = centerR;
          let maxR: number = centerR;
          let minG: number = centerG;
          let maxG: number = centerG;
          let minB: number = centerB;
          let maxB: number = centerB;
          let minLuma: number = centerLuma;
          let maxLuma: number = centerLuma;
          let blurSum: number = 0;
          let weightSum: number = 0;
          for (let yy = yStart; yy <= yEnd; yy++) {
            const rowOffset: number = yy * width;
            for (let xx = xStart; xx <= xEnd; xx++) {
              const neighborOffset: number = (rowOffset + xx) * 4;
              const nr: number = copy[neighborOffset];
              const ng: number = copy[neighborOffset + 1];
              const nb: number = copy[neighborOffset + 2];
              const nl: number = lumaOf(nr, ng, nb);
              const weight: number = (xx === x && yy === y) ? 4 : ((xx === x || yy === y) ? 2 : 1);
              blurSum += nl * weight;
              weightSum += weight;
              if (nr < minR) {
                minR = nr;
              }
              if (nr > maxR) {
                maxR = nr;
              }
              if (ng < minG) {
                minG = ng;
              }
              if (ng > maxG) {
                maxG = ng;
              }
              if (nb < minB) {
                minB = nb;
              }
              if (nb > maxB) {
                maxB = nb;
              }
              if (nl < minLuma) {
                minLuma = nl;
              }
              if (nl > maxLuma) {
                maxLuma = nl;
              }
            }
          }
          if (weightSum <= 0) {
            continue;
          }
          const localRange: number = maxLuma - minLuma;
          // 已压缩的强边缘不重复锐化。
          let edgeFactor: number = localRange > 96 ? 0.35 : (localRange > 48 ? 0.7 : 1);
          if (localRange > 140) {
            edgeFactor = 0.2;
          }
          const skin: boolean = skinMask !== undefined && skinMask[y * width + x] === 1;
          const localAmount: number = amount * edgeFactor * (skin ? 0.5 : 1);
          const blurLuma: number = blurSum / weightSum;
          const detail: number = centerLuma - blurLuma;
          const deltaR: number = localAmount * detail;
          const deltaG: number = localAmount * detail;
          const deltaB: number = localAmount * detail;
          const marginR: number = (maxR - minR) * 0.08;
          const marginG: number = (maxG - minG) * 0.08;
          const marginB: number = (maxB - minB) * 0.08;
          pixels[offset] = clampByte(clamp(centerR + deltaR, minR - marginR, maxR + marginR));
          pixels[offset + 1] = clampByte(clamp(centerG + deltaG, minG - marginG, maxG + marginG));
          pixels[offset + 2] = clampByte(clamp(centerB + deltaB, minB - marginB, maxB + marginB));
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /** 与 Android `AiEnhanceProfile.adaptiveExposureBias` 对齐，限制 ±0.35 EV。 */
  private static adaptiveExposureBias(p50: number, scene: SceneType): number {
    if (!Number.isFinite(p50)) {
      return 0;
    }
    let target = 0.46;
    if (scene === SceneType.PORTRAIT) {
      target = 0.48;
    } else if (scene === SceneType.NIGHT) {
      target = 0.36;
    } else if (scene === SceneType.DOCUMENT) {
      target = 0.62;
    }
    return clamp((target - clamp01(p50)) * 2, -0.35, 0.35);
  }

  /** 与 Android `AiEnhanceProfile.adaptiveContrast` 一致：发灰补对比，硬光收一点。 */
  private static adaptiveContrast(base: number, p01: number, p99: number): number {
    const range: number = clamp(p99, 0, 1) - clamp(p01, 0, 1);
    let adaptive: number = 0;
    if (range < 0.40) {
      adaptive = 0.08;
    } else if (range < 0.55) {
      adaptive = 0.04;
    } else if (range > 0.85) {
      adaptive = -0.05;
    } else if (range > 0.75) {
      adaptive = -0.02;
    }
    return clamp(base + adaptive, -0.25, 0.35);
  }

  /** 估算 sRGB 亮度 1%/50%/99% 分位（0..1），用于输出 S 曲线黑白点。 */
  private static estimatePercentiles(pixels: Uint8Array, width: number,
    height: number): number[] {
    const count: number = width * height;
    if (count <= 0) {
      return [0, 0.5, 1];
    }
    const step: number = Math.max(1, Math.floor(count / 200000));
    const histogram: Uint32Array = new Uint32Array(256);
    let samples: number = 0;
    for (let index = 0; index < count; index += step) {
      const offset: number = index * 4;
      const luma: number = lumaOf(pixels[offset], pixels[offset + 1], pixels[offset + 2]);
      const bin: number = clampByte(luma);
      histogram[bin] = histogram[bin] + 1;
      samples++;
    }
    const percentile = (fraction: number): number => {
      const target: number = Math.max(1, Math.round(samples * fraction));
      let cumulative: number = 0;
      for (let bin = 0; bin < 256; bin++) {
        cumulative += histogram[bin];
        if (cumulative >= target) {
          return bin / 255;
        }
      }
      return 1;
    };
    return [percentile(0.01), percentile(0.50), percentile(0.99)];
  }

  /** 输出 S 曲线（逐像素 256 项查表），与 Android 的 postCurve 同序。 */
  private static async applyOutputCurve(pixels: Uint8Array, width: number, height: number,
    curve: OutputCurve, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    if (!curve.applied) {
      if (onProgress !== undefined) {
        onProgress(1);
      }
      return;
    }
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 AI 增强', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let index = row * width; index < endRow * width; index++) {
        const offset: number = index * 4;
        pixels[offset] = curve.values[pixels[offset]];
        pixels[offset + 1] = curve.values[pixels[offset + 1]];
        pixels[offset + 2] = curve.values[pixels[offset + 2]];
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /** 与 Android `AiEnhanceProfile.tuningFor` 的数值保持一致。 */
  private static aiTuningFor(scene: SceneType): AiSceneTuning {
    switch (scene) {
      case SceneType.PORTRAIT:
        return new AiSceneTuning(1.05, -0.03, 1.0, 0.75, 0.85, 0.05, 0.05, 0.06, 0.02, 0.45);
      case SceneType.FOOD:
        return new AiSceneTuning(1.0, 0.02, 1.0, 0.65, 1.05, 0.16, 0.14, 0.12, 0.03, 0.5);
      case SceneType.LANDSCAPE:
        return new AiSceneTuning(1.0, 0.03, 1.18, 0.70, 1.15, 0.22, 0.30, 0.18, 0.08, 0.0);
      case SceneType.SUNSET:
        return new AiSceneTuning(1.0, 0.0, 1.10, 0.40, 1.0, 0.12, 0.16, 0.12, 0.04, 0.0);
      case SceneType.NIGHT:
        return new AiSceneTuning(1.30, 0.12, 1.20, 0.75, 0.80, 0.10, 0.08, 0.08, 0.10, 0.0);
      case SceneType.DOCUMENT:
        return new AiSceneTuning(0.65, 0.04, 0.95, 1.25, 1.20, 0.0, 0.28, 0.22, 0.0, 0.0);
      default:
        return new AiSceneTuning(1.0, 0.0, 1.0, 1.0, 1.0, 0.08, 0.10, 0.10, 0.04, 0.0);
    }
  }

  /** 自然饱和度：低饱和像素提升更多，肤色按场景保护系数收缩。 */
  private static async applyVibrance(pixels: Uint8Array, width: number, height: number,
    vibrance: number, skinProtection: number, skinMask: Uint8Array | undefined,
    token: CancelToken, onProgress?: (ratio: number) => void): Promise<void> {
    const base: number = clamp(vibrance, 0, 0.5);
    if (base <= 0.001) {
      if (onProgress !== undefined) {
        onProgress(1);
      }
      return;
    }
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 AI 增强', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        for (let x = 0; x < width; x++) {
          const index: number = y * width + x;
          const offset: number = index * 4;
          const r: number = pixels[offset];
          const g: number = pixels[offset + 1];
          const b: number = pixels[offset + 2];
          const maxChannel: number = Math.max(r, Math.max(g, b));
          const minChannel: number = Math.min(r, Math.min(g, b));
          if (maxChannel <= 0) {
            continue;
          }
          const saturation: number = (maxChannel - minChannel) / maxChannel;
          const skin: boolean = skinMask !== undefined ? skinMask[index] === 1 :
            SceneAnalyzer.isSkinPixel(r / 255, g / 255, b / 255, saturation);
          const boost: number = base * (skin ? clamp01(skinProtection) : 1) *
            (1 - saturation * 0.7);
          if (boost <= 0.0001) {
            continue;
          }
          const luma: number = lumaOf(r, g, b);
          pixels[offset] = clampByte(luma + (r - luma) * (1 + boost));
          pixels[offset + 1] = clampByte(luma + (g - luma) * (1 + boost));
          pixels[offset + 2] = clampByte(luma + (b - luma) * (1 + boost));
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /**
   * AI 清晰度：4px 网格低通亮度 → 3×3 平滑 → 双线性回采，
   * 只把中频细节加回 RGB；极亮/极暗与肤色自动收敛，避免光晕与毛孔放大。
   */
  private static async applyClarity(pixels: Uint8Array, width: number, height: number,
    clarity: number, skinProtection: number, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    const amount: number = clamp(clarity, 0, 0.5);
    if (width < 8 || height < 8 || amount <= 0.01) {
      if (onProgress !== undefined) {
        onProgress(1);
      }
      return;
    }
    const factor: number = 4;
    const smallW: number = Math.ceil(width / factor);
    const smallH: number = Math.ceil(height / factor);
    const lowSum: Float32Array = new Float32Array(smallW * smallH);
    const counts: Uint32Array = new Uint32Array(smallW * smallH);

    for (let y = 0; y < height; y += 2) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 AI 增强', ERR_CANCELLED);
      }
      const gridY: number = Math.floor(y / factor);
      for (let x = 0; x < width; x += 2) {
        const offset: number = (y * width + x) * 4;
        const luma: number = lumaOf(pixels[offset], pixels[offset + 1], pixels[offset + 2]);
        const index: number = gridY * smallW + Math.floor(x / factor);
        lowSum[index] = lowSum[index] + luma;
        counts[index] = counts[index] + 1;
      }
    }
    const low: Float32Array = new Float32Array(lowSum.length);
    for (let index = 0; index < low.length; index++) {
      low[index] = counts[index] > 0 ? lowSum[index] / counts[index] : 0;
    }
    const blurred: Float32Array = new Float32Array(low.length);
    for (let by = 0; by < smallH; by++) {
      const y0: number = Math.max(0, by - 1);
      const y1: number = Math.min(smallH - 1, by + 1);
      for (let bx = 0; bx < smallW; bx++) {
        const x0: number = Math.max(0, bx - 1);
        const x1: number = Math.min(smallW - 1, bx + 1);
        let sum: number = 0;
        let samples: number = 0;
        for (let yy = y0; yy <= y1; yy++) {
          for (let xx = x0; xx <= x1; xx++) {
            sum += low[yy * smallW + xx];
            samples++;
          }
        }
        blurred[by * smallW + bx] = samples > 0 ? sum / samples : 0;
      }
    }

    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 AI 增强', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        const fy: number = clamp(y / factor - 0.5, 0, smallH - 1);
        const y0: number = Math.floor(fy);
        const y1: number = Math.min(smallH - 1, y0 + 1);
        const ty: number = fy - y0;
        for (let x = 0; x < width; x++) {
          const offset: number = (y * width + x) * 4;
          const r: number = pixels[offset];
          const g: number = pixels[offset + 1];
          const b: number = pixels[offset + 2];
          const luma: number = lumaOf(r, g, b);
          const fx: number = clamp(x / factor - 0.5, 0, smallW - 1);
          const x0: number = Math.floor(fx);
          const x1: number = Math.min(smallW - 1, x0 + 1);
          const tx: number = fx - x0;
          const top: number = blurred[y0 * smallW + x0] +
            (blurred[y0 * smallW + x1] - blurred[y0 * smallW + x0]) * tx;
          const bottom: number = blurred[y1 * smallW + x0] +
            (blurred[y1 * smallW + x1] - blurred[y1 * smallW + x0]) * tx;
          const lowLuma: number = top + (bottom - top) * ty;
          const detail: number = clamp(luma - lowLuma, -40, 40);
          if (Math.abs(detail) <= 0.01) {
            continue;
          }
          const midTone: number = clamp01(1 - Math.abs(luma / 127.5 - 1));
          const saturation: number = maxChannelOf(r, g, b) > 0 ?
            (maxChannelOf(r, g, b) - minChannelOf(r, g, b)) / maxChannelOf(r, g, b) : 0;
          const skin: boolean = SceneAnalyzer.isSkinPixel(r / 255, g / 255, b / 255, saturation);
          const localAmount: number = amount * midTone * (skin ? clamp01(skinProtection) : 1);
          if (localAmount <= 0.0001) {
            continue;
          }
          const delta: number = detail * localAmount;
          pixels[offset] = clampByte(r + delta);
          pixels[offset + 1] = clampByte(g + delta);
          pixels[offset + 2] = clampByte(b + delta);
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /** 逐块应用场景 LUT（Lut3D.applyToRgba 为原地处理，支持取消与进度）。 */
  private static async applyLutChunked(pixels: Uint8Array, width: number, height: number,
    selection: AiLutSelection, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    if (selection.strength <= 0.001) {
      if (onProgress !== undefined) {
        onProgress(1);
      }
      return;
    }
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));
    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 AI 增强', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      selection.lut.applyToRgba(pixels, selection.strength, row * width, endRow * width);
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await PhotoOptimizer.yield();
    }
  }

  /** 横滚来源优先级：加速度计（拍摄窗口）> 华为 EXIF HwMnoteRollAngle。 */
  private static resolveRoll(exif: AutoExifSnapshot, options: PhotoOptimizeOptions): number {
    if (Number.isFinite(options.rollDegrees)) {
      return options.rollDegrees;
    }
    if (Number.isFinite(exif.rollAngleDeg)) {
      return exif.rollAngleDeg;
    }
    return Number.NaN;
  }

  private static resolveRollSource(exif: AutoExifSnapshot, options: PhotoOptimizeOptions): string {
    if (Number.isFinite(options.rollDegrees) && options.rollSource.length > 0) {
      return options.rollSource;
    }
    if (Number.isFinite(options.rollDegrees)) {
      return '加速度计（拍摄时）';
    }
    if (Number.isFinite(exif.rollAngleDeg)) {
      return 'EXIF HwMnoteRollAngle';
    }
    return '不可用';
  }

  /**
   * 3.6：按最大内接矩形旋转 + 裁剪，双线性采样。
   * 只在 |roll| ≤ 5° 时调用；1.15 安全系数避免旋转后四角露黑。
   */
  private static async rotateAndCrop(pixels: Uint8Array, width: number, height: number,
    correctionDegrees: number, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<RgbaBufferResult> {
    const radians: number = correctionDegrees * Math.PI / 180;
    const cos: number = Math.cos(radians);
    const sin: number = Math.sin(radians);
    const absSin: number = Math.abs(sin);
    const cropWidth: number = Math.max(1, Math.floor(width - 1.15 * height * absSin));
    const cropHeight: number = Math.max(1, Math.floor(height - 1.15 * width * absSin));
    if (cropWidth < width * 0.5 || cropHeight < height * 0.5) {
      throw new LumacraftError('横滚裁剪比例异常，已跳过');
    }
    const outBuffer = new ArrayBuffer(cropWidth * cropHeight * 4);
    const out = new Uint8Array(outBuffer);
    const centerX: number = (width - 1) / 2;
    const centerY: number = (height - 1) / 2;
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / cropWidth));
    for (let row = 0; row < cropHeight; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消本地自动优化', ERR_CANCELLED);
      }
      const endRow: number = Math.min(cropHeight, row + rowsPerChunk);
      for (let y = row; y < endRow; y++) {
        const dy: number = y - (cropHeight - 1) / 2;
        for (let x = 0; x < cropWidth; x++) {
          const dx: number = x - (cropWidth - 1) / 2;
          // 反向映射：输出中心对应源图中心；正向旋转角为 correctionDegrees。
          const sourceX: number = centerX + dx * cos + dy * sin;
          const sourceY: number = centerY - dx * sin + dy * cos;
          const clampedX: number = clamp(sourceX, 0, width - 1);
          const clampedY: number = clamp(sourceY, 0, height - 1);
          const x0: number = Math.floor(clampedX);
          const y0: number = Math.floor(clampedY);
          const x1: number = Math.min(width - 1, x0 + 1);
          const y1: number = Math.min(height - 1, y0 + 1);
          const fx: number = clampedX - x0;
          const fy: number = clampedY - y0;
          const o00: number = (y0 * width + x0) * 4;
          const o10: number = (y0 * width + x1) * 4;
          const o01: number = (y1 * width + x0) * 4;
          const o11: number = (y1 * width + x1) * 4;
          const w00: number = (1 - fx) * (1 - fy);
          const w10: number = fx * (1 - fy);
          const w01: number = (1 - fx) * fy;
          const w11: number = fx * fy;
          const outOffset: number = (y * cropWidth + x) * 4;
          out[outOffset] = clampByte(pixels[o00] * w00 + pixels[o10] * w10 +
            pixels[o01] * w01 + pixels[o11] * w11);
          out[outOffset + 1] = clampByte(pixels[o00 + 1] * w00 + pixels[o10 + 1] * w10 +
            pixels[o01 + 1] * w01 + pixels[o11 + 1] * w11);
          out[outOffset + 2] = clampByte(pixels[o00 + 2] * w00 + pixels[o10 + 2] * w10 +
            pixels[o01 + 2] * w01 + pixels[o11 + 2] * w11);
          out[outOffset + 3] = 255;
        }
      }
      if (onProgress !== undefined) {
        onProgress(endRow / cropHeight);
      }
      await PhotoOptimizer.yield();
    }
    return new RgbaBufferResult(outBuffer, cropWidth, cropHeight);
  }

  /** Tanner Helland 近似：K → 0..1 RGB（只用于手动色温的可选校正）。 */
  private static kelvinToRgb(kelvin: number): number[] {
    const temperature: number = clamp(kelvin, 1000, 40000) / 100;
    let red: number = 255;
    let green: number = 0;
    let blue: number = 0;
    if (temperature <= 66) {
      red = 255;
      green = 99.4708025861 * Math.log(temperature) - 161.1195681661;
      if (temperature <= 19) {
        blue = 0;
      } else {
        blue = 138.5177312231 * Math.log(temperature - 10) - 305.0447927307;
      }
    } else {
      red = 329.698727446 * Math.pow(temperature - 60, -0.1332047592);
      green = 288.1221695283 * Math.pow(temperature - 60, -0.0755148492);
      blue = 255;
    }
    const output: number[] = [
      clamp(red, 1, 255) / 255,
      clamp(green, 1, 255) / 255,
      clamp(blue, 1, 255) / 255
    ];
    return output;
  }

  private static yield(): Promise<void> {
    return yieldToUi();
  }
}
