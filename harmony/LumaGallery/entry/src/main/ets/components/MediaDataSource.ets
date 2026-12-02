import { MediaEntry } from '../common/Types';

const EMPTY_MEDIA: MediaEntry = {
  uri: '',
  displayName: '',
  isVideo: false,
  dateAdded: 0,
  duration: 0,
  width: 0,
  height: 0,
  isFavorite: false,
  sizeBytes: 0
};

/** 照片网格数据源；所有变更显式通知 LazyForEach。 */
export class MediaDataSource implements IDataSource {
  private items: MediaEntry[] = [];
  private listeners: DataChangeListener[] = [];

  totalCount(): number {
    return this.items.length;
  }

  getData(index: number): Object {
    if (index < 0 || index >= this.items.length) {
      return EMPTY_MEDIA;
    }
    return this.items[index];
  }

  getItems(): MediaEntry[] {
    return this.items;
  }

  getItem(index: number): MediaEntry | undefined {
    if (index < 0 || index >= this.items.length) {
      return undefined;
    }
    return this.items[index];
  }

  setItems(items: MediaEntry[]): void {
    this.items = items.slice(0);
    this.notifyReload();
  }

  append(items: MediaEntry[]): void {
    if (items.length === 0) {
      return;
    }
    const start = this.items.length;
    for (let i = 0; i < items.length; i++) {
      this.items.push(items[i]);
    }
    this.listeners.forEach((listener: DataChangeListener) => {
      for (let i = 0; i < items.length; i++) {
        listener.onDataAdd(start + i);
      }
    });
  }

  clear(): void {
    this.items = [];
    this.notifyReload();
  }

  registerDataChangeListener(listener: DataChangeListener): void {
    if (this.listeners.indexOf(listener) < 0) {
      this.listeners.push(listener);
    }
  }

  unregisterDataChangeListener(listener: DataChangeListener): void {
    const index = this.listeners.indexOf(listener);
    if (index >= 0) {
      this.listeners.splice(index, 1);
    }
  }

  private notifyReload(): void {
    this.listeners.forEach((listener: DataChangeListener) => {
      listener.onDataReloaded();
    });
  }
}
