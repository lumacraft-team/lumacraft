import { MediaEntry } from './Types';

/** 多选 → 对比/批量页的进程内桥接；只保留 URI 等轻量元数据。 */
const MAX_SELECTION: number = 300;

export class SelectionBridge {
  private static items: MediaEntry[] = [];

  static set(entries: MediaEntry[]): void {
    const copy: MediaEntry[] = [];
    if (entries !== undefined && entries !== null) {
      for (let i = 0; i < entries.length && copy.length < MAX_SELECTION; i++) {
        copy.push(entries[i]);
      }
    }
    SelectionBridge.items = copy;
  }

  static peek(): MediaEntry[] {
    return SelectionBridge.items;
  }

  /** 读取并清空，避免下次进入时误用旧选择。 */
  static take(): MediaEntry[] {
    const copy = SelectionBridge.items;
    SelectionBridge.items = [];
    return copy;
  }

  static count(): number {
    return SelectionBridge.items.length;
  }

  static clear(): void {
    SelectionBridge.items = [];
  }
}
