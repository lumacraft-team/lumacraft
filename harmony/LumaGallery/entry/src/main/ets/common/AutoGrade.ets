import {
  BeautifyParams,
  cloneEditState,
  defaultBeautify,
  defaultGrade,
  EditState,
  GradeParams
} from './Grading';

/**
 * 端侧启发式自动调色（“小 AI”）。
 *
 * 约束：不依赖 GMS / ML Kit / 云端；只对采样像素做直方图与肤色统计，
 * 生成可解释的建议（名称 + 理由 + 置信度），不宣称大模型或伪造 99% 置信度。
 */
export interface AutoSuggestion {
  id: string;
  name: string;
  reason: string;
  /** 60..95 的整数百分比 */
  confidence: number;
  grade: GradeParams;
  presetId: string;
  strength: number;
  beautify: BeautifyParams;
}

export interface ImageMetrics {
  averageLuma: number;
  lumaStdDev: number;
  averageSaturation: number;
  shadowClipRatio: number;
  highlightClipRatio: number;
  colorCast: number;
  skinRatio: number;
  sampleCount: number;
}

function clamp01(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  return Math.min(1, Math.max(0, value));
}

function makeSuggestion(id: string, name: string, reason: string, confidence: number,
  grade: GradeParams, presetId: string, strength: number, beautify: BeautifyParams): AutoSuggestion {
  return {
    id: id,
    name: name,
    reason: reason,
    confidence: Math.max(60, Math.min(95, Math.round(confidence))),
    grade: grade,
    presetId: presetId,
    strength: strength,
    beautify: beautify
  };
}

export class AutoGrade {
  /** 分析 RGBA8888 缓冲区；内部按步长采样，最多约 160×160 个像素。 */
  static analyze(buffer: ArrayBuffer, width: number, height: number): AutoSuggestion[] {
    const metrics = AutoGrade.measure(buffer, width, height);
    const suggestions: AutoSuggestion[] = [];

    if (metrics.skinRatio > 0.025 && metrics.averageLuma > 0.22) {
      const grade = defaultGrade();
      grade.temperature = 8;
      grade.highlights = -12;
      grade.shadows = 10;
      grade.saturation = 4;
      const beauty = defaultBeautify();
      beauty.enabled = true;
      beauty.smooth = 28;
      beauty.brighten = 12;
      beauty.warm = 16;
      suggestions.push(makeSuggestion(
        'portrait',
        '暖调人像',
        `检测到约 ${Math.round(metrics.skinRatio * 100)}% 肤色像素，建议轻暖肤色并柔化高光`,
        68 + metrics.skinRatio * 240,
        grade,
        'portrait-warm',
        55,
        beauty
      ));
    }

    if (metrics.averageLuma < 0.42 || metrics.shadowClipRatio > 0.12) {
      const grade = defaultGrade();
      const lift = clamp01((0.45 - metrics.averageLuma) * 2.2);
      grade.exposure = Math.round((0.25 + lift * 0.7) * 10) / 10;
      grade.shadows = 20 + Math.round(lift * 25);
      grade.highlights = -8;
      grade.contrast = 8;
      grade.grain = metrics.averageLuma < 0.25 ? 10 : 0;
      suggestions.push(makeSuggestion(
        'night-lift',
        '夜景提亮',
        `画面平均亮度 ${(metrics.averageLuma * 100).toFixed(0)}%，暗部占比 ${(metrics.shadowClipRatio * 100).toFixed(0)}%，建议提暗部并轻压高光`,
        70 + lift * 20,
        grade,
        'night-blue',
        45,
        defaultBeautify()
      ));
    }

    if (metrics.lumaStdDev < 0.24 || metrics.averageSaturation < 0.24) {
      const grade = defaultGrade();
      const needContrast = clamp01((0.24 - metrics.lumaStdDev) * 300);
      const needSat = clamp01((0.24 - metrics.averageSaturation) * 260);
      grade.contrast = 10 + Math.round(needContrast * 10);
      grade.vibrance = 14 + Math.round(needSat * 12);
      grade.clarity = 12;
      grade.shadows = 6;
      suggestions.push(makeSuggestion(
        'vivid',
        '通透风光',
        `对比度偏低、色彩层次较平，建议提升对比与自然饱和度`,
        66 + needContrast * 12 + needSat * 10,
        grade,
        'landscape-vivid',
        60,
        defaultBeautify()
      ));
    }

    if (metrics.colorCast < -0.055) {
      const grade = defaultGrade();
      grade.temperature = Math.round(Math.min(22, Math.abs(metrics.colorCast) * 120));
      grade.tint = 2;
      grade.highlights = -6;
      suggestions.push(makeSuggestion(
        'warm-cast',
        '暖调校正',
        '画面偏冷（蓝通道偏高），建议轻微加暖还原肤色与灯光',
        64 + Math.abs(metrics.colorCast) * 80,
        grade,
        'identity',
        100,
        defaultBeautify()
      ));
    } else if (metrics.colorCast > 0.075) {
      const grade = defaultGrade();
      grade.temperature = -Math.round(Math.min(18, metrics.colorCast * 100));
      grade.saturation = 4;
      suggestions.push(makeSuggestion(
        'cool-cast',
        '冷调校正',
        '画面偏暖（红通道偏高），建议轻微降色温提升白平衡',
        64 + metrics.colorCast * 70,
        grade,
        'identity',
        100,
        defaultBeautify()
      ));
    }

    if (metrics.averageSaturation < 0.16) {
      const grade = defaultGrade();
      grade.contrast = 6;
      grade.temperature = 6;
      grade.vignette = 12;
      grade.grain = 12;
      suggestions.push(makeSuggestion(
        'film',
        '胶片复古',
        '色彩较淡，建议低饱和胶片风格并增加轻微颗粒',
        62 + (0.16 - metrics.averageSaturation) * 120,
        grade,
        'film-fade',
        65,
        defaultBeautify()
      ));
    }

    // 按置信度降序，最多 3 条
    for (let i = 1; i < suggestions.length; i++) {
      const current = suggestions[i];
      let j = i - 1;
      while (j >= 0 && suggestions[j].confidence < current.confidence) {
        suggestions[j + 1] = suggestions[j];
        j--;
      }
      suggestions[j + 1] = current;
    }
    const result: AutoSuggestion[] = [];
    for (let i = 0; i < suggestions.length && result.length < 3; i++) {
      result.push(suggestions[i]);
    }
    return result;
  }

  static measure(buffer: ArrayBuffer, width: number, height: number): ImageMetrics {
    const safeWidth = Math.max(1, Math.floor(width));
    const safeHeight = Math.max(1, Math.floor(height));
    const bytes = new Uint8Array(buffer);
    const expected = safeWidth * safeHeight * 4;
    if (bytes.length < expected) {
      return AutoGrade.emptyMetrics();
    }
    const step = Math.max(1, Math.floor(Math.max(safeWidth, safeHeight) / 160));
    let count = 0;
    let sumLuma = 0;
    let sumLumaSq = 0;
    let sumSat = 0;
    let shadow = 0;
    let highlight = 0;
    let sumR = 0;
    let sumB = 0;
    let skin = 0;
    for (let y = 0; y < safeHeight; y += step) {
      for (let x = 0; x < safeWidth; x += step) {
        const index = (y * safeWidth + x) * 4;
        const r = bytes[index] / 255;
        const g = bytes[index + 1] / 255;
        const b = bytes[index + 2] / 255;
        const luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        const maxChannel = Math.max(r, Math.max(g, b));
        const minChannel = Math.min(r, Math.min(g, b));
        sumLuma += luma;
        sumLumaSq += luma * luma;
        sumSat += maxChannel - minChannel;
        if (luma < 0.05) {
          shadow++;
        }
        if (luma > 0.95) {
          highlight++;
        }
        sumR += r;
        sumB += b;
        if (AutoGrade.looksLikeSkin(r * 255, g * 255, b * 255)) {
          skin++;
        }
        count++;
      }
    }
    if (count === 0) {
      return AutoGrade.emptyMetrics();
    }
    const averageLuma = sumLuma / count;
    const variance = Math.max(0, sumLumaSq / count - averageLuma * averageLuma);
    const metrics: ImageMetrics = {
      averageLuma: averageLuma,
      lumaStdDev: Math.sqrt(variance),
      averageSaturation: sumSat / count,
      shadowClipRatio: shadow / count,
      highlightClipRatio: highlight / count,
      colorCast: sumR / count - sumB / count,
      skinRatio: skin / count,
      sampleCount: count
    };
    return metrics;
  }

  private static emptyMetrics(): ImageMetrics {
    const metrics: ImageMetrics = {
      averageLuma: 0.5,
      lumaStdDev: 0.2,
      averageSaturation: 0.2,
      shadowClipRatio: 0,
      highlightClipRatio: 0,
      colorCast: 0,
      skinRatio: 0,
      sampleCount: 0
    };
    return metrics;
  }

  private static looksLikeSkin(r: number, g: number, b: number): boolean {
    const y = 0.299 * r + 0.587 * g + 0.114 * b;
    if (y < 40 || y > 245) {
      return false;
    }
    const cb = 128 - 0.168736 * r - 0.331264 * g + 0.5 * b;
    const cr = 128 + 0.5 * r - 0.418688 * g - 0.081312 * b;
    return cb >= 77 && cb <= 127 && cr >= 133 && cr <= 173 && r > g && r > b;
  }

  /** 把建议写入编辑状态（覆盖调色参数与滤镜，保留曲线/局部/Log 等手工设置）。 */
  static applySuggestion(state: EditState, suggestion: AutoSuggestion): EditState {
    const next = cloneEditState(state);
    next.grade = {
      exposure: suggestion.grade.exposure,
      contrast: suggestion.grade.contrast,
      highlights: suggestion.grade.highlights,
      shadows: suggestion.grade.shadows,
      temperature: suggestion.grade.temperature,
      tint: suggestion.grade.tint,
      saturation: suggestion.grade.saturation,
      vibrance: suggestion.grade.vibrance,
      clarity: suggestion.grade.clarity,
      vignette: suggestion.grade.vignette,
      grain: suggestion.grade.grain
    };
    next.presetId = suggestion.presetId;
    next.strength = suggestion.strength;
    next.beautify = {
      enabled: suggestion.beautify.enabled,
      smooth: suggestion.beautify.smooth,
      brighten: suggestion.beautify.brighten,
      warm: suggestion.beautify.warm
    };
    next.autoLabel = suggestion.name;
    return next;
  }
}
