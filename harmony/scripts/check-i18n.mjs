import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

/**
 * Harmony UI 国际化检查（Node，无 Python）：
 * 1. 扫描 ets 中 $r('app.string.KEY')，确保 base/zh_CN/en_US 三套 string.json 都有 KEY；
 * 2. 统计页面/组件中仍硬编码的中文行，--strict 时任一硬编码即失败（供 CI 逐步收紧）。
 *
 * 用法：
 *   node harmony/scripts/check-i18n.mjs            # 只对缺失资源键失败
 *   node harmony/scripts/check-i18n.mjs --strict   # 额外对硬编码中文失败
 */
const strict = process.argv.includes('--strict');
const root = path.resolve(fileURLToPath(new URL('.', import.meta.url)), '..');
const projects = ['LumaCamera', 'LumaGallery'];
const scanDirs = ['entry/src/main/ets/pages', 'entry/src/main/ets/components'];
const chinese = /[一-鿿]/;
const keyPattern = /\$r\('app\.string\.([A-Za-z0-9_]+)'/g;

function walk(dir, out) {
  if (!fs.existsSync(dir)) {
    return out;
  }
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      walk(full, out);
    } else if (full.endsWith('.ets')) {
      out.push(full);
    }
  }
  return out;
}

function stripComments(src) {
  return src
    .replace(/\/\*[\s\S]*?\*\//g, (m) => m.replace(/[^\n]/g, ' '))
    .replace(/(^|[^:])\/\/.*$/gm, '$1');
}

function loadKeys(file) {
  try {
    const json = JSON.parse(fs.readFileSync(file, 'utf8'));
    const keys = new Set();
    for (const item of json.string ?? []) {
      if (item && typeof item.name === 'string') {
        keys.add(item.name);
      }
    }
    return keys;
  } catch (err) {
    console.error(`无法读取资源文件：${file}`);
    return new Set();
  }
}

let missing = 0;
let hardcodedLines = 0;
const hardcodedByFile = new Map();

for (const project of projects) {
  const projectDir = path.join(root, project);
  const resources = path.join(projectDir, 'entry/src/main/resources');
  const keySets = {
    base: loadKeys(path.join(resources, 'base/element/string.json')),
    zh_CN: loadKeys(path.join(resources, 'zh_CN/element/string.json')),
    en_US: loadKeys(path.join(resources, 'en_US/element/string.json')),
  };
  const files = [];
  for (const dir of scanDirs) {
    walk(path.join(projectDir, dir), files);
  }
  const usedKeys = new Set();
  for (const file of files) {
    const raw = fs.readFileSync(file, 'utf8');
    const code = stripComments(raw);
    for (const match of code.matchAll(keyPattern)) {
      usedKeys.add(match[1]);
    }
    let count = 0;
    for (const line of code.split('\n')) {
      if (chinese.test(line) && !/^\s*import\b/.test(line)) {
        count++;
      }
    }
    if (count > 0) {
      hardcodedLines += count;
      hardcodedByFile.set(path.relative(root, file), count);
    }
  }
  for (const key of usedKeys) {
    for (const locale of ['base', 'zh_CN', 'en_US']) {
      if (!keySets[locale].has(key)) {
        console.error(`缺少资源键 [${locale}] ${project}: ${key}`);
        missing++;
      }
    }
  }
}

const top = [...hardcodedByFile.entries()].sort((a, b) => b[1] - a[1]).slice(0, 15);
console.log(`硬编码中文行：${hardcodedLines}（仅统计 pages/components，已去掉注释）`);
for (const [file, count] of top) {
  console.log(`  ${count.toString().padStart(4)}  ${file}`);
}
if (missing > 0) {
  console.error(`资源键检查失败：${missing} 处缺失`);
  process.exit(1);
}
if (strict && hardcodedLines > 0) {
  console.error('严格模式：仍有硬编码中文，见上表');
  process.exit(1);
}
console.log('资源键检查通过（base/zh_CN/en_US 一致）');
