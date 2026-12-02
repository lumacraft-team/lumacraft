import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

/**
 * 配方 v1 跨端 round-trip 测试（Node，无 Python）。
 *
 * 直接读取 Harmony 的 Grading.ets / Lut.ets / Recipe.ets，用项目内 TypeScript
 * transpile 到 CommonJS 后执行，验证：
 * - encode → decode 保持 canonical 滤镜、强度、调色、Log、曲线、美化；
 * - 旧滤镜 ID（如 portrait-warm）解析为 canonical 并返回迁移提示；
 * - 高版本/未知滤镜/超长文本被拒绝；
 * - 编码结果只写稳定 ID 与数值，不写显示名。
 */
const require = createRequire(import.meta.url);
const ts = require('D:/AI/ICT/.buildtools/arkts-check/node_modules/typescript');
const here = path.dirname(fileURLToPath(import.meta.url));
const srcDir = path.resolve(here, '../LumaGallery/entry/src/main/ets/common');
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'lumacraft-recipe-'));

function transpile(sourceName, outName) {
  let source = fs.readFileSync(path.join(srcDir, sourceName), 'utf8');
  // Recipe.ets 顶部的系统 kit 导入只服务于 RecipeIO；测试只加载纯 codec，去掉外部依赖。
  source = source
    .split('\n')
    .filter((line) => !/^import .* from '@kit\./.test(line))
    .filter((line) => !/^import \{ Logger \} from '\.\/Logger';/.test(line))
    .join('\n');
  const output = ts.transpileModule(source, {
    compilerOptions: {
      module: ts.ModuleKind.CommonJS,
      target: ts.ScriptTarget.ES2020,
      esModuleInterop: true,
    },
    fileName: sourceName.replace(/\.ets$/, '.ts'),
  });
  fs.writeFileSync(path.join(tmp, outName), output.outputText, 'utf8');
}

transpile('Lut.ets', 'Lut.js');
transpile('Grading.ets', 'Grading.js');
transpile('Recipe.ets', 'Recipe.js');

const { RecipeCodec } = require(path.join(tmp, 'Recipe.js'));
const { defaultEditState, defaultCurves } = require(path.join(tmp, 'Grading.js'));

function assert(condition, message) {
  if (!condition) {
    throw new Error(`断言失败：${message}`);
  }
}

let passed = 0;
function test(name, fn) {
  try {
    fn();
    passed++;
    console.log(`  PASS  ${name}`);
  } catch (err) {
    console.error(`  FAIL  ${name}`);
    console.error(`        ${err.message}`);
    process.exitCode = 1;
  }
}

test('默认状态 encode → decode 保持稳定字段', () => {
  const state = defaultEditState();
  state.presetId = 'film';
  state.strength = 73;
  state.grade.exposure = 0.7;
  state.grade.contrast = -12;
  state.grade.tint = 8;
  state.log.kind = 'slog3';
  state.log.strength = 64;
  state.beautify.smooth = 20;
  state.beautify.brighten = 10;
  state.beautify.warm = 5;
  const raw = RecipeCodec.encode(state);
  assert(raw.includes('"version":1'), '包含 version 1');
  assert(raw.includes('"lut":"film"'), '写入 canonical 滤镜 ID');
  assert(!raw.includes('胶片'), '不写显示名');
  assert(raw.includes('"luma":['), '同时写 Android 曲线键 luma');
  assert(raw.includes('"points":{'), '同时写规范 curves.points');
  const decoded = RecipeCodec.decode(raw);
  assert(decoded.state.presetId === 'film', '滤镜保持');
  assert(Math.abs(decoded.state.strength - 73) < 0.001, 'LUT 强度保持');
  assert(Math.abs(decoded.state.grade.exposure - 0.7) < 0.001, '曝光保持');
  assert(decoded.state.grade.contrast === -12, '对比度保持');
  assert(decoded.state.log.kind === 'slog3', 'Log 类型保持');
  assert(Math.abs(decoded.state.log.strength - 64) < 0.001, 'Log 强度保持');
  assert(decoded.state.beautify.smooth === 20, '柔肤保持');
  assert(decoded.migrationNote === '', 'canonical 无需迁移提示');
});

test('旧 Harmony 滤镜 ID 迁移到 canonical', () => {
  const raw = JSON.stringify({
    version: 1,
    lut: 'portrait-warm',
    lutStrength: 0.8,
    logProfile: 'NONE',
    logStrength: 0.8,
    adjustments: { exposure: 0, contrast: 0, highlights: 0, shadows: 0, temperature: 0, tint: 0, saturation: 0, vibrance: 0, clarity: 0, vignette: 0, grain: 0 },
    curves: { points: { LUMA: [{ x: 0, y: 0 }, { x: 1, y: 1 }] } },
    beautify: { smoothing: 0, brighten: 0, warmth: 0 },
  });
  const decoded = RecipeCodec.decode(raw);
  assert(decoded.state.presetId === 'peach', 'portrait-warm → peach');
  assert(decoded.migrationNote.includes('portrait-warm'), '返回迁移提示');
});

test('规范别名 film-gold → film', () => {
  const raw = JSON.stringify({
    version: 1,
    lut: 'film-gold',
    lutStrength: 1,
    logProfile: 'NONE',
    logStrength: 0.8,
    adjustments: {},
    beautify: {},
  });
  const decoded = RecipeCodec.decode(raw);
  assert(decoded.state.presetId === 'film', 'film-gold → film');
  assert(decoded.state.beautify.smooth === 0, '缺失美化使用默认值');
});

test('兼容 Android curves 通道数组形状', () => {
  const raw = JSON.stringify({
    version: 1,
    lut: 'film',
    lutStrength: 0.5,
    logProfile: 'NONE',
    adjustments: { exposure: 0 },
    curves: {
      luma: [[0, 0], [0.5, 0.6], [1, 1]],
      red: [[0, 0], [1, 1]],
    },
    beautify: { smoothing: 0, brighten: 0, warmth: 0 },
  });
  const decoded = RecipeCodec.decode(raw);
  assert(decoded.state.curves.luma.length === 3, '读取 Android luma 点');
  assert(Math.abs(decoded.state.curves.luma[1].y - 0.6) < 0.001, 'luma 点值保持');
  assert(decoded.state.curves.r.length === 2, '读取 Android red 点');
});

test('规范 curves.points 形状优先', () => {
  const raw = JSON.stringify({
    version: 1,
    lut: 'film',
    curves: {
      points: { LUMA: [{ x: 0, y: 0 }, { x: 1, y: 0.9 }] },
      luma: [[0, 0], [1, 0.2]],
    },
  });
  const decoded = RecipeCodec.decode(raw);
  assert(Math.abs(decoded.state.curves.luma[1].y - 0.9) < 0.001, 'points 形状优先于 Android 数组');
});

test('高版本配方被拒绝', () => {
  let rejected = false;
  try {
    RecipeCodec.decode(JSON.stringify({ version: 2, lut: 'film' }));
  } catch (err) {
    rejected = String(err.message).includes('更新版本');
  }
  assert(rejected, 'version 2 拒绝并提示更新');
});

test('未知滤镜被拒绝', () => {
  let rejected = false;
  try {
    RecipeCodec.decode(JSON.stringify({ version: 1, lut: 'not-a-real-lut' }));
  } catch (err) {
    rejected = String(err.message).includes('未知滤镜');
  }
  assert(rejected, '未知滤镜拒绝');
});

test('超长文本被拒绝', () => {
  let rejected = false;
  try {
    RecipeCodec.decode('x'.repeat(64 * 1024 + 1));
  } catch (err) {
    rejected = String(err.message).includes('64KB');
  }
  assert(rejected, '64KB 上限生效');
});

test('越界数值被钳制', () => {
  const raw = JSON.stringify({
    version: 1,
    lut: 'film',
    lutStrength: 9,
    logProfile: 'S_LOG3',
    logStrength: -1,
    adjustments: { exposure: 99, contrast: -999, clarity: 999 },
    beautify: { smoothing: 999 },
  });
  const decoded = RecipeCodec.decode(raw);
  assert(decoded.state.strength === 100, 'LUT 强度上限 100');
  assert(decoded.state.log.strength === 0, 'Log 强度下限 0');
  assert(decoded.state.grade.exposure === 2, '曝光上限 2');
  assert(decoded.state.grade.contrast === -100, '对比度下限 -100');
  assert(decoded.state.grade.clarity === 100, '清晰度上限 100');
  assert(decoded.state.beautify.smooth === 100, '柔肤上限 100');
});

test('曲线点排序并限制数量', () => {
  const points = [];
  for (let i = 0; i < 20; i++) {
    points.push({ x: 1 - i / 20, y: i / 20 });
  }
  const raw = JSON.stringify({
    version: 1,
    lut: 'film',
    curves: { points: { LUMA: points } },
  });
  const decoded = RecipeCodec.decode(raw);
  assert(decoded.state.curves.luma.length <= 16, '最多 16 点');
  for (let i = 1; i < decoded.state.curves.luma.length; i++) {
    assert(decoded.state.curves.luma[i - 1].x <= decoded.state.curves.luma[i].x, '按 x 升序');
  }
});

fs.rmSync(tmp, { recursive: true, force: true });
console.log(`配方 round-trip 测试完成：${passed} 通过`);
if (process.exitCode) {
  process.exit(process.exitCode);
}
