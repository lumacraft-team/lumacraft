import { camera } from '@kit.CameraKit';
import { formatError } from './SafeAsync';
import { Logger } from './Log';

/**
 * HarmonyOS 相机能力探测与降级策略。
 *
 * 与 Android `DeviceCapabilities` 的目标一致：旗舰机尽量使用高分辨率与完整能力，
 * 中低端机自动降低预览分辨率、隐藏不可用控件，任何探测失败都不能导致相机页崩溃。
 *
 * 已知限制（TODO）：
 * - ArkTS 侧没有直接等价于 Android `INFO_SUPPORTED_HARDWARE_LEVEL` / GLES 版本 / memoryClass
 *   的公开 API，这里用「最大拍照像素 + 最大预览宽度」做保守分档（A/B/C），并不代表真实芯片档位。
 *   后续可通过 `deviceInfo`、`graphics.display` 扩展或由 Native 层上报更准确的 GPU 信息。
 * - 手动 ISO / 快门受 API 12 限制不可用（ManualIso/ManualExposure 为 API 24+），
 *   UI 显示禁用原因；白平衡只提供预设模式，EV/对焦按设备能力开放。
 *   `CameraManualController` 的预留说明见 README。
 */
const TAG: string = 'CameraCapabilities';
/**
 * 拍照像素预算（48MP）：所有拍摄比例（含“原画”）共用同一上限。
 * 108MP 档位会显著放大解码/保存峰值内存并增加 OOM 风险，因此不进入会话选择；
 * UI 的“原画”文案必须说明这是“内存预算内最高 JPEG”，而不是无条件设备最高像素。
 */
export const MAX_PHOTO_PIXELS: number = 48000000;
/** 与 Android `matchesAspect()` 一致的宽高比容差（3.5%）。 */
const ASPECT_TOLERANCE: number = 0.035;
/** 非原画比例的最小长边，避免选中 320×240 之类的小档位。 */
const MIN_ASPECT_LONG_EDGE: number = 1280;
/** 1:1 档位放宽长边门槛：部分设备只提供 1080×1080，不应被 1280 规则误判不可用。 */
const MIN_SQUARE_LONG_EDGE: number = 1024;

/**
 * 拍摄比例定义，与 Android `PhotoAspect` 的 key/label 对齐。
 * ratio 为 0 表示“原画”（设备在 48MP 内存预算内的最高 JPEG 分辨率，不是 RAW）。
 */
export class PhotoAspectSpec {
  readonly key: string;
  readonly label: string;
  readonly ratio: number;

  constructor(key: string, label: string, ratio: number) {
    this.key = key;
    this.label = label;
    this.ratio = ratio;
  }
}

/** UI 固定展示的五种比例；设备缺少对应拍照档位时禁用并说明。 */
export const PHOTO_ASPECTS: Array<PhotoAspectSpec> = [
  new PhotoAspectSpec('original', '原画', 0),
  new PhotoAspectSpec('4_3', '4:3', 4 / 3),
  new PhotoAspectSpec('16_9', '16:9', 16 / 9),
  new PhotoAspectSpec('1_1', '1:1', 1),
  new PhotoAspectSpec('3_2', '3:2', 3 / 2)
];

/**
 * 硬件防抖探测结果。
 * API 12 的 `PhotoSession` 没有 Stabilization 接口，无法在拍照会话查询 EIS/OIS；
 * 这里如实返回不可用原因，UI 禁用开关并说明，不伪造能力。
 */
export class StabilizationReport {
  readonly supported: boolean;
  readonly note: string;

  constructor(supported: boolean, note: string) {
    this.supported = supported;
    this.note = note;
  }
}

export class StabilizationProbe {
  /**
   * 硬件防抖能力探测。
   *
   * TODO(录像版本)：Camera Kit 的 `VideoSession.isVideoStabilizationModeSupported()` /
   * `setVideoStabilizationMode()`（API 11+）依赖包含 VideoOutput 的会话；等录像落地后，
   * 在 VideoSession 配置完成后查询并允许开关。
   * TODO(API 24+)：`PhotoSession` 的 OIS 查询/设置（isOISSupported/setOISMode）在 API 24
   * 才公开，本工程 compatibleSdkVersion 为 12，不能引用。
   */
  static probe(): StabilizationReport {
    return new StabilizationReport(false,
      '当前 Camera Kit（API 12）拍照会话无法查询防抖能力；硬件防抖由系统自动启用');
  }
}

/**
 * 一次能力探测的结果快照。相机页只依赖该对象，不直接散落读取 CameraManager，
 * 便于出错时回退与在 UI 上展示降级原因。
 */
export class CameraCapabilityReport {
  readonly cameras: Array<camera.CameraDevice>;
  readonly hasBack: boolean;
  readonly hasFront: boolean;
  readonly tier: string;
  readonly previewTargetWidth: number;
  readonly maxPhotoPixels: number;
  readonly degraded: boolean;
  readonly note: string;

  constructor(cameras: Array<camera.CameraDevice>, hasBack: boolean, hasFront: boolean, tier: string,
    previewTargetWidth: number, maxPhotoPixels: number, degraded: boolean, note: string) {
    this.cameras = cameras;
    this.hasBack = hasBack;
    this.hasFront = hasFront;
    this.tier = tier;
    this.previewTargetWidth = previewTargetWidth;
    this.maxPhotoPixels = maxPhotoPixels;
    this.degraded = degraded;
    this.note = note;
  }

  findCamera(position: camera.CameraPosition): camera.CameraDevice | undefined {
    for (let i = 0; i < this.cameras.length; i++) {
      const device: camera.CameraDevice = this.cameras[i];
      if (device.cameraPosition === position) {
        return device;
      }
    }
    return undefined;
  }
}

export class CameraCapabilities {
  /**
   * 探测所有摄像头并汇总能力。
   * 单个摄像头能力读取失败时跳过该摄像头，不影响其他摄像头；全部失败时返回 degraded 报告。
   */
  static probe(manager: camera.CameraManager): CameraCapabilityReport {
    let cameras: Array<camera.CameraDevice> = [];
    try {
      cameras = manager.getSupportedCameras();
    } catch (error) {
      Logger.error(TAG, `getSupportedCameras 失败：${formatError(error as Object)}`);
    }
    if (cameras === undefined) {
      cameras = [];
    }

    let hasBack: boolean = false;
    let hasFront: boolean = false;
    let maxPhotoPixels: number = 0;
    let maxPreviewWidth: number = 0;
    for (let i = 0; i < cameras.length; i++) {
      const device: camera.CameraDevice = cameras[i];
      if (device.cameraPosition === camera.CameraPosition.CAMERA_POSITION_BACK) {
        hasBack = true;
      }
      if (device.cameraPosition === camera.CameraPosition.CAMERA_POSITION_FRONT) {
        hasFront = true;
      }
      const capability: camera.CameraOutputCapability | undefined = CameraCapabilities.getOutputCapability(manager, device);
      if (capability === undefined) {
        continue;
      }
      const photoProfiles: Array<camera.Profile> = capability.photoProfiles;
      if (photoProfiles !== undefined) {
        for (let p = 0; p < photoProfiles.length; p++) {
          const area: number = photoProfiles[p].size.width * photoProfiles[p].size.height;
          if (area > maxPhotoPixels) {
            maxPhotoPixels = area;
          }
        }
      }
      const previewProfiles: Array<camera.Profile> = capability.previewProfiles;
      if (previewProfiles !== undefined) {
        for (let p = 0; p < previewProfiles.length; p++) {
          if (previewProfiles[p].size.width > maxPreviewWidth) {
            maxPreviewWidth = previewProfiles[p].size.width;
          }
        }
      }
    }

    let tier: string = 'C';
    if (maxPhotoPixels >= 10000000 && maxPreviewWidth >= 1920) {
      tier = 'A';
    } else if (maxPhotoPixels >= 4000000 || maxPreviewWidth >= 1280) {
      tier = 'B';
    }
    const previewTargetWidth: number = tier === 'A' ? 1920 : 1280;
    const degraded: boolean = cameras.length === 0 || maxPhotoPixels === 0 || maxPreviewWidth === 0;
    let note: string = `${tier} 档 · 预览目标 ${previewTargetWidth}px`;
    if (cameras.length === 0) {
      note = '未检测到可用摄像头';
    } else if (degraded) {
      note = '相机能力信息不完整，已启用保守配置';
    }
    if (degraded) {
      Logger.warn(TAG, note);
    }
    return new CameraCapabilityReport(cameras, hasBack, hasFront, tier, previewTargetWidth,
      maxPhotoPixels, degraded, note);
  }

  /**
   * 读取输出能力：优先使用带 SceneMode 的新接口；旧设备/旧版本回退到单参数接口。
   * 两者都失败时返回 undefined，由调用方决定错误页或降级。
   */
  static getOutputCapability(manager: camera.CameraManager,
    device: camera.CameraDevice): camera.CameraOutputCapability | undefined {
    try {
      return manager.getSupportedOutputCapability(device, camera.SceneMode.NORMAL_PHOTO);
    } catch (error) {
      Logger.warn(TAG, `按 SceneMode 读取输出能力失败，尝试兼容接口：${formatError(error as Object)}`);
    }
    try {
      // 兼容旧接口；API 12 仍保留，仅标记 deprecated。
      return manager.getSupportedOutputCapability(device);
    } catch (error) {
      Logger.error(TAG, `读取相机输出能力失败：${formatError(error as Object)}`);
      return undefined;
    }
  }

  /**
   * 优先选择与拍照分辨率宽高比一致的预览档位，避免部分设备在 commitConfig 时
   * 因预览/拍照流宽高比不一致而返回 7400201。找不到匹配比例时退回普通选择逻辑。
   */
  static pickPreviewProfileForPhoto(profiles: Array<camera.Profile>, targetWidth: number,
    photoProfile: camera.Profile | undefined): camera.Profile | undefined {
    if (photoProfile === undefined || profiles === undefined || profiles.length === 0) {
      return CameraCapabilities.pickPreviewProfile(profiles, targetWidth);
    }
    const targetRatio: number = photoProfile.size.width / photoProfile.size.height;
    let best: camera.Profile | undefined = undefined;
    let bestArea: number = 0;
    for (let i = 0; i < profiles.length; i++) {
      const profile: camera.Profile = profiles[i];
      const ratio: number = profile.size.width / profile.size.height;
      if (Math.abs(ratio - targetRatio) > 0.02) {
        continue;
      }
      const area: number = profile.size.width * profile.size.height;
      if (profile.size.width <= targetWidth && area > bestArea) {
        best = profile;
        bestArea = area;
      }
    }
    if (best !== undefined) {
      return best;
    }
    return CameraCapabilities.pickPreviewProfile(profiles, targetWidth);
  }

  /**
   * 选择预览分辨率：在不超过目标宽度（按宽度近似 16:9/4:3）的档位里选面积最大者；
   * 如果所有档位都高于目标（少见），选择面积最小者，保证低端设备能启动而不是直接失败。
   */
  static pickPreviewProfile(profiles: Array<camera.Profile>, targetWidth: number): camera.Profile | undefined {
    if (profiles === undefined || profiles.length === 0) {
      return undefined;
    }
    let best: camera.Profile | undefined = undefined;
    let bestArea: number = 0;
    let fallback: camera.Profile = profiles[0];
    let fallbackArea: number = fallback.size.width * fallback.size.height;
    for (let i = 0; i < profiles.length; i++) {
      const profile: camera.Profile = profiles[i];
      if (profile === undefined) {
        continue;
      }
      const area: number = profile.size.width * profile.size.height;
      if (area < fallbackArea) {
        fallback = profile;
        fallbackArea = area;
      }
      if (profile.size.width <= targetWidth && area > bestArea) {
        best = profile;
        bestArea = area;
      }
    }
    return best !== undefined ? best : fallback;
  }

  /**
   * 选择拍照分辨率：优先最大但不超过 48MP（防止超大图导致内存与编码压力）；
   * 如果设备只报告了更大的档位（例如仅 108MP），选择其中最小的可用档位。
   * 该函数的预算规则同时被 `resolvePhotoProfileForAspect()` 复用，保证“原画”和
   * 4:3/16:9/1:1/3:2 不会出现像素预算不一致。
   */
  static pickPhotoProfile(profiles: Array<camera.Profile>): camera.Profile | undefined {
    if (profiles === undefined || profiles.length === 0) {
      return undefined;
    }
    let best: camera.Profile | undefined = undefined;
    let bestArea: number = 0;
    let fallback: camera.Profile = profiles[0];
    let fallbackArea: number = fallback.size.width * fallback.size.height;
    for (let i = 0; i < profiles.length; i++) {
      const profile: camera.Profile = profiles[i];
      if (profile === undefined) {
        continue;
      }
      const area: number = profile.size.width * profile.size.height;
      if (area < fallbackArea) {
        fallback = profile;
        fallbackArea = area;
      }
      if (area <= MAX_PHOTO_PIXELS && area > bestArea) {
        best = profile;
        bestArea = area;
      }
    }
    return best !== undefined ? best : fallback;
  }

  /** 按 key 查找比例定义；未知 key 回退“原画”，保证 UI 不出现空标签。 */
  static findAspectSpec(key: string): PhotoAspectSpec {
    for (let i = 0; i < PHOTO_ASPECTS.length; i++) {
      if (PHOTO_ASPECTS[i].key === key) {
        return PHOTO_ASPECTS[i];
      }
    }
    return PHOTO_ASPECTS[0];
  }

  /**
   * 按拍摄比例选择拍照档位：原画沿用 `pickPhotoProfile()`；
   * 其他比例只接受“长边达标且面积不超过 48MP”的档位，并取面积最大者。
   * 1:1 使用更低的长边门槛（1024），避免 1080×1080 档被误判不可用；
   * 找不到时返回 undefined，由调用方把比例标为“不可用”，不得回退到错误比例。
   */
  static resolvePhotoProfileForAspect(profiles: Array<camera.Profile>,
    aspectKey: string): camera.Profile | undefined {
    const spec: PhotoAspectSpec = CameraCapabilities.findAspectSpec(aspectKey);
    if (spec.ratio <= 0) {
      return CameraCapabilities.pickPhotoProfile(profiles);
    }
    if (profiles === undefined || profiles.length === 0) {
      return undefined;
    }
    const minLongEdge: number = Math.abs(spec.ratio - 1) <= 0.02 ?
      MIN_SQUARE_LONG_EDGE : MIN_ASPECT_LONG_EDGE;
    let best: camera.Profile | undefined = undefined;
    let bestArea: number = 0;
    for (let i = 0; i < profiles.length; i++) {
      const profile: camera.Profile = profiles[i];
      if (profile === undefined || profile.size.width <= 0 || profile.size.height <= 0) {
        continue;
      }
      const area: number = profile.size.width * profile.size.height;
      // 像素预算统一：任何比例都不能绕过 48MP 上限。
      if (!Number.isFinite(area) || area <= 0 || area > MAX_PHOTO_PIXELS) {
        continue;
      }
      const longSide: number = Math.max(profile.size.width, profile.size.height);
      const shortSide: number = Math.min(profile.size.width, profile.size.height);
      if (longSide < minLongEdge || shortSide <= 0) {
        continue;
      }
      const actualRatio: number = longSide / shortSide;
      if (Math.abs(actualRatio - spec.ratio) > spec.ratio * ASPECT_TOLERANCE) {
        continue;
      }
      if (area > bestArea) {
        best = profile;
        bestArea = area;
      }
    }
    return best;
  }

  /** 当前设备/摄像头实际可用的比例 key 列表（用于禁用无档位的比例芯片）。 */
  static listAvailableAspects(profiles: Array<camera.Profile>): Array<string> {
    const result: Array<string> = [];
    for (let i = 0; i < PHOTO_ASPECTS.length; i++) {
      const spec: PhotoAspectSpec = PHOTO_ASPECTS[i];
      const profile: camera.Profile | undefined =
        CameraCapabilities.resolvePhotoProfileForAspect(profiles, spec.key);
      if (profile !== undefined) {
        result.push(spec.key);
      }
    }
    return result;
  }

  static profileMegapixels(profile: camera.Profile | undefined): number {
    if (profile === undefined) {
      return 0;
    }
    return Math.round(profile.size.width * profile.size.height / 1000000);
  }

  /** 顶部比例胶囊文案，例如 `4:3 · 12MP`；未就绪时只显示比例名。 */
  static aspectChipLabel(aspectKey: string, megapixels: number): string {
    const spec: PhotoAspectSpec = CameraCapabilities.findAspectSpec(aspectKey);
    return megapixels > 0 ? `${spec.label} · ${megapixels}MP` : spec.label;
  }

  static profileLabel(profile: camera.Profile | undefined): string {
    if (profile === undefined) {
      return '未知分辨率';
    }
    return `${profile.size.width}×${profile.size.height}`;
  }
}
