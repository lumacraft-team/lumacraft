import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo, picker } from '@kit.CoreFileKit';
import { util } from '@kit.ArkTS';
import {
  BeautifyParams,
  CurvePoint,
  CurveSet,
  defaultBeautify,
  defaultCurves,
  defaultEditState,
  EditState,
  GradeParams,
  LogKind
} from './Grading';
import { Logger } from './Logger';
import { LutPresets } from './Lut';

/**
 * 跨端编辑配方 v1（`.lumarecipe.json`）。
 *
 * 字段与 `docs/mobile-ui-layout-spec.md` 13.3 及 Android `EditRecipe.kt` 对齐：
 * - 只存稳定 ID、数值与通道，不存显示名/路径/设备状态；
 * - `lutStrength`/`logStrength` 为 0..1（Harmony UI 内部为 0..100，编解码时换算）；
 * - 读取时校验版本、范围、滤镜 ID、曲线点数量；高版本明确拒绝，不静默忽略；
 * - 旧 Harmony 滤镜 ID 通过 `LutPresets.canonicalId()` 迁移，并在 UI 提示已映射。
 */
const RECIPE_VERSION: number = 1;
const MAX_RECIPE_CHARS: number = 64 * 1024;
const MAX_CURVE_POINTS: number = 16;
const TAG: string = 'Recipe';

interface RecipePointJson {
  x?: number;
  y?: number;
}

interface RecipeCurvePointsJson {
  LUMA?: Array<RecipePointJson>;
  RGB?: Array<RecipePointJson>;
  RED?: Array<RecipePointJson>;
  GREEN?: Array<RecipePointJson>;
  BLUE?: Array<RecipePointJson>;
}

interface RecipeCurvesJson {
  points?: RecipeCurvePointsJson;
  /** Android `CurveSet.toJson()` 实际写出的通道键：[[x,y], …]。 */
  luma?: Array<Array<number>>;
  rgb?: Array<Array<number>>;
  red?: Array<Array<number>>;
  green?: Array<Array<number>>;
  blue?: Array<Array<number>>;
}

interface RecipeAdjustmentsJson {
  exposure?: number;
  contrast?: number;
  highlights?: number;
  shadows?: number;
  temperature?: number;
  tint?: number;
  saturation?: number;
  vibrance?: number;
  clarity?: number;
  vignette?: number;
  grain?: number;
}

interface RecipeBeautifyJson {
  smoothing?: number;
  brighten?: number;
  warmth?: number;
}

interface RecipeJson {
  version?: number;
  lut?: string;
  lutStrength?: number;
  logProfile?: string;
  logStrength?: number;
  adjustments?: RecipeAdjustmentsJson;
  curves?: RecipeCurvesJson;
  beautify?: RecipeBeautifyJson;
}

export interface DecodedRecipe {
  state: EditState;
  /** 旧滤镜 ID 被映射时返回提示文案，否则为空串。 */
  migrationNote: string;
}

function clampNumber(value: number | undefined, min: number, max: number, fallback: number): number {
  if (value === undefined || typeof value !== 'number' || !Number.isFinite(value)) {
    return fallback;
  }
  return Math.min(max, Math.max(min, value));
}

function logProfileOf(kind: LogKind): string {
  if (kind === LogKind.SLOG3) {
    return 'S_LOG3';
  }
  if (kind === LogKind.VLOG) {
    return 'V_LOG';
  }
  if (kind === LogKind.LOGC) {
    return 'LOGC';
  }
  if (kind === LogKind.HLG) {
    return 'HLG';
  }
  return 'NONE';
}

function logKindOf(profile: string | undefined): LogKind {
  if (profile === 'S_LOG3' || profile === 'SLOG3') {
    return LogKind.SLOG3;
  }
  if (profile === 'V_LOG' || profile === 'VLOG') {
    return LogKind.VLOG;
  }
  if (profile === 'LOGC') {
    return LogKind.LOGC;
  }
  if (profile === 'HLG') {
    return LogKind.HLG;
  }
  return LogKind.OFF;
}

function pointsOf(points: Array<RecipePointJson> | undefined): Array<CurvePoint> {
  const result: Array<CurvePoint> = [];
  if (!Array.isArray(points)) {
    return result;
  }
  for (let i = 0; i < points.length && result.length < MAX_CURVE_POINTS; i++) {
    const x = points[i] !== undefined && points[i] !== null ? points[i].x : undefined;
    const y = points[i] !== undefined && points[i] !== null ? points[i].y : undefined;
    if (typeof x !== 'number' || typeof y !== 'number' || !Number.isFinite(x) || !Number.isFinite(y)) {
      continue;
    }
    result.push({ x: Math.min(1, Math.max(0, x)), y: Math.min(1, Math.max(0, y)) });
  }
  result.sort((a: CurvePoint, b: CurvePoint): number => a.x - b.x);
  return result;
}

function pairsOf(points: Array<CurvePoint>): Array<Array<number>> {
  const result: Array<Array<number>> = [];
  for (let i = 0; i < points.length; i++) {
    result.push([points[i].x, points[i].y]);
  }
  return result;
}

function pointsOfPairs(raw: Array<Array<number>> | undefined): Array<CurvePoint> {
  const result: Array<CurvePoint> = [];
  if (!Array.isArray(raw)) {
    return result;
  }
  for (let i = 0; i < raw.length && result.length < MAX_CURVE_POINTS; i++) {
    const pair = raw[i];
    if (!Array.isArray(pair) || pair.length < 2) {
      continue;
    }
    const x = pair[0];
    const y = pair[1];
    if (typeof x !== 'number' || typeof y !== 'number' || !Number.isFinite(x) || !Number.isFinite(y)) {
      continue;
    }
    result.push({ x: Math.min(1, Math.max(0, x)), y: Math.min(1, Math.max(0, y)) });
  }
  result.sort((a: CurvePoint, b: CurvePoint): number => a.x - b.x);
  return result;
}

function curvesOf(curves: RecipeCurvesJson | undefined): CurveSet {
  const fallback: CurveSet = defaultCurves();
  if (curves === undefined || curves === null) {
    return fallback;
  }
  let luma: Array<CurvePoint> = [];
  let rgb: Array<CurvePoint> = [];
  let red: Array<CurvePoint> = [];
  let green: Array<CurvePoint> = [];
  let blue: Array<CurvePoint> = [];
  if (curves.points !== undefined && curves.points !== null) {
    // 规范 13.3 形状：curves.points.{LUMA,RGB,RED,GREEN,BLUE}
    const points: RecipeCurvePointsJson = curves.points;
    luma = pointsOf(points.LUMA);
    rgb = pointsOf(points.RGB);
    red = pointsOf(points.RED);
    green = pointsOf(points.GREEN);
    blue = pointsOf(points.BLUE);
  }
  // Android EditRecipe 形状：curves.{luma,rgb,red,green,blue} = [[x,y], …]
  // 两种都读取；规范形状优先，缺失通道再回退 Android 形状。
  if (luma.length < 2) {
    luma = pointsOfPairs(curves.luma);
  }
  if (rgb.length < 2) {
    rgb = pointsOfPairs(curves.rgb);
  }
  if (red.length < 2) {
    red = pointsOfPairs(curves.red);
  }
  if (green.length < 2) {
    green = pointsOfPairs(curves.green);
  }
  if (blue.length < 2) {
    blue = pointsOfPairs(curves.blue);
  }
  return {
    luma: luma.length >= 2 ? luma : fallback.luma,
    rgb: rgb.length >= 2 ? rgb : fallback.rgb,
    r: red.length >= 2 ? red : fallback.r,
    g: green.length >= 2 ? green : fallback.g,
    b: blue.length >= 2 ? blue : fallback.b
  };
}

function jsonPointsOf(points: Array<CurvePoint>): Array<RecipePointJson> {
  const result: Array<RecipePointJson> = [];
  for (let i = 0; i < points.length; i++) {
    result.push({ x: points[i].x, y: points[i].y });
  }
  return result;
}

export class RecipeCodec {
  /** 编码当前 EditState 为 v1 JSON 字符串。 */
  static encode(state: EditState): string {
    const canonical: string = LutPresets.canonicalId(state.presetId);
    const lut: string = canonical.length > 0 && LutPresets.isKnown(canonical) ? canonical : 'identity';
    const adjustments: RecipeAdjustmentsJson = {
      exposure: state.grade.exposure,
      contrast: state.grade.contrast,
      highlights: state.grade.highlights,
      shadows: state.grade.shadows,
      temperature: state.grade.temperature,
      tint: state.grade.tint,
      saturation: state.grade.saturation,
      vibrance: state.grade.vibrance,
      clarity: state.grade.clarity,
      vignette: state.grade.vignette,
      grain: state.grade.grain
    };
    const curves: RecipeCurvesJson = {
      points: {
        LUMA: jsonPointsOf(state.curves.luma),
        RGB: jsonPointsOf(state.curves.rgb),
        RED: jsonPointsOf(state.curves.r),
        GREEN: jsonPointsOf(state.curves.g),
        BLUE: jsonPointsOf(state.curves.b)
      },
      // 同时写出 Android `CurveSet.toJson()` 的通道键，保证 Android 可直接读取。
      luma: pairsOf(state.curves.luma),
      rgb: pairsOf(state.curves.rgb),
      red: pairsOf(state.curves.r),
      green: pairsOf(state.curves.g),
      blue: pairsOf(state.curves.b)
    };
    const beautify: RecipeBeautifyJson = {
      smoothing: state.beautify.smooth,
      brighten: state.beautify.brighten,
      warmth: state.beautify.warm
    };
    const recipe: RecipeJson = {
      version: RECIPE_VERSION,
      lut: lut,
      lutStrength: state.strength / 100,
      logProfile: logProfileOf(state.log.kind),
      logStrength: state.log.strength / 100,
      adjustments: adjustments,
      curves: curves,
      beautify: beautify
    };
    return JSON.stringify(recipe);
  }

  /**
   * 解析并校验 v1 配方；任何非法版本/未知滤镜/超长文本都抛出可读错误，
   * 数值越界钳制而不是丢弃整个配方。
   */
  static decode(raw: string): DecodedRecipe {
    if (!raw || raw.length === 0) {
      throw new Error('配方文件为空');
    }
    if (raw.length > MAX_RECIPE_CHARS) {
      throw new Error('配方文件超过 64KB 上限');
    }
    let parsed: RecipeJson;
    try {
      parsed = JSON.parse(raw) as RecipeJson;
    } catch (err) {
      throw new Error('配方 JSON 格式错误');
    }
    if (parsed === undefined || parsed === null) {
      throw new Error('配方内容为空');
    }
    const version: number = parsed.version !== undefined ? parsed.version : -1;
    if (typeof version !== 'number' || !Number.isFinite(version) || version <= 0) {
      throw new Error('配方缺少有效版本号');
    }
    if (version > RECIPE_VERSION) {
      throw new Error(`配方版本 ${version} 需要更新版本的 LumaCraft`);
    }

    const state: EditState = defaultEditState();
    let migrationNote: string = '';
    const rawLut: string = typeof parsed.lut === 'string' ? parsed.lut : '';
    if (rawLut.length > 0) {
      const canonical: string = LutPresets.canonicalId(rawLut);
      if (!LutPresets.isKnown(canonical)) {
        throw new Error(`配方引用了未知滤镜：${rawLut}`);
      }
      state.presetId = canonical;
      if (canonical !== rawLut) {
        migrationNote = `旧滤镜「${rawLut}」已映射为「${LutPresets.nameOf(canonical)}」`;
      }
    }
    state.strength = clampNumber(parsed.lutStrength, 0, 1, 1) * 100;
    state.log = { kind: logKindOf(parsed.logProfile), strength: clampNumber(parsed.logStrength, 0, 1, 0.8) * 100 };

    const adjustments: RecipeAdjustmentsJson | undefined = parsed.adjustments;
    if (adjustments !== undefined && adjustments !== null) {
      const grade: GradeParams = state.grade;
      grade.exposure = clampNumber(adjustments.exposure, -2, 2, 0);
      grade.contrast = clampNumber(adjustments.contrast, -100, 100, 0);
      grade.highlights = clampNumber(adjustments.highlights, -100, 100, 0);
      grade.shadows = clampNumber(adjustments.shadows, -100, 100, 0);
      grade.temperature = clampNumber(adjustments.temperature, -100, 100, 0);
      grade.tint = clampNumber(adjustments.tint, -100, 100, 0);
      grade.saturation = clampNumber(adjustments.saturation, -100, 100, 0);
      grade.vibrance = clampNumber(adjustments.vibrance, -100, 100, 0);
      grade.clarity = clampNumber(adjustments.clarity, 0, 100, 0);
      grade.vignette = clampNumber(adjustments.vignette, 0, 100, 0);
      grade.grain = clampNumber(adjustments.grain, 0, 100, 0);
    }
    state.curves = curvesOf(parsed.curves);

    const beautify: RecipeBeautifyJson | undefined = parsed.beautify;
    if (beautify !== undefined && beautify !== null) {
      const target: BeautifyParams = state.beautify;
      target.smooth = clampNumber(beautify.smoothing, 0, 100, 0);
      target.brighten = clampNumber(beautify.brighten, 0, 100, 0);
      target.warm = clampNumber(beautify.warmth, 0, 100, 0);
      target.enabled = target.smooth > 0 || target.brighten > 0 || target.warm > 0;
    } else {
      state.beautify = defaultBeautify();
    }
    return { state: state, migrationNote: migrationNote };
  }
}

/**
 * 配方文件导入/导出：使用系统 DocumentViewPicker，避免申请存储权限。
 * 导出失败/用户取消给出可读错误；读取限制 64KB，防止异常大文件占用内存。
 */
export class RecipeIO {
  static async exportToFile(context: common.UIAbilityContext, text: string): Promise<string> {
    if (!text || text.length > MAX_RECIPE_CHARS) {
      throw new Error('配方内容为空或超过 64KB');
    }
    const viewer: picker.DocumentViewPicker = new picker.DocumentViewPicker(context);
    const options: picker.DocumentSaveOptions = {
      newFileNames: [`LumaCraft_Recipe_${Date.now()}.lumarecipe.json`],
      fileSuffixChoices: ['.json']
    };
    const uris: Array<string> = await viewer.save(options);
    if (!uris || uris.length === 0 || !uris[0]) {
      throw new Error('用户取消');
    }
    const file = await fileIo.open(
      uris[0],
      fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC
    );
    try {
      const written = await fileIo.write(file.fd, text);
      if (written <= 0) {
        throw new Error('配方写入失败');
      }
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 已关闭
      }
    }
    Logger.info(`${TAG} 配方已导出`);
    return uris[0];
  }

  static async importFromFile(context: common.UIAbilityContext): Promise<string> {
    const viewer: picker.DocumentViewPicker = new picker.DocumentViewPicker(context);
    const options: picker.DocumentSelectOptions = {
      maxSelectNumber: 1,
      fileSuffixFilters: ['.json']
    };
    const uris: Array<string> = await viewer.select(options);
    if (!uris || uris.length === 0 || !uris[0]) {
      throw new Error('用户取消');
    }
    const file = await fileIo.open(uris[0], fileIo.OpenMode.READ_ONLY);
    try {
      const stat = await fileIo.stat(file.fd);
      if (stat.size <= 0 || stat.size > MAX_RECIPE_CHARS) {
        throw new Error('配方文件为空或超过 64KB');
      }
      const buffer = new ArrayBuffer(stat.size);
      const read = await fileIo.read(file.fd, buffer);
      if (read !== stat.size) {
        throw new Error('配方读取不完整');
      }
      const decoder = new util.TextDecoder('utf-8', { ignoreBOM: true });
      return decoder.decodeToString(new Uint8Array(buffer), { stream: false });
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 已关闭
      }
    }
  }
}
