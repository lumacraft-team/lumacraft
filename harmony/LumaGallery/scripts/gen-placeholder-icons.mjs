#!/usr/bin/env node
/**
 * LumaGallery 占位图标 / 启动图生成脚本
 *
 * 为什么用脚本：避免二进制资源来源不明，保证工程内所有 PNG 可复现；
 * 只依赖 Node.js 标准库（zlib），不引入图像库、不使用 Python。
 *
 * 用法：node scripts/gen-placeholder-icons.mjs
 * 产物：
 *   AppScope/resources/base/media/app_icon.png
 *   entry/src/main/resources/base/media/app_icon.png
 *   entry/src/main/resources/base/media/startIcon.png
 *   entry/src/main/resources/base/media/photo_placeholder.png
 */

import { deflateSync } from 'node:zlib';
import { mkdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

// ---------- PNG 编码（8bit RGBA） ----------
const CRC_TABLE = (() => {
  const table = new Uint32Array(256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) {
      c = (c & 1) !== 0 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    }
    table[n] = c >>> 0;
  }
  return table;
})();

function crc32(buf) {
  let c = 0xffffffff;
  for (let i = 0; i < buf.length; i++) {
    c = CRC_TABLE[(c ^ buf[i]) & 0xff] ^ (c >>> 8);
  }
  return (c ^ 0xffffffff) >>> 0;
}

function pngChunk(type, data) {
  const typeBuf = Buffer.from(type, 'ascii');
  const body = Buffer.concat([typeBuf, data]);
  const out = Buffer.alloc(12 + data.length);
  out.writeUInt32BE(data.length, 0);
  body.copy(out, 4);
  out.writeUInt32BE(crc32(body), 8 + data.length);
  return out;
}

function encodePng(width, height, rgba) {
  const stride = width * 4;
  const raw = Buffer.alloc((stride + 1) * height);
  for (let y = 0; y < height; y++) {
    raw[y * (stride + 1)] = 0; // filter: none
    rgba.copy(raw, y * (stride + 1) + 1, y * stride, y * stride + stride);
  }
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0);
  ihdr.writeUInt32BE(height, 4);
  ihdr[8] = 8;  // bit depth
  ihdr[9] = 6;  // color type RGBA
  ihdr[10] = 0; // compression
  ihdr[11] = 0; // filter
  ihdr[12] = 0; // interlace
  const signature = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  return Buffer.concat([
    signature,
    pngChunk('IHDR', ihdr),
    pngChunk('IDAT', deflateSync(raw, { level: 9 })),
    pngChunk('IEND', Buffer.alloc(0)),
  ]);
}

// ---------- 像素绘制辅助 ----------
function blend(px, width, x, y, r, g, b, a) {
  if (x < 0 || y < 0 || x >= width) return;
  const i = (y * width + x) * 4;
  if (i < 0 || i + 3 >= px.length) return;
  const alpha = Math.max(0, Math.min(255, a)) / 255;
  const inv = 1 - alpha;
  px[i] = Math.round(r * alpha + px[i] * inv);
  px[i + 1] = Math.round(g * alpha + px[i + 1] * inv);
  px[i + 2] = Math.round(b * alpha + px[i + 2] * inv);
  px[i + 3] = 255;
}

function insideRoundRect(x, y, left, top, w, h, radius) {
  if (x < left || y < top || x >= left + w || y >= top + h) return false;
  const right = left + w;
  const bottom = top + h;
  const cx = Math.min(Math.max(x, left + radius), right - radius);
  const cy = Math.min(Math.max(y, top + radius), bottom - radius);
  const dx = x - cx;
  const dy = y - cy;
  return dx * dx + dy * dy <= radius * radius;
}

function fillRoundRect(px, width, height, left, top, w, h, radius, color, alpha = 255) {
  for (let y = Math.floor(top); y < Math.ceil(top + h); y++) {
    for (let x = Math.floor(left); x < Math.ceil(left + w); x++) {
      if (insideRoundRect(x + 0.5, y + 0.5, left, top, w, h, radius)) {
        blend(px, width, x, y, color[0], color[1], color[2], alpha);
      }
    }
  }
}

function strokeRoundRect(px, width, height, left, top, w, h, radius, stroke, colorAt) {
  for (let y = Math.floor(top); y < Math.ceil(top + h); y++) {
    for (let x = Math.floor(left); x < Math.ceil(left + w); x++) {
      const outer = insideRoundRect(x + 0.5, y + 0.5, left, top, w, h, radius);
      if (!outer) continue;
      const inner = insideRoundRect(
        x + 0.5, y + 0.5,
        left + stroke, top + stroke,
        w - stroke * 2, h - stroke * 2,
        Math.max(0, radius - stroke)
      );
      if (!inner) {
        const color = colorAt(x, y);
        blend(px, width, x, y, color[0], color[1], color[2], 255);
      }
    }
  }
}

function fillCircle(px, width, height, cx, cy, radius, color, alpha = 255) {
  const x0 = Math.max(0, Math.floor(cx - radius));
  const x1 = Math.min(width - 1, Math.ceil(cx + radius));
  const y0 = Math.max(0, Math.floor(cy - radius));
  const y1 = Math.min(height - 1, Math.ceil(cy + radius));
  for (let y = y0; y <= y1; y++) {
    for (let x = x0; x <= x1; x++) {
      const dx = x + 0.5 - cx;
      const dy = y + 0.5 - cy;
      if (dx * dx + dy * dy <= radius * radius) {
        blend(px, width, x, y, color[0], color[1], color[2], alpha);
      }
    }
  }
}

function fillTriangle(px, width, height, p1, p2, p3, color, alpha = 255) {
  const minX = Math.max(0, Math.floor(Math.min(p1[0], p2[0], p3[0])));
  const maxX = Math.min(width - 1, Math.ceil(Math.max(p1[0], p2[0], p3[0])));
  const minY = Math.max(0, Math.floor(Math.min(p1[1], p2[1], p3[1])));
  const maxY = Math.min(height - 1, Math.ceil(Math.max(p1[1], p2[1], p3[1])));
  const edge = (ax, ay, bx, by, cx, cy) => (cx - ax) * (by - ay) - (cy - ay) * (bx - ax);
  const area = edge(p1[0], p1[1], p2[0], p2[1], p3[0], p3[1]);
  if (area === 0) return;
  const sign = area > 0 ? 1 : -1;
  for (let y = minY; y <= maxY; y++) {
    for (let x = minX; x <= maxX; x++) {
      const px0 = x + 0.5;
      const py0 = y + 0.5;
      const w1 = edge(p2[0], p2[1], p3[0], p3[1], px0, py0) * sign;
      const w2 = edge(p3[0], p3[1], p1[0], p1[1], px0, py0) * sign;
      const w3 = edge(p1[0], p1[1], p2[0], p2[1], px0, py0) * sign;
      if (w1 >= 0 && w2 >= 0 && w3 >= 0) {
        blend(px, width, x, y, color[0], color[1], color[2], alpha);
      }
    }
  }
}

function lerpColor(a, b, t) {
  const k = Math.max(0, Math.min(1, t));
  return [
    Math.round(a[0] + (b[0] - a[0]) * k),
    Math.round(a[1] + (b[1] - a[1]) * k),
    Math.round(a[2] + (b[2] - a[2]) * k),
  ];
}

const CYAN = [34, 211, 238];
const PURPLE = [167, 139, 250];
const BG_TOP = [15, 17, 21];
const BG_BOTTOM = [24, 29, 41];
const INK = [17, 21, 29];

/** 按 512 设计稿坐标渲染，内部放大 2 倍做超采样。 */
function renderIcon(targetSize) {
  const ss = 2;
  const size = targetSize * ss;
  const u = size / 512;
  const px = Buffer.alloc(size * size * 4, 0);
  const X = (v) => v * u;

  // 背景竖向渐变 + 顶部青色光晕
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const t = y / size;
      const base = lerpColor(BG_TOP, BG_BOTTOM, t);
      const dx = (x - size * 0.5) / (size * 0.55);
      const dy = (y - size * 0.12) / (size * 0.55);
      const glow = Math.max(0, 1 - Math.sqrt(dx * dx + dy * dy));
      const r = Math.min(255, base[0] + CYAN[0] * glow * 0.22);
      const g = Math.min(255, base[1] + CYAN[1] * glow * 0.18);
      const b = Math.min(255, base[2] + CYAN[2] * glow * 0.22);
      const i = (y * size + x) * 4;
      px[i] = Math.round(r);
      px[i + 1] = Math.round(g);
      px[i + 2] = Math.round(b);
      px[i + 3] = 255;
    }
  }

  // 外圈渐变描边
  strokeRoundRect(px, size, size, X(52), X(52), X(408), X(408), X(104), X(10), (x, y) => {
    return lerpColor(CYAN, PURPLE, (x + y) / (size * 2));
  });

  // 相框
  fillRoundRect(px, size, size, X(116), X(116), X(280), X(280), X(40), INK, 255);
  strokeRoundRect(px, size, size, X(116), X(116), X(280), X(280), X(40), X(7), (x, y) => {
    return lerpColor(PURPLE, CYAN, (x - X(116)) / X(280));
  });

  // 太阳
  fillCircle(px, size, size, X(208), X(212), X(34), CYAN, 255);

  // 山峦（裁剪在相框内部）
  const frameLeft = X(122);
  const frameTop = X(122);
  const frameRight = X(390);
  const frameBottom = X(390);
  const clip = (x, y) => x >= frameLeft && x <= frameRight && y >= frameTop && y <= frameBottom;

  const mountain = (p1, p2, p3, color, alpha) => {
    const minX = Math.max(frameLeft, Math.min(p1[0], p2[0], p3[0]));
    const maxX = Math.min(frameRight, Math.max(p1[0], p2[0], p3[0]));
    const minY = Math.max(frameTop, Math.min(p1[1], p2[1], p3[1]));
    const maxY = Math.min(frameBottom, Math.max(p1[1], p2[1], p3[1]));
    const edge = (ax, ay, bx, by, cx, cy) => (cx - ax) * (by - ay) - (cy - ay) * (bx - ax);
    const area = edge(p1[0], p1[1], p2[0], p2[1], p3[0], p3[1]);
    if (area === 0) return;
    const sign = area > 0 ? 1 : -1;
    for (let y = Math.floor(minY); y <= Math.ceil(maxY); y++) {
      for (let x = Math.floor(minX); x <= Math.ceil(maxX); x++) {
        const cx = x + 0.5;
        const cy = y + 0.5;
        if (!clip(cx, cy)) continue;
        const w1 = edge(p2[0], p2[1], p3[0], p3[1], cx, cy) * sign;
        const w2 = edge(p3[0], p3[1], p1[0], p1[1], cx, cy) * sign;
        const w3 = edge(p1[0], p1[1], p2[0], p2[1], cx, cy) * sign;
        if (w1 >= 0 && w2 >= 0 && w3 >= 0) {
          blend(px, size, x, y, color[0], color[1], color[2], alpha);
        }
      }
    }
  };

  // 后山：紫色
  mountain([X(120), X(360)], [X(244), X(196)], [X(392), X(360)], [124, 108, 246], 210);
  // 前山：青色
  mountain([X(120), X(372)], [X(214), X(268)], [X(330), X(372)], CYAN, 230);
  // 覆盖左侧纯色块，让山脚更干净
  fillRoundRect(px, size, size, X(122), X(360), X(268), X(30), X(14), INK, 235);

  // 底部三个小圆点（整理/相册视觉暗示）
  const dotY = X(436);
  const dotColors = [CYAN, PURPLE, [154, 163, 178]];
  for (let i = 0; i < 3; i++) {
    fillCircle(px, size, size, X(218 + i * 38), dotY, X(6), dotColors[i], 235);
  }

  return downsample(px, size, targetSize, ss);
}

/** 占位图：网格 + 山峦剪影，用于图片加载失败的 alt 占位。 */
function renderPlaceholder(targetSize) {
  const ss = 2;
  const size = targetSize * ss;
  const u = size / 512;
  const X = (v) => v * u;
  const px = Buffer.alloc(size * size * 4, 0);

  fillRoundRect(px, size, size, 0, 0, size, size, X(36), [26, 31, 42], 255);

  // 网格
  for (let g = 0; g <= 512; g += 64) {
    for (let y = 0; y < size; y++) {
      for (let t = 0; t < Math.max(1, Math.round(u)); t++) {
        const x = Math.round(X(g)) + t;
        if (x >= 0 && x < size) blend(px, size, x, y, 34, 41, 55, 120);
      }
    }
    for (let x = 0; x < size; x++) {
      for (let t = 0; t < Math.max(1, Math.round(u)); t++) {
        const y = Math.round(X(g)) + t;
        if (y >= 0 && y < size) blend(px, size, x, y, 34, 41, 55, 120);
      }
    }
  }

  // 圆角相框
  strokeRoundRect(px, size, size, X(96), X(112), X(320), X(288), X(40), X(8), () => [58, 66, 84]);
  fillCircle(px, size, size, X(196), X(204), X(32), [76, 84, 104], 255);
  fillTriangle(px, size, size, [X(112), X(368)], [X(238), X(246)], [X(348), X(368)], [52, 60, 78], 255);
  fillTriangle(px, size, size, [X(248), X(368)], [X(330), X(288)], [X(398), X(368)], [60, 69, 89], 255);

  return downsample(px, size, targetSize, ss);
}

function downsample(src, srcSize, dstSize, factor) {
  if (factor === 1) return src;
  const out = Buffer.alloc(dstSize * dstSize * 4);
  for (let y = 0; y < dstSize; y++) {
    for (let x = 0; x < dstSize; x++) {
      let r = 0, g = 0, b = 0, a = 0, n = 0;
      for (let dy = 0; dy < factor; dy++) {
        for (let dx = 0; dx < factor; dx++) {
          const sx = x * factor + dx;
          const sy = y * factor + dy;
          if (sx >= srcSize || sy >= srcSize) continue;
          const i = (sy * srcSize + sx) * 4;
          r += src[i];
          g += src[i + 1];
          b += src[i + 2];
          a += src[i + 3];
          n++;
        }
      }
      const o = (y * dstSize + x) * 4;
      out[o] = Math.round(r / Math.max(1, n));
      out[o + 1] = Math.round(g / Math.max(1, n));
      out[o + 2] = Math.round(b / Math.max(1, n));
      out[o + 3] = Math.round(a / Math.max(1, n));
    }
  }
  return out;
}

function writePng(relativePath, size, pixels) {
  const absolute = path.join(ROOT, relativePath);
  mkdirSync(path.dirname(absolute), { recursive: true });
  writeFileSync(absolute, encodePng(size, size, pixels));
  console.log(`generated ${relativePath} (${size}x${size})`);
}

const icon512 = renderIcon(512);
writePng('AppScope/resources/base/media/app_icon.png', 512, icon512);
writePng('entry/src/main/resources/base/media/app_icon.png', 512, icon512);
writePng('entry/src/main/resources/base/media/startIcon.png', 512, renderIcon(512));
writePng('entry/src/main/resources/base/media/photo_placeholder.png', 256, renderPlaceholder(256));
console.log('placeholder icons done.');
