import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { Logger } from './Logger';

/**
 * 应用设置持久化（Preferences）。
 *
 * 设计要点：
 * - 内存缓存 + 异步落盘：UI 读取同步、立即生效，写入失败只记录日志，不阻塞交互；
 * - 只存小体积配置（主题、强调色、网格列数、默认导出、最近搜索、LUT 收藏），不存媒体数据；
 * - 初始化只执行一次，多个页面重复调用会复用同一个 Promise，避免并发创建 Preferences 实例。
 */
const PREF_NAME: string = 'lumagallery_settings_v1';
const KEY_THEME_MODE: string = 'themeMode';
const KEY_ACCENT: string = 'accentId';
const KEY_GRID_COLUMNS: string = 'gridColumns';
const KEY_DEFAULT_FORMAT: string = 'defaultExportFormat';
const KEY_DEFAULT_QUALITY: string = 'defaultExportQuality';
const KEY_RECENT_SEARCH: string = 'recentSearches';
const KEY_LUT_FAVORITES: string = 'lutFavorites';
const MAX_RECENT_SEARCH: number = 8;

export class Settings {
  private static store: preferences.Preferences | null = null;
  private static cache: Map<string, string> = new Map<string, string>();
  private static loading: Promise<void> | null = null;
  private static loaded: boolean = false;

  /** 初始化；失败时使用内存默认值，应用仍可用。 */
  static init(context: common.UIAbilityContext): Promise<void> {
    if (Settings.loaded) {
      return Promise.resolve();
    }
    if (Settings.loading !== null) {
      return Settings.loading;
    }
    Settings.loading = Settings.load(context);
    return Settings.loading;
  }

  private static async load(context: common.UIAbilityContext): Promise<void> {
    try {
      const store = await preferences.getPreferences(context, PREF_NAME);
      Settings.store = store;
      await Settings.reload(store);
      Settings.loaded = true;
      try {
        AppStorage.setOrCreate<number>('gridColumns', Settings.getGridColumns());
      } catch (err) {
        // AppStorage 不可用时页面直接读 Settings
      }
      Logger.info('设置已加载');
    } catch (err) {
      Logger.warn('设置加载失败，使用默认值');
    } finally {
      Settings.loading = null;
    }
  }

  private static async reload(store: preferences.Preferences): Promise<void> {
    const keys: string[] = [
      KEY_THEME_MODE, KEY_ACCENT, KEY_GRID_COLUMNS, KEY_DEFAULT_FORMAT,
      KEY_DEFAULT_QUALITY, KEY_RECENT_SEARCH, KEY_LUT_FAVORITES
    ];
    for (let i = 0; i < keys.length; i++) {
      try {
        const value = await store.get(keys[i], '');
        if (typeof value === 'string' && value.length > 0) {
          Settings.cache.set(keys[i], value);
        } else if (typeof value === 'number' && Number.isFinite(value)) {
          Settings.cache.set(keys[i], `${value}`);
        }
      } catch (err) {
        // 单个键失败不影响其他设置
      }
    }
  }

  private static put(key: string, value: string): void {
    Settings.cache.set(key, value);
    const store = Settings.store;
    if (store === null) {
      return;
    }
    try {
      store.put(key, value).then(() => {
        return store.flush();
      }).catch((err: Error) => {
        Logger.warn(`设置写入失败 ${key}`);
      });
    } catch (err) {
      Logger.warn(`设置写入异常 ${key}`);
    }
  }

  static getString(key: string, fallback: string): string {
    const value = Settings.cache.get(key);
    return value !== undefined && value.length > 0 ? value : fallback;
  }

  static getNumber(key: string, fallback: number): number {
    const raw = Settings.cache.get(key);
    if (raw === undefined || raw.length === 0) {
      return fallback;
    }
    const parsed = Number(raw);
    return Number.isFinite(parsed) ? parsed : fallback;
  }

  // ---------------- 主题 ----------------

  static getThemeMode(): string {
    return Settings.getString(KEY_THEME_MODE, 'system');
  }

  static setThemeMode(mode: string): void {
    Settings.put(KEY_THEME_MODE, mode);
  }

  static getAccentId(): string {
    return Settings.getString(KEY_ACCENT, 'cyan');
  }

  static setAccentId(id: string): void {
    Settings.put(KEY_ACCENT, id);
  }

  // ---------------- 网格与导出 ----------------

  /** 0 表示自动（按屏幕宽度选 3/4 列）；2–5 为手动列数。 */
  static getGridColumns(): number {
    const value = Settings.getNumber(KEY_GRID_COLUMNS, 0);
    if (value < 0 || value > 5) {
      return 0;
    }
    return Math.floor(value);
  }

  static setGridColumns(columns: number): void {
    const safe = Math.max(0, Math.min(5, Math.floor(columns)));
    Settings.put(KEY_GRID_COLUMNS, `${safe}`);
    try {
      AppStorage.setOrCreate<number>('gridColumns', safe);
    } catch (err) {
      // AppStorage 不可用时仅持久化
    }
  }

  static getDefaultFormat(): string {
    const value = Settings.getString(KEY_DEFAULT_FORMAT, 'jpeg');
    return value === 'png' || value === 'webp' ? value : 'jpeg';
  }

  static setDefaultFormat(format: string): void {
    Settings.put(KEY_DEFAULT_FORMAT, format === 'png' || format === 'webp' ? format : 'jpeg');
  }

  static getDefaultQuality(): number {
    const value = Settings.getNumber(KEY_DEFAULT_QUALITY, 92);
    return Math.max(40, Math.min(100, Math.round(value)));
  }

  static setDefaultQuality(quality: number): void {
    const safe = Math.max(40, Math.min(100, Math.round(Number.isFinite(quality) ? quality : 92)));
    Settings.put(KEY_DEFAULT_QUALITY, `${safe}`);
  }

  // ---------------- 最近搜索 ----------------

  static getRecentSearches(): string[] {
    return Settings.parseStringArray(Settings.cache.get(KEY_RECENT_SEARCH));
  }

  static addRecentSearch(keyword: string): void {
    const trimmed = keyword.trim();
    if (trimmed.length === 0 || trimmed.length > 60) {
      return;
    }
    const current = Settings.getRecentSearches();
    const next: string[] = [trimmed];
    for (let i = 0; i < current.length && next.length < MAX_RECENT_SEARCH; i++) {
      if (current[i] !== trimmed) {
        next.push(current[i]);
      }
    }
    Settings.put(KEY_RECENT_SEARCH, JSON.stringify(next));
  }

  static clearRecentSearches(): void {
    Settings.put(KEY_RECENT_SEARCH, '[]');
  }

  // ---------------- LUT 收藏 ----------------

  static getLutFavorites(): string[] {
    return Settings.parseStringArray(Settings.cache.get(KEY_LUT_FAVORITES));
  }

  static isLutFavorite(id: string): boolean {
    const list = Settings.getLutFavorites();
    return list.indexOf(id) >= 0;
  }

  static toggleLutFavorite(id: string): boolean {
    const current = Settings.getLutFavorites();
    const next: string[] = [];
    let added = false;
    for (let i = 0; i < current.length; i++) {
      if (current[i] === id) {
        added = true;
      } else {
        next.push(current[i]);
      }
    }
    const willAdd = !added;
    if (willAdd) {
      next.push(id);
    }
    Settings.put(KEY_LUT_FAVORITES, JSON.stringify(next));
    return willAdd;
  }

  private static parseStringArray(raw: string | undefined): string[] {
    if (raw === undefined || raw.length === 0) {
      return [];
    }
    try {
      const parsed = JSON.parse(raw) as string[];
      if (!Array.isArray(parsed)) {
        return [];
      }
      const result: string[] = [];
      for (let i = 0; i < parsed.length && result.length < 100; i++) {
        if (typeof parsed[i] === 'string' && parsed[i].length > 0 && parsed[i].length <= 60) {
          result.push(parsed[i]);
        }
      }
      return result;
    } catch (err) {
      return [];
    }
  }
}
