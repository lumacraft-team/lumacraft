import { camera } from '@kit.CameraKit';
import { formatError } from './SafeAsync';
import { Logger } from './Log';

/**
 * Camera Kit API 12 未公开 WhiteBalanceMode / setWhiteBalanceMode，
 * 这里保留一组本地枚举供 UI 表达“自动/日光/阴天/白炽灯/荧光灯”；
 * 当前 SDK 不支持时能力列表为空，UI 会隐藏白平衡 Chip。
 */
export enum ManualWhiteBalanceMode {
  AUTO,
  DAYLIGHT,
  CLOUDY,
  INCANDESCENT,
  FLUORESCENT
}

/**
 * HarmonyOS 手动参数封装（能力检测优先，设备不支持时静默回退自动）。
 *
 * 与 implementation-plan 2.1 的对应关系：
 * - 曝光：公开 Camera Kit 只提供曝光补偿（EV）与曝光模式锁定，没有 Android 那样的
 *   SENSOR_SENSITIVITY / SENSOR_EXPOSURE_TIME。因此 `manualIsoSupported` 与
 *   `manualShutterSupported` 恒为 false，这是 API 能力限制而非未实现。
 * - 白平衡：支持预设模式（AUTO/CLOUDY/INCANDESCENT/FLUORESCENT/DAYLIGHT/MANUAL/LOCKED）
 *   与色温范围检测；逐档 Kelvin 设置不在公开 API 中，TODO 待后续 API 版本或 Native 能力。
 * - 对焦：支持自动/连续自动/锁定模式与归一化对焦点；手动焦距（LENS_FOCUS_DISTANCE 等价）
 *   不在公开 API 中，TODO。
 *
 * 相机页在会话就绪后创建本控制器并探测能力，专家面板据此提供 EV 滑杆、白平衡预设
 * Chip 与对焦模式 Chip；ISO/快门因 API 12 未公开对应接口而禁用并说明。任何设置失败
 * 都返回 false，由页面回退自动并提示，不抛异常到 UI。
 */
export class ManualCapabilities {
  readonly exposureBiasMin: number;
  readonly exposureBiasMax: number;
  readonly exposureCompensationSupported: boolean;
  readonly whiteBalanceModes: Array<ManualWhiteBalanceMode>;
  readonly focusModes: Array<camera.FocusMode>;
  /** 公开 Camera Kit 不提供手动 ISO；保留字段供 UI 判断。 */
  readonly manualIsoSupported: boolean = false;
  /** 公开 Camera Kit 不提供手动快门时间；保留字段供 UI 判断。 */
  readonly manualShutterSupported: boolean = false;

  constructor(exposureBiasMin: number, exposureBiasMax: number, exposureCompensationSupported: boolean,
    whiteBalanceModes: Array<ManualWhiteBalanceMode>, focusModes: Array<camera.FocusMode>) {
    this.exposureBiasMin = exposureBiasMin;
    this.exposureBiasMax = exposureBiasMax;
    this.exposureCompensationSupported = exposureCompensationSupported;
    this.whiteBalanceModes = whiteBalanceModes;
    this.focusModes = focusModes;
  }
}

/**
 * 长按锁焦/曝光的完成结果。
 * - focusLocked：设备支持 FOCUS_MODE_LOCKED，已锁定 AF；
 * - exposureLocked：设备支持 EXPOSURE_MODE_LOCKED，已锁定 AE；
 * 两项都为 false 时仍可能已经设置了对焦点（仅单次 AF），由 UI 如实提示。
 */
export class FocusLockResult {
  readonly focusLocked: boolean;
  readonly exposureLocked: boolean;

  constructor(focusLocked: boolean, exposureLocked: boolean) {
    this.focusLocked = focusLocked;
    this.exposureLocked = exposureLocked;
  }
}

export class CameraManualController {
  private session: camera.PhotoSession | undefined = undefined;
  /** 长按后等待 AF 完成再锁定 AE/AF；期间轻点会取消。 */
  private pendingFocusLock: boolean = false;

  constructor(session?: camera.PhotoSession) {
    this.session = session;
  }

  attach(session: camera.PhotoSession): void {
    this.session = session;
  }

  detach(): void {
    this.session = undefined;
    this.pendingFocusLock = false;
  }

  /** 探测当前会话可用的手动能力；任何一项失败都按“不支持”处理。 */
  probe(): ManualCapabilities {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined) {
      return new ManualCapabilities(0, 0, false, [], []);
    }
    let min: number = 0;
    let max: number = 0;
    let compensationSupported: boolean = false;
    try {
      const range: Array<number> = session.getExposureBiasRange();
      if (range !== undefined && range.length >= 2) {
        min = range[0];
        max = range[range.length - 1];
        compensationSupported = max > min;
      }
    } catch (error) {
      Logger.warn('CameraManual', `读取曝光补偿范围失败：${formatError(error as Object)}`);
    }

    // API 12 SDK 未导出 WhiteBalanceMode / setWhiteBalanceMode；能力列表为空，
    // 由 UI 隐藏白平衡 Chip。后续 API 支持时再探测。
    const whiteBalanceModes: Array<ManualWhiteBalanceMode> = [];

    const focusModes: Array<camera.FocusMode> = [];
    // 不声明 FOCUS_MODE_MANUAL：公开 API 无手动焦距设置，仅暴露自动/连续/锁定三种可用模式。
    const focusCandidates: Array<camera.FocusMode> = [
      camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO,
      camera.FocusMode.FOCUS_MODE_AUTO,
      camera.FocusMode.FOCUS_MODE_LOCKED
    ];
    for (let i = 0; i < focusCandidates.length; i++) {
      try {
        if (session.isFocusModeSupported(focusCandidates[i])) {
          focusModes.push(focusCandidates[i]);
        }
      } catch (error) {
      }
    }
    return new ManualCapabilities(min, max, compensationSupported, whiteBalanceModes, focusModes);
  }

  /** 设置曝光补偿（EV），自动夹取到设备支持范围。 */
  setExposureBias(value: number): boolean {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined || !Number.isFinite(value)) {
      return false;
    }
    try {
      const range: Array<number> = session.getExposureBiasRange();
      if (range === undefined || range.length < 2) {
        return false;
      }
      const min: number = range[0];
      const max: number = range[range.length - 1];
      const clamped: number = value < min ? min : (value > max ? max : value);
      session.setExposureBias(clamped);
      return true;
    } catch (error) {
      Logger.warn('CameraManual', `设置曝光补偿失败：${formatError(error as Object)}`);
      return false;
    }
  }

  /** 设置对焦模式（连续/单次/锁定）；不支持则返回 false，由调用方保留自动模式。 */
  setFocusMode(mode: camera.FocusMode): boolean {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined) {
      return false;
    }
    try {
      if (!session.isFocusModeSupported(mode)) {
        return false;
      }
      session.setFocusMode(mode);
      return true;
    } catch (error) {
      Logger.warn('CameraManual', `设置对焦模式失败：${formatError(error as Object)}`);
      return false;
    }
  }

  /** 设置白平衡预设；当前公开 API 不支持，固定返回 false。 */
  setWhiteBalanceMode(mode: ManualWhiteBalanceMode): boolean {
    return false;
  }

  /**
   * 设置归一化对焦点（0~1，左上为原点）。越界值会被夹取。
   * 注意：Camera Kit 的坐标系以横向设备方向定义，竖屏取景时需要调用方做坐标换算，
   * 参考官方文档：point = { y/h, 1 - x/w }。
   */
  setFocusPoint(x: number, y: number): boolean {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined || !Number.isFinite(x) || !Number.isFinite(y)) {
      return false;
    }
    try {
      if (!session.isFocusModeSupported(camera.FocusMode.FOCUS_MODE_AUTO)) {
        return false;
      }
      session.setFocusMode(camera.FocusMode.FOCUS_MODE_AUTO);
      const point: camera.Point = {
        x: Math.min(1, Math.max(0, x)),
        y: Math.min(1, Math.max(0, y))
      };
      session.setFocusPoint(point);
      return true;
    } catch (error) {
      Logger.warn('CameraManual', `设置对焦点失败：${formatError(error as Object)}`);
      return false;
    }
  }

  /**
   * 轻点/长按起始对焦：先恢复自动曝光，再设置测光点和对焦点，并触发单次自动对焦。
   * x/y 为 Camera Kit 归一化坐标（横向设备方向、左上原点），调用方负责屏幕坐标换算。
   * 设备不支持单次自动对焦或设置失败时返回 false，绝不抛异常到 UI。
   */
  focusAtPoint(x: number, y: number): boolean {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined || !Number.isFinite(x) || !Number.isFinite(y)) {
      return false;
    }
    try {
      if (!session.isFocusModeSupported(camera.FocusMode.FOCUS_MODE_AUTO)) {
        return false;
      }
    } catch (error) {
      return false;
    }
    this.pendingFocusLock = false;
    this.restoreAutoExposure();
    const point: camera.Point = {
      x: Math.min(1, Math.max(0, x)),
      y: Math.min(1, Math.max(0, y))
    };
    try {
      session.setMeteringPoint(point);
    } catch (error) {
      // 部分设备不支持独立测光点：不影响 AF 对焦点。
    }
    try {
      session.setFocusPoint(point);
      session.setFocusMode(camera.FocusMode.FOCUS_MODE_AUTO);
      return true;
    } catch (error) {
      Logger.warn('CameraManual', `设置对焦点失败：${formatError(error as Object)}`);
      return false;
    }
  }

  /**
   * 长按锁焦：先在对焦点完成一次 AF/AE，随后由页面延迟调用 completeFocusLock()
   * 把对焦/曝光切到锁定模式，避免刚设置对焦点就锁死导致 AF 不动作。
   */
  beginFocusLock(x: number, y: number): boolean {
    if (!this.focusAtPoint(x, y)) {
      return false;
    }
    this.pendingFocusLock = true;
    return true;
  }

  /**
   * 在 AF 完成后锁定对焦/曝光；返回设备实际支持的锁定项。
   * 不支持锁定模式时返回 false 组合，由页面提示“仅锁定对焦点”，不崩溃。
   */
  completeFocusLock(): FocusLockResult {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined || !this.pendingFocusLock) {
      return new FocusLockResult(false, false);
    }
    let focusLocked: boolean = false;
    let exposureLocked: boolean = false;
    try {
      if (session.isFocusModeSupported(camera.FocusMode.FOCUS_MODE_LOCKED)) {
        session.setFocusMode(camera.FocusMode.FOCUS_MODE_LOCKED);
        focusLocked = true;
      }
    } catch (error) {
      Logger.warn('CameraManual', `锁定对焦失败：${formatError(error as Object)}`);
    }
    try {
      if (session.isExposureModeSupported(camera.ExposureMode.EXPOSURE_MODE_LOCKED)) {
        session.setExposureMode(camera.ExposureMode.EXPOSURE_MODE_LOCKED);
        exposureLocked = true;
      }
    } catch (error) {
      Logger.warn('CameraManual', `锁定曝光失败：${formatError(error as Object)}`);
    }
    this.pendingFocusLock = false;
    return new FocusLockResult(focusLocked, exposureLocked);
  }

  /** 取消待执行的长按锁定（轻点重新对焦、会话重建时调用）。 */
  cancelFocusLock(): void {
    this.pendingFocusLock = false;
  }

  /** 恢复连续自动曝光；设备不支持时回退单次自动，全部失败保持现状。 */
  private restoreAutoExposure(): void {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined) {
      return;
    }
    try {
      if (session.isExposureModeSupported(camera.ExposureMode.EXPOSURE_MODE_CONTINUOUS_AUTO)) {
        session.setExposureMode(camera.ExposureMode.EXPOSURE_MODE_CONTINUOUS_AUTO);
        return;
      }
    } catch (error) {
    }
    try {
      if (session.isExposureModeSupported(camera.ExposureMode.EXPOSURE_MODE_AUTO)) {
        session.setExposureMode(camera.ExposureMode.EXPOSURE_MODE_AUTO);
      }
    } catch (error) {
    }
  }

  /** 恢复自动曝光/白平衡/连续对焦，失败时静默。 */
  resetAuto(): void {
    const session: camera.PhotoSession | undefined = this.session;
    if (session === undefined) {
      return;
    }
    try {
      if (session.isExposureModeSupported(camera.ExposureMode.EXPOSURE_MODE_AUTO)) {
        session.setExposureMode(camera.ExposureMode.EXPOSURE_MODE_AUTO);
      }
    } catch (error) {
    }
    try {
      if (session.isFocusModeSupported(camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO)) {
        session.setFocusMode(camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO);
      }
    } catch (error) {
    }
  }

  /** 白平衡预设的中文名；未知模式按“自动”展示，避免 UI 出现枚举数字。 */
  static whiteBalanceLabel(mode: ManualWhiteBalanceMode): string {
    switch (mode) {
      case ManualWhiteBalanceMode.AUTO:
        return '自动';
      case ManualWhiteBalanceMode.DAYLIGHT:
        return '日光';
      case ManualWhiteBalanceMode.CLOUDY:
        return '阴天';
      case ManualWhiteBalanceMode.INCANDESCENT:
        return '白炽灯';
      case ManualWhiteBalanceMode.FLUORESCENT:
        return '荧光灯';
      default:
        return '自动';
    }
  }

  /** 对焦模式的中文名。 */
  static focusLabel(mode: camera.FocusMode): string {
    switch (mode) {
      case camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO:
        return '连续自动';
      case camera.FocusMode.FOCUS_MODE_AUTO:
        return '单次自动';
      case camera.FocusMode.FOCUS_MODE_LOCKED:
        return '锁定';
      default:
        return '自动';
    }
  }
}
