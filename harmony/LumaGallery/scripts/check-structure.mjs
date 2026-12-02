#!/usr/bin/env node
/**
 * LumaGallery 静态结构自查（无 DevEco 环境时的辅助校验）：
 * - JSON/JSON5 可解析；
 * - $media/$string/$color/$profile 引用存在；
 * - 相对 import 可解析；
 * - main_pages 页面存在且包含 @Entry；
 * - 字符串/注释/模板字面量感知的括号平衡；
 * - 禁止 any/unknown、console.log 与 @Builder 链式属性等常见 ArkTS 问题。
 *
 * 用法：node scripts/check-structure.mjs
 * 注意：这不是 ArkTS 编译器，不能替代 DevEco 的实际编译。
 */

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const errors = [];
const warnings = [];
const files = [];

function walk(dir) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name === 'node_modules' || entry.name === '.git' || entry.name === 'build') continue;
      walk(full);
    } else {
      files.push(full);
    }
  }
}
walk(ROOT);
const rel = (f) => path.relative(ROOT, f).replace(/\\/g, '/');

// ---------- JSON ----------
for (const f of files) {
  if (!f.endsWith('.json') && !f.endsWith('.json5')) continue;
  try {
    JSON.parse(fs.readFileSync(f, 'utf8'));
  } catch (e) {
    errors.push(`JSON 解析失败 ${rel(f)}: ${e.message}`);
  }
}

// ---------- 资源索引 ----------
const media = new Set();
const strings = new Set();
const colors = new Set();
const profiles = new Set();

function indexResources(resourceDir) {
  if (!fs.existsSync(resourceDir)) return;
  for (const entry of fs.readdirSync(resourceDir, { withFileTypes: true })) {
    if (!entry.isDirectory()) continue;
    const sub = path.join(resourceDir, entry.name);
    if (entry.name === 'media') {
      for (const m of fs.readdirSync(sub)) media.add(m.replace(/\.[^.]+$/, ''));
    } else if (entry.name === 'element') {
      for (const ef of fs.readdirSync(sub)) {
        if (!ef.endsWith('.json')) continue;
        try {
          const parsed = JSON.parse(fs.readFileSync(path.join(sub, ef), 'utf8'));
          if (Array.isArray(parsed.string)) for (const s of parsed.string) strings.add(s.name);
          if (Array.isArray(parsed.color)) for (const c of parsed.color) colors.add(c.name);
        } catch (e) {
          // JSON 检查已记录
        }
      }
    } else if (entry.name === 'profile') {
      for (const p of fs.readdirSync(sub)) profiles.add(p.replace(/\.json$/, ''));
    }
  }
}
indexResources(path.join(ROOT, 'AppScope/resources/base'));
indexResources(path.join(ROOT, 'entry/src/main/resources/base'));
indexResources(path.join(ROOT, 'entry/src/main/resources/dark'));

for (const f of files) {
  if (!/\.(json5?|ets|ts)$/.test(f)) continue;
  const text = fs.readFileSync(f, 'utf8');
  let m;
  const rMedia = /\$media:([A-Za-z0-9_]+)/g;
  while ((m = rMedia.exec(text))) {
    if (!media.has(m[1])) errors.push(`资源缺失 $media:${m[1]} in ${rel(f)}`);
  }
  const rR = /\$r\('app\.media\.([^']+)'\)/g;
  while ((m = rR.exec(text))) {
    if (!media.has(m[1])) errors.push(`资源缺失 $r('app.media.${m[1]}') in ${rel(f)}`);
  }
  const rString = /\$string:([A-Za-z0-9_]+)/g;
  while ((m = rString.exec(text))) {
    if (!strings.has(m[1])) errors.push(`资源缺失 $string:${m[1]} in ${rel(f)}`);
  }
  const rColor = /\$color:([A-Za-z0-9_]+)/g;
  while ((m = rColor.exec(text))) {
    if (!colors.has(m[1])) errors.push(`资源缺失 $color:${m[1]} in ${rel(f)}`);
  }
  const rProfile = /\$profile:([A-Za-z0-9_]+)/g;
  while ((m = rProfile.exec(text))) {
    if (!profiles.has(m[1])) errors.push(`资源缺失 $profile:${m[1]} in ${rel(f)}`);
  }
}

// ---------- import ----------
for (const f of files) {
  if (!f.endsWith('.ets') && !f.endsWith('.ts') && !f.endsWith('.mjs')) continue;
  const text = fs.readFileSync(f, 'utf8');
  const re = /from\s+['"]([^'"]+)['"]/g;
  let m;
  while ((m = re.exec(text))) {
    const spec = m[1];
    if (spec.startsWith('.')) {
      const base = path.resolve(path.dirname(f), spec);
      const candidates = [base, `${base}.ets`, `${base}.ts`, path.join(base, 'index.ets')];
      if (!candidates.some((c) => fs.existsSync(c) && fs.statSync(c).isFile())) {
        errors.push(`导入无法解析 ${spec} in ${rel(f)}`);
      }
    } else if (!spec.startsWith('node:') && !spec.startsWith('@kit.') && !spec.startsWith('@ohos')) {
      warnings.push(`非系统导入 ${spec} in ${rel(f)}`);
    }
  }
}

// ---------- 本地导出符号 ----------
const exportMap = new Map();
for (const f of files) {
  if (!f.endsWith('.ets') && !f.endsWith('.ts')) continue;
  const text = fs.readFileSync(f, 'utf8');
  const names = new Set();
  let m;
  const patterns = [
    /\bexport\s+(?:default\s+)?(?:abstract\s+)?class\s+([A-Za-z_$][\w$]*)/g,
    /\bexport\s+(?:default\s+)?interface\s+([A-Za-z_$][\w$]*)/g,
    /\bexport\s+(?:default\s+)?enum\s+([A-Za-z_$][\w$]*)/g,
    /\bexport\s+(?:default\s+)?function\s+([A-Za-z_$][\w$]*)/g,
    /\bexport\s+(?:default\s+)?const\s+([A-Za-z_$][\w$]*)/g,
    /\bexport\s+(?:default\s+)?type\s+([A-Za-z_$][\w$]*)/g,
    /\bexport\s+struct\s+([A-Za-z_$][\w$]*)/g
  ];
  for (const re of patterns) {
    while ((m = re.exec(text))) names.add(m[1]);
  }
  const reExportList = /\bexport\s*\{([^}]*)\}/g;
  while ((m = reExportList.exec(text))) {
    for (const part of m[1].split(',')) {
      const pieces = part.trim().split(/\s+as\s+/);
      const exported = (pieces[1] || pieces[0]).trim();
      if (exported.length > 0) names.add(exported);
    }
  }
  exportMap.set(path.resolve(f), names);
}

function resolveLocal(spec, fromFile) {
  const base = path.resolve(path.dirname(fromFile), spec);
  const candidates = [base, `${base}.ets`, `${base}.ts`, path.join(base, 'index.ets')];
  for (const c of candidates) {
    if (fs.existsSync(c) && fs.statSync(c).isFile()) return path.resolve(c);
  }
  return '';
}

for (const f of files) {
  if (!f.endsWith('.ets') && !f.endsWith('.ts')) continue;
  const text = fs.readFileSync(f, 'utf8');
  const re = /import\s*\{([^}]*)\}\s*from\s*['"]([^'"]+)['"]/g;
  let m;
  while ((m = re.exec(text))) {
    const spec = m[2];
    if (!spec.startsWith('.')) continue;
    const target = resolveLocal(spec, f);
    if (!target || !exportMap.has(target)) continue;
    const exports = exportMap.get(target);
    for (const part of m[1].split(',')) {
      const name = part.trim().split(/\s+as\s+/)[0].trim();
      if (name.length > 0 && !exports.has(name)) {
        errors.push(`导入符号不存在: ${name} from ${spec} in ${rel(f)}`);
      }
    }
  }
  const reDefault = /import\s+([A-Za-z_$][\w$]*)\s+from\s*['"](\.[^'"]+)['"]/g;
  while ((m = reDefault.exec(text))) {
    const target = resolveLocal(m[2], f);
    if (!target) continue;
    const targetText = fs.readFileSync(target, 'utf8');
    if (!/\bexport\s+default\b/.test(targetText)) {
      errors.push(`默认导入但目标无 export default: ${m[1]} from ${m[2]} in ${rel(f)}`);
    }
  }
}

// ---------- struct 内 this 调用定义检查 ----------
const ARKUI_LIFECYCLE = new Set([
  'aboutToAppear', 'aboutToDisappear', 'onPageShow', 'onPageHide', 'onBackPress', 'build'
]);
const KEYWORDS = new Set(['if', 'for', 'while', 'switch', 'catch', 'function', 'return', 'constructor']);
for (const f of files) {
  if (!f.endsWith('.ets')) continue;
  const text = fs.readFileSync(f, 'utf8');
  if (!/\bstruct\s+[A-Za-z_$]/.test(text)) continue;
  const defined = new Set(ARKUI_LIFECYCLE);
  const methodRe = /^[ \t]+(?:(?:private|public|protected|static|async|readonly)[ \t]+)*([A-Za-z_$][\w$]*)[ \t]*\(/gm;
  let mm;
  while ((mm = methodRe.exec(text))) {
    const name = mm[1];
    if (!KEYWORDS.has(name)) defined.add(name);
  }
  const fieldRe = /^[ \t]+(?:(?:private|public|protected|readonly|static)[ \t]+)*([A-Za-z_$][\w$]*)[ \t]*:[ \t]*(?:\([^)\n]*\)[ \t]*=>|Function)/gm;
  while ((mm = fieldRe.exec(text))) defined.add(mm[1]);
  const callRe = /\bthis\.([A-Za-z_$][\w$]*)\s*\(/g;
  while ((mm = callRe.exec(text))) {
    const name = mm[1];
    if (!defined.has(name)) {
      const lineNo = text.slice(0, mm.index).split('\n').length;
      errors.push(`struct 内 this.${name}() 未定义: ${rel(f)}:${lineNo}`);
    }
  }
}

// ---------- 页面 ----------
const pagesPath = path.join(ROOT, 'entry/src/main/resources/base/profile/main_pages.json');
if (fs.existsSync(pagesPath)) {
  const pages = JSON.parse(fs.readFileSync(pagesPath, 'utf8')).src;
  for (const p of pages) {
    const file = path.join(ROOT, 'entry/src/main/ets', `${p}.ets`);
    if (!fs.existsSync(file)) {
      errors.push(`main_pages 缺失页面 ${p}`);
    } else if (!fs.readFileSync(file, 'utf8').includes('@Entry')) {
      errors.push(`页面缺少 @Entry: ${p}`);
    }
  }
}

// ---------- 括号平衡 ----------
function checkBalance(text, name) {
  let i = 0;
  let line = 1;
  let mode = 'code'; // code | line | block | single | double | template
  const stack = [];
  const templateExprDepths = [];
  const pairs = { ')': '(', ']': '[', '}': '{' };

  while (i < text.length) {
    const ch = text[i];
    const next = text[i + 1];
    if (ch === '\n') line++;

    if (mode === 'line') {
      if (ch === '\n') mode = 'code';
      i++;
      continue;
    }
    if (mode === 'block') {
      if (ch === '*' && next === '/') {
        mode = 'code';
        i += 2;
        continue;
      }
      i++;
      continue;
    }
    if (mode === 'single') {
      if (ch === '\\') { i += 2; continue; }
      if (ch === "'") mode = 'code';
      i++;
      continue;
    }
    if (mode === 'double') {
      if (ch === '\\') { i += 2; continue; }
      if (ch === '"') mode = 'code';
      i++;
      continue;
    }
    if (mode === 'template') {
      if (ch === '\\') { i += 2; continue; }
      if (ch === '`') { mode = 'code'; i++; continue; }
      if (ch === '$' && next === '{') {
        stack.push('{');
        templateExprDepths.push(stack.length);
        mode = 'code';
        i += 2;
        continue;
      }
      i++;
      continue;
    }

    // code
    if (ch === '/' && next === '/') { mode = 'line'; i += 2; continue; }
    if (ch === '/' && next === '*') { mode = 'block'; i += 2; continue; }
    if (ch === "'") { mode = 'single'; i++; continue; }
    if (ch === '"') { mode = 'double'; i++; continue; }
    if (ch === '`') { mode = 'template'; i++; continue; }
    if (ch === '(' || ch === '[' || ch === '{') {
      stack.push(ch);
      i++;
      continue;
    }
    if (ch === ')' || ch === ']' || ch === '}') {
      if (stack.length === 0) {
        errors.push(`括号不平衡 ${name}: 第 ${line} 行多余 ${ch}`);
        return;
      }
      const open = stack.pop();
      if (open !== pairs[ch]) {
        errors.push(`括号不平衡 ${name}: 第 ${line} 行 ${ch} 对不上 ${open}`);
        return;
      }
      if (ch === '}' && templateExprDepths.length > 0 &&
        stack.length === templateExprDepths[templateExprDepths.length - 1] - 1) {
        templateExprDepths.pop();
        mode = 'template';
      }
      i++;
      continue;
    }
    i++;
  }
  if (stack.length !== 0) errors.push(`括号未闭合 ${name}: ${stack.join('')}`);
  if (mode === 'block') errors.push(`块注释未闭合 ${name}`);
  if (mode === 'template') errors.push(`模板字符串未闭合 ${name}`);
}
for (const f of files) {
  if (f.endsWith('.ets') || f.endsWith('.ts')) {
    checkBalance(fs.readFileSync(f, 'utf8'), rel(f));
  }
}

// ---------- 模式检查 ----------
const structs = new Map();
const builderNames = new Set();
for (const f of files) {
  if (!f.endsWith('.ets') && !f.endsWith('.ts')) continue;
  const text = fs.readFileSync(f, 'utf8');
  const builderRe = /@Builder\s+(?:private\s+)?([A-Za-z_$][\w$]*)\s*\(/g;
  let bm;
  while ((bm = builderRe.exec(text))) builderNames.add(bm[1]);
}
for (const f of files) {
  if (!f.endsWith('.ets') && !f.endsWith('.ts')) continue;
  const text = fs.readFileSync(f, 'utf8');
  const lines = text.split('\n');
  lines.forEach((l, idx) => {
    if (/:\s*any\b/.test(l)) errors.push(`禁止 any: ${rel(f)}:${idx + 1}`);
    if (/:\s*unknown\b/.test(l)) errors.push(`禁止 unknown: ${rel(f)}:${idx + 1}`);
    if (/console\.log/.test(l)) errors.push(`console.log: ${rel(f)}:${idx + 1}`);
    if (/\bTODO\b/.test(l)) warnings.push(`TODO: ${rel(f)}:${idx + 1}`);
  });

  // 找出 @Builder 调用整体后直接接 .attribute 的情况（ArkUI 中不合法）
  for (const name of builderNames) {
    const needle = `this.${name}(`;
    let from = 0;
    while (true) {
      const start = text.indexOf(needle, from);
      if (start < 0) break;
      from = start + needle.length;
      let depth = 1;
      let i = start + needle.length;
      let inString = '';
      while (i < text.length && depth > 0) {
        const ch = text[i];
        if (inString) {
          if (ch === '\\') { i += 2; continue; }
          if (ch === inString) inString = '';
          i++;
          continue;
        }
        if (ch === "'" || ch === '"' || ch === '`') { inString = ch; i++; continue; }
        if (ch === '(') depth++;
        else if (ch === ')') depth--;
        i++;
      }
      if (depth !== 0) continue;
      let j = i;
      while (j < text.length && (text[j] === ' ' || text[j] === '\t')) j++;
      if (text[j] === '.') {
        const lineNo = text.slice(0, start).split('\n').length;
        errors.push(`@Builder 调用后接属性可疑: ${rel(f)}:${lineNo}`);
      }
    }
  }

  const re = /\bstruct\s+([A-Za-z_$][\w$]*)/g;
  let m;
  while ((m = re.exec(text))) {
    const list = structs.get(m[1]) || [];
    list.push(rel(f));
    structs.set(m[1], list);
  }
}
for (const [name, list] of structs) {
  if (list.length > 1) errors.push(`struct 重名: ${name} in ${list.join(', ')}`);
}

const etsCount = files.filter((f) => f.endsWith('.ets')).length;
console.log(`LumaGallery static check: ${etsCount} .ets files, ${files.length} files total`);
console.log('--- ERRORS ---');
if (errors.length === 0) console.log('none');
for (const e of errors) console.log(`ERROR ${e}`);
console.log('--- WARNINGS ---');
for (const w of warnings) console.log(`WARN ${w}`);
if (errors.length > 0) process.exit(1);
