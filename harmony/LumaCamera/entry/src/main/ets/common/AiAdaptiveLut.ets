import { Lut3D } from './Lut';
import { SceneAnalyzer, SceneResult, SceneStats, SceneType } from './SceneAnalyzer';

/**
 * AI 智能风格（与 Android app-camera/ai/AiLook + AiAdaptiveLut 对齐）。
 *
 * 1.3.0 起 AI 不再是设置里的开关，而是 LUT 条中的一组风格：
 * 选中后拍摄，PhotoOptimizer 会先做场景识别，再用成片自身统计动态生成 33³ LUT，
 * 因此同一风格在不同亮度/色彩/对比的画面下会产生不同的调色，而不是固定参数。
 *
 * 与 Android 的差异：Harmony Camera Kit 预览是系统 Surface，无法实时挂 3D LUT，
 * 所以动态 LUT 只在拍摄后应用；风格名称、参数与生成公式保持逐项一致。
 */

const PRESET_SIZE: number = 33;
const CURVE_SIZE: number = 1024;

export class AiLook {
  readonly presetId: string;
  readonly displayName: string;
  readonly description: string;
  readonly baseExposureEv: number;
  readonly contrast: number;
  readonly saturation: number;
  readonly temperature: number;
  readonly tint: number;
  readonly shadowLift: number;
  readonly highlightRolloff: number;
  readonly fade: number;
  readonly shadowTint: number[] | undefined;
  readonly highlightTint: number[] | undefined;
  readonly skinProtection: number;
  readonly denoiseScale: number;
  readonly sharpenScale: number;
  readonly clarityScale: number;

  constructor(presetId: string, displayName: string, description: string,
    baseExposureEv: number, contrast: number, saturation: number,
    temperature: number, tint: number, shadowLift: number, highlightRolloff: number,
    fade: number, shadowTint: number[] | undefined, highlightTint: number[] | undefined,
    skinProtection: number, denoiseScale: number, sharpenScale: number,
    clarityScale: number) {
    this.presetId = presetId;
    this.displayName = displayName;
    this.description = description;
    this.baseExposureEv = baseExposureEv;
    this.contrast = contrast;
    this.saturation = saturation;
    this.temperature = temperature;
    this.tint = tint;
    this.shadowLift = shadowLift;
    this.highlightRolloff = highlightRolloff;
    this.fade = fade;
    this.shadowTint = shadowTint;
    this.highlightTint = highlightTint;
    this.skinProtection = skinProtection;
    this.denoiseScale = denoiseScale;
    this.sharpenScale = sharpenScale;
    this.clarityScale = clarityScale;
  }

  static readonly ALL: AiLook[] = [
    new AiLook('ai-natural', 'AI 自然', '按画面亮度/对比/色彩自动微调，保留真实观感',
      0, 0.10, 1.04, 0.02, 0, 0.03, 0.16, 0.01, undefined, undefined, 0.55, 1, 1, 1),
    new AiLook('ai-portrait', 'AI 人像', '柔和高光与暖肤色，自动保护皮肤质感',
      -0.02, 0.07, 1.02, 0.10, 0.02, 0.04, 0.24, 0.02,
      [0.30, 0.18, 0.10], [0.35, 0.22, 0.12], 0.75, 1.05, 0.82, 0.55),
    new AiLook('ai-landscape', 'AI 风光', '压高光提暗部，强化天空与植被的层次',
      0.02, 0.16, 1.12, -0.02, 0, 0.06, 0.24, 0,
      [0.02, 0.16, 0.20], [0.16, 0.10, 0.02], 0, 1, 1.12, 1.35),
    new AiLook('ai-cinematic', 'AI 电影', '青橙分离与轻褪色，电影级冷暖对比',
      0, 0.18, 1.02, 0, 0, 0.05, 0.18, 0.05,
      [0, 0.38, 0.45], [0.55, 0.28, 0.08], 0.35, 1, 1, 1.10),
    new AiLook('ai-film', 'AI 胶片', '低饱和暖调与轻微褪色，胶片般的柔和层次',
      0, 0.08, 0.94, 0.12, 0.02, 0.06, 0.18, 0.12,
      [0.10, 0.28, 0.16], [0.45, 0.32, 0.14], 0.45, 1, 0.95, 0.85),
    new AiLook('ai-vivid', 'AI 鲜艳', '高饱和高对比，适合社交平台直接分享',
      0.01, 0.15, 1.22, 0.03, 0, 0.03, 0.20, 0,
      undefined, [0.30, 0.16, 0.04], 0.35, 1, 1.08, 1.10),
    new AiLook('ai-night', 'AI 夜景', '提亮暗部与抑制噪点，保留夜景灯光氛围',
      0.06, 0.10, 1.06, -0.10, 0, 0.10, 0.26, 0.02,
      [0.02, 0.10, 0.30], [0.35, 0.25, 0.08], 0.25, 1.25, 0.85, 0.75)
  ];

  static fromPresetId(id: string): AiLook | undefined {
    if (id.length === 0) {
      return undefined;
    }
    const normalized: string = id.indexOf(':') >= 0 ? id.substring(id.lastIndexOf(':') + 1) : id;
    for (let i = 0; i < AiLook.ALL.length; i++) {
      if (AiLook.ALL[i].presetId === normalized) {
        return AiLook.ALL[i];
      }
    }
    return undefined;
  }
}

class AiTuning {
  readonly exposureEv: number;
  readonly contrast: number;
  readonly saturation: number;
  readonly temperature: number;
  readonly tint: number;
  readonly shadowLift: number;
  readonly highlightRolloff: number;
  readonly fade: number;
  readonly shadowTint: number[] | undefined;
  readonly highlightTint: number[] | undefined;
  readonly skinProtection: number;

  constructor(exposureEv: number, contrast: number, saturation: number,
    temperature: number, tint: number, shadowLift: number, highlightRolloff: number,
    fade: number, shadowTint: number[] | undefined, highlightTint: number[] | undefined,
    skinProtection: number) {
    this.exposureEv = exposureEv;
    this.contrast = contrast;
    this.saturation = saturation;
    this.temperature = temperature;
    this.tint = tint;
    this.shadowLift = shadowLift;
    this.highlightRolloff = highlightRolloff;
    this.fade = fade;
    this.shadowTint = shadowTint;
    this.highlightTint = highlightTint;
    this.skinProtection = skinProtection;
  }
}

export class AiAdaptiveLut {
  static readonly NEUTRAL_STATS: SceneStats = {
    meanLuma: 0.50,
    meanSaturation: 0.25,
    contrast: 0.18,
    warmRatio: 0.20,
    greenRatio: 0.15,
    skyRatio: 0.12,
    skinRatio: 0,
    brightRatio: 0.08,
    darkRatio: 0.12,
    highLumaRatio: 0.45,
    hueHistogram: new Array<number>(12).fill(0)
  };

  static build(look: AiLook, stats: SceneStats, scene: SceneType): Lut3D {
    const tuning: AiTuning = AiAdaptiveLut.tune(look, stats, scene);
    const curve: number[] = AiAdaptiveLut.buildChannelCurve(tuning);
    const size: number = PRESET_SIZE;
    const denominator: number = size - 1;
    const data = new Float32Array(size * size * size * 3);
    const out: number[] = [0, 0, 0];
    let index: number = 0;
    for (let b = 0; b < size; b++) {
      const bv: number = b / denominator;
      for (let g = 0; g < size; g++) {
        const gv: number = g / denominator;
        for (let r = 0; r < size; r++) {
          AiAdaptiveLut.applyPixel(tuning, curve, r / denominator, gv, bv, out);
          data[index++] = out[0];
          data[index++] = out[1];
          data[index++] = out[2];
        }
      }
    }
    return new Lut3D(size, data);
  }

  static tune(look: AiLook, stats: SceneStats, scene: SceneType): AiTuning {
    const safeLuma: number = clamp01(stats.meanLuma);
    let targetLuma: number = 0.48;
    if (scene === SceneType.PORTRAIT) {
      targetLuma = 0.48;
    } else if (scene === SceneType.FOOD) {
      targetLuma = 0.50;
    } else if (scene === SceneType.LANDSCAPE) {
      targetLuma = 0.47;
    } else if (scene === SceneType.SUNSET) {
      targetLuma = 0.45;
    } else if (scene === SceneType.NIGHT) {
      targetLuma = 0.40;
    } else if (scene === SceneType.DOCUMENT) {
      targetLuma = 0.60;
    }
    const exposureEv: number = clamp(look.baseExposureEv + (targetLuma - safeLuma) * 1.6,
      -0.70, 0.70);

    let contrastAdaptive: number = 0;
    if (stats.contrast < 0.10) {
      contrastAdaptive = 0.06;
    } else if (stats.contrast < 0.16) {
      contrastAdaptive = 0.03;
    } else if (stats.contrast > 0.30) {
      contrastAdaptive = -0.04;
    } else if (stats.contrast > 0.24) {
      contrastAdaptive = -0.02;
    }
    let contrastCap: number = 0.30;
    if (scene === SceneType.PORTRAIT) {
      contrastCap = 0.12;
    } else if (scene === SceneType.DOCUMENT) {
      contrastCap = 0.22;
    }
    const contrast: number = clamp(look.contrast + contrastAdaptive, 0, contrastCap);

    let saturationAdaptive: number = 1;
    if (stats.meanSaturation < 0.12) {
      saturationAdaptive = 1.10;
    } else if (stats.meanSaturation > 0.45) {
      saturationAdaptive = 0.90;
    }
    let saturation: number = look.saturation * saturationAdaptive;
    if (scene === SceneType.PORTRAIT) {
      saturation *= 0.98;
    }
    if (stats.skinRatio > 0.15) {
      saturation *= 0.97;
    }
    saturation = clamp(saturation, 0.70, 1.35);

    const warmth: number = stats.warmRatio - stats.skyRatio;
    let temperature: number = look.temperature;
    if (scene !== SceneType.SUNSET && scene !== SceneType.FOOD && warmth > 0.25) {
      temperature -= 0.05 * clamp((warmth - 0.25) * 4, 0, 1);
    }
    if (scene === SceneType.NIGHT) {
      temperature -= 0.04;
    }
    temperature = clamp(temperature, -0.30, 0.30);

    const tint: number = clamp(look.tint, -0.20, 0.20);
    let shadowLift: number = look.shadowLift;
    if (stats.darkRatio > 0.50) {
      shadowLift += 0.03;
    }
    if (scene === SceneType.NIGHT) {
      shadowLift += 0.04;
    }
    shadowLift = clamp(shadowLift, 0, 0.18);

    let highlightRolloff: number = look.highlightRolloff;
    if (stats.brightRatio > 0.12) {
      highlightRolloff += 0.06;
    }
    if (scene === SceneType.DOCUMENT) {
      highlightRolloff -= 0.06;
    }
    highlightRolloff = clamp(highlightRolloff, 0.02, 0.40);

    let fade: number = look.fade;
    if (stats.contrast > 0.32) {
      fade += 0.02;
    }
    fade = clamp(fade, 0, 0.20);

    const skinProtection: number = stats.skinRatio > 0.08 ?
      Math.max(look.skinProtection, 0.50) : clamp01(look.skinProtection);

    return new AiTuning(exposureEv, contrast, saturation, temperature, tint,
      shadowLift, highlightRolloff, fade, look.shadowTint, look.highlightTint, skinProtection);
  }

  private static buildChannelCurve(tuning: AiTuning): number[] {
    const gain: number = Math.pow(2, tuning.exposureEv);
    const curve: number[] = new Array<number>(CURVE_SIZE);
    for (let i = 0; i < CURVE_SIZE; i++) {
      let y: number = clamp01(i / (CURVE_SIZE - 1) * gain);
      if (tuning.contrast > 0.0001) {
        const smooth: number = y * y * (3 - 2 * y);
        y += tuning.contrast * (smooth - y);
      }
      if (tuning.shadowLift > 0.0001) {
        y = 1 - Math.pow(1 - y, 1 + tuning.shadowLift);
      }
      if (tuning.highlightRolloff > 0.0001) {
        y = y / (1 + tuning.highlightRolloff * y * (1 - y));
      }
      if (tuning.fade > 0.0001) {
        y = y * (1 - tuning.fade) + 0.5 * tuning.fade;
      }
      curve[i] = clamp01(y);
    }
    return curve;
  }

  private static applyPixel(tuning: AiTuning, curve: number[], sourceR: number,
    sourceG: number, sourceB: number, out: number[]): void {
    let r: number = curve[AiAdaptiveLut.curveIndex(sourceR)];
    let g: number = curve[AiAdaptiveLut.curveIndex(sourceG)];
    let b: number = curve[AiAdaptiveLut.curveIndex(sourceB)];
    let luma: number = AiAdaptiveLut.luminance(r, g, b);

    const skin: number = tuning.skinProtection > 0.001 &&
      SceneAnalyzer.isSkinPixel(sourceR, sourceG, sourceB,
        AiAdaptiveLut.saturationOf(sourceR, sourceG, sourceB)) ?
      tuning.skinProtection : 0;
    const saturation: number = 1 + (tuning.saturation - 1) * (1 - skin);
    r = luma + (r - luma) * saturation;
    g = luma + (g - luma) * saturation;
    b = luma + (b - luma) * saturation;
    luma = AiAdaptiveLut.luminance(r, g, b);

    const shadowWeight: number = (1 - luma) * (1 - luma);
    const highlightWeight: number = luma * luma;
    const tintScale: number = 0.12 * (1 - 0.6 * skin);
    const shadowTint: number[] | undefined = tuning.shadowTint;
    if (shadowTint !== undefined) {
      r += shadowTint[0] * shadowWeight * tintScale;
      g += shadowTint[1] * shadowWeight * tintScale;
      b += shadowTint[2] * shadowWeight * tintScale;
    }
    const highlightTint: number[] | undefined = tuning.highlightTint;
    if (highlightTint !== undefined) {
      r += highlightTint[0] * highlightWeight * tintScale;
      g += highlightTint[1] * highlightWeight * tintScale;
      b += highlightTint[2] * highlightWeight * tintScale;
    }

    const warm: number = tuning.temperature * (1 - 0.65 * skin) * (0.06 + 0.10 * (1 - luma));
    r += warm;
    b -= warm;
    const tint: number = tuning.tint * (1 - 0.65 * skin);
    g += tint * 0.06;
    r -= tint * 0.03;
    b -= tint * 0.03;

    out[0] = clamp01(r);
    out[1] = clamp01(g);
    out[2] = clamp01(b);
  }

  private static curveIndex(value: number): number {
    return Math.round(clamp01(value) * (CURVE_SIZE - 1));
  }

  private static luminance(r: number, g: number, b: number): number {
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  }

  private static saturationOf(r: number, g: number, b: number): number {
    const maxChannel: number = Math.max(r, Math.max(g, b));
    const minChannel: number = Math.min(r, Math.min(g, b));
    return maxChannel > 0 ? (maxChannel - minChannel) / maxChannel : 0;
  }
}

function clamp01(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  return Math.min(1, Math.max(0, value));
}

function clamp(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) {
    return min;
  }
  return Math.min(max, Math.max(min, value));
}
