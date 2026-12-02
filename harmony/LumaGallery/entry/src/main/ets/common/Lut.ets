/**
 * 3D LUT 实现（ArkTS 移植，语义与 Android shared/lut/Lut3D 对齐）：
 * - 支持 .cube 的 LUT_3D_SIZE 17/32/33/64、DOMAIN_MIN/DOMAIN_MAX、注释；
 * - 数据按 .cube 约定排列：R 变化最快，其次 G，最后 B；
 * - 应用时使用三线性插值，strength 为原图与 LUT 结果的线性混合；
 * - 所有解析失败抛出带具体原因的 Error，由调用方转成用户提示。
 */

export interface LutPresetDescriptor {
  id: string;
  name: string;
  description: string;
  /** 基础分类；“热门/收藏”为虚拟视图，不写入此字段。 */
  category: string;
}

const ALLOWED_CUBE_SIZES: number[] = [17, 32, 33, 64];
const MAX_CUBE_TEXT_LENGTH: number = 16 * 1024 * 1024;
const MAX_CUBE_LINES: number = 400000;

function clamp01(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  if (value < 0) {
    return 0;
  }
  if (value > 1) {
    return 1;
  }
  return value;
}

/** 平滑 S 曲线，用于代码生成预设；输入输出均在 0..1。 */
function smoothCurve(value: number): number {
  const x = clamp01(value);
  return x * x * (3 - 2 * x);
}

export class Lut3D {
  readonly size: number;
  readonly data: Float32Array;
  private readonly domainMin: number[];
  private readonly domainMax: number[];

  constructor(size: number, data: Float32Array, domainMin?: number[], domainMax?: number[]) {
    if (!Number.isInteger(size) || ALLOWED_CUBE_SIZES.indexOf(size) < 0) {
      throw new Error(`LUT 尺寸非法：${size}（仅支持 17/32/33/64）`);
    }
    const expected = size * size * size * 3;
    if (data === undefined || data.length !== expected) {
      throw new Error(`LUT 数据长度不正确：期望 ${expected}，实际 ${data === undefined ? 0 : data.length}`);
    }
    for (let i = 0; i < data.length; i++) {
      if (!Number.isFinite(data[i])) {
        throw new Error(`LUT 数据包含非法数值（索引 ${i}）`);
      }
    }
    const mins: number[] = domainMin ?? [0, 0, 0];
    const maxs: number[] = domainMax ?? [1, 1, 1];
    if (mins.length !== 3 || maxs.length !== 3) {
      throw new Error('LUT 域范围必须包含 3 个分量');
    }
    this.domainMin = [0, 0, 0];
    this.domainMax = [1, 1, 1];
    for (let i = 0; i < 3; i++) {
      const lo = mins[i];
      const hi = maxs[i];
      if (!Number.isFinite(lo) || !Number.isFinite(hi) || hi <= lo) {
        throw new Error('LUT 域范围非法：DOMAIN_MAX 必须大于 DOMAIN_MIN');
      }
      this.domainMin[i] = lo;
      this.domainMax[i] = hi;
    }
    this.size = size;
    this.data = data;
  }

  /** 生成 identity LUT，主要用于测试与“原始”预设。 */
  static identity(size: number): Lut3D {
    if (!Number.isInteger(size) || ALLOWED_CUBE_SIZES.indexOf(size) < 0) {
      throw new Error(`LUT 尺寸非法：${size}（仅支持 17/32/33/64）`);
    }
    const grid = size - 1;
    const expected = size * size * size * 3;
    const data = new Float32Array(expected);
    let index = 0;
    for (let b = 0; b < size; b++) {
      for (let g = 0; g < size; g++) {
        for (let r = 0; r < size; r++) {
          data[index] = r / grid;
          data[index + 1] = g / grid;
          data[index + 2] = b / grid;
          index += 3;
        }
      }
    }
    return new Lut3D(size, data, [0, 0, 0], [1, 1, 1]);
  }

  /**
   * 解析 Adobe .cube 文本。
   * 与 Android/camera 端的解析器对齐：
   * - 指令大小写不敏感，支持 UTF-8 BOM、整行/行尾注释、TITLE；
   * - DOMAIN_MIN/MAX 支持 1 个分量广播或 3 个分量；
   * - 兼容 LUT_3D_INPUT_RANGE（广播到三个通道，与相机端一致）；
   * - 数据开始后不允许再出现指令；尺寸仅支持 17/32/33/64；
   * - 任一格式错误抛出带行号的 Error，由调用方转成用户提示。
   */
  static parseCube(text: string): Lut3D {
    if (!text || text.length === 0) {
      throw new Error('LUT 文件为空');
    }
    if (text.length > MAX_CUBE_TEXT_LENGTH) {
      throw new Error('LUT 文件过大（上限 16MB）');
    }
    let content = text;
    if (content.charCodeAt(0) === 0xfeff) {
      content = content.substring(1); // Windows 记事本常见 UTF-8 BOM
    }
    const lines = content.split(/\r?\n/);
    if (lines.length > MAX_CUBE_LINES) {
      throw new Error(`LUT 文件行数过多（上限 ${MAX_CUBE_LINES} 行）`);
    }

    let size = 0;
    let sizeSeen = false;
    let dataStarted = false;
    const domainMin: number[] = [0, 0, 0];
    const domainMax: number[] = [1, 1, 1];
    const values: number[] = [];

    for (let lineIndex = 0; lineIndex < lines.length; lineIndex++) {
      const lineNumber = lineIndex + 1;
      let line = lines[lineIndex].trim();
      const hashIndex = line.indexOf('#');
      if (hashIndex >= 0) {
        line = line.substring(0, hashIndex).trim();
      }
      if (line.length === 0) {
        continue;
      }
      const tokens = line.split(/\s+/);
      const keyword = tokens[0].toUpperCase();
      const isDirective = keyword === 'TITLE' || keyword === 'LUT_3D_SIZE' ||
        keyword === 'LUT_1D_SIZE' || keyword === 'DOMAIN_MIN' ||
        keyword === 'DOMAIN_MAX' || keyword === 'LUT_3D_INPUT_RANGE';
      if (isDirective) {
        if (dataStarted) {
          throw new Error(`第 ${lineNumber} 行：数据行开始后不允许再出现指令 ${keyword}`);
        }
        if (keyword === 'TITLE') {
          continue; // TITLE 允许包含空格，整行忽略
        }
        if (keyword === 'LUT_1D_SIZE') {
          throw new Error(`第 ${lineNumber} 行：仅支持 3D LUT，不支持 LUT_1D_SIZE`);
        }
        if (keyword === 'LUT_3D_SIZE') {
          if (sizeSeen) {
            throw new Error(`第 ${lineNumber} 行：LUT_3D_SIZE 重复声明`);
          }
          if (tokens.length !== 2) {
            throw new Error(`第 ${lineNumber} 行：LUT_3D_SIZE 需要且只需要 1 个参数`);
          }
          const parsed = Number(tokens[1]);
          if (!Number.isInteger(parsed) || ALLOWED_CUBE_SIZES.indexOf(parsed) < 0) {
            throw new Error(`第 ${lineNumber} 行：LUT_3D_SIZE 仅支持 17/32/33/64，实际为 ${tokens[1]}`);
          }
          size = parsed;
          sizeSeen = true;
          continue;
        }
        if (keyword === 'DOMAIN_MIN') {
          const triple = Lut3D.parseDomain(tokens, lineNumber, 'DOMAIN_MIN');
          domainMin[0] = triple[0];
          domainMin[1] = triple[1];
          domainMin[2] = triple[2];
          continue;
        }
        if (keyword === 'DOMAIN_MAX') {
          const triple = Lut3D.parseDomain(tokens, lineNumber, 'DOMAIN_MAX');
          domainMax[0] = triple[0];
          domainMax[1] = triple[1];
          domainMax[2] = triple[2];
          continue;
        }
        // LUT_3D_INPUT_RANGE min max → 广播到 RGB
        if (tokens.length !== 3) {
          throw new Error(`第 ${lineNumber} 行：LUT_3D_INPUT_RANGE 需要 2 个数值`);
        }
        const rangeMin = Number(tokens[1]);
        const rangeMax = Number(tokens[2]);
        if (!Number.isFinite(rangeMin) || !Number.isFinite(rangeMax)) {
          throw new Error(`第 ${lineNumber} 行：LUT_3D_INPUT_RANGE 包含非法数值`);
        }
        domainMin[0] = rangeMin;
        domainMin[1] = rangeMin;
        domainMin[2] = rangeMin;
        domainMax[0] = rangeMax;
        domainMax[1] = rangeMax;
        domainMax[2] = rangeMax;
        continue;
      }

      // 数据行
      if (!sizeSeen) {
        throw new Error(`第 ${lineNumber} 行：LUT_3D_SIZE 必须出现在数据行之前`);
      }
      if (tokens.length !== 3) {
        throw new Error(`第 ${lineNumber} 行：LUT 数据必须为 3 个数值，实际 ${tokens.length} 个`);
      }
      const expectedCount = size * size * size * 3;
      if (values.length >= expectedCount) {
        throw new Error(`第 ${lineNumber} 行：数据行数超过 ${size}³，文件可能损坏`);
      }
      dataStarted = true;
      for (let p = 0; p < 3; p++) {
        const value = Number(tokens[p]);
        if (!Number.isFinite(value)) {
          throw new Error(`第 ${lineNumber} 行：存在非法数值 "${tokens[p]}"`);
        }
        // 与 Android/camera 一致：只校验有限数，LUT 值允许 HDR 范围，应用时再钳制
        values.push(value);
      }
    }

    if (!sizeSeen) {
      throw new Error('LUT 文件缺少 LUT_3D_SIZE 声明');
    }
    const expected = size * size * size * 3;
    if (values.length !== expected) {
      throw new Error(`LUT 数据条目数量不正确：期望 ${size}³×3 = ${expected}，实际 ${values.length}`);
    }
    const data = new Float32Array(values);
    return new Lut3D(size, data, domainMin, domainMax);
  }

  /** DOMAIN 支持 1 个分量（广播到 RGB）或 3 个分量，与 Android 对齐。 */
  private static parseDomain(tokens: string[], lineNumber: number, name: string): number[] {
    const count = tokens.length - 1;
    if (count === 1) {
      const value = Number(tokens[1]);
      if (!Number.isFinite(value)) {
        throw new Error(`第 ${lineNumber} 行：${name} 存在非法数值 "${tokens[1]}"`);
      }
      return [value, value, value];
    }
    if (count !== 3) {
      throw new Error(`第 ${lineNumber} 行：${name} 需要 1 个或 3 个数值`);
    }
    const result: number[] = [0, 0, 0];
    for (let i = 0; i < 3; i++) {
      const value = Number(tokens[i + 1]);
      if (!Number.isFinite(value)) {
        throw new Error(`第 ${lineNumber} 行：${name} 存在非法数值 "${tokens[i + 1]}"`);
      }
      result[i] = value;
    }
    return result;
  }

  /** 对整个 RGBA8888 缓冲区应用 LUT（原地修改，alpha 不变）。 */
  applyToRgba(buffer: ArrayBuffer, width: number, height: number, strength: number): void {
    const bytes = new Uint8Array(buffer);
    this.applyToRgbaRows(bytes, width, height, strength, 0, height);
  }

  /**
   * 按行范围应用 LUT。
   * 为什么保留行范围：编辑器把大图拆成小批次并 await 让出主线程，
   * 既保持 UI 响应，也能在批次之间响应取消。
   */
  applyToRgbaRows(bytes: Uint8Array, width: number, height: number, strength: number,
    startRow: number, endRow: number): void {
    if (!Number.isInteger(width) || !Number.isInteger(height) || width <= 0 || height <= 0) {
      throw new Error('图像尺寸非法');
    }
    const expectedBytes = width * height * 4;
    if (bytes.length < expectedBytes) {
      throw new Error('像素缓冲区大小与图像尺寸不匹配');
    }
    if (!Number.isFinite(strength)) {
      // 与 Android/camera 一致：非法强度按 0 处理，宁可不变色也不写入随机像素
      return;
    }
    const blend = clamp01(strength);
    if (blend <= 0.000001) {
      return;
    }

    const start = Math.max(0, Math.floor(startRow));
    const end = Math.min(height, Math.floor(endRow));
    if (start >= end) {
      return;
    }

    const n = this.size;
    const grid = n - 1;
    const data = this.data;
    const minR = this.domainMin[0];
    const minG = this.domainMin[1];
    const minB = this.domainMin[2];
    const rangeR = this.domainMax[0] - minR;
    const rangeG = this.domainMax[1] - minG;
    const rangeB = this.domainMax[2] - minB;
    const rowStride = n * 3;
    const planeStride = n * n * 3;

    for (let y = start; y < end; y++) {
      let offset = y * width * 4;
      for (let x = 0; x < width; x++) {
        const origR = bytes[offset];
        const origG = bytes[offset + 1];
        const origB = bytes[offset + 2];

        // 映射到 LUT 网格坐标
        let nr = (origR / 255 - minR) / rangeR;
        let ng = (origG / 255 - minG) / rangeG;
        let nb = (origB / 255 - minB) / rangeB;
        nr = nr < 0 ? 0 : (nr > 1 ? 1 : nr);
        ng = ng < 0 ? 0 : (ng > 1 ? 1 : ng);
        nb = nb < 0 ? 0 : (nb > 1 ? 1 : nb);

        const fr = nr * grid;
        const fg = ng * grid;
        const fb = nb * grid;
        let ir = Math.floor(fr);
        let ig = Math.floor(fg);
        let ib = Math.floor(fb);
        let dr = fr - ir;
        let dg = fg - ig;
        let db = fb - ib;
        if (ir >= grid) {
          ir = grid - 1;
          dr = 1;
        }
        if (ig >= grid) {
          ig = grid - 1;
          dg = 1;
        }
        if (ib >= grid) {
          ib = grid - 1;
          db = 1;
        }

        const i000 = ((ib * n + ig) * n + ir) * 3;
        const i100 = i000 + 3;
        const i010 = i000 + rowStride;
        const i110 = i010 + 3;
        const i001 = i000 + planeStride;
        const i101 = i001 + 3;
        const i011 = i001 + rowStride;
        const i111 = i011 + 3;

        const w000 = (1 - dr) * (1 - dg) * (1 - db);
        const w100 = dr * (1 - dg) * (1 - db);
        const w010 = (1 - dr) * dg * (1 - db);
        const w110 = dr * dg * (1 - db);
        const w001 = (1 - dr) * (1 - dg) * db;
        const w101 = dr * (1 - dg) * db;
        const w011 = (1 - dr) * dg * db;
        const w111 = dr * dg * db;

        const lutR = data[i000] * w000 + data[i100] * w100 + data[i010] * w010 + data[i110] * w110 +
          data[i001] * w001 + data[i101] * w101 + data[i011] * w011 + data[i111] * w111;
        const lutG = data[i000 + 1] * w000 + data[i100 + 1] * w100 + data[i010 + 1] * w010 +
          data[i110 + 1] * w110 + data[i001 + 1] * w001 + data[i101 + 1] * w101 +
          data[i011 + 1] * w011 + data[i111 + 1] * w111;
        const lutB = data[i000 + 2] * w000 + data[i100 + 2] * w100 + data[i010 + 2] * w010 +
          data[i110 + 2] * w110 + data[i001 + 2] * w001 + data[i101 + 2] * w101 +
          data[i011 + 2] * w011 + data[i111 + 2] * w111;

        const outR = origR * (1 - blend) + lutR * 255 * blend;
        const outG = origG * (1 - blend) + lutG * 255 * blend;
        const outB = origB * (1 - blend) + lutB * 255 * blend;

        bytes[offset] = outR <= 0 ? 0 : (outR >= 255 ? 255 : Math.round(outR));
        bytes[offset + 1] = outG <= 0 ? 0 : (outG >= 255 ? 255 : Math.round(outG));
        bytes[offset + 2] = outB <= 0 ? 0 : (outB >= 255 ? 255 : Math.round(outB));
        offset += 4;
      }
    }
  }
}

/**
 * 内置预设：全部由代码生成，不依赖二进制资源。
 * 与 Android shared/lut/LutPresets.kt 及 LumaCamera common/Lut.ets 使用完全相同的
 * id、显示名、33³ 尺寸与逐像素公式；强度混合语义一致（s=0 原图，s=1 全量 LUT）。
 */
export class LutPresets {
  static readonly SIZE: number = 33;

  /**
   * 标准目录 30 项 = 原始（identity）+ 29 款原创风格，与
   * `docs/mobile-ui-layout-spec.md` 13.1 `LumaFilterCatalog v1` 及 Android
   * `EditorLuts` 的 ID/名称/分类一致。分类为虚拟视图，热门/收藏不复制条目。
   * 旧版 Harmony ID 通过 `MIGRATION_ALIASES` 解析到 canonical，不静默失效。
   */
  private static readonly LIST: LutPresetDescriptor[] = [
    { id: 'identity', name: '原始', description: '无调色', category: '热门' },
    { id: 'film', name: '胶片', description: '柔和暖调', category: '胶片' },
    { id: 'teal-orange', name: '青橙', description: '电影感', category: '电影' },
    { id: 'sunset', name: '日落', description: '暖金高光', category: '风光' },
    { id: 'cool', name: '冷调', description: '清冷蓝调', category: '胶片' },
    { id: 'portrait-soft', name: '柔光人像', description: '柔化高光、轻暖肤色', category: '人像' },
    { id: 'cream-skin', name: '奶油肌', description: '低对比、奶油质感', category: '人像' },
    { id: 'clear-skin', name: '通透人像', description: '提亮肤色、清透高光', category: '人像' },
    { id: 'peach', name: '蜜桃', description: '蜜桃暖肤', category: '人像' },
    { id: 'verdant', name: '山野青翠', description: '绿色增强、冷阴影', category: '风光' },
    { id: 'alpine-blue', name: '高原蓝', description: '蓝天与青水增强', category: '风光' },
    { id: 'golden-land', name: '暖阳大地', description: '暖沙色、去绿', category: '风光' },
    { id: 'vivid-land', name: '风光鲜明', description: '高饱和与通透对比', category: '风光' },
    { id: 'faded-film', name: '褪色胶片', description: '抬黑、低对比', category: '胶片' },
    { id: 'warm-negative', name: '暖调负片', description: '金色高光、暖阴影', category: '胶片' },
    { id: 'cool-negative', name: '冷调负片', description: '冷调高反差', category: '胶片' },
    { id: 'neon-night', name: '霓虹夜色', description: '洋红青蓝分离', category: '夜景' },
    { id: 'blue-night', name: '蓝调夜景', description: '冷蓝暗部、保留灯光', category: '夜景' },
    { id: 'city-glow', name: '城市灯火', description: '橙灯与青影', category: '夜景' },
    { id: 'warm-food', name: '暖食', description: '暖色、提升食欲', category: '美食' },
    { id: 'fresh-food', name: '清新鲜食', description: '冷绿、干净明亮', category: '美食' },
    { id: 'bw', name: '黑白', description: '高反差', category: '黑白' },
    { id: 'silver-contrast', name: '银盐高反差', description: '高反差硬朗', category: '黑白' },
    { id: 'soft-mono', name: '灰调柔黑', description: '柔和银盐灰阶', category: '黑白' },
    { id: 'cinema-noir', name: '暗夜电影', description: '冷调高反差', category: '电影' },
    { id: 'cinema-warm', name: '暖影电影', description: '琥珀高光、青暗部', category: '电影' },
    { id: 'cyber-purple', name: '赛博紫', description: '洋红青蓝高饱和', category: '潮流' },
    { id: 'mint-fresh', name: '薄荷', description: '低饱和清新绿', category: '潮流' },
    { id: 'milk-coffee', name: '奶咖', description: '奶咖暖调', category: '潮流' },
    { id: 'urban-grey', name: '城市灰', description: '克制的城市灰调', category: '潮流' }
  ];

  /**
   * 旧 ID → canonical ID。仅用于读取旧配方/旧收藏，不作为新 UI 显示。
   * 同时包含规范 13.1 要求的兼容别名与 Harmony 早期版本的内部 ID。
   */
  private static readonly MIGRATION_ALIASES: Map<string, string> = new Map<string, string>([
    ['film-gold', 'film'],
    ['film-teal', 'cool-negative'],
    ['mono', 'bw'],
    ['blues', 'cool'],
    ['clear', 'clear-skin'],
    ['cream', 'cream-skin'],
    ['nightfall', 'blue-night'],
    ['neon', 'neon-night'],
    ['cyber', 'cyber-purple'],
    // Harmony 早期 ID
    ['portrait-warm', 'peach'],
    ['portrait-cream', 'cream-skin'],
    ['portrait-rose', 'clear-skin'],
    ['landscape-vivid', 'vivid-land'],
    ['landscape-forest', 'verdant'],
    ['landscape-blue', 'alpine-blue'],
    ['landscape-desert', 'golden-land'],
    ['film-classic', 'cool-negative'],
    ['film-fade', 'faded-film'],
    ['night-blue', 'blue-night'],
    ['night-neon', 'neon-night'],
    ['night-city', 'city-glow'],
    ['food-warm', 'warm-food'],
    ['food-vivid', 'fresh-food'],
    ['food-fresh', 'fresh-food'],
    ['bw-high', 'silver-contrast'],
    ['bw-silver', 'soft-mono'],
    ['cinematic-green', 'cinema-warm'],
    ['cinematic-noir', 'cinema-noir'],
    ['cinematic-amber', 'cinema-warm'],
    ['cyberpunk', 'cyber-purple'],
    ['pastel', 'mint-fresh']
  ]);

  /**
   * canonical ID → 已实现公式的旧 ID。ID/名称/分类已与 `LumaFilterCatalog v1` 对齐；
   * 公式仍是 Harmony 既有的原创近似实现（例如 cool-negative 复用冷调负片意向公式），
   * 并非与 Android 逐像素一致。TODO：后续把 Android `EditorLuts` 的公式逐项移植，
   * 在保持 canonical ID 不变的前提下消除跨端色差。
   */
  private static readonly FORMULA_BY_CANONICAL: Map<string, string> = new Map<string, string>([
    ['cream-skin', 'portrait-cream'],
    ['clear-skin', 'portrait-rose'],
    ['peach', 'portrait-warm'],
    ['verdant', 'landscape-forest'],
    ['alpine-blue', 'landscape-blue'],
    ['golden-land', 'landscape-desert'],
    ['vivid-land', 'landscape-vivid'],
    ['faded-film', 'film-fade'],
    ['warm-negative', 'film-gold'],
    ['cool-negative', 'film-classic'],
    ['neon-night', 'night-neon'],
    ['blue-night', 'night-blue'],
    ['city-glow', 'night-city'],
    ['warm-food', 'food-warm'],
    ['fresh-food', 'food-fresh'],
    ['silver-contrast', 'bw-high'],
    ['soft-mono', 'bw-silver'],
    ['cinema-noir', 'cinematic-noir'],
    ['cinema-warm', 'cinematic-amber'],
    ['cyber-purple', 'cyberpunk'],
    ['mint-fresh', 'pastel'],
    ['milk-coffee', 'film-gold'],
    ['urban-grey', 'bw-silver']
  ]);

  /** 热门为虚拟视图：原始固定第一，其余按常用度排列（canonical ID）。 */
  private static readonly HOT_IDS: string[] = [
    'film', 'teal-orange', 'portrait-soft', 'vivid-land', 'sunset',
    'neon-night', 'warm-food', 'bw', 'cinema-noir', 'cyber-purple'
  ];

  static readonly CATEGORIES: string[] = [
    '热门', '人像', '风光', '胶片', '夜景', '美食', '黑白', '电影', '潮流', '收藏'
  ];

  private static readonly cache: Map<string, Lut3D> = new Map<string, Lut3D>();

  static descriptors(): LutPresetDescriptor[] {
    return LutPresets.LIST;
  }

  /** 不包含“原始”的风格数量（29）。 */
  static styleCount(): number {
    return LutPresets.LIST.length - 1;
  }

  static categories(): string[] {
    return LutPresets.CATEGORIES;
  }

  /**
   * 将旧 ID/别名解析为 canonical ID；未知 ID 原样返回，由调用方判定是否可用。
   * 持久化/配方只写 canonical ID，读取时兼容旧值。
   */
  static canonicalId(id: string): string {
    if (id === undefined || id === null || id.length === 0) {
      return '';
    }
    if (LutPresets.hasCanonicalId(id)) {
      return id;
    }
    const alias: string | undefined = LutPresets.MIGRATION_ALIASES.get(id);
    return alias !== undefined ? alias : id;
  }

  private static hasCanonicalId(id: string): boolean {
    for (let i = 0; i < LutPresets.LIST.length; i++) {
      if (LutPresets.LIST[i].id === id) {
        return true;
      }
    }
    return false;
  }

  /**
   * 按分类返回预设；热门/收藏为虚拟视图。
   * favorites 仅用于“收藏”分类，避免把收藏状态写进只读目录。
   */
  static descriptorsFor(category: string, favorites: string[]): LutPresetDescriptor[] {
    const result: LutPresetDescriptor[] = [];
    if (category === '收藏') {
      for (let i = 0; i < LutPresets.LIST.length; i++) {
        const item = LutPresets.LIST[i];
        let favorite = false;
        for (let f = 0; f < favorites.length; f++) {
          if (LutPresets.canonicalId(favorites[f]) === item.id) {
            favorite = true;
            break;
          }
        }
        if (favorite) {
          result.push(item);
        }
      }
      return result;
    }
    if (category === '热门') {
      const identity = LutPresets.findById('identity');
      if (identity !== undefined) {
        result.push(identity);
      }
      for (let i = 0; i < LutPresets.HOT_IDS.length; i++) {
        const item = LutPresets.findById(LutPresets.HOT_IDS[i]);
        if (item !== undefined) {
          result.push(item);
        }
      }
      return result;
    }
    for (let i = 0; i < LutPresets.LIST.length; i++) {
      const item = LutPresets.LIST[i];
      if (item.id !== 'identity' && item.category === category) {
        result.push(item);
      }
    }
    return result;
  }

  /** canonical ID 对应的公式实现 ID；未映射时使用自身。 */
  private static formulaIdOf(canonical: string): string {
    const formula: string | undefined = LutPresets.FORMULA_BY_CANONICAL.get(canonical);
    return formula !== undefined ? formula : canonical;
  }

  static findById(id: string): LutPresetDescriptor | undefined {
    const canonical: string = LutPresets.canonicalId(id);
    for (let i = 0; i < LutPresets.LIST.length; i++) {
      if (LutPresets.LIST[i].id === canonical) {
        return LutPresets.LIST[i];
      }
    }
    return undefined;
  }

  static descriptionOf(id: string): string {
    const item = LutPresets.findById(id);
    return item !== undefined ? item.description : '';
  }

  static isKnown(id: string): boolean {
    return LutPresets.findById(id) !== undefined;
  }

  /** 懒加载生成预设并缓存；33³ 单次生成约 3.6 万个采样点。旧 ID 复用 canonical 缓存。 */
  static get(id: string): Lut3D {
    const canonical: string = LutPresets.canonicalId(id);
    if (!LutPresets.hasCanonicalId(canonical)) {
      throw new Error(`未知的 LUT 预设：${id}`);
    }
    const cached = LutPresets.cache.get(canonical);
    if (cached !== undefined) {
      return cached;
    }
    const lut = LutPresets.build(canonical);
    LutPresets.cache.set(canonical, lut);
    return lut;
  }

  static nameOf(id: string): string {
    const item = LutPresets.findById(id);
    return item !== undefined ? item.name : id;
  }

  private static build(id: string): Lut3D {
    const size = LutPresets.SIZE;
    const grid = size - 1;
    const data = new Float32Array(size * size * size * 3);
    const out: number[] = [0, 0, 0];
    let index = 0;
    for (let b = 0; b < size; b++) {
      const nb = b / grid;
      for (let g = 0; g < size; g++) {
        const ng = g / grid;
        for (let r = 0; r < size; r++) {
          const nr = r / grid;
          const formulaId: string = LutPresets.formulaIdOf(id);
          LutPresets.transform(formulaId, nr, ng, nb, out);
          data[index] = out[0];
          data[index + 1] = out[1];
          data[index + 2] = out[2];
          index += 3;
        }
      }
    }
    return new Lut3D(size, data, [0, 0, 0], [1, 1, 1]);
  }

  /**
   * 预设公式：Rec.709 亮度、smoothstep、提黑、去饱和等基础操作组合。
   * 前 5 款（film/teal-orange/bw/sunset/cool）与 Android LutPresets.kt、
   * LumaCamera Lut.ets 保持同名同公式；其余 24 款为相册侧扩展的原创意向风格。
   */
  private static transform(id: string, r: number, g: number, b: number, out: number[]): void {
    const luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
    const shadow = 1 - luma;
    const highlight = luma;

    if (id === 'film') {
      let rr = r * 0.6 + smoothCurve(r) * 0.4;
      let gg = g * 0.6 + smoothCurve(g) * 0.4;
      let bb = b * 0.6 + smoothCurve(b) * 0.4;
      // 提黑：模拟胶片低对比暗部，但不把纯黑抬成灰
      rr = rr * 0.97 + 0.025 * (1 - rr);
      gg = gg * 0.97 + 0.025 * (1 - gg);
      bb = bb * 0.97 + 0.025 * (1 - bb);
      // 约 8% 去饱和 + 暖高光
      const desat = 0.08;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      out[0] = clamp01(rr + 0.020 * luma);
      out[1] = clamp01(gg + 0.008 * luma);
      out[2] = clamp01(bb - 0.018 * luma);
      return;
    }

    if (id === 'teal-orange') {
      let rr = r + 0.09 * highlight - 0.045 * shadow;
      let gg = g + 0.015 * highlight + 0.005 * shadow;
      let bb = b + 0.095 * shadow - 0.055 * highlight;
      // 对比度围绕 0.5 提升 12%（绿通道 10%）
      rr = (rr - 0.5) * 1.12 + 0.5;
      gg = (gg - 0.5) * 1.10 + 0.5;
      bb = (bb - 0.5) * 1.12 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'bw') {
      const contrasted = (luma - 0.5) * 1.15 + 0.5;
      const mono = clamp01(contrasted);
      out[0] = mono;
      out[1] = mono;
      out[2] = mono;
      return;
    }

    if (id === 'sunset') {
      const warmth = 0.035 * (1 - luma);
      out[0] = clamp01(r * 1.10 + 0.030 + warmth);
      out[1] = clamp01(g * 0.99 + 0.010);
      out[2] = clamp01(b * 0.84 - 0.005);
      return;
    }

    if (id === 'cool') {
      out[0] = clamp01(r * 0.93 - 0.010);
      out[1] = clamp01(g * 1.01 + 0.012);
      out[2] = clamp01(b * 1.08 + 0.035 * shadow + 0.010);
      return;
    }

    if (id === 'portrait-soft') {
      let rr = r * 0.90 + smoothCurve(r) * 0.10;
      let gg = g * 0.92 + smoothCurve(g) * 0.08;
      let bb = b * 0.94 + smoothCurve(b) * 0.06;
      const desat = 0.06;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      const lift = 0.018 * shadow;
      out[0] = clamp01(rr + 0.012 * shadow + lift);
      out[1] = clamp01(gg + 0.006 * shadow + lift);
      out[2] = clamp01(bb - 0.008 * shadow + lift);
      return;
    }

    if (id === 'portrait-warm') {
      let rr = r * 1.04 + 0.020;
      let gg = g * 1.00 + 0.010;
      let bb = b * 0.90;
      rr += (luma - rr) * 0.05;
      gg += (luma - gg) * 0.05;
      bb += (luma - bb) * 0.05;
      out[0] = clamp01(rr + 0.012 * shadow);
      out[1] = clamp01(gg + 0.006 * shadow);
      out[2] = clamp01(bb - 0.010 * shadow);
      return;
    }

    if (id === 'portrait-cream') {
      let rr = r * 0.88 + 0.050;
      let gg = g * 0.89 + 0.045;
      let bb = b * 0.90 + 0.040;
      const desat = 0.12;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      rr = (rr - 0.5) * 0.90 + 0.5;
      gg = (gg - 0.5) * 0.90 + 0.5;
      bb = (bb - 0.5) * 0.90 + 0.5;
      out[0] = clamp01(rr + 0.010 * highlight);
      out[1] = clamp01(gg + 0.006 * highlight);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'portrait-rose') {
      let rr = r * 1.05 + 0.015;
      let gg = g * 0.94;
      let bb = b * 1.01 + 0.008;
      rr += (luma - rr) * 0.08;
      gg += (luma - gg) * 0.08;
      bb += (luma - bb) * 0.08;
      out[0] = clamp01(rr + 0.010 * shadow);
      out[1] = clamp01(gg - 0.006 * shadow);
      out[2] = clamp01(bb + 0.008 * shadow);
      return;
    }

    if (id === 'landscape-vivid') {
      let rr = r * 1.08;
      let gg = g * 1.10;
      let bb = b * 1.08;
      const sat = 1.25;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.10 + 0.5;
      gg = (gg - 0.5) * 1.10 + 0.5;
      bb = (bb - 0.5) * 1.10 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb + 0.010 * shadow);
      return;
    }

    if (id === 'landscape-forest') {
      let rr = r * 0.98;
      let gg = g * 1.12 + 0.010;
      let bb = b * 0.96;
      const sat = 1.12;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.06 + 0.5;
      gg = (gg - 0.5) * 1.06 + 0.5;
      bb = (bb - 0.5) * 1.06 + 0.5;
      out[0] = clamp01(rr - 0.008 * shadow);
      out[1] = clamp01(gg + 0.010 * shadow);
      out[2] = clamp01(bb + 0.014 * shadow);
      return;
    }

    if (id === 'landscape-blue') {
      let rr = r * 0.96;
      let gg = g * 1.02;
      let bb = b * 1.14 + 0.020;
      const sat = 1.15;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.08 + 0.5;
      gg = (gg - 0.5) * 1.08 + 0.5;
      bb = (bb - 0.5) * 1.08 + 0.5;
      out[0] = clamp01(rr - 0.010 * shadow);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb + 0.012 * shadow);
      return;
    }

    if (id === 'landscape-desert') {
      let rr = r * 1.08 + 0.020;
      let gg = g * 1.00;
      let bb = b * 0.86;
      const desat = 0.08;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      rr = (rr - 0.5) * 1.05 + 0.5;
      gg = (gg - 0.5) * 1.05 + 0.5;
      bb = (bb - 0.5) * 1.05 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg + 0.006 * highlight);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'film-classic') {
      let rr = r * 0.62 + smoothCurve(r) * 0.38;
      let gg = g * 0.62 + smoothCurve(g) * 0.38;
      let bb = b * 0.62 + smoothCurve(b) * 0.38;
      rr = rr * 0.98 + 0.015;
      gg = gg * 0.98 + 0.012;
      bb = bb * 0.98 + 0.010;
      const desat = 0.10;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      rr = (rr - 0.5) * 1.05 + 0.5;
      gg = (gg - 0.5) * 1.05 + 0.5;
      bb = (bb - 0.5) * 1.05 + 0.5;
      out[0] = clamp01(rr + 0.018 * highlight);
      out[1] = clamp01(gg + 0.008 * highlight);
      out[2] = clamp01(bb - 0.014 * highlight);
      return;
    }

    if (id === 'film-fade') {
      let rr = r * 0.85 + 0.060;
      let gg = g * 0.85 + 0.050;
      let bb = b * 0.85 + 0.055;
      const desat = 0.18;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      rr = (rr - 0.5) * 0.92 + 0.5;
      gg = (gg - 0.5) * 0.92 + 0.5;
      bb = (bb - 0.5) * 0.92 + 0.5;
      out[0] = clamp01(rr + 0.012 * highlight);
      out[1] = clamp01(gg + 0.008 * highlight);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'film-gold') {
      let rr = r * 1.06 + 0.020;
      let gg = g * 1.02 + 0.015;
      let bb = b * 0.90;
      const sat = 1.05;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.05 + 0.5;
      gg = (gg - 0.5) * 1.05 + 0.5;
      bb = (bb - 0.5) * 1.05 + 0.5;
      out[0] = clamp01(rr + 0.020 * highlight);
      out[1] = clamp01(gg + 0.012 * highlight);
      out[2] = clamp01(bb - 0.015 * highlight);
      return;
    }

    if (id === 'night-blue') {
      let rr = r * 0.90;
      let gg = g * 0.97 + 0.010;
      let bb = b * 1.08 + 0.030 * shadow;
      rr = (rr - 0.5) * 1.12 + 0.5;
      gg = (gg - 0.5) * 1.12 + 0.5;
      bb = (bb - 0.5) * 1.12 + 0.5;
      out[0] = clamp01(rr - 0.010 * shadow);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb + 0.020 * shadow);
      return;
    }

    if (id === 'night-neon') {
      let rr = r + 0.050 * highlight - 0.020 * shadow;
      let gg = g + 0.020 * shadow;
      let bb = b + 0.080 * shadow + 0.030 * highlight;
      const sat = 1.20;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.12 + 0.5;
      gg = (gg - 0.5) * 1.12 + 0.5;
      bb = (bb - 0.5) * 1.12 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg - 0.010 * shadow);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'night-city') {
      let rr = r + 0.060 * highlight - 0.030 * shadow;
      let gg = g + 0.005;
      let bb = b + 0.070 * shadow - 0.020 * highlight;
      rr = (rr - 0.5) * 1.10 + 0.5;
      gg = (gg - 0.5) * 1.10 + 0.5;
      bb = (bb - 0.5) * 1.10 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'food-warm') {
      let rr = r * 1.08 + 0.020;
      let gg = g * 1.02 + 0.010;
      let bb = b * 0.90;
      const sat = 1.15;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.06 + 0.5;
      gg = (gg - 0.5) * 1.06 + 0.5;
      bb = (bb - 0.5) * 1.06 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'food-vivid') {
      let rr = r * 1.10;
      let gg = g * 1.06;
      let bb = b * 0.94;
      const sat = 1.30;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.08 + 0.5;
      gg = (gg - 0.5) * 1.08 + 0.5;
      bb = (bb - 0.5) * 1.08 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'food-fresh') {
      let rr = r * 0.98;
      let gg = g * 1.06 + 0.010;
      let bb = b * 1.02 + 0.010;
      const sat = 1.18;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.03 + 0.5;
      gg = (gg - 0.5) * 1.03 + 0.5;
      bb = (bb - 0.5) * 1.03 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg + 0.008 * highlight);
      out[2] = clamp01(bb + 0.006 * highlight);
      return;
    }

    if (id === 'bw-high') {
      const mono = clamp01((luma - 0.5) * 1.35 + 0.5);
      out[0] = mono;
      out[1] = mono;
      out[2] = mono;
      return;
    }

    if (id === 'bw-silver') {
      let mono = (luma - 0.5) * 1.05 + 0.5;
      mono = mono * 0.92 + 0.030;
      const safe = clamp01(mono);
      out[0] = safe;
      out[1] = safe;
      out[2] = safe;
      return;
    }

    if (id === 'cinematic-green') {
      let rr = r + 0.020 * highlight - 0.010 * shadow;
      let gg = g + 0.035 * shadow + 0.010 * highlight;
      let bb = b + 0.020 * shadow - 0.010 * highlight;
      const sat = 0.95;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.10 + 0.5;
      gg = (gg - 0.5) * 1.10 + 0.5;
      bb = (bb - 0.5) * 1.10 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'cinematic-noir') {
      let rr = r * 0.90 + 0.020 * highlight;
      let gg = g * 0.95 + 0.010 * highlight;
      let bb = b * 1.05 + 0.030 * shadow;
      rr = (rr - 0.5) * 1.18 + 0.5;
      gg = (gg - 0.5) * 1.18 + 0.5;
      bb = (bb - 0.5) * 1.18 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'cinematic-amber') {
      let rr = r + 0.070 * highlight - 0.020 * shadow;
      let gg = g + 0.020 * highlight;
      let bb = b + 0.050 * shadow - 0.040 * highlight;
      rr = (rr - 0.5) * 1.08 + 0.5;
      gg = (gg - 0.5) * 1.08 + 0.5;
      bb = (bb - 0.5) * 1.08 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'cyberpunk') {
      let rr = r + 0.080 * shadow + 0.040 * highlight;
      let gg = g + 0.040 * shadow;
      let bb = b + 0.120 * shadow + 0.060 * highlight;
      const sat = 1.25;
      rr = luma + (rr - luma) * sat;
      gg = luma + (gg - luma) * sat;
      bb = luma + (bb - luma) * sat;
      rr = (rr - 0.5) * 1.12 + 0.5;
      gg = (gg - 0.5) * 1.12 + 0.5;
      bb = (bb - 0.5) * 1.12 + 0.5;
      out[0] = clamp01(rr);
      out[1] = clamp01(gg);
      out[2] = clamp01(bb);
      return;
    }

    if (id === 'pastel') {
      let rr = r * 0.85 + 0.070;
      let gg = g * 0.87 + 0.060;
      let bb = b * 0.90 + 0.060;
      const desat = 0.15;
      rr += (luma - rr) * desat;
      gg += (luma - gg) * desat;
      bb += (luma - bb) * desat;
      rr = (rr - 0.5) * 0.92 + 0.5;
      gg = (gg - 0.5) * 0.92 + 0.5;
      bb = (bb - 0.5) * 0.92 + 0.5;
      out[0] = clamp01(rr + 0.006 * shadow);
      out[1] = clamp01(gg + 0.004 * shadow);
      out[2] = clamp01(bb + 0.010 * shadow);
      return;
    }

    // identity；未知 id 已由 get() 拦截
    out[0] = r;
    out[1] = g;
    out[2] = b;
  }
}
