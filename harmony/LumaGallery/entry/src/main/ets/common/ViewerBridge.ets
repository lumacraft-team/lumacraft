import { MediaEntry } from './Types';

/** 查看器最多携带的相邻条目数量，避免 AppStorage/静态桥接常驻大对象。 */
const MAX_BRIDGE_ITEMS: number = 500;

/**
 * 相册网格 → 查看器的进程内桥接。
 * 为什么不用 router 参数传完整数组：URI 数组可能数百条，序列化开销大且存在大小限制；
 * 同一进程内用静态桥接更稳，router 参数只作为冷启动兜底。
 */
export class ViewerBridge {
  private static entries: MediaEntry[] = [];
  private static currentIndex: number = 0;

  static set(entries: MediaEntry[], index: number): void {
    if (!entries || entries.length === 0) {
      ViewerBridge.clear();
      return;
    }
    const safeIndex = Math.min(entries.length - 1, Math.max(0, Math.floor(index)));
    let start = Math.max(0, safeIndex - Math.floor(MAX_BRIDGE_ITEMS / 2));
    let end = Math.min(entries.length, start + MAX_BRIDGE_ITEMS);
    start = Math.max(0, end - MAX_BRIDGE_ITEMS);

    const copy: MediaEntry[] = [];
    for (let i = start; i < end; i++) {
      copy.push(entries[i]);
    }
    ViewerBridge.entries = copy;
    ViewerBridge.currentIndex = safeIndex - start;
  }

  static getAll(): MediaEntry[] {
    return ViewerBridge.entries;
  }

  static getIndex(): number {
    return ViewerBridge.currentIndex;
  }

  static current(): MediaEntry | undefined {
    if (ViewerBridge.currentIndex < 0 || ViewerBridge.currentIndex >= ViewerBridge.entries.length) {
      return undefined;
    }
    return ViewerBridge.entries[ViewerBridge.currentIndex];
  }

  static setIndex(index: number): void {
    if (index >= 0 && index < ViewerBridge.entries.length) {
      ViewerBridge.currentIndex = index;
    }
  }

  static indexOf(uri: string): number {
    for (let i = 0; i < ViewerBridge.entries.length; i++) {
      if (ViewerBridge.entries[i].uri === uri) {
        return i;
      }
    }
    return -1;
  }

  static next(): MediaEntry | undefined {
    if (ViewerBridge.currentIndex + 1 < ViewerBridge.entries.length) {
      ViewerBridge.currentIndex++;
      return ViewerBridge.entries[ViewerBridge.currentIndex];
    }
    return undefined;
  }

  static prev(): MediaEntry | undefined {
    if (ViewerBridge.currentIndex > 0) {
      ViewerBridge.currentIndex--;
      return ViewerBridge.entries[ViewerBridge.currentIndex];
    }
    return undefined;
  }

  /** 删除成功后移除桥接中的条目，避免查看器滑动到已删除 URI。 */
  static removeByUri(uri: string): void {
    const index = ViewerBridge.indexOf(uri);
    if (index < 0) {
      return;
    }
    const copy: MediaEntry[] = [];
    for (let i = 0; i < ViewerBridge.entries.length; i++) {
      if (i !== index) {
        copy.push(ViewerBridge.entries[i]);
      }
    }
    ViewerBridge.entries = copy;
    if (ViewerBridge.currentIndex >= copy.length) {
      ViewerBridge.currentIndex = Math.max(0, copy.length - 1);
    }
  }

  static clear(): void {
    ViewerBridge.entries = [];
    ViewerBridge.currentIndex = 0;
  }
}
