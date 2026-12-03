import { common } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { sha256Hex } from './P2pCrypto';
import {
  PcMediaItem,
  P2P_MAX_ALBUM_ITEMS,
  P2P_MAX_RESULT_BYTES,
  utf8Decode,
  utf8Encode
} from './P2pProtocol';

/**
 * 电脑相册/处理结果的本地缓存：列表 + 低清缩略图。
 *
 * 与 Android PcMediaCache.kt 对齐：
 * - 打开过相册后，断网或电脑处理期间仍能查看已缓存的预览；
 * - 处理期间不再向同一条 P2P 会话插入相册请求，避免打断结果回传；
 * - 缩略图很小，缓存在 cacheDir，系统空间不足时可被自动清理。
 */

const CACHE_DIR_NAME: string = 'pc_media';
const THUMB_DIR_NAME: string = 'thumbs';
const THUMB_TRIM_LIMIT: number = 256;

class CachedMediaItem {
  id: string = '';
  name: string = '';
  size: number = 0;
  isVideo: boolean = false;
  modifiedMs: number = 0;
}

class CachedMediaList {
  items: CachedMediaItem[] = [];
}

function isCacheKind(kind: string): boolean {
  return kind === 'album' || kind === 'result';
}

function rootDir(context: common.UIAbilityContext): string {
  return `${context.cacheDir}/${CACHE_DIR_NAME}`;
}

function listPath(context: common.UIAbilityContext, kind: string): string {
  return `${rootDir(context)}/${kind}.json`;
}

function thumbDir(context: common.UIAbilityContext): string {
  return `${rootDir(context)}/${THUMB_DIR_NAME}`;
}

async function ensureDir(path: string): Promise<void> {
  try {
    await fileIo.mkdir(path, true);
  } catch (err) {
    // 目录已存在或无权限；后续读写失败会被调用方忽略
  }
}

async function readBytes(path: string): Promise<Uint8Array | null> {
  try {
    const stat = await fileIo.stat(path);
    if (!stat.isFile() || stat.size <= 0) {
      return null;
    }
    const size = Math.floor(stat.size);
    if (!Number.isFinite(size) || size <= 0) {
      return null;
    }
    const file = await fileIo.open(path, fileIo.OpenMode.READ_ONLY);
    try {
      const buffer = new ArrayBuffer(size);
      const read = await fileIo.read(file.fd, buffer);
      if (read <= 0) {
        return null;
      }
      if (read === size) {
        return new Uint8Array(buffer);
      }
      const bytes = new Uint8Array(buffer);
      return bytes.subarray(0, read);
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 句柄可能已失效
      }
    }
  } catch (err) {
    return null;
  }
}

async function writeBytes(path: string, bytes: Uint8Array): Promise<void> {
  if (bytes.length === 0) {
    return;
  }
  const exact = new ArrayBuffer(bytes.length);
  new Uint8Array(exact).set(bytes);
  const file = await fileIo.open(path,
    fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC);
  try {
    await fileIo.write(file.fd, exact);
  } finally {
    try {
      await fileIo.close(file);
    } catch (err) {
      // 句柄可能已失效
    }
  }
}

async function thumbFileName(kind: string, id: string): Promise<string> {
  const digest = await sha256Hex([utf8Encode(`${kind}:${id}`)]);
  return `${digest}.jpg`;
}

export class PcMediaCache {
  /** 读取缓存的相册/结果列表；文件缺失或损坏时返回空数组。 */
  static async loadItems(context: common.UIAbilityContext,
    kind: string): Promise<PcMediaItem[]> {
    if (!isCacheKind(kind)) {
      return [];
    }
    const bytes = await readBytes(listPath(context, kind));
    if (bytes === null || bytes.length === 0) {
      return [];
    }
    try {
      const parsed = JSON.parse(utf8Decode(bytes)) as CachedMediaList;
      const list = parsed.items;
      if (list === undefined || !Array.isArray(list)) {
        return [];
      }
      const result: PcMediaItem[] = [];
      for (let i = 0; i < list.length && result.length < P2P_MAX_ALBUM_ITEMS; i++) {
        const item = list[i];
        if (item === null || item === undefined) {
          continue;
        }
        const id = typeof item.id === 'string' ? item.id.trim() : '';
        if (id.length === 0 || id.length > 1024 || id.indexOf('..') >= 0) {
          continue;
        }
        const size = typeof item.size === 'number' && Number.isFinite(item.size)
          ? Math.floor(item.size) : 0;
        if (size <= 0 || size > P2P_MAX_RESULT_BYTES) {
          continue;
        }
        const rawName = typeof item.name === 'string' ? item.name.trim() : '';
        const media = new PcMediaItem();
        media.kind = kind;
        media.id = id;
        media.name = rawName.length > 0
          ? (rawName.length <= 180 ? rawName : rawName.substring(0, 180)) : id;
        media.size = size;
        media.isVideo = item.isVideo === true;
        media.modifiedMs = typeof item.modifiedMs === 'number' &&
          Number.isFinite(item.modifiedMs) ? Math.floor(item.modifiedMs) : 0;
        result.push(media);
      }
      return result;
    } catch (err) {
      return [];
    }
  }

  /** 保存相册/结果列表；空列表也会写回，避免旧缓存残留。失败不影响在线浏览。 */
  static async saveItems(context: common.UIAbilityContext, kind: string,
    items: PcMediaItem[]): Promise<void> {
    if (!isCacheKind(kind)) {
      return;
    }
    try {
      await ensureDir(rootDir(context));
      const list = new CachedMediaList();
      const limit = Math.min(items.length,
        kind === 'result' ? 200 : P2P_MAX_ALBUM_ITEMS);
      for (let i = 0; i < limit; i++) {
        const item = items[i];
        const cached = new CachedMediaItem();
        cached.id = item.id;
        cached.name = item.name;
        cached.size = item.size;
        cached.isVideo = item.isVideo;
        cached.modifiedMs = item.modifiedMs;
        list.items.push(cached);
      }
      const text = JSON.stringify(list);
      const bytes = utf8Encode(text);
      await writeBytes(listPath(context, kind), bytes);
    } catch (err) {
      // 缓存失败不影响在线浏览
    }
  }

  /** 读取缩略图；不存在或超过 2 MB 时返回 null。 */
  static async loadThumb(context: common.UIAbilityContext, kind: string,
    id: string): Promise<Uint8Array | null> {
    if (!isCacheKind(kind) || id.length === 0) {
      return null;
    }
    try {
      const name = await thumbFileName(kind, id);
      const bytes = await readBytes(`${thumbDir(context)}/${name}`);
      if (bytes === null || bytes.length === 0 || bytes.length > 2 * 1024 * 1024) {
        return null;
      }
      return bytes;
    } catch (err) {
      return null;
    }
  }

  /** 保存缩略图；仅保留最近 256 张，按最后修改时间淘汰。 */
  static async saveThumb(context: common.UIAbilityContext, kind: string, id: string,
    bytes: Uint8Array): Promise<void> {
    if (!isCacheKind(kind) || id.length === 0 || bytes.length === 0 ||
      bytes.length > 2 * 1024 * 1024) {
      return;
    }
    try {
      await ensureDir(thumbDir(context));
      const name = await thumbFileName(kind, id);
      await writeBytes(`${thumbDir(context)}/${name}`, bytes);
      await PcMediaCache.trimThumbs(context);
    } catch (err) {
      // 缓存失败不影响在线浏览
    }
  }

  private static async trimThumbs(context: common.UIAbilityContext): Promise<void> {
    try {
      const dir = thumbDir(context);
      const names = await fileIo.listFile(dir);
      if (names.length <= THUMB_TRIM_LIMIT) {
        return;
      }
      const entries: ThumbEntry[] = [];
      for (let i = 0; i < names.length; i++) {
        const path = `${dir}/${names[i]}`;
        try {
          const stat = await fileIo.stat(path);
          entries.push(new ThumbEntry(path, stat.mtime));
        } catch (err) {
          // 单个文件读取失败不影响其他项
        }
      }
      entries.sort((a: ThumbEntry, b: ThumbEntry): number => a.mtime - b.mtime);
      const removeCount = entries.length - THUMB_TRIM_LIMIT;
      for (let i = 0; i < removeCount; i++) {
        try {
          await fileIo.unlink(entries[i].path);
        } catch (err) {
          // 文件可能已被清理
        }
      }
    } catch (err) {
      // 目录不存在或不可读
    }
  }
}

class ThumbEntry {
  path: string;
  mtime: number;

  constructor(path: string, mtime: number) {
    this.path = path;
    this.mtime = mtime;
  }
}
