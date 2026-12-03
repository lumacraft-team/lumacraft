import { image } from '@kit.ImageKit';
import { CancelToken, ERR_CANCELLED, LumacraftError } from './SafeAsync';

/**
 * 3D LUT 引擎（ArkTS 版）。
 *
 * 与 Android 端共享的行为约定（对齐要点）：
 * 1. `.cube` 解析：仅支持 LUT_3D_SIZE 17/32/33/64（与 Android 一致），支持注释、TITLE、
 *    DOMAIN_MIN/MAX（1 或 3 个分量）、LUT_3D_INPUT_RANGE；数据行顺序为 R 变化最快、B 变化最慢。
 * 2. 应用：CPU 三线性插值，输出按 strength 与原始像素线性混合，alpha 保持不变。
 * 3. 六个内置预设：identity / film / teal-orange / bw / sunset / cool，均按 33³ 由代码生成，
 *    不依赖二进制资源；预设公式逐行移植自 Android `shared/lut/LutPresets.kt`。
 *
 * 性能与内存：手机端按像素预算解码（默认 2.5MP）后逐行处理，并在行块之间让出 UI 线程，
 * 避免大图一次性占用过多内存或长时间阻塞主线程。原始照片始终保留，LUT 副本另行保存。
 */
/**
 * 与 Android 端对齐的允许尺寸。17/32/33/64 覆盖常见 .cube 资源；
 * 非标准尺寸直接拒绝，避免同一文件在两端表现不一致。
 */
const SUPPORTED_LUT_SIZES: Array<number> = [17, 32, 33, 64];
const PRESET_SIZE: number = 33;
/** .cube 文本上限：64³ 约 7MB，留出富余并防御畸形超大文件。 */
const MAX_CUBE_CHARS: number = 48 * 1024 * 1024;
/** 行数上限（64³ 数据 + 头部），防御畸形文件在 split 后占用过多内存。 */
const MAX_CUBE_LINES: number = 400000;

/** LUT 副本处理的最大像素数。超过则等比降采样；原始照片不受影响。 */
export const MAX_LUT_PIXELS: number = 2500000;

/** 每处理约 20 万像素让出一次 UI 线程，兼顾吞吐与响应。 */
const PIXELS_PER_CHUNK: number = 200000;

function clamp01(value: number): number {
  if (value < 0) {
    return 0;
  }
  if (value > 1) {
    return 1;
  }
  return value;
}

function luminance(r: number, g: number, b: number): number {
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

/** 0..1 平滑 S 曲线，与 Android LutPresets.smoothStep 对齐。 */
function smoothCurve(value: number): number {
  const x = clamp01(value);
  return x * x * (3 - 2 * x);
}

/**
 * 3D LUT 数据：size³ 个 RGB 三元组，Float32Array 按 [r, g, b] 交错存储。
 * 数据按 .cube 文件顺序存放：red 变化最快、blue 变化最慢。
 */
export class Lut3D {
  readonly size: number;
  readonly data: Float32Array;
  private domainMin: Array<number> = [0, 0, 0];
  private domainMax: Array<number> = [1, 1, 1];

  constructor(size: number, data: Float32Array, domainMin?: Array<number>, domainMax?: Array<number>) {
    if (!Number.isInteger(size) || SUPPORTED_LUT_SIZES.indexOf(size) < 0) {
      throw new LumacraftError(`不支持的 LUT 尺寸：${size}（仅支持 ${SUPPORTED_LUT_SIZES.join('/')}）`);
    }
    const expected: number = size * size * size * 3;
    if (data === undefined || data.length !== expected) {
      throw new LumacraftError(`LUT 数据长度不正确：期望 ${expected}，实际 ${data === undefined ? 0 : data.length}`);
    }
    for (let i = 0; i < data.length; i++) {
      if (!Number.isFinite(data[i])) {
        throw new LumacraftError(`LUT 数据包含非法数值（索引 ${i}）`);
      }
    }
    this.size = size;
    this.data = data;
    if (domainMin !== undefined) {
      this.domainMin = [domainMin[0], domainMin[1], domainMin[2]];
    }
    if (domainMax !== undefined) {
      this.domainMax = [domainMax[0], domainMax[1], domainMax[2]];
    }
    this.validateDomain();
  }

  private validateDomain(): void {
    for (let channel = 0; channel < 3; channel++) {
      const min: number = this.domainMin[channel];
      const max: number = this.domainMax[channel];
      if (!Number.isFinite(min) || !Number.isFinite(max) || min >= max) {
        throw new LumacraftError('LUT DOMAIN_MIN/MAX 非法：必须满足 min < max');
      }
    }
  }

  /**
   * 解析 .cube 文本。校验尺寸、DOMAIN、数据行数量与数值合法性；
   * 任何格式问题都抛出带行号的 LumacraftError，调用方可展示可读错误。
   */
  static parseCube(text: string): Lut3D {
    if (text === undefined || text.length === 0) {
      throw new LumacraftError('LUT 文件为空');
    }
    if (text.length > MAX_CUBE_CHARS) {
      throw new LumacraftError(`LUT 文件过大（上限 ${MAX_CUBE_CHARS} 字符）`);
    }
    let content: string = text;
    if (content.length > 0 && content.charCodeAt(0) === 0xFEFF) {
      content = content.substring(1); // 去掉 Windows 记事本常见的 UTF-8 BOM
    }
    const lines: Array<string> = content.split(/\r\n|\n|\r/);
    if (lines.length > MAX_CUBE_LINES) {
      throw new LumacraftError(`LUT 文件行数过多（上限 ${MAX_CUBE_LINES} 行）`);
    }
    let size: number = 0;
    let sizeSeen: boolean = false;
    let dataStarted: boolean = false;
    let domainMin: Array<number> = [0, 0, 0];
    let domainMax: Array<number> = [1, 1, 1];
    const values: Array<number> = [];

    for (let lineIndex = 0; lineIndex < lines.length; lineIndex++) {
      const lineNumber: number = lineIndex + 1;
      let line: string = lines[lineIndex].trim();
      const commentIndex: number = line.indexOf('#');
      if (commentIndex >= 0) {
        line = line.substring(0, commentIndex).trim();
      }
      if (line.length === 0) {
        continue;
      }
      const tokens: Array<string> = line.split(/\s+/);
      // 与 Android 解析器一致：指令大小写不敏感；数据行首 token 为数字，不受影响。
      const keyword: string = tokens[0].toUpperCase();
      const isDirective: boolean = keyword === 'TITLE' || keyword === 'LUT_3D_SIZE' ||
        keyword === 'LUT_1D_SIZE' || keyword === 'DOMAIN_MIN' || keyword === 'DOMAIN_MAX' ||
        keyword === 'LUT_3D_INPUT_RANGE';
      if (isDirective && dataStarted) {
        throw new LumacraftError(`第 ${lineNumber} 行：数据行开始后不允许再出现指令 ${keyword}`);
      }

      if (keyword === 'TITLE') {
        continue; // TITLE 允许包含空格，整行忽略
      }
      if (keyword === 'LUT_3D_SIZE') {
        if (sizeSeen) {
          throw new LumacraftError(`第 ${lineNumber} 行：LUT_3D_SIZE 重复声明`);
        }
        if (tokens.length !== 2) {
          throw new LumacraftError(`第 ${lineNumber} 行：LUT_3D_SIZE 需要且只需要 1 个参数`);
        }
        const parsed: number = Number(tokens[1]);
        if (!Number.isInteger(parsed) || SUPPORTED_LUT_SIZES.indexOf(parsed) < 0) {
          throw new LumacraftError(`第 ${lineNumber} 行：不支持的 LUT 尺寸 ${tokens[1]}（仅支持 ${SUPPORTED_LUT_SIZES.join('/')}）`);
        }
        size = parsed;
        sizeSeen = true;
        continue;
      }
      if (keyword === 'LUT_1D_SIZE') {
        throw new LumacraftError(`第 ${lineNumber} 行：仅支持 3D LUT，不支持 LUT_1D_SIZE`);
      }
      if (keyword === 'DOMAIN_MIN') {
        domainMin = Lut3D.parseDomain(tokens, lineNumber, 'DOMAIN_MIN');
        continue;
      }
      if (keyword === 'DOMAIN_MAX') {
        domainMax = Lut3D.parseDomain(tokens, lineNumber, 'DOMAIN_MAX');
        continue;
      }
      if (keyword === 'LUT_3D_INPUT_RANGE') {
        // 部分工具用两值表示所有通道的输入范围，这里等价映射到 DOMAIN_MIN/MAX
        if (tokens.length !== 3) {
          throw new LumacraftError(`第 ${lineNumber} 行：LUT_3D_INPUT_RANGE 需要 2 个数值`);
        }
        const rangeMin: number = Number(tokens[1]);
        const rangeMax: number = Number(tokens[2]);
        if (!Number.isFinite(rangeMin) || !Number.isFinite(rangeMax)) {
          throw new LumacraftError(`第 ${lineNumber} 行：LUT_3D_INPUT_RANGE 包含非法数值`);
        }
        domainMin = [rangeMin, rangeMin, rangeMin];
        domainMax = [rangeMax, rangeMax, rangeMax];
        continue;
      }
      if (!sizeSeen) {
        throw new LumacraftError(`第 ${lineNumber} 行：LUT_3D_SIZE 必须出现在数据行之前`);
      }
      if (tokens.length !== 3) {
        throw new LumacraftError(`第 ${lineNumber} 行：数据行必须是 3 个浮点数，实际为 ${tokens.length} 个`);
      }
      const expectedCount: number = size * size * size * 3;
      if (values.length >= expectedCount) {
        throw new LumacraftError(`第 ${lineNumber} 行：数据行数超过 ${size}³，文件可能损坏`);
      }
      dataStarted = true;
      for (let i = 0; i < 3; i++) {
        const value: number = Number(tokens[i]);
        if (!Number.isFinite(value)) {
          throw new LumacraftError(`第 ${lineNumber} 行：非法浮点数 ${tokens[i]}`);
        }
        values.push(value);
      }
    }

    if (!sizeSeen) {
      throw new LumacraftError('缺少 LUT_3D_SIZE 声明');
    }
    const expected: number = size * size * size * 3;
    if (values.length === 0) {
      throw new LumacraftError('LUT 文件没有任何数据行');
    }
    if (values.length !== expected) {
      throw new LumacraftError(`LUT 数据数量不匹配：期望 ${expected} 个数值，实际 ${values.length} 个`);
    }
    const data = new Float32Array(values.length);
    for (let i = 0; i < values.length; i++) {
      data[i] = values[i];
    }
    return new Lut3D(size, data, domainMin, domainMax);
  }

  /**
   * DOMAIN 支持 1 个分量（广播到 RGB）或 3 个分量，与 Android 解析器一致。
   */
  private static parseDomain(tokens: Array<string>, lineNumber: number, name: string): Array<number> {
    const count: number = tokens.length - 1;
    if (count === 1) {
      const value: number = Number(tokens[1]);
      if (!Number.isFinite(value)) {
        throw new LumacraftError(`第 ${lineNumber} 行：${name} 包含非法数值 ${tokens[1]}`);
      }
      return [value, value, value];
    }
    if (count !== 3) {
      throw new LumacraftError(`第 ${lineNumber} 行：${name} 需要 1 个或 3 个数值`);
    }
    const result: Array<number> = [0, 0, 0];
    for (let i = 0; i < 3; i++) {
      const value: number = Number(tokens[i + 1]);
      if (!Number.isFinite(value)) {
        throw new LumacraftError(`第 ${lineNumber} 行：${name} 包含非法数值 ${tokens[i + 1]}`);
      }
      result[i] = value;
    }
    return result;
  }

  private normalize(value: number, channel: number): number {
    const min: number = this.domainMin[channel];
    const max: number = this.domainMax[channel];
    return clamp01((value - min) / (max - min));
  }

  /**
   * 对 RGBA_8888 像素缓冲区应用 LUT。
   * @param pixels RGBA 交错像素
   * @param strength 0~1，0 表示不变，1 表示完全替换
   * @param startPixel 起始像素下标（含），用于分块处理
   * @param endPixel 结束像素下标（不含），负数表示到末尾
   */
  applyToRgba(pixels: Uint8Array, strength: number, startPixel: number = 0, endPixel: number = -1): void {
    const blend: number = Number.isFinite(strength) ? clamp01(strength) : 0;
    if (blend <= 0 || pixels === undefined || pixels.length < 4) {
      return;
    }
    const data: Float32Array = this.data;
    const size: number = this.size;
    const last: number = size - 1;
    const totalPixels: number = Math.floor(pixels.length / 4);
    const start: number = Math.max(0, Math.floor(startPixel));
    const end: number = endPixel < 0 ? totalPixels : Math.min(totalPixels, Math.floor(endPixel));

    for (let pixel = start; pixel < end; pixel++) {
      const offset: number = pixel * 4;
      const srcR: number = pixels[offset] / 255;
      const srcG: number = pixels[offset + 1] / 255;
      const srcB: number = pixels[offset + 2] / 255;

      const fr: number = this.normalize(srcR, 0) * last;
      const fg: number = this.normalize(srcG, 1) * last;
      const fb: number = this.normalize(srcB, 2) * last;
      const r0: number = Math.floor(fr);
      const g0: number = Math.floor(fg);
      const b0: number = Math.floor(fb);
      const r1: number = r0 >= last ? last : r0 + 1;
      const g1: number = g0 >= last ? last : g0 + 1;
      const b1: number = b0 >= last ? last : b0 + 1;
      const dr: number = fr - r0;
      const dg: number = fg - g0;
      const db: number = fb - b0;

      const i000: number = ((b0 * size + g0) * size + r0) * 3;
      const i100: number = ((b0 * size + g0) * size + r1) * 3;
      const i010: number = ((b0 * size + g1) * size + r0) * 3;
      const i110: number = ((b0 * size + g1) * size + r1) * 3;
      const i001: number = ((b1 * size + g0) * size + r0) * 3;
      const i101: number = ((b1 * size + g0) * size + r1) * 3;
      const i011: number = ((b1 * size + g1) * size + r0) * 3;
      const i111: number = ((b1 * size + g1) * size + r1) * 3;

      const w000: number = (1 - dr) * (1 - dg) * (1 - db);
      const w100: number = dr * (1 - dg) * (1 - db);
      const w010: number = (1 - dr) * dg * (1 - db);
      const w110: number = dr * dg * (1 - db);
      const w001: number = (1 - dr) * (1 - dg) * db;
      const w101: number = dr * (1 - dg) * db;
      const w011: number = (1 - dr) * dg * db;
      const w111: number = dr * dg * db;

      const lutR: number = data[i000] * w000 + data[i100] * w100 + data[i010] * w010 + data[i110] * w110 +
        data[i001] * w001 + data[i101] * w101 + data[i011] * w011 + data[i111] * w111;
      const lutG: number = data[i000 + 1] * w000 + data[i100 + 1] * w100 + data[i010 + 1] * w010 +
        data[i110 + 1] * w110 + data[i001 + 1] * w001 + data[i101 + 1] * w101 + data[i011 + 1] * w011 +
        data[i111 + 1] * w111;
      const lutB: number = data[i000 + 2] * w000 + data[i100 + 2] * w100 + data[i010 + 2] * w010 +
        data[i110 + 2] * w110 + data[i001 + 2] * w001 + data[i101 + 2] * w101 + data[i011 + 2] * w011 +
        data[i111 + 2] * w111;

      pixels[offset] = Math.round(clamp01(srcR * (1 - blend) + clamp01(lutR) * blend) * 255);
      pixels[offset + 1] = Math.round(clamp01(srcG * (1 - blend) + clamp01(lutG) * blend) * 255);
      pixels[offset + 2] = Math.round(clamp01(srcB * (1 - blend) + clamp01(lutB) * blend) * 255);
      // alpha 保持原值
    }
  }
}

/** 与 Android CameraLutCatalog.LutStyle 对齐的通用风格参数（AI 常用预设）。 */
interface CameraStyle {
  contrast?: number;
  gamma?: number;
  saturation?: number;
  temperature?: number;
  tint?: number;
  lift?: number;
  fade?: number;
  shadowTint?: number[];
  highlightTint?: number[];
  blackAndWhite?: boolean;
}

/** 预设展示信息（UI 卡片使用），与 LutPresets 的索引一一对应。 */
export class LutPresetInfo {
  readonly id: string;
  readonly name: string;
  readonly subtitle: string;
  readonly colorTop: string;
  readonly colorBottom: string;

  constructor(id: string, name: string, subtitle: string, colorTop: string, colorBottom: string) {
    this.id = id;
    this.name = name;
    this.subtitle = subtitle;
    this.colorTop = colorTop;
    this.colorBottom = colorBottom;
  }
}

/**
 * 六个内置 LUT 预设。
 * 公式对齐说明：以下实现逐行移植自 Android `shared/lut/LutPresets.kt`，使用相同的
 * Rec.709 亮度、smoothstep、去饱和与青橙对比度参数，以及相同的 33³ 网格顺序；
 * 任意一端修改公式时，另一端必须同步，否则同一预设会出现可见色差。
 */
export class LutPresets {
  private static readonly PRESETS: Array<LutPresetInfo> = [
    new LutPresetInfo('identity', '原始', '无调色', '#9CA3AF', '#E5E7EB'),
    new LutPresetInfo('film', '胶片', '柔和暖调', '#F5C58B', '#7A4E2D'),
    new LutPresetInfo('teal-orange', '青橙', '电影感', '#0E7490', '#F97316'),
    new LutPresetInfo('bw', '黑白', '高反差', '#1F2937', '#E5E7EB'),
    new LutPresetInfo('sunset', '日落', '暖金高光', '#F59E0B', '#BE123C'),
    new LutPresetInfo('cool', '冷调', '清冷蓝调', '#38BDF8', '#1E3A8A'),
    // 与 Android 相机 CameraLutCatalog 对齐的 AI 常用预设。
    new LutPresetInfo('clear', '清透', '干净通透', '#BFDBFE', '#E0F2FE'),
    new LutPresetInfo('cream', '奶油', '低对比柔光', '#FDE68A', '#FEF3C7'),
    new LutPresetInfo('warm-food', '暖食', '暖色诱人', '#FDBA74', '#B45309'),
    new LutPresetInfo('forest', '森林', '绿色层次', '#4ADE80', '#14532D'),
    new LutPresetInfo('coast', '海岸', '青蓝水面', '#67E8F9', '#0E7490'),
    new LutPresetInfo('neon', '霓虹', '洋红青蓝', '#F472B6', '#22D3EE'),
    new LutPresetInfo('nightfall', '夜幕', '深蓝夜色', '#1E3A8A', '#0F172A'),
    // AI 智能风格（1.3.0）：LUT 由成片场景统计动态生成，这里只登记名称与色卡。
    new LutPresetInfo('ai-natural', 'AI 自然', '场景自适应', '#93C5FD', '#DBEAFE'),
    new LutPresetInfo('ai-portrait', 'AI 人像', '暖肤柔光', '#FBCFE8', '#FDE68A'),
    new LutPresetInfo('ai-landscape', 'AI 风光', '压高光提层次', '#34D399', '#0EA5E9'),
    new LutPresetInfo('ai-cinematic', 'AI 电影', '青橙分离', '#0E7490', '#F97316'),
    new LutPresetInfo('ai-film', 'AI 胶片', '低饱和暖调', '#D6BCFA', '#B45309'),
    new LutPresetInfo('ai-vivid', 'AI 鲜艳', '高饱和直出', '#F87171', '#FACC15'),
    new LutPresetInfo('ai-night', 'AI 夜景', '提暗部降噪', '#1E3A8A', '#312E81')
  ];

  /**
   * AI 常用预设的通用风格参数，逐项对齐 Android CameraLutCatalog 的 LutStyle。
   * 仅覆盖 AI 映射会用到的 id；其余预设继续使用下面的专用公式。
   */
  private static readonly CAMERA_STYLES: Map<string, CameraStyle> = new Map<string, CameraStyle>([
    ['clear', { contrast: 1.07, gamma: 0.98, saturation: 1.05, temperature: 0.05 }],
    ['cream', { contrast: 0.95, gamma: 1.0, saturation: 0.90, temperature: 0.18, fade: 0.12, lift: 0.05 }],
    ['warm-food', {
      contrast: 1.05, gamma: 1.0, saturation: 1.18, temperature: 0.32,
      highlightTint: [0.9, 0.55, 0.2]
    }],
    ['forest', {
      contrast: 1.10, gamma: 1.0, saturation: 1.12, temperature: 0.02, tint: 0.08,
      shadowTint: [0.05, 0.55, 0.2]
    }],
    ['coast', {
      contrast: 1.12, gamma: 1.0, saturation: 1.06, temperature: -0.15,
      shadowTint: [0.0, 0.35, 0.75], highlightTint: [0.5, 0.45, 0.2]
    }],
    ['neon', {
      contrast: 1.18, gamma: 1.0, saturation: 1.35, temperature: -0.10, tint: 0.12,
      shadowTint: [0.7, 0.0, 0.6], highlightTint: [0.0, 0.6, 0.9]
    }],
    ['nightfall', {
      contrast: 1.20, gamma: 0.92, saturation: 1.05, temperature: -0.22,
      shadowTint: [0.05, 0.15, 0.6]
    }]
  ]);

  private static readonly cache: Map<string, Lut3D> = new Map<string, Lut3D>();

  static list(): Array<LutPresetInfo> {
    return LutPresets.PRESETS.slice();
  }

  static count(): number {
    return LutPresets.PRESETS.length;
  }

  /** 按持久化的 LUT id 查找索引；不存在返回 -1，由调用方回退 identity。 */
  static indexOfId(id: string): number {
    if (id === undefined || id.length === 0) {
      return -1;
    }
    for (let i = 0; i < LutPresets.PRESETS.length; i++) {
      if (LutPresets.PRESETS[i].id === id) {
        return i;
      }
    }
    return -1;
  }

  static getInfo(index: number): LutPresetInfo {
    if (!Number.isInteger(index) || index < 0 || index >= LutPresets.PRESETS.length) {
      throw new LumacraftError(`LUT 预设索引越界：${index}`);
    }
    const info: LutPresetInfo = LutPresets.PRESETS[index];
    if (info === undefined) {
      throw new LumacraftError(`LUT 预设索引越界：${index}`);
    }
    return info;
  }

  static getLut(index: number): Lut3D {
    const info: LutPresetInfo = LutPresets.getInfo(index);
    const cached: Lut3D | undefined = LutPresets.cache.get(info.id);
    if (cached !== undefined) {
      return cached;
    }
    const lut: Lut3D = LutPresets.generate(info.id, PRESET_SIZE);
    LutPresets.cache.set(info.id, lut);
    return lut;
  }

  private static generate(id: string, size: number): Lut3D {
    const count: number = size * size * size;
    const data = new Float32Array(count * 3);
    const out: Array<number> = [0, 0, 0];
    let cursor: number = 0;
    for (let b = 0; b < size; b++) {
      const bv: number = b / (size - 1);
      for (let g = 0; g < size; g++) {
        const gv: number = g / (size - 1);
        for (let r = 0; r < size; r++) {
          const rv: number = r / (size - 1);
          LutPresets.evaluate(id, rv, gv, bv, out);
          data[cursor] = out[0];
          data[cursor + 1] = out[1];
          data[cursor + 2] = out[2];
          cursor += 3;
        }
      }
    }
    return new Lut3D(size, data);
  }

  private static evaluate(id: string, r: number, g: number, b: number, out: Array<number>): void {
    if (id === 'identity') {
      out[0] = r;
      out[1] = g;
      out[2] = b;
      return;
    }
    if (id === 'film') {
      LutPresets.evalFilm(r, g, b, out);
      return;
    }
    if (id === 'teal-orange') {
      LutPresets.evalTealOrange(r, g, b, out);
      return;
    }
    if (id === 'bw') {
      LutPresets.evalBw(r, g, b, out);
      return;
    }
    if (id === 'sunset') {
      LutPresets.evalSunset(r, g, b, out);
      return;
    }
    if (id === 'cool') {
      LutPresets.evalCool(r, g, b, out);
      return;
    }
    const style: CameraStyle | undefined = LutPresets.CAMERA_STYLES.get(id);
    if (style !== undefined) {
      LutPresets.evalStyle(style, r, g, b, out);
      return;
    }
    if (id.indexOf('ai-') === 0) {
      // AI 风格由 AiAdaptiveLut 在拍摄后按成片统计动态生成；
      // 这里返回 identity 仅作防御，正常路径不会读取它。
      out[0] = clamp01(r);
      out[1] = clamp01(g);
      out[2] = clamp01(b);
      return;
    }
    throw new LumacraftError(`未知 LUT 预设：${id}`);
  }

  private static styleNumber(value: number | undefined, fallback: number): number {
    return value === undefined ? fallback : value;
  }

  private static styleCurve(value: number, gamma: number, contrast: number): number {
    const g: number = Math.min(2, Math.max(0.5, gamma));
    const c: number = Math.min(2, Math.max(0.5, contrast));
    const v: number = Math.pow(clamp01(value), g);
    return (v - 0.5) * c + 0.5;
  }

  /**
   * 通用风格公式，逐行对齐 Android CameraLutCatalog.applyStyle：
   * 伽马/对比 → 饱和度 → 阴影/高光染色 → 色温/色调 → 褪色/提黑 → 黑白。
   */
  private static evalStyle(style: CameraStyle, sourceR: number, sourceG: number, sourceB: number,
    out: Array<number>): void {
    let r: number = clamp01(sourceR);
    let g: number = clamp01(sourceG);
    let b: number = clamp01(sourceB);
    const gamma: number = LutPresets.styleNumber(style.gamma, 1.0);
    const contrast: number = LutPresets.styleNumber(style.contrast, 1.0);
    r = LutPresets.styleCurve(r, gamma, contrast);
    g = LutPresets.styleCurve(g, gamma, contrast);
    b = LutPresets.styleCurve(b, gamma, contrast);

    const luma: number = luminance(r, g, b);
    const saturation: number = LutPresets.styleNumber(style.saturation, 1.0);
    r = luma + (r - luma) * saturation;
    g = luma + (g - luma) * saturation;
    b = luma + (b - luma) * saturation;

    const shadow: number = clamp01(1 - luma);
    const highlight: number = clamp01(luma);
    const shadowTint: number[] | undefined = style.shadowTint;
    if (shadowTint !== undefined) {
      r += shadowTint[0] * shadow * 0.12;
      g += shadowTint[1] * shadow * 0.12;
      b += shadowTint[2] * shadow * 0.12;
    }
    const highlightTint: number[] | undefined = style.highlightTint;
    if (highlightTint !== undefined) {
      r += highlightTint[0] * highlight * 0.12;
      g += highlightTint[1] * highlight * 0.12;
      b += highlightTint[2] * highlight * 0.12;
    }

    const temperature: number = LutPresets.styleNumber(style.temperature, 0);
    const tint: number = LutPresets.styleNumber(style.tint, 0);
    const warm: number = temperature * (0.06 + 0.10 * shadow);
    r += warm;
    b -= warm;
    g += tint * 0.06;
    r -= tint * 0.03;
    b -= tint * 0.03;

    const fade: number = Math.min(0.5, Math.max(0, LutPresets.styleNumber(style.fade, 0)));
    if (fade > 0) {
      r = r * (1 - fade) + 0.5 * fade;
      g = g * (1 - fade) + 0.5 * fade;
      b = b * (1 - fade) + 0.5 * fade;
    }
    const lift: number = Math.min(0.2, Math.max(0, LutPresets.styleNumber(style.lift, 0)));
    if (lift > 0) {
      r = lift + r * (1 - lift);
      g = lift + g * (1 - lift);
      b = lift + b * (1 - lift);
    }

    if (style.blackAndWhite === true) {
      const y: number = luminance(r, g, b);
      r = y;
      g = y;
      b = y;
    }

    out[0] = clamp01(r);
    out[1] = clamp01(g);
    out[2] = clamp01(b);
  }

  private static evalFilm(r: number, g: number, b: number, out: Array<number>): void {
    // 与 Android LutPresets.generateFilm 完全一致：轻微 S 曲线、提黑、约 8% 去饱和、暖高光。
    const luma: number = luminance(r, g, b);
    let rr: number = r * 0.6 + smoothCurve(r) * 0.4;
    let gg: number = g * 0.6 + smoothCurve(g) * 0.4;
    let bb: number = b * 0.6 + smoothCurve(b) * 0.4;
    rr = rr * 0.97 + 0.025 * (1 - rr);
    gg = gg * 0.97 + 0.025 * (1 - gg);
    bb = bb * 0.97 + 0.025 * (1 - bb);
    const desat: number = 0.08;
    rr += (luma - rr) * desat;
    gg += (luma - gg) * desat;
    bb += (luma - bb) * desat;
    out[0] = clamp01(rr + 0.020 * luma);
    out[1] = clamp01(gg + 0.008 * luma);
    out[2] = clamp01(bb - 0.018 * luma);
  }

  private static evalTealOrange(r: number, g: number, b: number, out: Array<number>): void {
    // 与 Android LutPresets.generateTealOrange 一致：电影青橙分离 + 对比度提升。
    const luma: number = luminance(r, g, b);
    const shadow: number = 1 - luma;
    const highlight: number = luma;
    let rr: number = r + 0.09 * highlight - 0.045 * shadow;
    let gg: number = g + 0.015 * highlight + 0.005 * shadow;
    let bb: number = b + 0.095 * shadow - 0.055 * highlight;
    rr = (rr - 0.5) * 1.12 + 0.5;
    gg = (gg - 0.5) * 1.10 + 0.5;
    bb = (bb - 0.5) * 1.12 + 0.5;
    out[0] = clamp01(rr);
    out[1] = clamp01(gg);
    out[2] = clamp01(bb);
  }

  private static evalBw(r: number, g: number, b: number, out: Array<number>): void {
    // 与 Android LutPresets.generateBlackWhite 一致：Rec.709 亮度 + 15% 对比度。
    const luma: number = luminance(r, g, b);
    const contrasted: number = clamp01((luma - 0.5) * 1.15 + 0.5);
    out[0] = contrasted;
    out[1] = contrasted;
    out[2] = contrasted;
  }

  private static evalSunset(r: number, g: number, b: number, out: Array<number>): void {
    // 与 Android LutPresets.generateSunset 一致：暖化、红/黄增强、蓝通道压低。
    const luma: number = luminance(r, g, b);
    const warmth: number = 0.035 * (1 - luma);
    out[0] = clamp01(r * 1.10 + 0.030 + warmth);
    out[1] = clamp01(g * 0.99 + 0.010);
    out[2] = clamp01(b * 0.84 - 0.005);
  }

  private static evalCool(r: number, g: number, b: number, out: Array<number>): void {
    // 与 Android LutPresets.generateCool 一致：整体偏青蓝，暗部保留更多蓝色。
    const luma: number = luminance(r, g, b);
    const shadow: number = 1 - luma;
    out[0] = clamp01(r * 0.93 - 0.010);
    out[1] = clamp01(g * 1.01 + 0.012);
    out[2] = clamp01(b * 1.08 + 0.035 * shadow + 0.010);
  }
}

/**
 * PixelMap 级别的 LUT 应用器。
 * - 逐行分块 + 让出事件循环，避免长任务卡死 UI；
 * - 支持取消（CancelToken），取消时抛出 ERR_CANCELLED；
 * - 通过像素预算限制内存（解码阶段就应降采样到 MAX_LUT_PIXELS 以内）。
 */
export class LutProcessor {
  static fitToPixelBudget(width: number, height: number, maxPixels: number): image.Size {
    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) {
      throw new LumacraftError('图片尺寸非法');
    }
    const pixels: number = width * height;
    if (pixels <= maxPixels) {
      const same: image.Size = { width: Math.floor(width), height: Math.floor(height) };
      return same;
    }
    const scale: number = Math.sqrt(maxPixels / pixels);
    const scaled: image.Size = {
      width: Math.max(1, Math.floor(width * scale)),
      height: Math.max(1, Math.floor(height * scale))
    };
    return scaled;
  }

  static async applyToPixelMap(pixelMap: image.PixelMap, lut: Lut3D, strength: number, token: CancelToken,
    onProgress?: (ratio: number) => void): Promise<void> {
    const info: image.ImageInfo = await pixelMap.getImageInfo();
    const width: number = info.size.width;
    const height: number = info.size.height;
    if (width <= 0 || height <= 0) {
      throw new LumacraftError('PixelMap 尺寸非法');
    }
    if (info.pixelFormat !== image.PixelMapFormat.RGBA_8888) {
      throw new LumacraftError('仅支持 RGBA_8888 像素格式的 LUT 处理');
    }
    const pixelCount: number = width * height;
    if (pixelCount > MAX_LUT_PIXELS) {
      throw new LumacraftError(`图片像素数 ${pixelCount} 超过 LUT 处理上限 ${MAX_LUT_PIXELS}`);
    }
    const buffer = new ArrayBuffer(pixelCount * 4);
    await pixelMap.readPixelsToBuffer(buffer);
    const pixels = new Uint8Array(buffer);
    const rowsPerChunk: number = Math.max(4, Math.floor(PIXELS_PER_CHUNK / width));

    for (let row = 0; row < height; row += rowsPerChunk) {
      if (token.isCancelled()) {
        throw new LumacraftError('已取消 LUT 处理', ERR_CANCELLED);
      }
      const endRow: number = Math.min(height, row + rowsPerChunk);
      lut.applyToRgba(pixels, strength, row * width, endRow * width);
      if (onProgress !== undefined) {
        onProgress(endRow / height);
      }
      await LutProcessor.yieldToUi();
    }
    if (token.isCancelled()) {
      throw new LumacraftError('已取消 LUT 处理', ERR_CANCELLED);
    }
    await pixelMap.writeBufferToPixels(buffer);
  }

  private static yieldToUi(): Promise<void> {
    return new Promise<void>((resolve) => {
      setTimeout(() => {
        resolve();
      }, 0);
    });
  }
}
