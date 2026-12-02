import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

/**
 * CameraCapabilities 纯逻辑测试（Node，无 Python）：
 * 验证“原画”和各比例共用 48MP 预算，108MP 档位不会因切到 4:3 而绕过预算；
 * 同时验证 1080×1080 的 1:1 档位不会被 1280 长边门槛误判不可用。
 */
const require = createRequire(import.meta.url);
const ts = require('D:/AI/ICT/.buildtools/arkts-check/node_modules/typescript');
const here = path.dirname(fileURLToPath(import.meta.url));
const src = path.resolve(here, '../LumaCamera/entry/src/main/ets/common/CameraCapabilities.ets');
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'lumacraft-caps-'));

let source = fs.readFileSync(src, 'utf8')
  .split('\n')
  .filter((line) => !/^import .* from '@kit\./.test(line))
  .filter((line) => !/^import .* from '\.\/(SafeAsync|Log)';/.test(line))
  .join('\n');
const output = ts.transpileModule(source, {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 },
  fileName: 'CameraCapabilities.ts',
});
const file = path.join(tmp, 'CameraCapabilities.js');
fs.writeFileSync(file, output.outputText, 'utf8');
const caps = require(file);

function profile(width, height) {
  return { format: 1003, size: { width, height } };
}

function areaOf(p) {
  return p === undefined || p === null ? 0 : p.size.width * p.size.height;
}

function assert(condition, message) {
  if (!condition) {
    throw new Error(message);
  }
}

const profiles = [
  profile(12000, 9000), // 108MP 4:3
  profile(8000, 6000),  // 48MP 4:3
  profile(4000, 3000),  // 12MP 4:3
  profile(1920, 1080),  // 2MP 16:9
  profile(1080, 1080)   // 1.16MP 1:1
];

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

test('原画选择 48MP，不选 108MP', () => {
  const p = caps.CameraCapabilities.pickPhotoProfile(profiles);
  assert(areaOf(p) === 48000000, `期望 48MP，实际 ${areaOf(p)}`);
});

test('4:3 与“原画”使用同一 48MP 预算', () => {
  const p = caps.CameraCapabilities.resolvePhotoProfileForAspect(profiles, '4_3');
  assert(areaOf(p) === 48000000, `期望 48MP，实际 ${areaOf(p)}`);
  const original = caps.CameraCapabilities.resolvePhotoProfileForAspect(profiles, 'original');
  assert(areaOf(original) === areaOf(p), '原画与 4:3 像素预算一致');
});

test('1080×1080 的 1:1 档位可用（长边门槛 1024）', () => {
  const p = caps.CameraCapabilities.resolvePhotoProfileForAspect([profile(1080, 1080)], '1_1');
  assert(p !== undefined && p.size.width === 1080, '1:1 1080 档位应可用');
  const aspects = caps.CameraCapabilities.listAvailableAspects([profile(1080, 1080)]);
  assert(aspects.indexOf('1_1') >= 0, 'availableAspects 应包含 1_1');
});

test('小于 1024 的方形档位仍不可用', () => {
  const p = caps.CameraCapabilities.resolvePhotoProfileForAspect([profile(800, 800)], '1_1');
  assert(p === undefined, '800×800 不应被选中');
});

test('4:3 不会选中 1080×1080', () => {
  const p = caps.CameraCapabilities.resolvePhotoProfileForAspect([profile(1080, 1080)], '4_3');
  assert(p === undefined, '比例不符应返回 undefined');
});

fs.rmSync(tmp, { recursive: true, force: true });
console.log(`相机能力测试完成：${passed} 通过`);
if (process.exitCode) {
  process.exit(process.exitCode);
}
