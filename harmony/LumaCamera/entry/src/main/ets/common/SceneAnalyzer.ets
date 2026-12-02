import { image } from '@kit.ImageKit';

/**
 * 拍摄后场景分类（与 Android app-camera/ai/SceneAnalyzer 对齐）。
 *
 * 输入为拍摄后解码的 RGBA 像素（会按固定步长降采样），只统计数据特征：
 * - 平均亮度与亮度标准差（对比度）；
 * - 平均饱和度、亮部/暗部占比；
 * - 12 档色相直方图，以及暖色/绿色/天空蓝占比；
 * - YCbCr + RGB 双规则估计的肤色占比。
 *
 * 分类顺序刻意把“文档 → 人像 → 夜景 → 日落 → 美食 → 风光”排在前面，
 * 阈值与 Android 完全一致，避免在普通场景里频繁误判。
 *
 * 注意：Harmony Camera Kit 的预览是系统 Surface，无法把 3D LUT 挂到实时预览；
 * 本分析只用于拍摄完成后的成片副本，不参与实时取景。
 */

export enum SceneType {
  PORTRAIT = 'portrait',
  FOOD = 'food',
  LANDSCAPE = 'landscape',
  SUNSET = 'sunset',
  NIGHT = 'night',
  DOCUMENT = 'document',
  OTHER = 'other'
}

/** 一帧画面的统计特征，全部归一到 0..1（色相直方图为计数）。 */
export interface SceneStats {
  meanLuma: number;
  meanSaturation: number;
  contrast: number;
  warmRatio: number;
  greenRatio: number;
  skyRatio: number;
  skinRatio: number;
  brightRatio: number;
  darkRatio: number;
  /** 中高亮部占比（luma >= 0.50），用于区分日落与平坦的暖色美食画面。 */
  highLumaRatio: number;
  hueHistogram: number[];
}

/** 场景分类结果；confidence 为 0..1 的启发式置信度。 */
export interface SceneResult {
  scene: SceneType;
  stats: SceneStats;
  confidence: number;
}

/** 场景 → 内置 LUT 预设的选择结果。 */
export interface SceneLutChoice {
  presetId: string;
  strength: number;
  scene: SceneType;
}

const HUE_BINS: number = 12;
const MIN_VALID_PIXELS: number = 16;
/** 单次分析的采样点上限，兼顾统计稳定性与端侧耗时。 */
const MAX_SAMPLES: number = 200000;

/** 肤色规则（比人脸校验稍宽，因为成片画面包含背景与光照变化）。 */
const SKIN_Y_MIN: number = 0.18;
const SKIN_Y_MAX: number = 0.96;
const SKIN_CB_MIN: number = 0.29;
const SKIN_CB_MAX: number = 0.54;
const SKIN_CR_MIN: number = 0.50;
const SKIN_CR_MAX: number = 0.74;

function emptyHistogram(): number[] {
  const histogram: number[] = [];
  for (let i = 0; i < HUE_BINS; i++) {
    histogram.push(0);
  }
  return histogram;
}

function emptyStats(): SceneStats {
  const stats: SceneStats = {
    meanLuma: 0,
    meanSaturation: 0,
    contrast: 0,
    warmRatio: 0,
    greenRatio: 0,
    skyRatio: 0,
    skinRatio: 0,
    brightRatio: 0,
    darkRatio: 0,
    highLumaRatio: 0,
    hueHistogram: emptyHistogram()
  };
  return stats;
}

function otherResult(): SceneResult {
  const result: SceneResult = {
    scene: SceneType.OTHER,
    stats: emptyStats(),
    confidence: 0
  };
  return result;
}

/** 场景的中文标签，供相机结果提示使用。 */
export function sceneLabel(scene: SceneType): string {
  if (scene === SceneType.PORTRAIT) {
    return '人像';
  }
  if (scene === SceneType.FOOD) {
    return '美食';
  }
  if (scene === SceneType.LANDSCAPE) {
    return '风光';
  }
  if (scene === SceneType.SUNSET) {
    return '日落';
  }
  if (scene === SceneType.NIGHT) {
    return '夜景';
  }
  if (scene === SceneType.DOCUMENT) {
    return '文档';
  }
  return '其他';
}

export class SceneAnalyzer {
  /**
   * 分析一帧 RGBA_8888 像素。输入非法时返回 OTHER 与空统计，不抛异常。
   * @param buffer RGBA 交错像素
   */
  static analyzeRgba(buffer: ArrayBuffer, width: number, height: number): SceneResult {
    if (!Number.isInteger(width) || !Number.isInteger(height) || width <= 0 || height <= 0) {
      return otherResult();
    }
    const count: number = width * height;
    if (count < MIN_VALID_PIXELS || buffer.byteLength < count * 4) {
      return otherResult();
    }
    const bytes = new Uint8Array(buffer);
    const step: number = Math.max(1, Math.floor(count / MAX_SAMPLES));
    const hueHistogram: number[] = emptyHistogram();
    let lumaSum: number = 0;
    let lumaSquareSum: number = 0;
    let saturationSum: number = 0;
    let warmCount: number = 0;
    let greenCount: number = 0;
    let skyCount: number = 0;
    let skinCount: number = 0;
    let brightCount: number = 0;
    let darkCount: number = 0;
    let highLumaCount: number = 0;
    let samples: number = 0;

    for (let index = 0; index < count; index += step) {
      const offset: number = index * 4;
      const r: number = bytes[offset] / 255;
      const g: number = bytes[offset + 1] / 255;
      const b: number = bytes[offset + 2] / 255;
      const maxChannel: number = Math.max(r, Math.max(g, b));
      const minChannel: number = Math.min(r, Math.min(g, b));
      const delta: number = maxChannel - minChannel;
      const saturation: number = maxChannel > 0 ? delta / maxChannel : 0;
      const luma: number = 0.2126 * r + 0.7152 * g + 0.0722 * b;
      lumaSum += luma;
      lumaSquareSum += luma * luma;
      saturationSum += saturation;
      if (luma >= 0.75) {
        brightCount++;
      }
      if (luma <= 0.20) {
        darkCount++;
      }
      if (luma >= 0.50) {
        highLumaCount++;
      }

      const hue: number = SceneAnalyzer.hueDegrees(r, g, b, maxChannel, delta);
      let hueBin: number = Math.floor(hue / 30);
      if (hueBin < 0) {
        hueBin = 0;
      }
      if (hueBin > HUE_BINS - 1) {
        hueBin = HUE_BINS - 1;
      }
      hueHistogram[hueBin]++;

      const saturatedEnough: boolean = saturation >= 0.12 && luma >= 0.10;
      if (saturatedEnough) {
        if (hue < 50 || hue >= 330) {
          warmCount++;
        } else if (hue >= 70 && hue <= 170) {
          greenCount++;
        } else if (hue >= 180 && hue <= 260) {
          if (luma >= 0.30) {
            skyCount++;
          }
        }
      }
      if (SceneAnalyzer.isSkinPixel(r, g, b, saturation)) {
        skinCount++;
      }
      samples++;
    }

    if (samples === 0) {
      return otherResult();
    }
    const invCount: number = 1 / samples;
    const meanLuma: number = lumaSum * invCount;
    const variance: number = lumaSquareSum * invCount - meanLuma * meanLuma;
    const stats: SceneStats = {
      meanLuma: SceneAnalyzer.clamp01(meanLuma),
      meanSaturation: SceneAnalyzer.clamp01(saturationSum * invCount),
      contrast: SceneAnalyzer.clamp01(Math.sqrt(variance > 0 ? variance : 0)),
      warmRatio: warmCount * invCount,
      greenRatio: greenCount * invCount,
      skyRatio: skyCount * invCount,
      skinRatio: skinCount * invCount,
      brightRatio: brightCount * invCount,
      darkRatio: darkCount * invCount,
      highLumaRatio: highLumaCount * invCount,
      hueHistogram: hueHistogram
    };
    return SceneAnalyzer.classify(stats);
  }

  /**
   * 读取 PixelMap 像素并分类。调用方负责在完成后释放 PixelMap。
   * PixelMap 应为 RGBA_8888（相机保存流程使用同一解码参数）；读取失败会抛出，由调用方降级。
   */
  static async analyzePixelMap(pixelMap: image.PixelMap): Promise<SceneResult> {
    const info: image.ImageInfo = await pixelMap.getImageInfo();
    const width: number = Math.floor(info.size.width);
    const height: number = Math.floor(info.size.height);
    if (!Number.isFinite(width) || !Number.isFinite(height) ||
      width <= 0 || height <= 0) {
      return otherResult();
    }
    const buffer = new ArrayBuffer(width * height * 4);
    await pixelMap.readPixelsToBuffer(buffer);
    return SceneAnalyzer.analyzeRgba(buffer, width, height);
  }

  private static classify(stats: SceneStats): SceneResult {
    // 文档：高亮、低饱和、有明显文字/边缘造成的对比度，且几乎没有肤色。
    if (stats.meanLuma >= 0.58 && stats.meanSaturation <= 0.16 &&
      stats.brightRatio >= 0.35 && stats.contrast >= 0.06 &&
      stats.skinRatio < 0.08) {
      const doc: SceneResult = { scene: SceneType.DOCUMENT, stats: stats, confidence: 0.80 };
      return doc;
    }
    // 人像：肤色占比足够高。
    if (stats.skinRatio >= 0.10 && stats.meanLuma >= 0.15) {
      const confidence: number = Math.min(0.92, Math.max(0.55, 0.55 + stats.skinRatio * 1.8));
      const portrait: SceneResult = {
        scene: SceneType.PORTRAIT,
        stats: stats,
        confidence: confidence
      };
      return portrait;
    }
    // 夜景：整体很暗，且暗部占比高。
    if (stats.meanLuma <= 0.22 && stats.darkRatio >= 0.45) {
      const night: SceneResult = { scene: SceneType.NIGHT, stats: stats, confidence: 0.78 };
      return night;
    }
    // 日落：暖色为主、整体有一定亮度，且存在中高亮部与明暗对比。
    if (stats.warmRatio >= 0.30 && stats.meanSaturation >= 0.25 &&
      stats.meanLuma >= 0.30 && stats.highLumaRatio >= 0.10 &&
      stats.contrast >= 0.10 &&
      stats.skinRatio < 0.12 && stats.greenRatio < 0.20) {
      const sunset: SceneResult = { scene: SceneType.SUNSET, stats: stats, confidence: 0.76 };
      return sunset;
    }
    // 美食：暖色 + 较高饱和 + 中间亮度，通常没有大面积高光。
    if (stats.warmRatio >= 0.30 && stats.meanSaturation >= 0.24 &&
      stats.meanLuma >= 0.18 && stats.meanLuma <= 0.86 &&
      stats.skinRatio < 0.18) {
      const food: SceneResult = { scene: SceneType.FOOD, stats: stats, confidence: 0.72 };
      return food;
    }
    // 风光：大面积绿色，或明亮的天空蓝；同时没有明显肤色。
    if ((stats.greenRatio >= 0.25 ||
      (stats.skyRatio >= 0.28 && stats.meanLuma >= 0.30)) &&
      stats.skinRatio < 0.10) {
      const confidence: number = stats.greenRatio >= 0.25 ? 0.74 : 0.70;
      const landscape: SceneResult = {
        scene: SceneType.LANDSCAPE,
        stats: stats,
        confidence: confidence
      };
      return landscape;
    }
    const other: SceneResult = { scene: SceneType.OTHER, stats: stats, confidence: 0.35 };
    return other;
  }

  private static hueDegrees(r: number, g: number, b: number, maxChannel: number,
    delta: number): number {
    if (delta <= 1e-5) {
      return 0;
    }
    let hue: number = 0;
    if (maxChannel === r) {
      hue = ((g - b) / delta) % 6;
    } else if (maxChannel === g) {
      hue = (b - r) / delta + 2;
    } else {
      hue = (r - g) / delta + 4;
    }
    hue = hue * 60;
    if (hue < 0) {
      return hue + 360;
    }
    if (hue >= 360) {
      return hue - 360;
    }
    return hue;
  }

  /**
   * 肤色规则（YCbCr + 饱和度约束）。公开给本地自动优化器复用，
   * 用于白平衡/降噪/锐化的肤色保护，避免维护两套阈值。
   */
  static isSkinPixel(r: number, g: number, b: number, saturation: number): boolean {
    if (saturation < 0.06 || saturation > 0.78) {
      return false;
    }
    const y: number = 0.299 * r + 0.587 * g + 0.114 * b;
    if (y < SKIN_Y_MIN || y > SKIN_Y_MAX) {
      return false;
    }
    const cb: number = -0.168736 * r - 0.331264 * g + 0.5 * b + 0.5;
    const cr: number = 0.5 * r - 0.418688 * g - 0.081312 * b + 0.5;
    return cb >= SKIN_CB_MIN && cb <= SKIN_CB_MAX &&
      cr >= SKIN_CR_MIN && cr <= SKIN_CR_MAX;
  }

  private static clamp01(value: number): number {
    if (!Number.isFinite(value)) {
      return 0;
    }
    if (value < 0) {
      return 0;
    }
    return value > 1 ? 1 : value;
  }
}

/**
 * 场景 → 已有 LUT 预设的映射。
 *
 * 与 Android SceneLutMapper 完全一致：Harmony 相机已补齐 clear/cream/warm-food/
 * forest/coast/neon/nightfall 等 AI 常用预设，因此直接使用相同 id 与强度。
 * OTHER 返回 undefined，保持原图不变，避免在普通场景里强行调色。
 */
export class SceneLutMapper {
  static readonly MIN_STRENGTH: number = 0.5;
  static readonly MAX_STRENGTH: number = 0.95;
  /** 允许 AI 滤镜使用的内置预设 id，与 LutPresets/Android 保持同步。 */
  static readonly PRESET_IDS: string[] = [
    'clear', 'cream', 'warm-food', 'forest', 'coast', 'sunset', 'neon', 'nightfall'
  ];

  static choiceFor(result: SceneResult): SceneLutChoice | undefined {
    const scene: SceneType = result.scene;
    const stats: SceneStats = result.stats;
    let presetId: string = '';
    let strength: number = 0;
    if (scene === SceneType.PORTRAIT) {
      presetId = 'clear';
      strength = 0.85;
    } else if (scene === SceneType.FOOD) {
      presetId = 'warm-food';
      strength = 0.90;
    } else if (scene === SceneType.LANDSCAPE) {
      presetId = stats.greenRatio >= stats.skyRatio ? 'forest' : 'coast';
      strength = 0.85;
    } else if (scene === SceneType.SUNSET) {
      presetId = 'sunset';
      strength = 0.90;
    } else if (scene === SceneType.NIGHT) {
      if (stats.meanSaturation >= 0.30 && stats.brightRatio >= 0.05) {
        presetId = 'neon';
        strength = 0.80;
      } else {
        presetId = 'nightfall';
        strength = 0.85;
      }
    } else if (scene === SceneType.DOCUMENT) {
      presetId = 'clear';
      strength = 0.72;
    } else {
      return undefined;
    }
    if (SceneLutMapper.PRESET_IDS.indexOf(presetId) < 0) {
      return undefined;
    }
    const clamped: number = Math.min(SceneLutMapper.MAX_STRENGTH,
      Math.max(SceneLutMapper.MIN_STRENGTH, strength));
    const choice: SceneLutChoice = {
      presetId: presetId,
      strength: clamped,
      scene: scene
    };
    return choice;
  }
}
