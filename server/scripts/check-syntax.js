'use strict';

/**
 * 对 src / tests / scripts 下所有 .js 文件执行 `node --check`。
 * 目的：CI 中一次性发现语法错误，而不是只检查入口文件。
 */

const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const ROOT = path.resolve(__dirname, '..');
const TARGETS = ['src', 'tests', 'scripts'];
const SKIP_DIRS = new Set(['node_modules', '.local-storage']);

function collect(dir, files) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    if (SKIP_DIRS.has(entry.name)) continue;
    const fullPath = path.join(dir, entry.name);
    if (entry.isDirectory()) collect(fullPath, files);
    else if (entry.isFile() && entry.name.endsWith('.js')) files.push(fullPath);
  }
  return files;
}

const files = [];
for (const target of TARGETS) {
  const dir = path.join(ROOT, target);
  if (fs.existsSync(dir)) collect(dir, files);
}

for (const file of files) {
  execFileSync(process.execPath, ['--check', file], { stdio: 'inherit' });
}

console.log(`语法检查通过：${files.length} 个 JavaScript 文件`);
