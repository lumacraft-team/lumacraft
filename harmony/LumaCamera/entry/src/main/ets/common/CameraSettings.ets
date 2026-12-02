import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { Logger } from './Log';

/**
 * 相机设置持久化（Preferences）。
 *
 * 只保存小体积偏好（拍摄比例、拍摄信息、网格、陀螺仪、LUT、EV、闪光灯、简易模式），
 * 不保存照片数据。默认值与 Android CameraSettingsStore 对齐：LUT=identity、强度=1.0、
 * 网格=关、闪光=AUTO、EV=0、简易模式=关。
 * 读取失败/权限拒绝/存储不可用时回退默认值并记录日志，绝不阻塞相机启动；
 * 写入使用异步 flush，UI 先更新内存缓存，失败只降级为“本次会话有效”。
 */
const TAG: string = 'CameraSettings';
const PREF_NAME: string = 'lumacamera_settings_v1';

export const KEY_SELECTED_ASPECT: string = 'selectedAspect';
export const KEY_SHOW_CAPTURE_INFO: string = 'showCaptureInfo';
export const KEY_GRID_ENABLED: string = 'gridEnabled';
export const KEY_GYRO_ENABLED: string = 'gyroEnabled';
export const KEY_LEVEL_ENABLED: string = 'levelEnabled';
export const KEY_LUT_ID: string = 'lutId';
export const KEY_LUT_STRENGTH: string = 'lutStrength';
export const KEY_LUT_ENABLED: string = 'lutEnabled';
export const KEY_EV: string = 'evValue';
export const KEY_FLASH_MODE: string = 'flashMode';
export const KEY_SIMPLE_MODE: string = 'simpleMode';
/** AI 自动滤镜：拍摄后端侧分析成片并自动套用 LUT 副本（非实时预览）。 */
export const KEY_AI_FILTER: string = 'aiFilterEnabled';
/** 本地自动优化：拍摄后按 EXIF/传感器参数另存 `_AUTO` 副本（原图只读），默认开启。 */
export const KEY_AUTO_OPTIMIZE: string = 'autoOptimizeEnabled';

/** 与 Android CameraSettingsStore 对齐的默认 LUT（原始/无调色）。 */
export const DEFAULT_LUT_ID: string = 'identity';

export class CameraSettings {
  private static store: preferences.Preferences | null = null;
  private static cache: Map<string, string> = new Map<string, string>();
  private static loading: Promise<void> | null = null;
  private static loaded: boolean = false;

  /** 幂等初始化；多个入口重复调用复用同一个 Promise。失败后使用内存默认值。 */
  static init(context: common.UIAbilityContext): Promise<void> {
    if (CameraSettings.loaded) {
      return Promise.resolve();
    }
    if (CameraSettings.loading !== null) {
      return CameraSettings.loading;
    }
    CameraSettings.loading = CameraSettings.load(context);
    return CameraSettings.loading;
  }

  private static async load(context: common.UIAbilityContext): Promise<void> {
    try {
      const store = await preferences.getPreferences(context, PREF_NAME);
      CameraSettings.store = store;
      const keys: string[] = [
        KEY_SELECTED_ASPECT, KEY_SHOW_CAPTURE_INFO, KEY_GRID_ENABLED, KEY_GYRO_ENABLED, KEY_LEVEL_ENABLED,
        KEY_LUT_ID, KEY_LUT_STRENGTH, KEY_LUT_ENABLED, KEY_EV, KEY_FLASH_MODE,
        KEY_SIMPLE_MODE, KEY_AI_FILTER, KEY_AUTO_OPTIMIZE
      ];
      for (let i = 0; i < keys.length; i++) {
        try {
          const value = await store.get(keys[i], '');
          if (typeof value === 'string' && value.length > 0) {
            CameraSettings.cache.set(keys[i], value);
          }
        } catch (err) {
          // 单个键读取失败不影响其他设置
        }
      }
      Logger.info(TAG, '相机设置已加载');
    } catch (err) {
      Logger.warn(TAG, '相机设置加载失败，使用默认值');
    } finally {
      CameraSettings.loaded = true;
      CameraSettings.loading = null;
    }
  }

  static getString(key: string, fallback: string): string {
    const value: string | undefined = CameraSettings.cache.get(key);
    return value !== undefined && value.length > 0 ? value : fallback;
  }

  static getBoolean(key: string, fallback: boolean): boolean {
    const value: string | undefined = CameraSettings.cache.get(key);
    if (value === '1') {
      return true;
    }
    if (value === '0') {
      return false;
    }
    return fallback;
  }

  /** 读取数值偏好（LUT 强度、EV、闪光灯模式）；非法/缺失时回退，避免脏数据影响启动。 */
  static getNumber(key: string, fallback: number): number {
    const value: string | undefined = CameraSettings.cache.get(key);
    if (value === undefined || value.length === 0) {
      return fallback;
    }
    const parsed: number = Number(value);
    return Number.isFinite(parsed) ? parsed : fallback;
  }

  static setString(key: string, value: string): void {
    if (!value || value.length === 0) {
      return;
    }
    CameraSettings.put(key, value);
  }

  static setBoolean(key: string, value: boolean): void {
    CameraSettings.put(key, value ? '1' : '0');
  }

  static setNumber(key: string, value: number): void {
    if (!Number.isFinite(value)) {
      return;
    }
    CameraSettings.put(key, value.toString());
  }

  private static put(key: string, value: string): void {
    CameraSettings.cache.set(key, value);
    const store: preferences.Preferences | null = CameraSettings.store;
    if (store === null) {
      // 初始化失败时仅保留内存值，避免高频重试阻塞 UI。
      return;
    }
    try {
      store.put(key, value).then(() => {
        return store.flush();
      }).catch((err: Error) => {
        Logger.warn(TAG, `相机设置写入失败：${key}`);
      });
    } catch (err) {
      Logger.warn(TAG, `相机设置写入异常：${key}`);
    }
  }
}
