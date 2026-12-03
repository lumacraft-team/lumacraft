import { camera } from '@kit.CameraKit';
import { image } from '@kit.ImageKit';
import { abilityAccessCtrl, common, Permissions, Want } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { display, promptAction } from '@kit.ArkUI';
import { sensor, vibrator } from '@kit.SensorServiceKit';
import { CameraCapabilities, CameraCapabilityReport, PHOTO_ASPECTS, PhotoAspectSpec,
  StabilizationProbe, StabilizationReport, MAX_PHOTO_PIXELS } from '../common/CameraCapabilities';
import { CameraManualController, FocusLockResult, ManualCapabilities,
  ManualWhiteBalanceMode } from '../common/CameraManualController';
import {
  CameraSettings,
  DEFAULT_LUT_ID,
  KEY_AUTO_OPTIMIZE,
  KEY_EV,
  KEY_FLASH_MODE,
  KEY_GRID_ENABLED,
  KEY_GYRO_ENABLED,
  KEY_LEVEL_ENABLED,
  KEY_LUT_ENABLED,
  KEY_LUT_ID,
  KEY_LUT_STRENGTH,
  KEY_SELECTED_ASPECT,
  KEY_SHOW_CAPTURE_INFO,
  KEY_SIMPLE_MODE
} from '../common/CameraSettings';
import { AiAdaptiveLut, AiLook } from '../common/AiAdaptiveLut';
import { CaptureMetadata, ExifSnapshot } from '../common/CaptureMetadata';
import { GyroProbeReport, GyroRecorder } from '../common/GyroRecorder';
import { Interop } from '../common/Interop';
import { Lut3D, LutPresetInfo, LutPresets, LutProcessor, MAX_LUT_PIXELS } from '../common/Lut';
import { MediaLib } from '../common/MediaLib';
import {
  AiLutSelection,
  CaptureRollProbe,
  PhotoOptimizeOptions,
  PhotoOptimizeResult,
  PhotoOptimizer
} from '../common/PhotoOptimizer';
import { SafeArea } from '../common/SafeArea';
import { SceneAnalyzer, SceneResult, sceneLabel } from '../common/SceneAnalyzer';
import {
  CancelToken,
  ERR_CANCELLED,
  formatError,
  hasErrorCode,
  LumacraftError,
  withTimeout
} from '../common/SafeAsync';
import { Logger } from '../common/Log';

/**
 * LumaCraft 相机页。
 *
 * 功能与鲁棒性要点：
 * - XComponent(SURFACE) + Camera Kit：createCameraInput / createPreviewOutput / PhotoOutput；
 * - 拍照结果通过 photoAvailable 回调拿到 camera.Photo，经 PhotoAccessHelper 保存到系统相册；
 * - 拍摄后可选应用 6 个内置 LUT 之一，并保存调色副本（原图始终保留）；
 * - 专家模式：EV（设备范围，150ms 防抖）、白平衡预设、对焦模式；ISO/快门因 API 12
 *   未公开对应接口而禁用并显示原因；
 * - 拍摄比例：原画/4:3/16:9/1:1/3:2，按真实 photoProfiles 过滤，切换时重建会话；
 * - 拍摄信息：EXIF 读取 + 沙箱旁车 JSON；陀螺仪 CSV 与照片同名，异步有界写盘；
 * - 前后摄切换、网格、闪光灯（按能力启用）、权限引导、相机占用/异常错误页 + 重试；
 * - 页面隐藏 / XComponent 销毁 / 切后台时释放 Session、Input、Output，避免相机占用泄漏；
 * - 所有系统调用都有超时，失败只降级/提示，不崩溃。
 *
 * 实时 LUT 预览（TODO）：
 * 首版明确不承诺实时 LUT。Camera Kit 的 XComponent 预览是系统 Surface，ArkTS 侧无法直接
 * 把 3D LUT 采样着色器挂上去；要做到 60fps 实时滤镜需要 Native C++ + OpenGL/Vulkan
 * 或 ImageReceiver + 自绘管线。当前实现为「拍摄后应用」，与 architecture 5 的约定一致。
 */
const TAG: string = 'CameraPage';
const STATE_IDLE: string = 'idle';
const STATE_INITIALIZING: string = 'initializing';
const STATE_READY: string = 'ready';
const STATE_ERROR: string = 'error';
/** 首启只请求相机；麦克风/相册读取在对应功能路径按需请求（规范 7.1/5.12）。 */
const CAMERA_PERMISSION: Permissions = 'ohos.permission.CAMERA';
const MEDIA_PERMISSION: Permissions = 'ohos.permission.READ_IMAGEVIDEO';
/** 简易模式/普通模式实时信息低频刷新间隔；仅刷新 UI，不做逐帧采样。 */
const LIVE_INFO_INTERVAL_MS: number = 1000;
const PRESET_INFOS: Array<LutPresetInfo> = LutPresets.list();
/** 快门长按进入变焦模式的等待时间，与 Android ShutterButton 的 280ms 保持一致。 */
const SHUTTER_ZOOM_LONG_PRESS_MS: number = 280;
/** 快门纵向拖动变焦斜率：拖动 420vp 约改变 1x（与 Android 的 420 系数一致）。 */
const SHUTTER_ZOOM_DRAG_SCALE: number = 420;
/** 快门拖动/点击判定阈值（vp），与 Android 的 12dp touchSlop 对齐。 */
const SHUTTER_TOUCH_SLOP_VP: number = 12;
/** 变焦徽标在持续手势中的自动隐藏时间；手势结束后稍短，与 Android 一致。 */
const ZOOM_BADGE_LINGER_MS: number = 900;
const ZOOM_BADGE_END_LINGER_MS: number = 700;

@Entry
@Component
struct CameraPage {
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;

  @State permissionChecked: boolean = false;
  @State permissionGranted: boolean = false;
  @State readMediaGranted: boolean = false;
  @State cameraState: string = STATE_IDLE;
  @State cameraReady: boolean = false;
  @State cameraError: string = '';
  @State isFront: boolean = false;
  @State hasFrontCamera: boolean = false;
  @State hasBackCamera: boolean = false;
  @State flashAvailable: boolean = false;
  /** 与 Android 对齐的闪光灯三态：默认 AUTO；AUTO/ON/OFF 循环切换。 */
  @State flashMode: camera.FlashMode = camera.FlashMode.FLASH_MODE_AUTO;
  @State gridEnabled: boolean = false;
  /** 与 Android 默认一致：identity（原始）、强度 1.0、滤镜关闭，默认不生成调色副本。 */
  @State lutEnabled: boolean = false;
  @State selectedLut: number = 0;
  @State lutStrength: number = 1.0;
  /** AI 自动滤镜：拍摄后分析成片并生成自动调色副本（非实时预览）。 */
  @State aiNote: string = '';
  /** 本地自动优化：按 EXIF/传感器参数另存 `_AUTO` 副本，默认开启。 */
  @State autoOptimizeEnabled: boolean = true;
  @State autoNote: string = '';
  @State processingTitle: string = '正在应用 LUT';
  @State capturing: boolean = false;
  @State processing: boolean = false;
  @State progress: number = 0;
  @State lastThumb: image.PixelMap | undefined = undefined;
  @State tier: string = '-';
  @State previewLabel: string = '-';
  // ---- 拍摄比例 ----
  @State selectedAspect: string = 'original';
  @State availableAspects: Array<string> = [];
  @State photoMegapixels: number = 0;
  @State aspectPickerOpen: boolean = false;
  // ---- 专家模式 ----
  @State proOpen: boolean = false;
  @State simpleMode: boolean = false;
  @State evSupported: boolean = false;
  @State evMin: number = -2;
  @State evMax: number = 2;
  @State evValue: number = 0;
  @State evBarVisible: boolean = true;
  @State wbModes: Array<ManualWhiteBalanceMode> = [];
  @State wbMode: ManualWhiteBalanceMode = ManualWhiteBalanceMode.AUTO;
  @State focusModes: Array<camera.FocusMode> = [];
  @State focusMode: camera.FocusMode = camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO;
  @State infoLines: Array<string> = [];
  @State captureInfoLine: string = 'ISO — · 快门 — · WB 自动 · EV +0.0';
  // ---- 隐藏模式 / 页面内相机提示 ----
  @State stealthMode: boolean = false;
  @State hintText: string = '';
  @State hintVisible: boolean = false;
  // ---- 滤镜面板折叠 ----
  @State lutExpanded: boolean = true;
  // ---- 长按锁焦/曝光、轻点解锁 ----
  @State focusVisible: boolean = false;
  @State focusLocked: boolean = false;
  @State focusX: number = 0;
  @State focusY: number = 0;
  @State previewWidth: number = 0;
  @State previewHeight: number = 0;
  // ---- 变焦（捏合 / 快门长按拖动） ----
  @State zoomRatio: number = 1;
  @State zoomBadgeVisible: boolean = false;
  // ---- 设置 / 拍摄信息 / 陀螺仪 / 防抖 ----
  @State showSettings: boolean = false;
  @State showCaptureInfo: boolean = false;
  @State levelEnabled: boolean = true;
  @State pageActive: boolean = true;
  @State gyroProbed: boolean = false;
  @State gyroSupported: boolean = false;
  @State gyroEnabled: boolean = false;
  @State gyroActive: boolean = false;
  @State gyroNote: string = '正在检测陀螺仪…';
  @State stabilizationSupported: boolean = false;
  @State stabilizationNote: string = '正在检测防抖能力…';
  @State latestGyroFile: string = '';
  @State latestMetadataFile: string = '';
  // ---- 响应式布局（横屏/平板右侧控制栏） ----
  @State windowWidth: number = 0;
  @State windowHeight: number = 0;

  private context: common.UIAbilityContext = getContext(this) as common.UIAbilityContext;
  private xComponentController: XComponentController = new XComponentController();
  private surfaceId: string = '';
  private surfaceReady: boolean = false;
  private pageVisible: boolean = true;
  private destroyed: boolean = false;
  private generation: number = 0;
  private initializing: boolean = false;
  private requestingPermissions: boolean = false;
  private cameraManager: camera.CameraManager | undefined = undefined;
  private cameraInput: camera.CameraInput | undefined = undefined;
  private previewOutput: camera.PreviewOutput | undefined = undefined;
  private photoOutput: camera.PhotoOutput | undefined = undefined;
  private photoSession: camera.PhotoSession | undefined = undefined;
  private manualController: CameraManualController | undefined = undefined;
  private currentDevice: camera.CameraDevice | undefined = undefined;
  private capability: CameraCapabilityReport | undefined = undefined;
  private targetPosition: camera.CameraPosition = camera.CameraPosition.CAMERA_POSITION_BACK;
  private captureWatchdog: number = -1;
  private photoProcessing: boolean = false;
  private processingToken: CancelToken | undefined = undefined;
  private lastPhotoUri: string = '';
  /** 串行化释放操作，避免「快速切后台再回前台」时旧资源释放与新初始化交叠。 */
  private releaseChain: Promise<void> = Promise.resolve();
  // ---- 专家模式状态（非 @State，避免每次滑动触发 UI 重排） ----
  private proApplyTimer: number = -1;
  private pendingWbChange: boolean = false;
  private pendingFocusChange: boolean = false;
  /** 长按锁焦/曝光、轻点解锁、页面内提示的计时器与去重状态。 */
  private evFailureHinted: boolean = false;
  private hintTimer: number = -1;
  private focusHideTimer: number = -1;
  private focusLockTimer: number = -1;
  // ---- 变焦（捏合 / 快门长按拖动） ----
  private zoomMin: number = 1;
  private zoomMax: number = 1;
  private zoomSupported: boolean = false;
  private pinchActive: boolean = false;
  private pinchStartZoom: number = 1;
  private zoomBadgeTimer: number = -1;
  /** 取景器当前按下的手指 id：≥2 时抑制 480ms 锁焦，避免捏合误触发。 */
  private previewFingerIds: Set<number> = new Set<number>();
  private previewMultiTouch: boolean = false;
  /** 最近一次多指触摸时间：捏合结束后短时间内的点击不应触发对焦。 */
  private lastMultiTouchAt: number = 0;
  private shutterLongPressTimer: number = -1;
  private shutterZoomActive: boolean = false;
  private shutterSuppressClick: boolean = false;
  private shutterMovedBeforeLongPress: boolean = false;
  private shutterDownX: number = 0;
  private shutterDownY: number = 0;
  private shutterLastY: number = 0;
  /** 快门按下瞬间的变焦倍率快照，供 LC_META 记录。 */
  private captureZoomRatio: number = 1;
  // ---- 简易模式 / 实时信息 ----
  private savedGridEnabled: boolean = false;
  private savedShowCaptureInfo: boolean = false;
  private liveInfoTimer: number = -1;
  private settingsLoaded: boolean = false;
  // ---- 陀螺仪 / 拍摄信息 ----
  private gyroRecorder: GyroRecorder | undefined = undefined;
  private gyroStartTask: Promise<void> = Promise.resolve();
  private gyroCaptureRequested: boolean = false;
  /** 自动优化横滚采样：只在快门按下到照片返回的窗口内订阅加速度计。 */
  private rollProbe: CaptureRollProbe = new CaptureRollProbe();
  private captureAutoOptimizeRequested: boolean = false;
  private captureBaseTitle: string = '';
  private photoWidth: number = 0;
  private photoHeight: number = 0;
  private lastIso: number = 0;
  private lastShutterNs: number = 0;
  private lastAperture: number = 0;
  private lastFocalLengthMm: number = 0;

  aboutToAppear(): void {
    this.pageVisible = true;
    this.pageActive = true;
    this.destroyed = false;
    this.gyroRecorder = new GyroRecorder(this.context);
    const stabilization: StabilizationReport = StabilizationProbe.probe();
    this.stabilizationSupported = stabilization.supported;
    this.stabilizationNote = stabilization.note;
    this.refreshCaptureInfo();
    this.probeGyro();
    SafeArea.init(this.context);
    // 设置恢复不阻塞首屏：相机权限先请求，偏好读取完成后再套用。
    CameraSettings.init(this.context).then(() => {
      this.applyStoredSettings();
    }).catch((error: Error) => {
      Logger.warn(TAG, `恢复相机设置失败，使用默认值：${formatError(error as Object)}`);
    });
    this.requestCameraPermission();
  }

  aboutToDisappear(): void {
    this.pageVisible = false;
    this.pageActive = false;
    this.destroyed = true;
    this.cancelProcessing();
    this.clearCaptureWatchdog();
    this.stopLiveInfoTimer();
    this.stopProDebounce();
    this.clearInteractionTimers();
    this.capturing = false;
    this.photoProcessing = false;
    this.rollProbe.cancel();
    this.releaseGyroOnHide();
    this.releaseCamera();
    this.releaseThumbnail();
    SafeArea.dispose();
  }

  onPageShow(): void {
    this.pageVisible = true;
    this.pageActive = true;
    if (!this.permissionChecked) {
      return;
    }
    // 从系统设置返回：只检查授权状态，不再次弹窗（避免拒绝后反复打扰）。
    this.refreshPermissionState();
  }

  onPageHide(): void {
    this.pageVisible = false;
    this.pageActive = false;
    this.cancelProcessing();
    this.clearCaptureWatchdog();
    this.stopLiveInfoTimer();
    this.stopProDebounce();
    this.clearInteractionTimers();
    this.capturing = false;
    this.photoProcessing = false;
    this.rollProbe.cancel();
    this.releaseGyroOnHide();
    this.releaseCamera();
  }

  onBackPress(): boolean {
    // 返回手势优先关闭弹层，与 Android 一致；系统返回只在所有弹层关闭后退出页面。
    if (this.stealthMode) {
      this.exitStealthMode();
      return true;
    }
    if (this.showSettings) {
      this.showSettings = false;
      return true;
    }
    if (this.proOpen) {
      this.flushProDebounce();
      this.proOpen = false;
      return true;
    }
    if (this.aspectPickerOpen) {
      this.aspectPickerOpen = false;
      return true;
    }
    return false;
  }

  // ================= 权限 =================

  /** 首启只请求相机权限；麦克风与相册读取按功能路径分别请求。 */
  private async requestCameraPermission(): Promise<void> {
    if (this.requestingPermissions) {
      return;
    }
    this.requestingPermissions = true;
    try {
      const atManager: abilityAccessCtrl.AtManager = abilityAccessCtrl.createAtManager();
      const result = await atManager.requestPermissionsFromUser(this.context, [CAMERA_PERMISSION]);
      const authResults: Array<number> = result.authResults;
      const cameraGranted: boolean = authResults.length > 0 && authResults[0] === 0;

      this.permissionChecked = true;
      this.permissionGranted = cameraGranted;

      if (!cameraGranted) {
        Logger.warn(TAG, '相机权限未授予，展示权限引导页');
        this.toast($r('app.string.camera_permission_denied'));
        return;
      }
      // 相册读取权限不主动弹窗；已授权时再加载最新缩略图。
      const readGranted: boolean = await this.checkPermission(MEDIA_PERMISSION);
      this.readMediaGranted = readGranted;
      if (readGranted) {
        this.loadLatestThumbnail();
      }
      // 先恢复持久化设置再建会话，避免“UI 显示 4:3、实际仍按原画输出”。
      await this.ensureSettingsLoaded();
      if (this.surfaceReady && this.pageVisible) {
        this.initCamera();
      }
    } catch (error) {
      Logger.error(TAG, `请求相机权限失败：${formatError(error as Object)}`);
      this.permissionChecked = true;
      this.permissionGranted = false;
    } finally {
      this.requestingPermissions = false;
    }
  }

  /** 相册读取权限：只有缩略图/进入相册等读取路径才请求。 */
  private async requestMediaPermission(): Promise<boolean> {
    if (this.readMediaGranted) {
      return true;
    }
    try {
      const atManager: abilityAccessCtrl.AtManager = abilityAccessCtrl.createAtManager();
      const result = await atManager.requestPermissionsFromUser(this.context, [MEDIA_PERMISSION]);
      const granted: boolean = result.authResults.length > 0 && result.authResults[0] === 0;
      this.readMediaGranted = granted;
      if (granted) {
        this.loadLatestThumbnail();
      } else {
        this.toast($r('app.string.camera_media_denied'));
      }
      return granted;
    } catch (error) {
      Logger.warn(TAG, `请求相册权限失败：${formatError(error as Object)}`);
      return false;
    }
  }

  /** 查询单个权限状态，不触发系统弹窗。 */
  private async checkPermission(permission: Permissions): Promise<boolean> {
    try {
      const atManager: abilityAccessCtrl.AtManager = abilityAccessCtrl.createAtManager();
      const tokenId: number = this.context.applicationInfo.accessTokenId;
      const result: abilityAccessCtrl.GrantStatus = await atManager.checkAccessToken(tokenId, permission);
      return result === abilityAccessCtrl.GrantStatus.PERMISSION_GRANTED;
    } catch (error) {
      Logger.warn(TAG, `检查权限失败：${formatError(error as Object)}`);
      return false;
    }
  }

  /** 页面重新可见时检查系统设置中的授权变化；已授权则自动重建相机。 */
  private async refreshPermissionState(): Promise<void> {
    const cameraGranted: boolean = await this.checkPermission(CAMERA_PERMISSION);
    const readGranted: boolean = await this.checkPermission(MEDIA_PERMISSION);
    if (this.destroyed) {
      return;
    }
    this.permissionGranted = cameraGranted;
    this.readMediaGranted = readGranted;
    if (readGranted && this.lastThumb === undefined) {
      this.loadLatestThumbnail();
    }
    if (cameraGranted && this.surfaceReady && !this.cameraReady && this.cameraState !== STATE_ERROR) {
      this.initCamera();
    }
  }

  private async ensureSettingsLoaded(): Promise<void> {
    if (this.settingsLoaded) {
      return;
    }
    try {
      await CameraSettings.init(this.context);
      this.applyStoredSettings();
    } catch (error) {
      Logger.warn(TAG, `读取相机设置失败，使用默认值：${formatError(error as Object)}`);
      this.settingsLoaded = true;
    }
  }

  private applyStoredSettings(): void {
    if (this.destroyed || this.settingsLoaded) {
      return;
    }
    this.settingsLoaded = true;
    const aspect: string = CameraSettings.getString(KEY_SELECTED_ASPECT, 'original');
    const spec: PhotoAspectSpec = CameraCapabilities.findAspectSpec(aspect);
    this.selectedAspect = spec.key === aspect ? aspect : 'original';
    const storedGrid: boolean = CameraSettings.getBoolean(KEY_GRID_ENABLED, false);
    const storedCaptureInfo: boolean = CameraSettings.getBoolean(KEY_SHOW_CAPTURE_INFO, false);
    // 先保留用户偏好再套用简易模式，退出简易模式时恢复。
    this.savedGridEnabled = storedGrid;
    this.savedShowCaptureInfo = storedCaptureInfo;
    this.gridEnabled = storedGrid;
    this.showCaptureInfo = storedCaptureInfo;
    this.levelEnabled = CameraSettings.getBoolean(KEY_LEVEL_ENABLED, true);
    // 陀螺仪开关只在能力探测为支持时恢复；探测失败的设备保持关闭。
    this.gyroEnabled = CameraSettings.getBoolean(KEY_GYRO_ENABLED, false) && this.gyroSupported;
    this.simpleMode = CameraSettings.getBoolean(KEY_SIMPLE_MODE, false);
    if (this.simpleMode) {
      this.gridEnabled = false;
      this.showCaptureInfo = false;
    }
    // 默认 identity（原始/无调色）；旧版本从未写入这些键，不会把胶片 LUT 复活。
    const storedLutIndex: number = LutPresets.indexOfId(
      CameraSettings.getString(KEY_LUT_ID, DEFAULT_LUT_ID));
    this.selectedLut = storedLutIndex >= 0 ? storedLutIndex : 0;
    this.lutStrength = this.clamp(CameraSettings.getNumber(KEY_LUT_STRENGTH, 1.0), 0, 1);
    this.lutEnabled = CameraSettings.getBoolean(KEY_LUT_ENABLED, false);
    // AI 智能风格由 LUT 条中选中的 AI 预设决定（1.3.0 起不再是独立开关）。
    // 本地自动优化默认开启；用户可关闭，简易模式下与 LUT/AI 一样不参与。
    this.autoOptimizeEnabled = CameraSettings.getBoolean(KEY_AUTO_OPTIMIZE, true);
    // EV 持久化的是 EV 值（与 Android manualSettings.evIndex 的语义对应）；默认 0。
    this.evValue = CameraSettings.getNumber(KEY_EV, 0);
    // 闪光灯默认 AUTO，与 Android ImageCapture.FLASH_MODE_AUTO 对齐。
    this.flashMode = this.decodeFlashMode(
      CameraSettings.getNumber(KEY_FLASH_MODE, camera.FlashMode.FLASH_MODE_AUTO));
    // 设置读取可能晚于相机会话就绪；此时把恢复值补到当前会话。
    const session: camera.PhotoSession | undefined = this.photoSession;
    if (session !== undefined) {
      this.applyFlashModeToSession(session);
      if (this.evSupported) {
        this.evValue = this.clamp(this.evValue, this.evMin, this.evMax);
        this.reapplyManualParameters();
      }
    }
    this.refreshCaptureInfo();
  }

  private async openSettings(): Promise<void> {
    // TODO: 系统设置页 abilityName 随 HarmonyOS 版本/设备可能变化，这里使用公开的设置主入口；
    // 若设备不支持，提示用户手动进入「设置 > 应用 > LumaCraft 相机 > 权限」。
    const want: Want = {
      bundleName: 'com.huawei.hmos.settings',
      abilityName: 'com.huawei.hmos.settings.MainAbility'
    };
    try {
      await this.context.startAbility(want);
    } catch (error) {
      Logger.warn(TAG, `打开系统设置失败：${formatError(error as Object)}`);
      this.toast('请手动前往 设置 > 应用 > LumaCraft 相机 授权');
    }
  }

  // ================= 相机生命周期 =================

  private isGeneration(gen: number): boolean {
    return gen === this.generation;
  }

  private async initCamera(): Promise<void> {
    if (this.initializing) {
      return;
    }
    if (!this.permissionGranted || !this.surfaceReady || !this.pageVisible) {
      return;
    }
    if (this.surfaceId.length === 0) {
      return;
    }
    this.initializing = true;
    // 等待此前排队的释放完成，避免新会话与旧会话同时占用相机
    for (let i = 0; i < 3; i++) {
      const chain: Promise<void> = this.releaseChain;
      try {
        await chain;
      } catch (error) {
      }
      if (chain === this.releaseChain) {
        break;
      }
    }
    if (!this.permissionGranted || !this.surfaceReady || !this.pageVisible || this.surfaceId.length === 0) {
      this.initializing = false;
      return;
    }
    if (this.cameraReady) {
      // 已有就绪会话，避免重复初始化；XComponent 重建时会先走释放链，故不会误挡重建
      this.initializing = false;
      return;
    }
    // 错误恢复或 Surface 重建时可能残留旧管线，先释放再重建
    if (this.cameraInput !== undefined || this.previewOutput !== undefined ||
      this.photoOutput !== undefined || this.photoSession !== undefined) {
      await this.releaseCamera();
    }
    if (!this.permissionGranted || !this.surfaceReady || !this.pageVisible || this.surfaceId.length === 0) {
      this.initializing = false;
      return;
    }
    const gen: number = this.generation;
    this.cameraState = STATE_INITIALIZING;
    this.cameraError = '';

    let manager: camera.CameraManager | undefined = undefined;
    let device: camera.CameraDevice | undefined = undefined;
    let input: camera.CameraInput | undefined = undefined;
    let preview: camera.PreviewOutput | undefined = undefined;
    let photo: camera.PhotoOutput | undefined = undefined;
    let session: camera.PhotoSession | undefined = undefined;
    let committed: boolean = false;

    try {
      manager = camera.getCameraManager(this.context);
      const report: CameraCapabilityReport = CameraCapabilities.probe(manager);
      if (!this.isGeneration(gen)) {
        return;
      }
      this.capability = report;
      this.tier = report.tier;
      this.hasBackCamera = report.hasBack;
      this.hasFrontCamera = report.hasFront;

      if (report.cameras.length === 0) {
        throw new LumacraftError('未检测到可用摄像头');
      }
      device = this.selectDevice(report);
      if (device === undefined) {
        throw new LumacraftError('未找到可用的摄像头');
      }

      input = manager.createCameraInput(device);
      input.on('error', device, this.onCameraDeviceError);
      await withTimeout(input.open(), 8000, '打开相机');
      if (!this.isGeneration(gen)) {
        return;
      }

      const outputCap: camera.CameraOutputCapability | undefined =
        CameraCapabilities.getOutputCapability(manager, device);
      if (outputCap === undefined) {
        throw new LumacraftError('无法读取相机输出能力');
      }
      // 拍摄比例必须映射到真实拍照档位；当前摄像头缺少该比例档位时回退原画并提示。
      const requestedAspect: string = this.selectedAspect;
      const aspectList: Array<string> = CameraCapabilities.listAvailableAspects(outputCap.photoProfiles);
      let aspectForSession: string = requestedAspect;
      if (aspectList.indexOf(aspectForSession) < 0) {
        aspectForSession = 'original';
      }
      let selectedProfile: camera.Profile | undefined =
        CameraCapabilities.resolvePhotoProfileForAspect(outputCap.photoProfiles, aspectForSession);
      if (selectedProfile === undefined) {
        selectedProfile = CameraCapabilities.pickPhotoProfile(outputCap.photoProfiles);
      }
      if (selectedProfile === undefined) {
        throw new LumacraftError('没有可用的拍照分辨率');
      }
      const selectedPixels: number = selectedProfile.size.width * selectedProfile.size.height;
      if (selectedPixels > MAX_PHOTO_PIXELS) {
        // 设备只上报超预算档位时只能回退最小档；记录警告，UI 仍按降采样/内存预算说明。
        Logger.warn(TAG,
          `设备无 ${Math.round(MAX_PHOTO_PIXELS / 1000000)}MP 内拍照档位，回退到 ` +
            `${selectedProfile.size.width}×${selectedProfile.size.height}`);
      }
      const photoProfile: camera.Profile = selectedProfile;
      const previewProfile: camera.Profile | undefined =
        CameraCapabilities.pickPreviewProfileForPhoto(outputCap.previewProfiles, report.previewTargetWidth,
          photoProfile);
      if (previewProfile === undefined) {
        throw new LumacraftError('没有可用的预览分辨率');
      }

      preview = manager.createPreviewOutput(previewProfile, this.surfaceId);
      photo = manager.createPhotoOutput(photoProfile);
      photo.on('photoAvailable', this.onPhotoAvailable);
      photo.on('error', this.onPhotoOutputError);

      session = manager.createSession(camera.SceneMode.NORMAL_PHOTO) as camera.PhotoSession;
      session.on('error', this.onSessionError);
      session.beginConfig();
      session.addInput(input);
      session.addOutput(preview);
      session.addOutput(photo);
      await withTimeout(session.commitConfig(), 8000, '配置相机会话');
      if (!this.isGeneration(gen)) {
        return;
      }
      await withTimeout(session.start(), 8000, '启动相机预览');
      if (!this.isGeneration(gen)) {
        return;
      }

      this.cameraManager = manager;
      this.cameraInput = input;
      this.previewOutput = preview;
      this.photoOutput = photo;
      this.photoSession = session;
      this.currentDevice = device;
      // 变焦范围属于当前镜头/会话，必须在会话启动后、UI 就绪前读取并复位徽标。
      this.refreshZoomCapabilities(session);
      this.isFront = device.cameraPosition === camera.CameraPosition.CAMERA_POSITION_FRONT;
      this.flashAvailable = this.queryFlashAvailable(session);
      this.applyFlashModeToSession(session);
      this.previewLabel = CameraCapabilities.profileLabel(previewProfile);
      this.availableAspects = aspectList;
      if (aspectForSession !== requestedAspect) {
        this.toast('当前摄像头不支持所选比例，已使用原画');
        CameraSettings.setString(KEY_SELECTED_ASPECT, aspectForSession);
      }
      this.selectedAspect = aspectForSession;
      this.photoWidth = photoProfile.size.width;
      this.photoHeight = photoProfile.size.height;
      this.photoMegapixels = CameraCapabilities.profileMegapixels(photoProfile);
      this.manualController = new CameraManualController(session);
      const manualCapabilities: ManualCapabilities = this.manualController.probe();
      this.applyManualCapabilities(manualCapabilities);
      this.reapplyManualParameters();
      this.refreshCaptureInfo();
      Logger.info(TAG,
        `手动能力：EV [${manualCapabilities.exposureBiasMin}, ${manualCapabilities.exposureBiasMax}]，` +
          `WB 模式 ${manualCapabilities.whiteBalanceModes.length} 个，对焦模式 ${manualCapabilities.focusModes.length} 个`);
      this.cameraReady = true;
      this.cameraState = STATE_READY;
      this.startLiveInfoTimer();
      committed = true;
      Logger.info(TAG, `相机就绪：${device.cameraId}，预览 ${this.previewLabel}，${report.note}`);
    } catch (error) {
      if (this.isGeneration(gen)) {
        this.cameraReady = false;
        this.cameraState = STATE_ERROR;
        this.cameraError = this.mapCameraError(error as Object);
      }
      Logger.error(TAG, `相机初始化失败：${formatError(error as Object)}`);
    } finally {
      if (!committed) {
        await this.disposePipeline(session, device, input, preview, photo);
      }
      const current: boolean = this.isGeneration(gen);
      this.initializing = false;
      if (current) {
        if (committed) {
          this.cameraState = STATE_READY;
        } else if (this.cameraState !== STATE_ERROR) {
          this.cameraReady = false;
          this.cameraState = STATE_IDLE;
        }
      } else if (this.pageVisible && this.permissionGranted && this.surfaceReady) {
        // 初始化过程中页面被隐藏又重新显示：等这一轮清理完成后重试一次
        setTimeout(() => {
          this.initCamera();
        }, 0);
      }
    }
  }

  private selectDevice(report: CameraCapabilityReport): camera.CameraDevice | undefined {
    const requested: camera.CameraPosition = this.targetPosition;
    const direct: camera.CameraDevice | undefined = report.findCamera(requested);
    if (direct !== undefined) {
      return direct;
    }
    // 前后摄切换失败时回退到另一颗摄像头，避免直接黑屏
    const opposite: camera.CameraPosition = requested === camera.CameraPosition.CAMERA_POSITION_BACK ?
      camera.CameraPosition.CAMERA_POSITION_FRONT : camera.CameraPosition.CAMERA_POSITION_BACK;
    const fallback: camera.CameraDevice | undefined = report.findCamera(opposite);
    if (fallback !== undefined) {
      this.targetPosition = opposite;
      Logger.warn(TAG, '目标摄像头不可用，已回退到另一颗摄像头');
      return fallback;
    }
    if (report.cameras.length > 0) {
      return report.cameras[0];
    }
    return undefined;
  }

  private releaseCamera(): Promise<void> {
    this.releaseChain = this.releaseChain.then(() => this.performReleaseCamera()).catch((error: BusinessError) => {
      Logger.warn(TAG, `释放相机链异常：${formatError(error as Object)}`);
    });
    return this.releaseChain;
  }

  private async performReleaseCamera(): Promise<void> {
    this.generation++;
    this.cameraReady = false;
    this.resetFocusOverlay();
    // 切镜头/切比例/退后台都会重建会话，变焦范围与倍率必须随会话一起复位。
    this.resetZoomState();
    this.stopProDebounce();
    this.evSupported = false;
    this.wbModes = [];
    this.focusModes = [];
    if (this.cameraState !== STATE_ERROR) {
      this.cameraState = STATE_IDLE;
    }
    const input: camera.CameraInput | undefined = this.cameraInput;
    const preview: camera.PreviewOutput | undefined = this.previewOutput;
    const photo: camera.PhotoOutput | undefined = this.photoOutput;
    const session: camera.PhotoSession | undefined = this.photoSession;
    const device: camera.CameraDevice | undefined = this.currentDevice;
    this.cameraInput = undefined;
    this.previewOutput = undefined;
    this.photoOutput = undefined;
    this.photoSession = undefined;
    this.cameraManager = undefined;
    this.currentDevice = undefined;
    if (this.manualController !== undefined) {
      this.manualController.detach();
      this.manualController = undefined;
    }
    this.flashAvailable = false;
    // flashMode 是用户偏好，会话释放后保留，重建会话/重启时恢复。

    if (input !== undefined && device !== undefined) {
      try {
        input.off('error', device, this.onCameraDeviceError);
      } catch (error) {
      }
    }
    if (photo !== undefined) {
      try {
        photo.off('photoAvailable', this.onPhotoAvailable);
      } catch (error) {
      }
      try {
        photo.off('error', this.onPhotoOutputError);
      } catch (error) {
      }
    }
    if (session !== undefined) {
      try {
        session.off('error', this.onSessionError);
      } catch (error) {
      }
      try {
        await withTimeout(session.stop(), 3000, '停止相机会话');
      } catch (error) {
        Logger.warn(TAG, `停止相机会话失败：${formatError(error as Object)}`);
      }
    }
    if (input !== undefined) {
      try {
        await withTimeout(input.close(), 3000, '关闭相机');
      } catch (error) {
        Logger.warn(TAG, `关闭相机失败：${formatError(error as Object)}`);
      }
    }
    if (preview !== undefined) {
      try {
        await preview.release();
      } catch (error) {
        Logger.warn(TAG, `释放预览输出失败：${formatError(error as Object)}`);
      }
    }
    if (photo !== undefined) {
      try {
        await photo.release();
      } catch (error) {
        Logger.warn(TAG, `释放拍照输出失败：${formatError(error as Object)}`);
      }
    }
    if (session !== undefined) {
      try {
        await session.release();
      } catch (error) {
        Logger.warn(TAG, `释放相机会话失败：${formatError(error as Object)}`);
      }
    }
  }

  private async disposePipeline(session: camera.PhotoSession | undefined, device: camera.CameraDevice | undefined,
    input: camera.CameraInput | undefined, preview: camera.PreviewOutput | undefined,
    photo: camera.PhotoOutput | undefined): Promise<void> {
    if (input !== undefined && device !== undefined) {
      try {
        input.off('error', device, this.onCameraDeviceError);
      } catch (error) {
      }
    }
    if (photo !== undefined) {
      try {
        photo.off('photoAvailable', this.onPhotoAvailable);
      } catch (error) {
      }
      try {
        photo.off('error', this.onPhotoOutputError);
      } catch (error) {
      }
    }
    if (session !== undefined) {
      try {
        session.off('error', this.onSessionError);
      } catch (error) {
      }
      try {
        await withTimeout(session.stop(), 3000, '停止相机会话');
      } catch (error) {
      }
    }
    if (input !== undefined) {
      try {
        await withTimeout(input.close(), 3000, '关闭相机');
      } catch (error) {
      }
    }
    if (preview !== undefined) {
      try {
        await preview.release();
      } catch (error) {
      }
    }
    if (photo !== undefined) {
      try {
        await photo.release();
      } catch (error) {
      }
    }
    if (session !== undefined) {
      try {
        await session.release();
      } catch (error) {
      }
    }
  }

  private async retryCamera(): Promise<void> {
    this.cameraError = '';
    this.cameraState = STATE_INITIALIZING;
    await this.releaseCamera();
    if (this.pageVisible && this.surfaceReady && this.permissionGranted) {
      await this.initCamera();
    } else if (!this.permissionGranted) {
      // 权限在系统层被撤销：回到 idle，由权限引导层接管
      this.cameraState = STATE_IDLE;
    }
  }

  private async switchCamera(): Promise<void> {
    if (this.initializing) {
      this.toast('相机正在初始化，请稍候');
      return;
    }
    if (!this.cameraReady) {
      this.toast('相机尚未就绪');
      return;
    }
    if (this.capturing || this.processing) {
      this.toast('请等待当前照片处理完成');
      return;
    }
    const report: CameraCapabilityReport | undefined = this.capability;
    if (report === undefined || !report.hasBack || !report.hasFront) {
      this.toast('本设备不支持前后摄切换');
      return;
    }
    const previous: camera.CameraPosition = this.targetPosition;
    this.targetPosition = previous === camera.CameraPosition.CAMERA_POSITION_BACK ?
      camera.CameraPosition.CAMERA_POSITION_FRONT : camera.CameraPosition.CAMERA_POSITION_BACK;
    await this.releaseCamera();
    if (!this.pageVisible) {
      return;
    }
    await this.initCamera();
    if (this.cameraState === STATE_ERROR && previous !== this.targetPosition) {
      this.targetPosition = previous;
      this.toast('切换摄像头失败，已回退到原摄像头');
      await this.releaseCamera();
      if (this.pageVisible) {
        await this.initCamera();
      }
    }
  }

  /**
   * 闪光灯三态切换，与 Android 一致：关 → 自动 → 开 → 关。
   * 跳过设备未上报的模式；若没有任何可切换模式则提示并保持现状。
   */
  private toggleFlash(): void {
    const session: camera.PhotoSession | undefined = this.photoSession;
    if (session === undefined || !this.flashAvailable) {
      this.toast('本设备不支持闪光灯');
      return;
    }
    const current: camera.FlashMode = this.flashMode;
    let candidate: camera.FlashMode = this.nextFlashMode(current);
    for (let i = 0; i < 3; i++) {
      if (candidate === current) {
        break;
      }
      try {
        if (session.isFlashModeSupported(candidate)) {
          session.setFlashMode(candidate);
          this.flashMode = candidate;
          this.persistFlashMode();
          this.refreshCaptureInfo();
          this.toast(this.flashToast(candidate));
          return;
        }
      } catch (error) {
        Logger.warn(TAG, `切换闪光灯失败：${formatError(error as Object)}`);
        break;
      }
      candidate = this.nextFlashMode(candidate);
    }
    this.toast('本设备不支持其他闪光灯模式');
  }

  /** 与 Android 循环顺序一致：OFF → AUTO → ON → OFF。 */
  private nextFlashMode(mode: camera.FlashMode): camera.FlashMode {
    if (mode === camera.FlashMode.FLASH_MODE_CLOSE) {
      return camera.FlashMode.FLASH_MODE_AUTO;
    }
    if (mode === camera.FlashMode.FLASH_MODE_AUTO) {
      return camera.FlashMode.FLASH_MODE_OPEN;
    }
    return camera.FlashMode.FLASH_MODE_CLOSE;
  }

  /** 只接受 OFF/AUTO/ON；其他值（例如 ALWAYS_OPEN）回退默认 AUTO。 */
  private decodeFlashMode(raw: number): camera.FlashMode {
    const value: number = Math.round(raw);
    if (value === camera.FlashMode.FLASH_MODE_CLOSE) {
      return camera.FlashMode.FLASH_MODE_CLOSE;
    }
    if (value === camera.FlashMode.FLASH_MODE_OPEN) {
      return camera.FlashMode.FLASH_MODE_OPEN;
    }
    return camera.FlashMode.FLASH_MODE_AUTO;
  }

  /**
   * 把当前闪光模式应用到会话。Camera Kit API 12 提供 FLASH_MODE_AUTO；
   * 若设备未上报所选模式（AUTO 或 ON），回退 OFF 并记录日志，不静默改成常亮。
   */
  private applyFlashModeToSession(session: camera.PhotoSession): void {
    if (!this.flashAvailable) {
      return;
    }
    try {
      if (session.isFlashModeSupported(this.flashMode)) {
        session.setFlashMode(this.flashMode);
        return;
      }
      Logger.warn(TAG, `设备不支持闪光模式 ${this.flashMode}，回退关闭`);
      if (session.isFlashModeSupported(camera.FlashMode.FLASH_MODE_CLOSE)) {
        session.setFlashMode(camera.FlashMode.FLASH_MODE_CLOSE);
      }
      // 仅本次会话回退；持久化偏好在下次启动/重建会话时重试。
      this.flashMode = camera.FlashMode.FLASH_MODE_CLOSE;
    } catch (error) {
      Logger.warn(TAG, `应用闪光灯模式失败：${formatError(error as Object)}`);
    }
  }

  private persistFlashMode(): void {
    CameraSettings.setNumber(KEY_FLASH_MODE, Number(this.flashMode));
  }

  private flashModeText(): string {
    if (this.flashMode === camera.FlashMode.FLASH_MODE_OPEN) {
      return '开';
    }
    if (this.flashMode === camera.FlashMode.FLASH_MODE_AUTO) {
      return '自动';
    }
    return '关';
  }

  private flashLabel(): string {
    return `闪光 ${this.flashModeText()}`;
  }

  private flashActive(): boolean {
    return this.flashAvailable && this.flashMode !== camera.FlashMode.FLASH_MODE_CLOSE;
  }

  private flashToast(mode: camera.FlashMode): string {
    if (mode === camera.FlashMode.FLASH_MODE_OPEN) {
      return '闪光：开';
    }
    if (mode === camera.FlashMode.FLASH_MODE_AUTO) {
      return '闪光：自动';
    }
    return '闪光：关';
  }

  private queryFlashAvailable(session: camera.PhotoSession): boolean {
    try {
      if (!session.hasFlash()) {
        return false;
      }
      // Camera Kit 提供 AUTO；只要上报任一可交互模式即可启用按钮。
      return session.isFlashModeSupported(camera.FlashMode.FLASH_MODE_AUTO) ||
        session.isFlashModeSupported(camera.FlashMode.FLASH_MODE_OPEN) ||
        session.isFlashModeSupported(camera.FlashMode.FLASH_MODE_CLOSE);
    } catch (error) {
      return false;
    }
  }

  // ================= 拍照 =================

  private async capturePhoto(): Promise<void> {
    if (!this.cameraReady) {
      this.toast('相机尚未就绪');
      return;
    }
    if (this.capturing || this.processing) {
      this.toast('正在处理上一张照片');
      return;
    }
    const output: camera.PhotoOutput | undefined = this.photoOutput;
    if (output === undefined) {
      this.toast('相机输出不可用，请重试');
      return;
    }
    this.capturing = true;
    // 快门按下瞬间的倍率快照：照片处理期间用户可能继续变焦，元数据不能记录成新倍率。
    this.captureZoomRatio = this.currentZoomRatio();
    this.captureBaseTitle = `LumaCraft_${Date.now()}`;
    this.latestGyroFile = '';
    this.latestMetadataFile = '';
    // 新一张照片开始时清除上一张的自动优化提示，避免状态行误指当前照片。
    this.autoNote = '';
    this.lastIso = 0;
    this.lastShutterNs = 0;
    this.lastAperture = 0;
    this.lastFocalLengthMm = 0;
    this.refreshCaptureInfo();
    this.gyroCaptureRequested = this.gyroEnabled && this.gyroSupported;
    if (this.gyroCaptureRequested) {
      // 不 await：传感器启动约几十毫秒，不应阻塞快门；stop() 会等待启动任务完成。
      this.startGyroForCapture(this.captureBaseTitle);
    }
    // 自动优化只在快门按下到照片返回的窗口内采样横滚；不阻塞拍照。
    this.captureAutoOptimizeRequested = this.effectiveAutoOptimizeEnabled();
    if (this.captureAutoOptimizeRequested) {
      this.rollProbe.start();
    }
    try {
      const settings: camera.PhotoCaptureSetting = {
        quality: camera.QualityLevel.QUALITY_LEVEL_HIGH,
        rotation: this.getPhotoRotation(output)
      };
      try {
        if (this.isFront && output.isMirrorSupported()) {
          settings.mirror = true;
        }
      } catch (error) {
        // 镜像能力探测失败不影响拍照
      }
      await withTimeout(output.capture(settings), 8000, '触发拍照');
      this.armCaptureWatchdog();
    } catch (error) {
      this.capturing = false;
      this.clearCaptureWatchdog();
      this.rollProbe.cancel();
      this.captureAutoOptimizeRequested = false;
      await this.stopGyroRecording(false);
      this.toast(`拍照失败：${this.mapCameraError(error as Object)}`);
      Logger.error(TAG, `拍照失败：${formatError(error as Object)}`);
    }
  }

  private onPhotoAvailable = (err: BusinessError, photo: camera.Photo): void => {
    if (err !== undefined && err !== null) {
      this.finishCaptureFailure(`获取照片失败：${formatError(err as Object)}`);
      return;
    }
    if (photo === undefined || photo === null || photo.main === undefined) {
      this.finishCaptureFailure('相机返回的照片数据为空');
      return;
    }
    this.handlePhoto(photo).catch((error: BusinessError) => {
      Logger.error(TAG, `照片回调处理异常：${formatError(error as Object)}`);
      this.capturing = false;
      this.photoProcessing = false;
      this.clearCaptureWatchdog();
    });
  };

  private async handlePhoto(photo: camera.Photo): Promise<void> {
    if (this.photoProcessing) {
      // 极端情况下同一张照片可能重复回调；释放多余引用，避免内存泄漏
      try {
        await photo.main.release();
      } catch (error) {
      }
      return;
    }
    this.photoProcessing = true;
    // 照片回调已到达：拍照看门狗只负责“迟迟拿不到结果”，不应在后续优化/调色期间误触发。
    this.clearCaptureWatchdog();
    let jpeg: ArrayBuffer | undefined = undefined;
    try {
      const component: ArrayBuffer = await MediaLib.getPhotoJpeg(photo, 8000);
      // 立即复制并释放相机 Image：后续保存/系统授权弹窗可能耗时较长，
      // 长时间持有 photo.main 会影响相机缓冲区回收与后续拍照。
      jpeg = MediaLib.copyBuffer(component);
    } catch (error) {
      Logger.error(TAG, `读取照片数据失败：${formatError(error as Object)}`);
      this.toast(`读取照片失败：${formatError(error as Object)}`);
    } finally {
      try {
        await photo.main.release();
      } catch (error) {
        Logger.warn(TAG, `释放相机照片内存失败：${formatError(error as Object)}`);
      }
    }

    try {
      if (jpeg !== undefined) {
        // 横滚角在读取 JPEG 后立即冻结，避免等待陀螺仪收尾时用户移动手机影响校正方向。
        const rollDegrees: number = this.rollProbe.stop();
        // 拍照已成功，保留拍照窗口内记录的陀螺仪 CSV；随后再处理高开销的 LUT。
        const gyroFile: string = this.gyroCaptureRequested ? await this.stopGyroRecording(true) : '';
        await this.processCapturedJpeg(jpeg, this.captureBaseTitle, gyroFile, rollDegrees);
      } else {
        this.rollProbe.cancel();
        await this.stopGyroRecording(false);
      }
    } catch (error) {
      Logger.error(TAG, `照片处理失败：${formatError(error as Object)}`);
      this.toast(`照片处理失败：${formatError(error as Object)}`);
    } finally {
      this.rollProbe.cancel();
      this.captureAutoOptimizeRequested = false;
      this.gyroCaptureRequested = false;
      this.photoProcessing = false;
      this.capturing = false;
      this.clearCaptureWatchdog();
    }
  }

  private async processCapturedJpeg(jpeg: ArrayBuffer, baseTitle: string,
    gyroFile: string, rollDegrees: number): Promise<void> {
    // 缩略图属于“锦上添花”，失败不阻塞保存
    try {
      const thumbnail: image.PixelMap = await MediaLib.decodeJpeg(jpeg, 220);
      this.replaceThumbnail(thumbnail);
    } catch (error) {
      Logger.warn(TAG, `生成缩略图失败：${formatError(error as Object)}`);
    }

    const originalUri: string = await MediaLib.saveImageBuffer(this.context, jpeg, baseTitle);
    this.lastPhotoUri = originalUri;
    Logger.info(TAG, `原图已保存：${originalUri}`);

    // 原图保存成功后才运行高开销的拍后处理；失败/取消只提示，不阻塞原图。
    // AI 增强已包含自动优化链与场景 LUT，开启时不再重复生成 `_AUTO`。
    const aiRequested: boolean = this.effectiveAiEnabled() && !this.destroyed;
    let autoResult: PhotoOptimizeResult | undefined = undefined;
    let aiResult: PhotoOptimizeResult | undefined = undefined;
    if (aiRequested) {
      aiResult = await this.runAiEnhance(jpeg, baseTitle, rollDegrees);
    } else if (this.captureAutoOptimizeRequested && !this.destroyed) {
      autoResult = await this.runAutoOptimize(jpeg, baseTitle, rollDegrees);
    }

    // EXIF + 旁车属于附加信息，失败不能影响成片；缺失字段保持 0/空，UI 显示“—”。
    try {
      const exif: ExifSnapshot = await CaptureMetadata.readExif(jpeg);
      this.lastIso = exif.iso;
      this.lastShutterNs = exif.shutterNs;
      this.lastAperture = exif.aperture;
      this.lastFocalLengthMm = exif.focalLengthMm;
      const metadata: CaptureMetadata = new CaptureMetadata(Date.now(),
        this.photoWidth > 0 ? this.photoWidth : exif.width,
        this.photoHeight > 0 ? this.photoHeight : exif.height);
      metadata.lens = this.isFront ? 'front' : 'back';
      metadata.orientation = this.getDeviceDegree();
      // 与 Android 一致：只有强制开启（ON）才在旁车中标记 flash=true；AUTO 不虚报。
      metadata.flash = this.flashMode === camera.FlashMode.FLASH_MODE_OPEN;
      metadata.exposureCompensation = this.evValue;
      // 记录快门按下时真实生效的变焦倍率，与 Android LC_META.zoomRatio 对齐。
      metadata.zoomRatio = this.captureZoomRatio;
      if (exif.iso > 0) {
        metadata.iso = exif.iso;
      }
      if (exif.shutterNs > 0) {
        metadata.shutterNs = exif.shutterNs;
      }
      if (exif.aperture > 0) {
        metadata.aperture = exif.aperture;
      }
      if (exif.focalLengthMm > 0) {
        metadata.focalLengthMm = exif.focalLengthMm;
      }
      // AI 自动滤镜开启时成片副本由场景决定，不把手动滤镜写进旁车，避免元数据失真。
      if (this.effectiveLutEnabled() && !this.effectiveAiEnabled()) {
        metadata.lut = LutPresets.getInfo(this.selectedLut).id;
      }
      if (gyroFile.length > 0) {
        metadata.gyroCsv = gyroFile;
      }
      // 自动优化参数快照（来源标签/跳过阶段/耗时）；旧版本旁车没有这些可选字段。
      if (autoResult !== undefined) {
        metadata.autoOptimizeApplied = autoResult.ok;
        metadata.autoOptimizeNotes = autoResult.note;
        metadata.autoOptimizeParameters = autoResult.parameters;
      }
      // AI 增强参数快照：场景、调参、LUT 与跳过原因。
      if (aiResult !== undefined) {
        metadata.aiEnhanceApplied = aiResult.ok;
        metadata.aiEnhanceNotes = aiResult.note;
        metadata.aiEnhanceParameters = aiResult.parameters;
      }
      const sidecar: string = await CaptureMetadata.writeSidecar(this.context, baseTitle, metadata);
      if (sidecar.length > 0) {
        this.latestMetadataFile = sidecar;
      }
      this.refreshCaptureInfo();
    } catch (error) {
      Logger.warn(TAG, `构建拍摄信息失败：${formatError(error as Object)}`);
    }

    // 用户取消的是整段拍后处理：原图与旁车已保留，不再继续生成 AI/LUT 副本。
    if ((autoResult !== undefined && autoResult.cancelled) ||
      (aiResult !== undefined && aiResult.cancelled)) {
      return;
    }
    if (aiResult !== undefined) {
      // AI 增强已优先执行：原图始终保留；手动 LUT 选择与设置不被修改，
      // 关闭 AI 后继续按手动选择生成副本。
      this.aiNote = aiResult.note;
      if (aiResult.ok) {
        let message: string = aiResult.note;
        if (gyroFile.length > 0) {
          message += ' · 陀螺仪 CSV 已记录';
        }
        this.toast(message);
      }
    } else if (this.effectiveLutEnabled() && !this.destroyed) {
      await this.bakeLutCopy(jpeg, baseTitle);
    } else {
      let message: string = '已保存到系统相册';
      if (autoResult !== undefined && autoResult.ok) {
        message += ' · 已另存 _AUTO 副本';
      }
      if (gyroFile.length > 0) {
        message += ' · 陀螺仪 CSV 已记录';
      }
      this.toast(message);
    }
  }

  /**
   * 本地自动优化：复用 PhotoOptimizer 在像素副本上完成降噪/色调/WB/锐化/小角度横滚校正，
   * 另存 `_AUTO` 副本。原图已在调用前保存且不会被修改；失败/取消只更新状态提示。
   */
  private async runAutoOptimize(jpeg: ArrayBuffer, baseTitle: string,
    rollDegrees: number): Promise<PhotoOptimizeResult> {
    const token: CancelToken = new CancelToken();
    this.processingToken = token;
    this.processing = true;
    this.processingTitle = '正在本地自动优化';
    this.progress = 0;
    try {
      const options: PhotoOptimizeOptions = new PhotoOptimizeOptions();
      options.rollDegrees = rollDegrees;
      options.rollSource = Number.isFinite(rollDegrees) ? '加速度计（拍摄时）' : '';
      options.manualKelvin = 0;
      const result: PhotoOptimizeResult = await PhotoOptimizer.optimize(
        this.context, jpeg, baseTitle, options, token, (ratio: number): void => {
          this.progress = Math.round(ratio * 100);
        });
      this.autoNote = result.note;
      if (result.ok) {
        Logger.info(TAG, result.note);
      } else if (result.cancelled) {
        Logger.info(TAG, result.note);
      } else {
        Logger.warn(TAG, result.note);
      }
      this.toast(result.note);
      return result;
    } catch (error) {
      // PhotoOptimizer 设计为不抛异常；这里仍兜底，保证拍摄流程不被优化器打断。
      const result: PhotoOptimizeResult = new PhotoOptimizeResult();
      result.error = formatError(error as Object);
      result.note = `本地自动优化失败，原图已保留：${result.error}`;
      this.autoNote = result.note;
      Logger.warn(TAG, result.note);
      this.toast(result.note);
      return result;
    } finally {
      this.processing = false;
      this.progress = 0;
      this.processingToken = undefined;
      this.processingTitle = '正在应用 LUT';
    }
  }

  private async bakeLutCopy(jpeg: ArrayBuffer, baseTitle: string): Promise<void> {
    const token: CancelToken = new CancelToken();
    this.processingToken = token;
    this.processing = true;
    this.processingTitle = '正在应用 LUT';
    this.progress = 0;
    let source: image.ImageSource | undefined = undefined;
    let pixelMap: image.PixelMap | undefined = undefined;
    let packer: image.ImagePacker | undefined = undefined;
    try {
      const preset: LutPresetInfo = LutPresets.getInfo(this.selectedLut);
      source = image.createImageSource(jpeg);
      if (source === undefined) {
        throw new LumacraftError('无法解析照片数据');
      }
      const info: image.ImageInfo = await withTimeout(source.getImageInfo(), 5000, '读取照片信息');
      const desired: image.Size = LutProcessor.fitToPixelBudget(info.size.width, info.size.height, MAX_LUT_PIXELS);
      const decodeOptions: image.DecodingOptions = {
        desiredSize: desired,
        desiredPixelFormat: image.PixelMapFormat.RGBA_8888,
        editable: true
      };
      pixelMap = await withTimeout(source.createPixelMap(decodeOptions), 10000, '解码照片');
      if (pixelMap === undefined) {
        throw new LumacraftError('解码照片失败');
      }

      const lut: Lut3D = LutPresets.getLut(this.selectedLut);
      await LutProcessor.applyToPixelMap(pixelMap, lut, this.lutStrength, token, (ratio: number) => {
        this.progress = Math.round(ratio * 100);
      });

      packer = image.createImagePacker();
      const packingOptions: image.PackingOption = {
        format: 'image/jpeg',
        quality: 92
      };
      const baked: ArrayBuffer = await withTimeout(packer.packing(pixelMap, packingOptions), 15000, '编码 LUT 照片');
      const title: string = `${baseTitle}_${preset.id}`;
      const uri: string = await MediaLib.saveImageBuffer(this.context, baked, title);
      this.lastPhotoUri = uri;
      Logger.info(TAG, `LUT 副本已保存：${uri}`);
      this.toast(`已保存「${preset.name}」调色副本`);
    } catch (error) {
      if (hasErrorCode(error as Object, ERR_CANCELLED)) {
        this.toast('已取消 LUT 处理，原图已保存');
      } else if (formatError(error as Object).indexOf('用户取消') >= 0) {
        this.toast('已取消保存调色副本，原图已保留');
      } else {
        Logger.error(TAG, `LUT 处理失败：${formatError(error as Object)}`);
        this.toast(`LUT 处理失败：${formatError(error as Object)}`);
      }
    } finally {
      if (packer !== undefined) {
        try {
          await packer.release();
        } catch (error) {
        }
      }
      if (pixelMap !== undefined) {
        try {
          await pixelMap.release();
        } catch (error) {
        }
      }
      if (source !== undefined) {
        try {
          await source.release();
        } catch (error) {
        }
      }
      this.processing = false;
      this.progress = 0;
      this.processingToken = undefined;
    }
  }

  /**
   * AI 自动滤镜（拍摄后应用，非实时预览）：
   * 1) PhotoOptimizer 解码成片并做端侧场景分类；
   * 2) 按全部相机参数/EXIF 做降噪、高光保护、白平衡、锐化、清晰度与输出 S 曲线；
   * 3) 按成片场景选择 LUT 作为最后一步，另存 `_AI` 增强副本，原图始终保留。
   *
   * 与 Android `AutoOptimizer.AiOptions` 的处理顺序与场景调参一致；
   * 未识别场景时不套 LUT，但仍执行完整自动修补。
   */
  private async runAiEnhance(jpeg: ArrayBuffer, baseTitle: string,
    rollDegrees: number): Promise<PhotoOptimizeResult> {
    const token: CancelToken = new CancelToken();
    this.processingToken = token;
    this.processing = true;
    this.processingTitle = 'AI 正在分析场景';
    this.progress = 0;
    try {
      const options: PhotoOptimizeOptions = new PhotoOptimizeOptions();
      options.rollDegrees = rollDegrees;
      options.rollSource = Number.isFinite(rollDegrees) ? '加速度计（拍摄时）' : '';
      options.manualKelvin = 0;
      options.outputSuffix = '_AI';
      options.aiEnhance = true;
      // 动态 LUT 已包含曝光/对比/饱和度/色温，PhotoOptimizer 不再叠加固定曲线。
      options.dynamicAiLut = true;
      const look: AiLook | undefined = this.selectedAiLook();
      options.aiLutProvider = (scene: SceneResult): AiLutSelection | undefined => {
        const activeLook: AiLook | undefined = look;
        if (activeLook === undefined) {
          return undefined;
        }
        // 用成片自身统计重建 33³ LUT：同一风格在不同画面下结果不同。
        const lut: Lut3D = AiAdaptiveLut.build(activeLook, scene.stats, scene.scene);
        return new AiLutSelection(lut, this.lutStrength, activeLook.presetId,
          activeLook.displayName);
      };
      this.processingTitle = 'AI 正在生成增强副本';
      const result: PhotoOptimizeResult = await PhotoOptimizer.optimize(
        this.context, jpeg, baseTitle, options, token, (ratio: number): void => {
          this.progress = Math.round(ratio * 100);
        });
      this.aiNote = result.note;
      if (result.ok) {
        this.lastPhotoUri = result.uri;
        Logger.info(TAG, result.note);
      } else {
        // 失败/取消在这里提示；成功提示统一由 processCapturedJpeg 带上 CSV 信息。
        this.toast(result.note);
      }
      return result;
    } catch (error) {
      const message: string = formatError(error as Object);
      const result: PhotoOptimizeResult = new PhotoOptimizeResult();
      if (hasErrorCode(error as Object, ERR_CANCELLED) || message.indexOf('用户取消') >= 0) {
        result.cancelled = true;
        result.note = 'AI 增强已取消，原图已保留';
      } else {
        result.error = message;
        result.note = `AI 增强失败，原图已保留：${message}`;
        Logger.error(TAG, result.note);
      }
      this.aiNote = result.note;
      this.toast(result.note);
      return result;
    } finally {
      this.processing = false;
      this.progress = 0;
      this.processingToken = undefined;
      this.processingTitle = '正在应用 LUT';
    }
  }

  private finishCaptureFailure(message: string): void {
    Logger.error(TAG, message);
    this.capturing = false;
    this.photoProcessing = false;
    this.clearCaptureWatchdog();
    this.rollProbe.cancel();
    this.captureAutoOptimizeRequested = false;
    this.discardGyroQuietly();
    this.toast(message);
  }

  private armCaptureWatchdog(): void {
    this.clearCaptureWatchdog();
    this.captureWatchdog = setTimeout(() => {
      if (this.capturing) {
        this.capturing = false;
        this.photoProcessing = false;
        this.rollProbe.cancel();
        this.captureAutoOptimizeRequested = false;
        this.discardGyroQuietly();
        this.toast('拍照结果返回超时，请重试');
      }
    }, 15000);
  }

  private clearCaptureWatchdog(): void {
    if (this.captureWatchdog >= 0) {
      clearTimeout(this.captureWatchdog);
      this.captureWatchdog = -1;
    }
  }

  private cancelProcessing(): void {
    const token: CancelToken | undefined = this.processingToken;
    if (token !== undefined) {
      token.cancel();
    }
  }

  // ================= 拍摄比例 =================

  private isAspectSupported(key: string): boolean {
    if (key === 'original') {
      return true;
    }
    if (!this.cameraReady && this.availableAspects.length === 0) {
      // 能力尚未探测：不做“不可用”误判，最终由 initCamera 按真实档位回退。
      return true;
    }
    return this.availableAspects.indexOf(key) >= 0;
  }

  /** 下拉项是否标注并禁用：只有能力已探测且当前镜头确实缺少该档位时才成立。 */
  private isAspectUnavailable(key: string): boolean {
    return this.cameraReady && this.availableAspects.length > 0 && !this.isAspectSupported(key);
  }

  private aspectChipText(): string {
    return CameraCapabilities.aspectChipLabel(this.selectedAspect, this.photoMegapixels);
  }

  private resolutionText(): string {
    if (this.photoWidth <= 0 || this.photoHeight <= 0) {
      return '—';
    }
    return `${this.photoWidth}×${this.photoHeight}`;
  }

  /**
   * 切换拍摄比例：重建相机会话（PhotoOutput 档位在 commitConfig 时固定）。
   * 当前摄像头缺少该比例档位、或系统无法建立预览时，自动恢复原比例，绝不假装成功。
   */
  private async selectAspect(key: string): Promise<void> {
    if (key === this.selectedAspect) {
      this.aspectPickerOpen = false;
      this.showSettings = false;
      return;
    }
    if (this.isAspectUnavailable(key)) {
      this.toast('当前摄像头不支持该拍摄比例');
      return;
    }
    if (this.initializing || this.capturing || this.processing) {
      this.toast('请等待当前操作完成');
      return;
    }
    const previous: string = this.selectedAspect;
    this.selectedAspect = key;
    CameraSettings.setString(KEY_SELECTED_ASPECT, key);
    this.aspectPickerOpen = false;
    this.showSettings = false;
    if (!this.cameraReady) {
      this.photoMegapixels = 0;
      this.refreshCaptureInfo();
      return;
    }
    await this.releaseCamera();
    if (!this.pageVisible) {
      return;
    }
    await this.initCamera();
    if (this.cameraState === STATE_ERROR) {
      this.toast('该比例无法建立预览，已恢复原比例');
      this.selectedAspect = previous;
      CameraSettings.setString(KEY_SELECTED_ASPECT, previous);
      await this.releaseCamera();
      if (this.pageVisible) {
        await this.initCamera();
      }
    } else if (this.selectedAspect !== key) {
      // initCamera 在摄像头缺少该比例时会回退原画，同步修正持久化值。
      CameraSettings.setString(KEY_SELECTED_ASPECT, this.selectedAspect);
    }
  }

  // ================= 简易模式 / 实时信息 =================

  /** 简易模式：关闭 Pro、网格、拍摄信息与 LUT 副本；退出后恢复用户原选择。 */
  private toggleSimpleMode(): void {
    if (!this.simpleMode) {
      this.savedGridEnabled = this.gridEnabled;
      this.savedShowCaptureInfo = this.showCaptureInfo;
      if (this.proOpen) {
        this.flushProDebounce();
        this.proOpen = false;
      }
      this.simpleMode = true;
      this.gridEnabled = false;
      this.showCaptureInfo = false;
      // 只持久化简易模式开关本身，网格/信息偏好保留供退出时恢复（与 Android 一致）。
      CameraSettings.setBoolean(KEY_SIMPLE_MODE, true);
      this.toast($r('app.string.camera_simple_on'));
    } else {
      this.simpleMode = false;
      // 优先读回持久化偏好：简易模式期间用户在设置里改动网格/拍摄信息也不会丢失。
      this.gridEnabled = CameraSettings.getBoolean(KEY_GRID_ENABLED, this.savedGridEnabled);
      this.showCaptureInfo = CameraSettings.getBoolean(KEY_SHOW_CAPTURE_INFO, this.savedShowCaptureInfo);
      CameraSettings.setBoolean(KEY_SIMPLE_MODE, false);
      this.toast($r('app.string.camera_simple_off'));
    }
    this.refreshCaptureInfo();
  }

  /** 生效的 LUT 开关：简易模式不生成 LUT 副本，避免风格突变。 */
  private effectiveLutEnabled(): boolean {
    return this.lutEnabled && !this.simpleMode && this.selectedLut > 0;
  }

  /** 当前 LUT 条选中的 AI 智能风格；非 AI 预设返回 undefined。 */
  private selectedAiLook(): AiLook | undefined {
    if (this.selectedLut <= 0 || this.selectedLut >= PRESET_INFOS.length) {
      return undefined;
    }
    return AiLook.fromPresetId(PRESET_INFOS[this.selectedLut].id);
  }

  /**
   * 生效的 AI 智能风格：由 LUT 条选择决定，简易模式下不参与，避免风格突变。
   * 选中 AI 风格后拍摄会做场景识别 + 成片统计驱动的动态 LUT。
   */
  private effectiveAiEnabled(): boolean {
    return !this.simpleMode && this.selectedAiLook() !== undefined;
  }

  /**
   * 本地自动优化开关（持久化）。只决定拍摄后是否另存 `_AUTO` 副本，
   * 不修改原图、手动 LUT 或 AI 设置；简易模式下与 LUT/AI 一样不参与。
   */
  private setAutoOptimizeEnabled(enabled: boolean): void {
    this.autoOptimizeEnabled = enabled;
    CameraSettings.setBoolean(KEY_AUTO_OPTIMIZE, enabled);
    if (!enabled) {
      this.autoNote = '';
    }
    this.refreshCaptureInfo();
    this.toast(enabled ? '本地自动优化已开启：拍摄后另存 _AUTO 副本' : '已关闭本地自动优化');
  }

  private effectiveAutoOptimizeEnabled(): boolean {
    return this.autoOptimizeEnabled && !this.simpleMode;
  }

  private startLiveInfoTimer(): void {
    if (this.liveInfoTimer >= 0) {
      return;
    }
    this.liveInfoTimer = setInterval(() => {
      if (!this.pageVisible || this.destroyed) {
        return;
      }
      // 仅当用户需要查看信息时刷新，避免无意义的 1Hz UI 重排。
      if (this.showCaptureInfo || this.proOpen) {
        this.refreshCaptureInfo();
      }
    }, LIVE_INFO_INTERVAL_MS);
  }

  private stopLiveInfoTimer(): void {
    if (this.liveInfoTimer >= 0) {
      clearInterval(this.liveInfoTimer);
      this.liveInfoTimer = -1;
    }
  }

  // ================= 专家模式（EV / WB / 对焦） =================

  private clamp(value: number, min: number, max: number): number {
    if (!Number.isFinite(value)) {
      return min;
    }
    if (value < min) {
      return min;
    }
    return value > max ? max : value;
  }

  /** 用探针结果刷新 UI 可选范围；设备不支持时清空列表并显示禁用原因。 */
  private applyManualCapabilities(cap: ManualCapabilities): void {
    if (cap.exposureCompensationSupported && cap.exposureBiasMax > cap.exposureBiasMin) {
      this.evSupported = true;
      this.evMin = cap.exposureBiasMin;
      this.evMax = cap.exposureBiasMax;
      this.evValue = this.clamp(this.evValue, this.evMin, this.evMax);
    } else {
      this.evSupported = false;
      this.evMin = -2;
      this.evMax = 2;
      this.evValue = 0;
    }

    this.wbModes = cap.whiteBalanceModes;
    let wb: ManualWhiteBalanceMode = ManualWhiteBalanceMode.AUTO;
    if (cap.whiteBalanceModes.indexOf(this.wbMode) >= 0) {
      wb = this.wbMode;
    } else if (cap.whiteBalanceModes.indexOf(ManualWhiteBalanceMode.AUTO) >= 0) {
      wb = ManualWhiteBalanceMode.AUTO;
    } else if (cap.whiteBalanceModes.length > 0) {
      wb = cap.whiteBalanceModes[0];
    }
    this.wbMode = wb;

    this.focusModes = cap.focusModes;
    let focus: camera.FocusMode = camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO;
    if (cap.focusModes.indexOf(this.focusMode) >= 0) {
      focus = this.focusMode;
    } else if (cap.focusModes.indexOf(camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO) >= 0) {
      focus = camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO;
    } else if (cap.focusModes.length > 0) {
      focus = cap.focusModes[0];
    }
    this.focusMode = focus;
  }

  /** 重建会话（切换摄像头/比例）后恢复用户手动参数，避免界面显示手动而底层已回自动。 */
  private reapplyManualParameters(): void {
    const controller: CameraManualController | undefined = this.manualController;
    if (controller === undefined) {
      return;
    }
    if (this.evSupported && this.evValue !== 0) {
      controller.setExposureBias(this.evValue);
    }
    this.evFailureHinted = false;
    if (this.wbModes.length > 0) {
      controller.setWhiteBalanceMode(this.wbMode);
    }
    if (this.focusModes.length > 0) {
      controller.setFocusMode(this.focusMode);
    }
  }

  /**
   * 主界面 EV 滑条：拖动过程中立即下发，不做 150ms 防抖，数值与预览同步更新。
   * 下发失败只提示一次并回零，避免每个滑动事件都弹窗。
   */
  private onEvChanged(value: number): void {
    if (!this.evSupported) {
      return;
    }
    const clamped: number = this.clamp(value, this.evMin, this.evMax);
    this.evValue = clamped;
    this.refreshCaptureInfo();
    const controller: CameraManualController | undefined = this.manualController;
    if (controller === undefined) {
      return;
    }
    if (controller.setExposureBias(clamped)) {
      this.evFailureHinted = false;
      return;
    }
    this.evValue = 0;
    controller.setExposureBias(0);
    this.refreshCaptureInfo();
    if (!this.evFailureHinted) {
      this.evFailureHinted = true;
      this.showHint('EV 设置失败，已回退自动');
    }
  }

  /** 持久化当前 EV；拖动结束/点击滑杆时调用，避免拖动过程中高频写盘。 */
  private persistEv(): void {
    CameraSettings.setNumber(KEY_EV, this.evValue);
  }

  private onWbSelected(mode: ManualWhiteBalanceMode): void {
    this.wbMode = mode;
    this.pendingWbChange = true;
    this.refreshCaptureInfo();
    this.scheduleProApply();
  }

  private onFocusSelected(mode: camera.FocusMode): void {
    this.focusMode = mode;
    this.pendingFocusChange = true;
    this.scheduleProApply();
  }

  /** 白平衡/对焦参数变更 150ms 防抖；EV 已在主滑条上实时下发。 */
  private scheduleProApply(): void {
    if (this.proApplyTimer >= 0) {
      clearTimeout(this.proApplyTimer);
    }
    this.proApplyTimer = setTimeout(() => {
      this.proApplyTimer = -1;
      this.applyProSettings();
    }, 150);
  }

  private flushProDebounce(): void {
    if (this.proApplyTimer >= 0) {
      clearTimeout(this.proApplyTimer);
      this.proApplyTimer = -1;
    }
    this.applyProSettings();
  }

  private stopProDebounce(): void {
    if (this.proApplyTimer >= 0) {
      clearTimeout(this.proApplyTimer);
      this.proApplyTimer = -1;
    }
    this.pendingWbChange = false;
    this.pendingFocusChange = false;
  }

  /**
   * 下发白平衡/对焦参数。任何一步失败都回退对应自动项并提示，不能停留在
   * “看着手动、实际自动”的假状态（规范 7.4）。EV 由主界面滑条即时下发。
   */
  private applyProSettings(): void {
    const controller: CameraManualController | undefined = this.manualController;
    if (controller === undefined) {
      this.pendingWbChange = false;
      this.pendingFocusChange = false;
      return;
    }
    if (this.pendingWbChange) {
      this.pendingWbChange = false;
      if (!controller.setWhiteBalanceMode(this.wbMode)) {
        this.wbMode = this.wbModes.indexOf(ManualWhiteBalanceMode.AUTO) >= 0 ?
          ManualWhiteBalanceMode.AUTO : (this.wbModes.length > 0 ? this.wbModes[0] :
            ManualWhiteBalanceMode.AUTO);
        this.toast('白平衡设置失败，已回退自动');
      }
    }
    if (this.pendingFocusChange) {
      this.pendingFocusChange = false;
      if (!controller.setFocusMode(this.focusMode)) {
        this.focusMode = this.focusModes.indexOf(camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO) >= 0 ?
          camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO : (this.focusModes.length > 0 ? this.focusModes[0] :
            camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO);
        this.toast('对焦模式设置失败，已回退连续自动');
      }
    }
    this.refreshCaptureInfo();
  }

  private resetProParameters(): void {
    this.stopProDebounce();
    const controller: CameraManualController | undefined = this.manualController;
    if (controller !== undefined) {
      // resetAuto 只恢复曝光模式/白平衡/对焦，EV 补偿需要显式归零。
      controller.setExposureBias(0);
      controller.resetAuto();
    }
    this.evValue = 0;
    CameraSettings.setNumber(KEY_EV, 0);
    this.wbMode = this.wbModes.indexOf(ManualWhiteBalanceMode.AUTO) >= 0 ?
      ManualWhiteBalanceMode.AUTO : (this.wbModes.length > 0 ? this.wbModes[0] : ManualWhiteBalanceMode.AUTO);
    this.focusMode = this.focusModes.indexOf(camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO) >= 0 ?
      camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO :
      (this.focusModes.length > 0 ? this.focusModes[0] : camera.FocusMode.FOCUS_MODE_CONTINUOUS_AUTO);
    this.refreshCaptureInfo();
    this.toast('已恢复自动参数');
  }

  private formatEv(value: number): string {
    const safe: number = Number.isFinite(value) ? value : 0;
    return `${safe >= 0 ? '+' : ''}${safe.toFixed(1)}`;
  }

  /**
   * 刷新普通模式一行拍摄信息 + Pro/设置中的完整字段；缺失项统一显示“—”。
   *
   * 普通模式显示的是当前取景参数（WB/EV 为用户当前设置），不再把上一张照片的 EXIF
   * ISO/快门冒充实时值。API 12 的 PhotoSession 未公开实时 ISO/快门回调，因此这里
   * 固定显示“—”，并把最近一张照片的 EXIF 只保留在“拍摄信息/最近拍摄”区块。
   * TODO(API 24+/Native)：接入自动曝光回调或低频元数据采样后填入真实 ISO/快门。
   */
  private refreshCaptureInfo(): void {
    const isoText: string = '—';
    const shutterText: string = '—';
    const wbText: string = CameraManualController.whiteBalanceLabel(this.wbMode);
    const evText: string = this.formatEv(this.evValue);
    this.captureInfoLine = `ISO ${isoText} · 快门 ${shutterText} · WB ${wbText} · EV ${evText}`;

    const lastIsoText: string = this.lastIso > 0 ? `${this.lastIso}` : '—';
    const lastShutterText: string = CaptureMetadata.formatShutter(this.lastShutterNs);
    const lines: Array<string> = [];
    const aspect: PhotoAspectSpec = CameraCapabilities.findAspectSpec(this.selectedAspect);
    lines.push(`分辨率 ${this.resolutionText()}`);
    lines.push(`比例 ${aspect.label}${this.photoMegapixels > 0 ? ' · ' + this.photoMegapixels + 'MP' : ''}`);
    lines.push(`ISO ${lastIsoText}`);
    lines.push(`快门 ${lastShutterText}`);
    lines.push(`光圈 ${this.lastAperture > 0 ? 'f/' + this.lastAperture.toFixed(1) : '—'}`);
    lines.push(`焦距 ${this.lastFocalLengthMm > 0 ? this.lastFocalLengthMm.toFixed(1) + ' mm' : '—'}`);
    lines.push(`白平衡 ${wbText}`);
    lines.push(`曝光补偿 EV ${evText}`);
    lines.push(`闪光 ${this.flashModeText()}`);
    lines.push(`滤镜 ${this.effectiveLutEnabled() ? LutPresets.getInfo(this.selectedLut).name : '原始'}`);
    const aiLook: AiLook | undefined = this.selectedAiLook();
    lines.push(`AI 智能 ${aiLook !== undefined
      ? (this.simpleMode ? `已选 ${aiLook.displayName}（简易模式不应用）`
        : `已选 ${aiLook.displayName} · 拍摄后动态调色`)
      : '未选择（LUT 条中选择 AI 风格）'}`);
    lines.push(`本地自动优化 ${this.autoOptimizeEnabled
      ? (this.simpleMode ? '开启（简易模式不应用）' : '开启 · 另存 _AUTO 副本')
      : '关闭'}${this.autoNote.length > 0 ? ' · ' + this.autoNote : ''}`);
    if (this.autoOptimizeEnabled) {
      lines.push('自动优化跳过：镜头畸变/COLOR_CORRECTION_GAINS（Harmony 无公开 API，详见旁车）');
    }
    lines.push(`陀螺仪 ${this.latestGyroFile.length > 0 ? this.latestGyroFile : '—'}`);
    if (this.latestMetadataFile.length > 0) {
      lines.push(`拍摄信息 ${this.latestMetadataFile}`);
    }
    this.infoLines = lines;
  }

  // ================= 陀螺仪 CSV =================

  private async probeGyro(): Promise<void> {
    try {
      const report: GyroProbeReport = await GyroRecorder.probe();
      if (this.destroyed) {
        return;
      }
      this.gyroProbed = true;
      this.gyroSupported = report.supported;
      this.gyroNote = report.note;
      if (!report.supported) {
        this.gyroEnabled = false;
      } else if (this.settingsLoaded) {
        // 设置恢复可能早于传感器探测完成：探测支持后补上持久化开关。
        this.gyroEnabled = CameraSettings.getBoolean(KEY_GYRO_ENABLED, false);
      }
      if (this.gyroRecorder !== undefined) {
        this.gyroRecorder.configure(report);
      }
    } catch (error) {
      if (!this.destroyed) {
        this.gyroProbed = true;
        this.gyroSupported = false;
        this.gyroNote = '传感器检测失败，陀螺仪记录不可用';
      }
      Logger.warn(TAG, `传感器探测失败：${formatError(error as Object)}`);
    }
  }

  private startGyroForCapture(baseTitle: string): void {
    const recorder: GyroRecorder | undefined = this.gyroRecorder;
    if (recorder === undefined || !this.gyroCaptureRequested) {
      return;
    }
    this.gyroStartTask = this.doStartGyro(recorder, baseTitle);
  }

  private async doStartGyro(recorder: GyroRecorder, baseTitle: string): Promise<void> {
    try {
      const file: string = await recorder.start(baseTitle);
      if (this.destroyed) {
        return;
      }
      if (file.length > 0) {
        this.gyroActive = true;
      } else if (this.gyroCaptureRequested) {
        // 传感器占用/权限/IO 失败：只提示一次，照片仍照常拍摄与保存。
        this.gyroNote = '陀螺仪记录启动失败（权限、传感器占用或 IO 错误）';
        this.toast('陀螺仪记录启动失败，照片仍会正常保存');
      }
    } catch (error) {
      Logger.warn(TAG, `启动陀螺仪记录异常：${formatError(error as Object)}`);
    }
  }

  /** 等待可能尚未完成的 start()，再停止；避免遗留传感器订阅或半开文件。 */
  private async stopGyroRecording(keep: boolean): Promise<string> {
    try {
      await this.gyroStartTask;
    } catch (error) {
    }
    const recorder: GyroRecorder | undefined = this.gyroRecorder;
    const active: boolean = this.gyroActive || (recorder !== undefined && recorder.isActive());
    this.gyroActive = false;
    if (recorder === undefined) {
      return '';
    }
    if (!keep && !active) {
      // 没有正在进行的记录：不能调用 stop(false)，否则会删掉上一张照片已保留的 CSV。
      return '';
    }
    let file: string = '';
    try {
      file = await recorder.stop(keep);
    } catch (error) {
      Logger.warn(TAG, `停止陀螺仪记录失败：${formatError(error as Object)}`);
    }
    if (keep && file.length > 0) {
      this.latestGyroFile = file;
    }
    this.refreshCaptureInfo();
    return file;
  }

  private discardGyroQuietly(): void {
    this.stopGyroRecording(false).catch((error: BusinessError) => {
      Logger.warn(TAG, `丢弃陀螺仪数据失败：${formatError(error as Object)}`);
    });
  }

  private releaseGyroOnHide(): void {
    this.doReleaseGyroOnHide().catch((error: BusinessError) => {
      Logger.warn(TAG, `释放陀螺仪记录失败：${formatError(error as Object)}`);
    });
  }

  private async doReleaseGyroOnHide(): Promise<void> {
    try {
      await this.gyroStartTask;
    } catch (error) {
    }
    const recorder: GyroRecorder | undefined = this.gyroRecorder;
    const stillRecording: boolean = this.gyroActive;
    this.gyroActive = false;
    if (recorder === undefined) {
      return;
    }
    if (stillRecording) {
      // 拍照未完成：CSV 没有对应成片，丢弃半成品。
      await recorder.stop(false);
    } else {
      // 已完成的 CSV 保留，供后续分享/导出；release 不会删除已落盘文件。
      await recorder.release();
    }
  }

  private getPhotoRotation(output: camera.PhotoOutput): camera.ImageRotation {
    try {
      return output.getPhotoRotation(this.getDeviceDegree());
    } catch (error) {
      return camera.ImageRotation.ROTATION_0;
    }
  }

  /**
   * 获取当前屏幕旋转角度。
   * TODO: 折叠屏/平板悬停等特殊形态下 display.rotation 可能不足以描述真实拍摄方向，
   * 后续可结合 sensor 重力方向细化（参考 Camera Kit 官方 getPhotoRotation 示例）。
   */
  private getDeviceDegree(): number {
    try {
      const displayInfo = display.getDefaultDisplaySync();
      // rotation 为 0/1/2/3，分别代表顺时针 0/90/180/270 度。
      // 避免直接依赖 display.Rotation 枚举，兼容不同 API 版本（部分版本该字段类型为 int）。
      const rotation: number = displayInfo.rotation;
      if (rotation === 1) {
        return 90;
      }
      if (rotation === 2) {
        return 180;
      }
      if (rotation === 3) {
        return 270;
      }
      return 0;
    } catch (error) {
      return 0;
    }
  }

  // ================= 错误处理 =================

  private onCameraDeviceError = (err: BusinessError): void => {
    this.handleRuntimeCameraError('相机设备异常', err);
  };

  private onPhotoOutputError = (err: BusinessError): void => {
    this.handleRuntimeCameraError('拍照输出异常', err);
  };

  private onSessionError = (err: BusinessError): void => {
    this.handleRuntimeCameraError('相机会话异常', err);
  };

  private handleRuntimeCameraError(prefix: string, err: BusinessError): void {
    const message: string = `${prefix}：${this.mapCameraError(err as Object)}`;
    Logger.error(TAG, message);
    if (!this.pageVisible) {
      // 页面已隐藏时的迟到错误不弹错误页，避免返回后无法自动重建相机
      return;
    }
    this.cameraReady = false;
    this.cameraState = STATE_ERROR;
    this.cameraError = message;
    this.capturing = false;
    this.clearCaptureWatchdog();
  }

  private mapCameraError(error: Object): string {
    const business = error as BusinessError;
    if (business !== undefined && business.code !== undefined) {
      switch (business.code) {
        case 201:
          return '相机权限被拒绝';
        case 7400101:
          return '相机参数不合法';
        case 7400102:
          return '当前状态不允许该相机操作';
        case 7400103:
          return '相机会话未正确配置';
        case 7400104:
          return '相机会话尚未运行';
        case 7400107:
          return '相机被其他应用占用';
        case 7400108:
          return '相机被系统安全策略禁用';
        case 7400201:
          return '相机服务异常，请重试';
        default:
          return formatError(error);
      }
    }
    return formatError(error);
  }

  // ================= 缩略图与互通 =================

  private async loadLatestThumbnail(): Promise<void> {
    if (!this.readMediaGranted) {
      return;
    }
    const size: image.Size = { width: 180, height: 180 };
    try {
      const thumbnail: image.PixelMap | undefined = await MediaLib.getLatestThumbnail(this.context, size);
      if (thumbnail !== undefined) {
        this.replaceThumbnail(thumbnail);
      }
    } catch (error) {
      Logger.warn(TAG, `加载相册缩略图失败：${formatError(error as Object)}`);
    }
  }

  private replaceThumbnail(pixelMap: image.PixelMap): void {
    if (this.destroyed) {
      // 页面已销毁时异步任务才返回：立即释放，避免 PixelMap 泄漏
      pixelMap.release().catch((error: BusinessError) => {
        Logger.warn(TAG, `释放迟到缩略图失败：${formatError(error as Object)}`);
      });
      return;
    }
    const old: image.PixelMap | undefined = this.lastThumb;
    this.lastThumb = pixelMap;
    if (old !== undefined) {
      // 延迟释放，给新缩略图一帧渲染时间，避免 UI 引用已释放的 PixelMap
      setTimeout(() => {
        old.release().catch((error: BusinessError) => {
          Logger.warn(TAG, `释放旧缩略图失败：${formatError(error as Object)}`);
        });
      }, 500);
    }
  }

  private releaseThumbnail(): void {
    const thumbnail: image.PixelMap | undefined = this.lastThumb;
    this.lastThumb = undefined;
    if (thumbnail !== undefined) {
      thumbnail.release().catch((error: BusinessError) => {
        Logger.warn(TAG, `释放缩略图失败：${formatError(error as Object)}`);
      });
    }
  }

  private async openGallery(): Promise<void> {
    const result = await Interop.openGallery(this.context, this.lastPhotoUri);
    if (!result.success) {
      this.toast(result.message);
    }
  }

  /** 相册缩略图入口：此时才请求相册读取权限（按需，不阻塞首启拍照）。 */
  private async openGalleryFromThumb(): Promise<void> {
    await this.requestMediaPermission();
    await this.openGallery();
  }

  private canSwitchCamera(): boolean {
    return this.cameraReady && this.hasBackCamera && this.hasFrontCamera && !this.initializing;
  }

  private toast(message: ResourceStr): void {
    // 隐藏模式内不使用系统白色 Toast，统一走顶部青色相机提示。
    if (this.stealthMode && typeof message === 'string') {
      this.showHint(message as string);
      return;
    }
    try {
      promptAction.showToast({ message: message, duration: 2200 });
    } catch (error) {
      Logger.warn(TAG, `Toast 失败：${formatError(error as Object)}`);
    }
  }

  // ================= 隐藏模式 / 顶部相机提示 =================

  /** 顶部青色文字 + 半透明底，替代系统白色 Snackbar；2.4 秒后自动消失。 */
  private showHint(message: string): void {
    if (message.length === 0 || this.destroyed) {
      return;
    }
    this.hintText = message;
    this.hintVisible = true;
    if (this.hintTimer >= 0) {
      clearTimeout(this.hintTimer);
    }
    this.hintTimer = setTimeout(() => {
      this.hintTimer = -1;
      this.hintVisible = false;
    }, 2400);
  }

  /** 隐藏模式：收起全部控件，仅保留半透明快门；双击空白或返回退出。 */
  private enterStealthMode(): void {
    if (this.stealthMode) {
      return;
    }
    if (!this.cameraReady) {
      this.showHint('相机尚未就绪');
      return;
    }
    if (this.capturing || this.processing) {
      this.showHint('请等待当前照片处理完成');
      return;
    }
    if (this.proOpen) {
      this.flushProDebounce();
      this.proOpen = false;
    }
    this.showSettings = false;
    this.aspectPickerOpen = false;
    this.stealthMode = true;
    // 隐藏模式不显示变焦徽标；快门长按拖动仍可调节倍率，与 Android 一致。
    this.hideZoomBadge();
    this.showHint('隐藏模式：仅保留快门，双击空白处退出');
  }

  private exitStealthMode(): void {
    if (!this.stealthMode) {
      return;
    }
    this.stealthMode = false;
    this.showHint('已退出隐藏模式');
  }

  // ================= 长按锁焦/曝光 =================

  private onPreviewLongPress(event: GestureEvent): void {
    if (this.stealthMode) {
      return;
    }
    // 双指捏合期间不触发锁焦：等效于 Android 在 ACTION_POINTER_DOWN 时取消锁焦计时器。
    if (this.pinchActive || this.previewMultiTouch) {
      return;
    }
    if (!this.cameraReady) {
      this.showHint('相机尚未就绪');
      return;
    }
    const controller: CameraManualController | undefined = this.manualController;
    if (controller === undefined) {
      this.showHint('相机尚未就绪');
      return;
    }
    const fingers: Array<FingerInfo> = event.fingerList;
    if (this.previewWidth <= 0 || this.previewHeight <= 0 ||
      fingers === undefined || fingers.length === 0) {
      return;
    }
    if (fingers.length > 1) {
      return;
    }
    const finger: FingerInfo = fingers[0];
    const localX: number = Number(finger.localX);
    const localY: number = Number(finger.localY);
    if (!Number.isFinite(localX) || !Number.isFinite(localY)) {
      return;
    }
    const point: camera.Point = this.toFocusPoint(localX, localY);
    if (!controller.beginFocusLock(point.x, point.y)) {
      this.showHint('本设备不支持长按锁焦/曝光');
      return;
    }
    this.focusX = localX;
    this.focusY = localY;
    this.focusVisible = true;
    this.focusLocked = true;
    if (this.focusHideTimer >= 0) {
      clearTimeout(this.focusHideTimer);
      this.focusHideTimer = -1;
    }
    if (this.focusLockTimer >= 0) {
      clearTimeout(this.focusLockTimer);
    }
    this.hapticFeedback();
    // 给 AF/AE 约 650ms 收敛时间，再切换到设备支持的锁定模式；不支持则如实提示。
    this.focusLockTimer = setTimeout(() => {
      this.focusLockTimer = -1;
      if (this.destroyed || !this.focusLocked) {
        return;
      }
      const active: CameraManualController | undefined = this.manualController;
      if (active === undefined) {
        return;
      }
      const result: FocusLockResult = active.completeFocusLock();
      if (result.focusLocked && result.exposureLocked) {
        this.showHint('已锁定对焦/曝光，轻点画面解锁');
      } else if (result.focusLocked) {
        this.showHint('已锁定对焦，轻点画面解锁');
      } else if (result.exposureLocked) {
        this.showHint('已锁定曝光，轻点画面解锁');
      } else {
        this.showHint('已锁定对焦点（设备不支持 AE/AF 锁定模式）');
      }
    }, 650);
  }

  /** 轻点取景器：解锁上次 AE/AF 锁定，并在新位置重新对焦。 */
  private onPreviewTap(event: GestureEvent): void {
    if (this.stealthMode || !this.cameraReady) {
      return;
    }
    // 捏合手势（含刚结束的多指触摸）不应当被识别为点击对焦。
    if (this.pinchActive || this.previewMultiTouch ||
      Date.now() - this.lastMultiTouchAt < 400) {
      return;
    }
    const controller: CameraManualController | undefined = this.manualController;
    if (controller === undefined) {
      return;
    }
    const fingers: Array<FingerInfo> = event.fingerList;
    if (this.previewWidth <= 0 || this.previewHeight <= 0 ||
      fingers === undefined || fingers.length === 0) {
      return;
    }
    const finger: FingerInfo = fingers[0];
    const localX: number = Number(finger.localX);
    const localY: number = Number(finger.localY);
    if (!Number.isFinite(localX) || !Number.isFinite(localY)) {
      return;
    }
    const point: camera.Point = this.toFocusPoint(localX, localY);
    if (!controller.focusAtPoint(point.x, point.y)) {
      this.showHint('本设备不支持点击对焦');
      return;
    }
    this.focusX = localX;
    this.focusY = localY;
    this.focusVisible = true;
    this.focusLocked = false;
    if (this.focusLockTimer >= 0) {
      clearTimeout(this.focusLockTimer);
      this.focusLockTimer = -1;
    }
    if (this.focusHideTimer >= 0) {
      clearTimeout(this.focusHideTimer);
    }
    this.focusHideTimer = setTimeout(() => {
      this.focusHideTimer = -1;
      if (!this.focusLocked) {
        this.focusVisible = false;
      }
    }, 1400);
  }

  /**
   * 屏幕取景坐标 → Camera Kit 归一化对焦点。
   * Camera Kit 以横向设备方向定义坐标（左上原点），竖屏取景时按官方示例换算：
   * point = { y / h, 1 - x / w }。
   */
  private toFocusPoint(localX: number, localY: number): camera.Point {
    const width: number = this.previewWidth > 0 ? this.previewWidth : 1;
    const height: number = this.previewHeight > 0 ? this.previewHeight : 1;
    return {
      x: this.clamp(localY / height, 0, 1),
      y: this.clamp(1 - localX / width, 0, 1)
    };
  }

  private resetFocusOverlay(): void {
    this.focusVisible = false;
    this.focusLocked = false;
    if (this.focusHideTimer >= 0) {
      clearTimeout(this.focusHideTimer);
      this.focusHideTimer = -1;
    }
    if (this.focusLockTimer >= 0) {
      clearTimeout(this.focusLockTimer);
      this.focusLockTimer = -1;
    }
  }

  private clearInteractionTimers(): void {
    this.resetFocusOverlay();
    this.hideZoomBadge();
    this.cancelShutterZoom();
    this.shutterSuppressClick = false;
    this.shutterMovedBeforeLongPress = false;
    this.pinchActive = false;
    this.previewFingerIds.clear();
    this.previewMultiTouch = false;
    if (this.hintTimer >= 0) {
      clearTimeout(this.hintTimer);
      this.hintTimer = -1;
    }
    this.hintVisible = false;
  }

  /** 长按振动（锁焦/快门变焦共用）；无马达、权限缺失或系统拒绝时静默降级。 */
  private hapticFeedback(): void {
    try {
      const effect: vibrator.VibrateTime = { type: 'time', duration: 30 };
      const attribute: vibrator.VibrateAttribute = { id: 0, usage: 'physicalFeedback' };
      vibrator.startVibration(effect, attribute).catch((error: BusinessError) => {
        Logger.warn(TAG, `振动提示失败（忽略）：${formatError(error as Object)}`);
      });
    } catch (error) {
      Logger.warn(TAG, `振动提示不可用（忽略）：${formatError(error as Object)}`);
    }
  }

  // ================= 变焦（捏合 / 快门长按拖动） =================

  /** 读取当前会话的真实变焦倍率；失败时退回 UI 缓存值。 */
  private currentZoomRatio(): number {
    const session: camera.PhotoSession | undefined = this.photoSession;
    if (session !== undefined) {
      try {
        const ratio: number = session.getZoomRatio();
        if (Number.isFinite(ratio) && ratio > 0) {
          return ratio;
        }
      } catch (error) {
        Logger.warn(TAG, `读取变焦倍率失败：${formatError(error as Object)}`);
      }
    }
    return this.zoomRatio;
  }

  /**
   * 读取当前会话支持的变焦范围。Camera Kit 把 Zoom 接口混入 PhotoSession：
   * `getZoomRatioRange()` 返回 [最小, 最大]，`getZoomRatio()` / `setZoomRatio()` 读写倍率。
   * 会话重建（切镜头/比例）后必须重新读取，不能沿用上一颗镜头的范围。
   */
  private refreshZoomCapabilities(session?: camera.PhotoSession): void {
    const target: camera.PhotoSession | undefined = session !== undefined ? session : this.photoSession;
    if (target === undefined) {
      this.zoomMin = 1;
      this.zoomMax = 1;
      this.zoomSupported = false;
      this.zoomRatio = 1;
      return;
    }
    let min: number = 1;
    let max: number = 1;
    try {
      const range: Array<number> = target.getZoomRatioRange();
      if (range !== undefined && range.length >= 2) {
        const rawMin: number = Number(range[0]);
        const rawMax: number = Number(range[range.length - 1]);
        if (Number.isFinite(rawMin) && Number.isFinite(rawMax) && rawMax > 0) {
          min = rawMin > 0 ? rawMin : 1;
          max = rawMax >= min ? rawMax : min;
        }
      }
    } catch (error) {
      Logger.warn(TAG, `读取变焦范围失败：${formatError(error as Object)}`);
    }
    let current: number = 1;
    try {
      const ratio: number = target.getZoomRatio();
      if (Number.isFinite(ratio) && ratio > 0) {
        current = ratio;
      }
    } catch (error) {
      Logger.warn(TAG, `读取变焦倍率失败：${formatError(error as Object)}`);
    }
    this.zoomMin = min;
    this.zoomMax = max;
    this.zoomSupported = max > min;
    this.zoomRatio = this.clamp(current, min, max);
    this.zoomBadgeVisible = false;
    this.clearZoomBadgeTimer();
  }

  /** 会话释放/切镜头时同步复位变焦 UI，避免徽标沿用上一颗镜头的倍率。 */
  private resetZoomState(): void {
    this.zoomMin = 1;
    this.zoomMax = 1;
    this.zoomSupported = false;
    this.zoomRatio = 1;
    this.pinchActive = false;
    this.pinchStartZoom = 1;
    this.previewFingerIds.clear();
    this.previewMultiTouch = false;
    this.lastMultiTouchAt = 0;
    this.zoomBadgeVisible = false;
    this.clearZoomBadgeTimer();
    this.cancelShutterZoom();
  }

  /**
   * 应用目标变焦倍率：夹取到当前会话范围后调用 Zoom.setZoomRatio。
   * 失败只记录日志且不更新徽标，绝不显示未生效的倍率；捏合与快门拖动共用。
   */
  private applyZoomRatio(target: number): void {
    const session: camera.PhotoSession | undefined = this.photoSession;
    if (session === undefined || !Number.isFinite(target) || target <= 0) {
      return;
    }
    const clamped: number = this.clamp(target, this.zoomMin, this.zoomMax);
    try {
      session.setZoomRatio(clamped);
    } catch (error) {
      Logger.warn(TAG, `设置变焦失败：${formatError(error as Object)}`);
      return;
    }
    this.zoomRatio = clamped;
    this.showZoomBadge();
  }

  /** 变焦徽标：隐藏模式不显示（与 Android showZoomBadge 一致）。 */
  private showZoomBadge(): void {
    if (this.stealthMode) {
      return;
    }
    this.zoomBadgeVisible = true;
    this.scheduleZoomBadgeHide(ZOOM_BADGE_LINGER_MS);
  }

  private scheduleZoomBadgeHide(delayMs: number): void {
    this.clearZoomBadgeTimer();
    this.zoomBadgeTimer = setTimeout(() => {
      this.zoomBadgeTimer = -1;
      this.zoomBadgeVisible = false;
    }, delayMs);
  }

  private clearZoomBadgeTimer(): void {
    if (this.zoomBadgeTimer >= 0) {
      clearTimeout(this.zoomBadgeTimer);
      this.zoomBadgeTimer = -1;
    }
  }

  private hideZoomBadge(): void {
    this.clearZoomBadgeTimer();
    this.zoomBadgeVisible = false;
  }

  /** 捏合开始：以手势起点真实倍率为基准，event.scale 是相对起点的累计比例。 */
  private onPinchStart(): void {
    if (this.stealthMode || this.photoSession === undefined) {
      return;
    }
    this.pinchActive = true;
    this.pinchStartZoom = this.currentZoomRatio();
    if (this.zoomSupported) {
      this.zoomRatio = this.pinchStartZoom;
      this.showZoomBadge();
    }
  }

  private onPinchUpdate(event: GestureEvent): void {
    if (!this.pinchActive || !this.zoomSupported) {
      return;
    }
    const scale: number = Number(event.scale);
    if (!Number.isFinite(scale) || scale <= 0) {
      return;
    }
    // 乘法缩放：目标 = 手势起点倍率 × 累计比例，再夹取到设备范围。
    this.applyZoomRatio(this.pinchStartZoom * scale);
  }

  private onPinchEnd(): void {
    if (!this.pinchActive) {
      return;
    }
    this.pinchActive = false;
    if (this.zoomBadgeVisible) {
      this.scheduleZoomBadgeHide(ZOOM_BADGE_END_LINGER_MS);
    }
  }

  /** 取景器触摸：维护按下的手指 id 集合，供长按锁焦判断是否多点触控。 */
  private onPreviewTouch(event: TouchEvent): void {
    if (event.type === TouchType.Up || event.type === TouchType.Cancel) {
      // 抬指即清空：避免陈旧 id 让后续单指锁焦永久失效。
      this.previewFingerIds.clear();
      this.previewMultiTouch = false;
      return;
    }
    if (event.type !== TouchType.Down && event.type !== TouchType.Move) {
      return;
    }
    const touches: TouchObject[] = event.touches;
    if (touches !== undefined) {
      for (let i = 0; i < touches.length; i++) {
        this.previewFingerIds.add(touches[i].id);
      }
    }
    this.previewMultiTouch = this.previewFingerIds.size >= 2;
    if (this.previewMultiTouch) {
      this.lastMultiTouchAt = Date.now();
    }
  }

  // ---- 快门长按拖动变焦（与预览的 480ms 锁焦为独立组件，互不抢占） ----

  private firstTouch(event: TouchEvent): TouchObject | undefined {
    if (event.touches !== undefined && event.touches.length > 0) {
      return event.touches[0];
    }
    if (event.changedTouches !== undefined && event.changedTouches.length > 0) {
      return event.changedTouches[0];
    }
    return undefined;
  }

  private cancelShutterLongPressTimer(): void {
    if (this.shutterLongPressTimer >= 0) {
      clearTimeout(this.shutterLongPressTimer);
      this.shutterLongPressTimer = -1;
    }
  }

  /** 取消快门长按计时并退出变焦拖动状态（不主动隐藏徽标，由调用方决定）。 */
  private cancelShutterZoom(): void {
    this.cancelShutterLongPressTimer();
    this.shutterZoomActive = false;
  }

  private onShutterTouchDown(event: TouchEvent): void {
    this.cancelShutterZoom();
    this.shutterSuppressClick = false;
    this.shutterMovedBeforeLongPress = false;
    const touch: TouchObject | undefined = this.firstTouch(event);
    if (touch === undefined) {
      return;
    }
    const x: number = Number(touch.x);
    const y: number = Number(touch.y);
    if (!Number.isFinite(x) || !Number.isFinite(y)) {
      return;
    }
    this.shutterDownX = x;
    this.shutterDownY = y;
    this.shutterLastY = y;
    this.shutterLongPressTimer = setTimeout(() => {
      this.shutterLongPressTimer = -1;
      this.beginShutterZoom();
    }, SHUTTER_ZOOM_LONG_PRESS_MS);
  }

  /**
   * 长按快门进入变焦模式。即使当前镜头不可变焦也进入该模式，
   * 保证长按松手不会误触发拍照（与 Android ShutterButton 语义一致）。
   */
  private beginShutterZoom(): void {
    if (!this.cameraReady) {
      return;
    }
    this.shutterZoomActive = true;
    this.hapticFeedback();
    if (this.photoSession === undefined || !this.zoomSupported) {
      return;
    }
    this.zoomRatio = this.currentZoomRatio();
    this.showZoomBadge();
  }

  private onShutterTouchMove(event: TouchEvent): void {
    const touch: TouchObject | undefined = this.firstTouch(event);
    if (touch === undefined) {
      return;
    }
    const x: number = Number(touch.x);
    const y: number = Number(touch.y);
    if (!Number.isFinite(x) || !Number.isFinite(y)) {
      return;
    }
    if (this.shutterZoomActive) {
      if (!this.zoomSupported) {
        // 当前镜头不可变焦：长按仍吞掉点击，但不显示虚假倍率。
        return;
      }
      // 向上拖动（y 变小）增大倍率；斜率与 Android zoomByDelta 的 /420 一致。
      const delta: number = this.shutterLastY - y;
      this.shutterLastY = y;
      if (delta !== 0) {
        this.applyZoomRatio(this.zoomRatio * (1 + delta / SHUTTER_ZOOM_DRAG_SCALE));
      }
      return;
    }
    if (!this.shutterMovedBeforeLongPress &&
      (Math.abs(x - this.shutterDownX) > SHUTTER_TOUCH_SLOP_VP ||
        Math.abs(y - this.shutterDownY) > SHUTTER_TOUCH_SLOP_VP)) {
      // 长按阈值前已拖动：按 Android 语义取消长按，且松手不算点击。
      this.shutterMovedBeforeLongPress = true;
      this.cancelShutterLongPressTimer();
    }
  }

  private onShutterTouchUp(): void {
    this.cancelShutterLongPressTimer();
    if (this.shutterZoomActive) {
      this.shutterZoomActive = false;
      // 长按进入变焦后松手：吞掉可能生成的 click，绝不触发拍照。
      this.shutterSuppressClick = true;
      this.scheduleZoomBadgeHide(ZOOM_BADGE_END_LINGER_MS);
      return;
    }
    if (this.shutterMovedBeforeLongPress) {
      this.shutterSuppressClick = true;
    }
  }

  private onShutterTouchCancel(): void {
    this.cancelShutterLongPressTimer();
    if (this.shutterZoomActive) {
      this.shutterZoomActive = false;
      this.scheduleZoomBadgeHide(ZOOM_BADGE_END_LINGER_MS);
    }
    this.shutterSuppressClick = true;
  }

  private onShutterClick(): void {
    if (this.shutterSuppressClick) {
      this.shutterSuppressClick = false;
      return;
    }
    this.capturePhoto();
  }

  // ================= UI =================

  /**
   * 横屏 / 平板使用“预览左 + 控制右”布局（规范 3.5/7.7）。
   * 只要窗口横向（高<宽）或宽度 ≥720vp 就切换，避免 640×360 横屏时底栏把预览挤到 0。
   */
  private isSideLayout(): boolean {
    if (this.windowWidth <= 0 || this.windowHeight <= 0) {
      return false;
    }
    return this.windowWidth > this.windowHeight || this.windowWidth >= 720;
  }

  private sidePanelWidth(): number {
    // 280–360vp：小横屏优先保住预览宽度，大平板按 40% 但不无限拉宽。
    return Math.min(360, Math.max(280, this.windowWidth * 0.4));
  }

  private onRootAreaChange(newArea: Area): void {
    const width: number = Number(newArea.width);
    const height: number = Number(newArea.height);
    if (Number.isFinite(width) && width > 0) {
      this.windowWidth = width;
    }
    if (Number.isFinite(height) && height > 0) {
      this.windowHeight = height;
    }
  }

  @Builder
  PillButton(label: ResourceStr, active: boolean, actionKind: number, enabled: boolean) {
    Button(label)
      .fontSize(11)
      .fontColor(active ? '#071016' : '#DCE3F2')
      .backgroundColor(active ? '#22D3EE' : 'rgba(18,22,31,0.72)')
      .borderRadius(14)
      .height(48)
      .padding({ left: 10, right: 10 })
      .border({ width: 1, color: active ? '#22D3EE' : 'rgba(255,255,255,0.12)' })
      .enabled(enabled)
      .opacity(enabled ? 1 : 0.38)
      .onClick(() => {
        switch (actionKind) {
          case 0:
            this.gridEnabled = !this.gridEnabled;
            CameraSettings.setBoolean(KEY_GRID_ENABLED, this.gridEnabled);
            break;
          case 1:
            this.toggleFlash();
            break;
          case 2:
            this.showSettings = true;
            break;
          case 3:
            this.aspectPickerOpen = !this.aspectPickerOpen;
            break;
          case 4:
            this.switchCamera();
            break;
          default:
            break;
        }
      })
  }

  /** 顶部小眼睛：进入隐藏模式。图标用 Canvas 绘制，避免新增二进制资源。 */
  @Builder
  StealthButton() {
    Stack({ alignContent: Alignment.Center }) {
      EyeGlyph()
    }
    .width(48)
    .height(48)
    .borderRadius(14)
    .backgroundColor('rgba(18,22,31,0.72)')
    .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
    .opacity(this.cameraReady ? 1 : 0.45)
    .accessibilityText('隐藏模式')
    .onClick(() => {
      this.enterStealthMode();
    })
  }

  @Builder
  TopBar() {
    // 顶部优先显示状态与操作；品牌字标移除（规范 7.8），把空间留给比例/设置/切换。
    Row({ space: 8 }) {
      this.StealthButton()
      Blank()
      this.PillButton(this.flashLabel(), this.flashActive(), 1, this.flashAvailable)
      this.PillButton(this.aspectChipText(), this.aspectPickerOpen, 3, true)
      this.PillButton($r('app.string.camera_settings'), this.showSettings, 2, true)
      this.PillButton($r('app.string.camera_switch'), false, 4, this.canSwitchCamera())
    }
    .width('100%')
    .justifyContent(FlexAlign.End)
    .padding({
      left: 16 + this.safeLeft,
      right: 16 + this.safeRight,
      top: this.safeTop + 8,
      bottom: 8
    })
  }

  @Builder
  PreviewArea() {
    // TODO(实时 LUT)：Camera Kit 的 XComponent 预览使用系统 Surface，ArkTS 侧无法直接挂
    // 3D LUT 片段着色器。首版只做“拍摄后应用”；实时预览需 Native C++ + OpenGL/Vulkan，
    // 或 ImageReceiver + 自绘管线，详见 README 已知限制第 1 条。
    Stack({ alignContent: Alignment.Bottom }) {
      XComponent({
        id: 'lumacraft_camera_surface',
        type: XComponentType.SURFACE,
        controller: this.xComponentController
      })
        .width('100%')
        .height('100%')
        .onLoad(() => {
          this.surfaceId = this.xComponentController.getXComponentSurfaceId();
          this.surfaceReady = this.surfaceId.length > 0;
          if (this.surfaceReady && this.permissionGranted && this.pageVisible) {
            this.initCamera();
          }
        })
        .onDestroy(() => {
          this.surfaceId = '';
          this.surfaceReady = false;
          this.releaseCamera();
        })

      // 取景手势层：双指捏合变焦、长按锁焦/曝光、轻点重新对焦。
      // 1% 底色近似透明，仅用于稳定命中测试；onTouch 只做多指计数，不消费事件。
      Row()
        .width('100%')
        .height('100%')
        .backgroundColor('rgba(0,0,0,0.01)')
        .onAreaChange((_oldArea: Area, newArea: Area) => {
          const width: number = Number(newArea.width);
          const height: number = Number(newArea.height);
          if (Number.isFinite(width) && width > 0) {
            this.previewWidth = width;
          }
          if (Number.isFinite(height) && height > 0) {
            this.previewHeight = height;
          }
        })
        .onTouch((event: TouchEvent) => {
          this.onPreviewTouch(event);
        })
        .gesture(
          // 捏合优先：Exclusive 保证一次手势只识别一种，捏合后不会再触发点击对焦。
          GestureGroup(GestureMode.Exclusive,
            PinchGesture({ fingers: 2 })
              .onActionStart(() => {
                this.onPinchStart();
              })
              .onActionUpdate((event: GestureEvent) => {
                this.onPinchUpdate(event);
              })
              .onActionEnd(() => {
                this.onPinchEnd();
              })
              .onActionCancel(() => {
                this.onPinchEnd();
              }),
            LongPressGesture({ repeat: false, duration: 480 })
              .onAction((event: GestureEvent) => {
                this.onPreviewLongPress(event);
              }),
            TapGesture({ count: 1 })
              .onAction((event: GestureEvent) => {
                this.onPreviewTap(event);
              })
          )
        )

      if (this.gridEnabled && !this.simpleMode && !this.stealthMode) {
        GridOverlay()
      }

      if (this.levelEnabled && this.pageActive && !this.stealthMode && !this.simpleMode) {
        LevelOverlay()
      }

      if (!this.stealthMode) {
        Column({ space: 6 }) {
        Row({ space: 8 }) {
          Text(this.isFront ? '前摄' : '后摄')
            .fontSize(9)
            .fontColor('#9AA5BE')
          Text(`${this.tier} 档`)
            .fontSize(9)
            .fontColor('#9AA5BE')
          Text(this.previewLabel)
            .fontSize(9)
            .fontColor('#9AA5BE')
          Text('LUT 拍摄后应用')
            .fontSize(9)
            .fontColor('#6EE7F9')
        }
        .padding({ left: 9, right: 9, top: 4, bottom: 4 })
        .borderRadius(10)
        .backgroundColor('rgba(8,10,15,0.62)')

        if ((this.showCaptureInfo || this.proOpen) && !this.simpleMode) {
          Text(this.captureInfoLine)
            .fontSize(11)
            .fontColor('#E8ECF6')
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .constraintSize({ maxWidth: 300 })
            .padding({ left: 9, right: 9, top: 5, bottom: 5 })
            .borderRadius(9)
            .backgroundColor('rgba(8,10,15,0.66)')
        }

        // AI 自动滤镜结果提示（拍摄后应用；失败/取消也在这里说明原图已保留）。
        if (this.aiNote.length > 0 && !this.simpleMode) {
          Text(this.aiNote)
            .fontSize(9)
            .fontColor('#6EE7F9')
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .constraintSize({ maxWidth: 300 })
            .padding({ left: 9, right: 9, top: 4, bottom: 4 })
            .borderRadius(8)
            .backgroundColor('rgba(8,10,15,0.72)')
        }

        // 本地自动优化结果提示（非阻塞状态行；失败/取消同样说明原图已保留）。
        if (this.autoNote.length > 0 && !this.simpleMode) {
          Text(this.autoNote)
            .fontSize(9)
            .fontColor('#A7F3D0')
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .constraintSize({ maxWidth: 300 })
            .padding({ left: 9, right: 9, top: 4, bottom: 4 })
            .borderRadius(8)
            .backgroundColor('rgba(8,10,15,0.72)')
        }

        if (this.gyroActive) {
          Row({ space: 5 }) {
            Row()
              .width(6)
              .height(6)
              .borderRadius(3)
              .backgroundColor('#F87171')
            Text('GYRO 记录中')
              .fontSize(9)
              .fontColor('#FCA5A5')
          }
          .padding({ left: 8, right: 8, top: 4, bottom: 4 })
          .borderRadius(8)
          .backgroundColor('rgba(127,29,29,0.55)')
        }
      }
      .alignItems(HorizontalAlign.Start)
      .position({ x: 12 + this.safeLeft, y: 12 })
      .hitTestBehavior(HitTestMode.None)
      }

      if (this.focusVisible && !this.stealthMode) {
        Stack({ alignContent: Alignment.Center }) {
          if (this.focusLocked) {
            // 小米相机风格的小方框 + 中心点：长按锁定后常驻，直到轻点画面。
            Row()
              .width(56)
              .height(56)
              .borderRadius(4)
              .border({ width: 1.5, color: '#22D3EE' })
              .backgroundColor('rgba(34,211,238,0.06)')
          } else {
            Row()
              .width(64)
              .height(64)
              .borderRadius(32)
              .border({ width: 1.5, color: '#22D3EE' })
          }
          Row()
            .width(4)
            .height(4)
            .borderRadius(2)
            .backgroundColor('#22D3EE')
        }
        .width(64)
        .height(64)
        .position({
          x: this.clamp(this.focusX - 32, 0, Math.max(0, this.previewWidth - 64)),
          y: this.clamp(this.focusY - 32, 0, Math.max(0, this.previewHeight - 64))
        })
        .hitTestBehavior(HitTestMode.None)
      }

      if (this.zoomBadgeVisible && !this.stealthMode) {
        this.ZoomBadge()
      }

      if (this.cameraState === STATE_INITIALIZING) {
        Column({ space: 8 }) {
          LoadingProgress()
            .width(30)
            .height(30)
            .color('#22D3EE')
          Text('正在启动相机…')
            .fontSize(11)
            .fontColor('#C7D0E4')
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .hitTestBehavior(HitTestMode.None)
      }

      if (this.proOpen) {
        this.ProPanel()
      }
    }
    .layoutWeight(1)
    .width('100%')
    .margin({ left: 12 + this.safeLeft, right: 12 + this.safeRight })
    .borderRadius(24)
    .clip(true)
    .backgroundColor('#05070B')
  }

  /** 变焦倍率徽标（顶部居中），仅捏合/快门拖动期间短暂显示，与 Android zoom_badge 一致。 */
  @Builder
  ZoomBadge() {
    Row() {
      Text(`${this.zoomRatio.toFixed(1)}x`)
        .fontSize(13)
        .fontWeight(FontWeight.Bold)
        .fontColor('#22D3EE')
        .padding({ left: 12, right: 12, top: 6, bottom: 6 })
        .borderRadius(12)
        .backgroundColor('rgba(8,10,15,0.62)')
        .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
    }
    .width('100%')
    .justifyContent(FlexAlign.Center)
    .position({ x: 0, y: 88 })
    .hitTestBehavior(HitTestMode.None)
  }

  // ================= 拍摄比例 / 模式栏 / 专家面板 =================

  /**
   * 顶部比例胶囊的独立下拉：当前项打勾，当前镜头不支持的档位标注并禁用。
   * 全屏透明层只用于点击空白关闭，菜单固定在右上、TopBar 下方。
   */
  @Builder
  AspectMenuOverlay() {
    Stack({ alignContent: Alignment.TopEnd }) {
      Row()
        .width('100%')
        .height('100%')
        .backgroundColor('rgba(0,0,0,0.01)')
        .onClick(() => {
          this.aspectPickerOpen = false;
        })

      Column({ space: 2 }) {
        ForEach(PHOTO_ASPECTS, (aspect: PhotoAspectSpec, index: number) => {
          Row({ space: 8 }) {
            Text(this.selectedAspect === aspect.key ? '✓' : '')
              .fontSize(14)
              .fontColor('#22D3EE')
              .width(18)
              .textAlign(TextAlign.Center)
            Text(aspect.label)
              .fontSize(13)
              .fontColor(this.isAspectUnavailable(aspect.key) ? '#6E7891' :
                (this.selectedAspect === aspect.key ? '#22D3EE' : '#E8ECF6'))
            Blank()
            if (this.isAspectUnavailable(aspect.key)) {
              Text('当前镜头不支持')
                .fontSize(9)
                .fontColor('#6E7891')
            }
          }
          .width('100%')
          .height(44)
          .padding({ left: 10, right: 12 })
          .borderRadius(10)
          .backgroundColor(this.selectedAspect === aspect.key ? 'rgba(34,211,238,0.12)' :
            'rgba(255,255,255,0.02)')
          .enabled(!this.isAspectUnavailable(aspect.key))
          .opacity(this.isAspectUnavailable(aspect.key) ? 0.55 : 1)
          .onClick(() => {
            if (this.isAspectUnavailable(aspect.key)) {
              this.showHint('当前镜头不支持该拍摄比例');
              return;
            }
            this.selectAspect(aspect.key);
          })
        }, (aspect: PhotoAspectSpec, index: number) => `aspect_menu_${aspect.key}_${index}`)
      }
      .width(230)
      .padding(6)
      .margin({ top: this.safeTop + 62, right: 16 + this.safeRight })
      .backgroundColor('rgba(18,21,29,0.98)')
      .borderRadius(16)
      .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
      .shadow({ radius: 18, color: 'rgba(0,0,0,0.42)', offsetY: 6 })
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  ModeSegment(label: ResourceStr, selected: boolean, enabled: boolean, kind: number) {
    Row() {
      Text(label)
        .fontSize(12)
        .fontWeight(selected ? FontWeight.Medium : FontWeight.Normal)
        .fontColor(selected ? '#071016' : (enabled ? '#C7D0E4' : '#5B6378'))
    }
    .layoutWeight(1)
    .height(48)
    .justifyContent(FlexAlign.Center)
    .borderRadius(11)
    .backgroundColor(selected ? '#22D3EE' : 'rgba(255,255,255,0.04)')
    .opacity(enabled ? 1 : 0.62)
    .onClick(() => {
      if (kind === 1) {
        // 未实现的能力保持可见但明确说明原因，点击必须有反馈（规范 7.2）。
        this.toast($r('app.string.camera_video_unsupported'));
        return;
      }
      if (kind === 2) {
        if (this.simpleMode) {
          this.toast('简易模式下不提供专业参数');
          return;
        }
        if (this.proOpen) {
          this.flushProDebounce();
        } else {
          // 专业面板会隐藏滤镜标题行；若 EV 条已收起，先恢复，避免无入口。
          this.evBarVisible = true;
        }
        this.proOpen = !this.proOpen;
        return;
      }
      if (kind === 3) {
        this.toggleSimpleMode();
      }
    })
  }

  @Builder
  ModeRail() {
    Row({ space: 6 }) {
      this.ModeSegment($r('app.string.camera_mode_photo'), true, true, 0)
      this.ModeSegment($r('app.string.camera_mode_video'), false, false, 1)
      // 简易模式隐藏专业段，退出后恢复；避免“专业/简易”同时高亮造成状态歧义。
      if (!this.simpleMode) {
        this.ModeSegment($r('app.string.camera_mode_pro'), this.proOpen, true, 2)
      }
      this.ModeSegment($r('app.string.camera_mode_simple'), this.simpleMode, true, 3)
    }
    .width('100%')
    .height(48)
  }

  @Builder
  WbChip(mode: ManualWhiteBalanceMode) {
    Button(CameraManualController.whiteBalanceLabel(mode))
      .fontSize(11)
      .fontColor(this.wbMode === mode ? '#071016' : '#DCE3F2')
      .backgroundColor(this.wbMode === mode ? '#22D3EE' : 'rgba(255,255,255,0.07)')
      .borderRadius(10)
      .height(48)
      .padding({ left: 12, right: 12 })
      .border({
        width: 1,
        color: this.wbMode === mode ? '#22D3EE' : 'rgba(255,255,255,0.12)'
      })
      .onClick(() => {
        this.onWbSelected(mode);
      })
  }

  @Builder
  FocusChip(mode: camera.FocusMode) {
    Button(CameraManualController.focusLabel(mode))
      .fontSize(11)
      .fontColor(this.focusMode === mode ? '#071016' : '#DCE3F2')
      .backgroundColor(this.focusMode === mode ? '#22D3EE' : 'rgba(255,255,255,0.07)')
      .borderRadius(10)
      .height(48)
      .padding({ left: 12, right: 12 })
      .border({
        width: 1,
        color: this.focusMode === mode ? '#22D3EE' : 'rgba(255,255,255,0.12)'
      })
      .onClick(() => {
        this.onFocusSelected(mode);
      })
  }

  @Builder
  ProPanel() {
    Column({ space: 8 }) {
      Row() {
        Text('专业参数')
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor('#F5F7FA')
        Blank()
        Text('LUT')
          .fontSize(12)
          .fontColor('#6EE7F9')
          .height(48)
          .padding({ left: 10, right: 10 })
          .onClick(() => {
            this.flushProDebounce();
            this.proOpen = false;
          })
        Text('关闭')
          .fontSize(12)
          .fontColor('#DCE3F2')
          .height(48)
          .padding({ left: 10, right: 10 })
          .onClick(() => {
            this.flushProDebounce();
            this.proOpen = false;
          })
      }
      .width('100%')

      Scroll() {
        Column({ space: 10 }) {
          Row() {
            Text('EV')
              .fontSize(11)
              .fontColor('#8B96B2')
              .width(36)
            Text(this.evSupported ? '曝光补偿已移至主界面底部滑条，拖动实时生效。' :
              '该设备不支持曝光补偿（EV），保持自动曝光。')
              .fontSize(10)
              .fontColor('#8B96B2')
              .layoutWeight(1)
          }
          .width('100%')
          .height(30)

          Text('白平衡 · 设备能力相关（无 Kelvin 滑杆）')
            .fontSize(11)
            .fontColor('#8B96B2')
            .width('100%')

          Scroll() {
            Row({ space: 6 }) {
              ForEach(this.wbModes, (mode: ManualWhiteBalanceMode, index: number) => {
                this.WbChip(mode)
              }, (mode: ManualWhiteBalanceMode, index: number) => `wb_${mode}_${index}`)
            }
          }
          .scrollable(ScrollDirection.Horizontal)
          .scrollBar(BarState.Off)
          .width('100%')
          .height(48)

          if (this.wbModes.length === 0) {
            Text('该设备不支持白平衡模式调节，保持自动。')
              .fontSize(10)
              .fontColor('#8B96B2')
              .height(48)
          }

          Text('对焦')
            .fontSize(11)
            .fontColor('#8B96B2')
            .width('100%')

          Row({ space: 6 }) {
            ForEach(this.focusModes, (mode: camera.FocusMode, index: number) => {
              this.FocusChip(mode)
            }, (mode: camera.FocusMode, index: number) => `focus_${mode}_${index}`)
          }

          // TODO(API 24+)：ManualIso/ManualExposure 可用时，把下面两段禁用说明替换为
          // ISO/快门滑杆，并让 CameraManualController 暴露 setIso/setExposureDuration。
          Row() {
            Text('ISO')
              .fontSize(11)
              .fontColor('#8B96B2')
              .width(52)
            Text('自动')
              .fontSize(12)
              .fontColor('#AEB7CC')
            Blank()
            Text('不支持手动')
              .fontSize(10)
              .fontColor('#6E7891')
          }
          .height(48)
          .opacity(0.66)

          Text('当前 Camera Kit（API 12）未开放手动 ISO；使用自动 ISO + EV 补偿。')
            .fontSize(10)
            .fontColor('#8B96B2')
            .height(48)

          Row() {
            Text('快门')
              .fontSize(11)
              .fontColor('#8B96B2')
              .width(52)
            Text('自动')
              .fontSize(12)
              .fontColor('#AEB7CC')
            Blank()
            Text('不支持手动')
              .fontSize(10)
              .fontColor('#6E7891')
          }
          .height(48)
          .opacity(0.66)

          Text('当前 Camera Kit（API 12）未开放手动快门；长曝光需稳定设备，暂不可用。')
            .fontSize(10)
            .fontColor('#8B96B2')
            .height(48)

          if (this.infoLines.length > 0) {
            Text('最近拍摄 / 当前参数')
              .fontSize(11)
              .fontColor('#8B96B2')
              .width('100%')
            ForEach(this.infoLines, (line: string, index: number) => {
              Text(line)
                .fontSize(11)
                .fontColor('#AEB7CC')
                .maxLines(1)
                .textOverflow({ overflow: TextOverflow.Ellipsis })
                .width('100%')
            }, (line: string, index: number) => `info_${index}_${line}`)
          }

          Button('重置全部')
            .width('100%')
            .height(48)
            .fontSize(12)
            .fontColor('#DCE3F2')
            .backgroundColor('rgba(255,255,255,0.08)')
            .borderRadius(12)
            .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
            .onClick(() => {
              this.resetProParameters();
            })
        }
        .alignItems(HorizontalAlign.Start)
        .padding({ top: 2, bottom: 4 })
      }
      .layoutWeight(1)
      .scrollBar(BarState.Off)
      .width('100%')
    }
    .height('62%')
    .width('94%')
    .padding({ left: 14, right: 14, top: 8, bottom: 10 })
    .backgroundColor('rgba(18,21,29,0.97)')
    .borderRadius(20)
    .border({ width: 1, color: 'rgba(255,255,255,0.10)' })
    .margin({ bottom: 8 })
  }

  // ================= 设置面板 =================

  @Builder
  SettingsSectionTitle(title: string) {
    Text(title)
      .fontSize(12)
      .fontWeight(FontWeight.Medium)
      .fontColor('#6EE7F9')
      .width('100%')
      .margin({ top: 6 })
  }

  @Builder
  SettingTextBlock(title: string, description: string) {
    Column({ space: 2 }) {
      Text(title)
        .fontSize(13)
        .fontColor('#E8ECF6')
      Text(description)
        .fontSize(10)
        .fontColor('#8B96B2')
        .maxLines(2)
    }
    .alignItems(HorizontalAlign.Start)
    .layoutWeight(1)
  }

  @Builder
  SettingsSheet() {
    Scroll() {
      Column({ space: 12 }) {
        Row() {
          Text($r('app.string.camera_settings_title'))
            .fontSize(18)
            .fontWeight(FontWeight.Bold)
            .fontColor('#F5F7FA')
          Blank()
          Button($r('app.string.common_close'))
            .height(48)
            .fontSize(12)
            .fontColor('#DCE3F2')
            .backgroundColor('rgba(255,255,255,0.08)')
            .borderRadius(12)
            .onClick(() => {
              this.showSettings = false;
            })
        }
        .width('100%')

        this.SettingsSectionTitle('外观')
        Text('取景器 chrome 固定暗色；五主题与六强调色为后续版本，首版不提供无效切换入口。' +
          '设置/权限/错误面板当前使用静态度量色。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')

        this.SettingsSectionTitle('拍摄')
        Text('拍摄比例请使用顶部比例胶囊；点击后弹出独立下拉，当前镜头不支持的档位会标注并禁用。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')
        Text(`当前 ${CameraCapabilities.findAspectSpec(this.selectedAspect).label} · ${this.resolutionText()}` +
          `${this.photoMegapixels > 0 ? ' · ' + this.photoMegapixels + 'MP' : ''}`)
          .fontSize(11)
          .fontColor('#AEB7CC')
          .width('100%')
        Text(`“原画”指设备在 ${Math.round(MAX_PHOTO_PIXELS / 1000000)}MP 像素预算内的最高 JPEG 分辨率` +
          '（不是 RAW，也不是 108MP 直出）；所有比例共用同一预算，缺少对应档位的比例会禁用并提示。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')

        this.SettingsSectionTitle('显示与辅助')
        Row() {
          this.SettingTextBlock('显示拍摄信息', '取景器显示最近拍摄的 ISO、快门、白平衡与 EV；缺失显示“—”。')
          Toggle({ type: ToggleType.Switch, isOn: this.showCaptureInfo })
            .selectedColor('#22D3EE')
            .onChange((isOn: boolean) => {
              this.showCaptureInfo = isOn;
              CameraSettings.setBoolean(KEY_SHOW_CAPTURE_INFO, isOn);
              this.refreshCaptureInfo();
            })
        }
        .width('100%')
        .constraintSize({ minHeight: 56 })

        Row() {
          this.SettingTextBlock('网格', '三分法 + 中心参考线，Canvas 绘制。')
          Toggle({ type: ToggleType.Switch, isOn: this.gridEnabled })
            .selectedColor('#22D3EE')
            .onChange((isOn: boolean) => {
              this.gridEnabled = isOn;
              CameraSettings.setBoolean(KEY_GRID_ENABLED, isOn);
            })
        }
        .width('100%')
        .constraintSize({ minHeight: 56 })

        Row() {
          this.SettingTextBlock('水平仪', '按重力方向横贯取景器的水平参考线；无加速度传感器时自动隐藏。')
          Toggle({ type: ToggleType.Switch, isOn: this.levelEnabled })
            .selectedColor('#22D3EE')
            .enabled(!this.simpleMode)
            .onChange((isOn: boolean) => {
              if (this.simpleMode) {
                return;
              }
              this.levelEnabled = isOn;
              CameraSettings.setBoolean(KEY_LEVEL_ENABLED, isOn);
            })
        }
        .width('100%')
        .constraintSize({ minHeight: 56 })

        this.SettingsSectionTitle('AI 智能风格')
        Text('AI 风格已并入滤镜条：选择「AI 自然 / AI 人像 / AI 风光 / AI 电影 / AI 胶片 / AI 鲜艳 / ' +
          'AI 夜景」后，拍摄完成会先识别场景，再用成片自身的亮度/对比/饱和度/色温统计动态生成 LUT，' +
          '另存 _AI 副本；同一风格在不同画面下参数不同。原图始终保留。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')

        this.SettingsSectionTitle('本地自动优化')
        this.AutoOptimizeToggleRow()
        Text('使用 EXIF 的 ISO/快门/光圈/焦距/白平衡/闪光/场景与实际拍摄横滚角，执行降噪、高光保护、' +
          '白平衡、锐化与小角度水平校正，另存 _AUTO 副本（JPEG 95，最长边 4096/2.5MP 预算）。' +
          'Harmony 无公开相机内参/畸变系数与 COLOR_CORRECTION_GAINS，相关阶段会跳过并在旁车记录；' +
          '原图、EXIF、GPS 始终不被改写。简易模式下不应用。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')

        this.SettingsSectionTitle('防抖与数据')
        Row() {
          this.SettingTextBlock('记录陀螺仪数据',
            this.gyroProbed ? this.gyroNote : '正在检测陀螺仪…')
          Toggle({ type: ToggleType.Switch, isOn: this.gyroEnabled })
            .selectedColor('#A855F7')
            .enabled(this.gyroProbed && this.gyroSupported)
            .onChange((isOn: boolean) => {
              if (!this.gyroSupported) {
                this.gyroEnabled = false;
                this.toast('本机不支持陀螺仪记录');
                return;
              }
              this.gyroEnabled = isOn;
              CameraSettings.setBoolean(KEY_GYRO_ENABLED, isOn);
            })
        }
        .width('100%')
        .constraintSize({ minHeight: 56 })
        Text('拍照/录像时按时间戳写入 CSV（照片 CSV 与成片同名）；CSV 位于应用沙箱，' +
          '其他应用不能直接读取。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')

        Row() {
          this.SettingTextBlock('硬件防抖', this.stabilizationNote)
          Text(this.stabilizationSupported ? '支持' : '系统自动')
            .fontSize(11)
            .fontColor(this.stabilizationSupported ? '#22D3EE' : '#8B96B2')
        }
        .width('100%')
        .constraintSize({ minHeight: 56 })

        this.SettingsSectionTitle('拍摄信息')
        if (this.infoLines.length > 0) {
          ForEach(this.infoLines, (line: string, index: number) => {
            Text(line)
              .fontSize(11)
              .fontColor('#AEB7CC')
              .maxLines(1)
              .textOverflow({ overflow: TextOverflow.Ellipsis })
              .width('100%')
          }, (line: string, index: number) => `settings_info_${index}_${line}`)
        } else {
          Text('尚无拍摄记录；拍摄后这里显示 ISO、快门、光圈、焦距、白平衡与旁车文件名。')
            .fontSize(10)
            .fontColor('#8B96B2')
            .width('100%')
        }

        this.SettingsSectionTitle('关于')
        Text('LumaCraft Camera 1.0 · HarmonyOS NEXT')
          .fontSize(11)
          .fontColor('#AEB7CC')
          .width('100%')
        Text('端侧处理，不上传照片。首版仅拍照：实时 LUT、录像、手动 ISO/快门、五主题、' +
          '横屏/平板布局尚未实现，详情见 README 已知限制。')
          .fontSize(10)
          .fontColor('#8B96B2')
          .width('100%')
          .padding({ bottom: 20 })
      }
      .width('100%')
      .alignItems(HorizontalAlign.Start)
      .padding({
        left: 18 + this.safeLeft,
        right: 18 + this.safeRight,
        top: 8,
        bottom: 24 + this.safeBottom
      })
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
    .backgroundColor('#151924')
  }

  /** 滤镜标题行摘要：收起时仍显示当前滤镜与强度/开关状态。 */
  private lutSummary(): string {
    const info: LutPresetInfo = LutPresets.getInfo(this.selectedLut);
    if (this.selectedLut <= 0) {
      return '原始';
    }
    if (!this.lutEnabled) {
      return `${info.name} · 已关闭`;
    }
    return `${info.name} · ${Math.round(this.lutStrength * 100)}%`;
  }

  /** 主界面 EV 滑条：拖动实时下发；× 仅收起滑条，EV 值继续生效。 */
  @Builder
  EvBar() {
    Row({ space: 6 }) {
      Text('EV')
        .fontSize(12)
        .fontColor('#8B96B2')
        .width(22)
      Slider({
        value: this.evValue,
        min: this.evMin,
        max: this.evMax,
        step: 0.1
      })
        .layoutWeight(1)
        .selectedColor('#22D3EE')
        .trackColor('rgba(255,255,255,0.12)')
        .blockColor('#FFFFFF')
        .enabled(this.evSupported)
        .onChange((value: number, mode: SliderChangeMode) => {
          // 拖动过程中立即下发（保持实时手感），仅在结束/点击时持久化。
          this.onEvChanged(value);
          if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
            this.persistEv();
          }
        })
      Text(`EV ${this.formatEv(this.evValue)}`)
        .fontSize(12)
        .fontColor('#22D3EE')
        .width(66)
        .textAlign(TextAlign.End)
      Text('×')
        .fontSize(20)
        .fontColor('#C7D0E4')
        .width(40)
        .height(40)
        .textAlign(TextAlign.Center)
        .accessibilityText('收起 EV 滑条')
        .onClick(() => {
          this.evBarVisible = false;
        })
    }
    .width('100%')
    .height(44)
  }

  /** 收起 EV 滑条后，在滤镜标题行显示的恢复徽标。 */
  @Builder
  EvBadge() {
    Text(`EV ${this.formatEv(this.evValue)}`)
      .fontSize(11)
      .fontColor('#22D3EE')
      .height(32)
      .padding({ left: 8, right: 8 })
      .borderRadius(10)
      .backgroundColor('rgba(34,211,238,0.14)')
      .border({ width: 1, color: 'rgba(34,211,238,0.35)' })
      .accessibilityText('显示 EV 滑条')
      .onClick(() => {
        this.evBarVisible = true;
      })
  }

  @Builder
  LutHeader() {
    Row({ space: 2 }) {
      Row({ space: 6 }) {
        Text('滤镜')
          .fontSize(13)
          .fontWeight(FontWeight.Medium)
          .fontColor('#E8ECF6')
        Text(this.lutSummary())
          .fontSize(11)
          .fontColor('#AEB7CC')
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .layoutWeight(1)
      }
      .layoutWeight(1)
      .height(48)
      .onClick(() => {
        this.lutExpanded = !this.lutExpanded;
      })

      if (this.evSupported && !this.evBarVisible) {
        this.EvBadge()
      }

      // 展开时箭头朝下，收起时箭头朝上（旋转 180°）。
      Text('▾')
        .fontSize(16)
        .fontColor('#C7D0E4')
        .width(40)
        .height(48)
        .textAlign(TextAlign.Center)
        .rotate({ angle: this.lutExpanded ? 0 : 180 })
        .onClick(() => {
          this.lutExpanded = !this.lutExpanded;
        })
    }
    .width('100%')
  }

  /** 本地自动优化开关：主界面滤镜条与设置页共用，原图始终保留。 */
  @Builder
  AutoOptimizeToggleRow() {
    Row({ space: 8 }) {
      Column({ space: 2 }) {
        Text('本地自动优化')
          .fontSize(12)
          .fontColor('#E8ECF6')
        Text(this.simpleMode
          ? '简易模式下暂不应用本地自动优化，退出简易模式后恢复'
          : '拍摄后按 EXIF/传感器另存 _AUTO 副本；畸变/白平衡增益等 Harmony 缺失参数阶段跳过并记录')
          .fontSize(9)
          .fontColor('#8B96B2')
          .maxLines(2)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .width('100%')
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      Toggle({ type: ToggleType.Switch, isOn: this.autoOptimizeEnabled })
        .selectedColor('#34D399')
        .onChange((isOn: boolean) => {
          this.setAutoOptimizeEnabled(isOn);
        })
    }
    .width('100%')
    .constraintSize({ minHeight: 46 })
  }

  @Builder
  LutStrip() {
    Column({ space: 10 }) {
      this.LutHeader()

      this.AutoOptimizeToggleRow()

      if (this.lutExpanded) {
        List({ space: 9 }) {
          ForEach(PRESET_INFOS, (item: LutPresetInfo, index: number) => {
            ListItem() {
              Column({ space: 4 }) {
                Row()
                  .width(34)
                  .height(34)
                  .borderRadius(10)
                  .linearGradient({ angle: 135, colors: [[item.colorTop, 0.0], [item.colorBottom, 1.0]] })

                Text(item.name)
                  .fontSize(10)
                  .fontColor(this.selectedLut === index ? '#FFFFFF' : '#AEB7CC')
              }
              .width(60)
              .padding({ top: 6, bottom: 6 })
              .borderRadius(14)
              .backgroundColor(this.selectedLut === index ? 'rgba(34,211,238,0.16)' : 'rgba(255,255,255,0.04)')
              .border({
                width: 1,
                color: this.selectedLut === index ? '#22D3EE' : 'rgba(255,255,255,0.06)'
              })
              .onClick(() => {
                this.selectedLut = index;
                if (index > 0) {
                  this.lutEnabled = true;
                }
                CameraSettings.setString(KEY_LUT_ID, PRESET_INFOS[index].id);
                CameraSettings.setBoolean(KEY_LUT_ENABLED, this.lutEnabled);
                this.refreshCaptureInfo();
              })
            }
          }, (item: LutPresetInfo, index: number) => `${item.id}_${index}`)
        }
        .listDirection(Axis.Horizontal)
        .scrollBar(BarState.Off)
        .height(70)
        .width('100%')

        Row({ space: 10 }) {
          Text('强度')
            .fontSize(10)
            .fontColor('#8B96B2')
            .width(24)

          Slider({
            value: this.lutStrength * 100,
            min: 0,
            max: 100,
            step: 1
          })
            .layoutWeight(1)
            .selectedColor('#22D3EE')
            .trackColor('rgba(255,255,255,0.12)')
            .blockColor('#FFFFFF')
            .onChange((value: number, mode: SliderChangeMode) => {
              this.lutStrength = value / 100;
              if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
                CameraSettings.setNumber(KEY_LUT_STRENGTH, this.lutStrength);
              }
            })

          Text(`${Math.round(this.lutStrength * 100)}%`)
            .fontSize(10)
            .fontColor('#C7D0E4')
            .width(32)
            .textAlign(TextAlign.End)

          Toggle({ type: ToggleType.Switch, isOn: this.lutEnabled })
            .selectedColor('#A855F7')
            .onChange((isOn: boolean) => {
              this.lutEnabled = isOn;
              CameraSettings.setBoolean(KEY_LUT_ENABLED, isOn);
              this.refreshCaptureInfo();
            })
        }
        .width('100%')
      }
    }
    .width('100%')
  }

  @Builder
  ThumbButton() {
    Stack({ alignContent: Alignment.Center }) {
      if (this.lastThumb !== undefined) {
        Image(this.lastThumb as image.PixelMap)
          .width(50)
          .height(50)
          .borderRadius(13)
          .objectFit(ImageFit.Cover)
      } else {
        Column({ space: 2 }) {
          Text('相册')
            .fontSize(11)
            .fontColor('#D7DEEE')
          Text('LumaGallery')
            .fontSize(8)
            .fontColor('#6E7891')
        }
      }
    }
    .width(56)
    .height(56)
    .borderRadius(16)
    .backgroundColor('rgba(255,255,255,0.06)')
    .border({ width: 1, color: 'rgba(255,255,255,0.10)' })
    .onClick(() => {
      this.openGalleryFromThumb();
    })
  }

  @Builder
  ShutterButton() {
    Stack({ alignContent: Alignment.Center }) {
      Row()
        .width(72)
        .height(72)
        .borderRadius(36)
        .backgroundColor('rgba(255,255,255,0.08)')
        .border({ width: 2, color: 'rgba(255,255,255,0.82)' })
      Row()
        .width(56)
        .height(56)
        .borderRadius(28)
        .linearGradient({ angle: 135, colors: [['#F8FAFC', 0.0], ['#DCE3EE', 1.0]] })
      if (this.capturing || this.processing) {
        LoadingProgress()
          .width(24)
          .height(24)
          .color('#0B0D12')
      }
    }
    .width(76)
    .height(76)
    .enabled(this.cameraReady && !this.capturing && !this.processing)
    .opacity(this.cameraReady ? 1 : 0.45)
    .accessibilityText('快门')
    .onTouch((event: TouchEvent) => {
      // 长按 280ms 进入变焦模式、纵向拖动调节倍率；长按松手不触发拍照。
      switch (event.type) {
        case TouchType.Down:
          this.onShutterTouchDown(event);
          break;
        case TouchType.Move:
          this.onShutterTouchMove(event);
          break;
        case TouchType.Up:
          this.onShutterTouchUp();
          break;
        case TouchType.Cancel:
          this.onShutterTouchCancel();
          break;
        default:
          break;
      }
    })
    .onClick(() => {
      this.onShutterClick();
    })
  }

  @Builder
  FlipButton() {
    Column({ space: 2 }) {
      Text('切换')
        .fontSize(11)
        .fontColor(this.canSwitchCamera() ? '#D7DEEE' : '#5B6378')
      Text('前后摄')
        .fontSize(8)
        .fontColor('#6E7891')
    }
    .width(56)
    .height(56)
    .borderRadius(16)
    .justifyContent(FlexAlign.Center)
    .backgroundColor('rgba(255,255,255,0.06)')
    .border({ width: 1, color: 'rgba(255,255,255,0.10)' })
    .enabled(this.canSwitchCamera())
    .opacity(this.canSwitchCamera() ? 1 : 0.38)
    .onClick(() => {
      this.switchCamera();
    })
  }

  @Builder
  CoreRow() {
    Row() {
      this.ThumbButton()
      Blank()
      this.ShutterButton()
      Blank()
      this.FlipButton()
    }
    .width('100%')
    .height(78)
  }

  @Builder
  BottomPanel() {
    Column({ space: 9 }) {
      // 专家模式打开时收起 LUT 条（规范 5.5/7.4），把高度留给参数面板；快门始终可见。
      // 简易模式同样隐藏 LUT/辅助区（规范 5.5），退出后恢复。
      if (!this.proOpen && !this.simpleMode) {
        this.LutStrip()
      }
      if (this.evSupported && this.evBarVisible && !this.simpleMode) {
        this.EvBar()
      }

      this.ModeRail()

      this.CoreRow()
    }
    .width('100%')
    .padding({
      left: 16 + this.safeLeft,
      right: 16 + this.safeRight,
      top: 10,
      bottom: 14 + this.safeBottom
    })
    .backgroundColor('#12151D')
    .borderRadius(24)
    .border({ width: 1, color: 'rgba(255,255,255,0.06)' })
    .margin({
      left: 12 + this.safeLeft,
      right: 12 + this.safeRight,
      top: 10,
      bottom: 12 + this.safeBottom
    })
  }

  /** 横屏/平板右侧控制栏：可滚动，避免小高度设备把快门挤出屏幕。 */
  @Builder
  SidePanel() {
    Scroll() {
      Column({ space: 9 }) {
        if (!this.proOpen && !this.simpleMode) {
          this.LutStrip()
        }
        if (this.evSupported && this.evBarVisible && !this.simpleMode) {
          this.EvBar()
        }
        this.ModeRail()
        this.CoreRow()
      }
      .width('100%')
    }
    .scrollable(ScrollDirection.Vertical)
    .scrollBar(BarState.Off)
    .width('100%')
    .height('100%')
    .padding({
      left: 16 + this.safeLeft,
      right: 16 + this.safeRight,
      top: 10,
      bottom: 14 + this.safeBottom
    })
    .backgroundColor('#12151D')
    .borderRadius(24)
    .border({ width: 1, color: 'rgba(255,255,255,0.06)' })
    .margin({
      left: 8,
      right: 12 + this.safeRight,
      top: 8,
      bottom: 12 + this.safeBottom
    })
  }

  @Builder
  PermissionOverlay() {
    Column({ space: 16 }) {
      Stack({ alignContent: Alignment.Center }) {
        Row()
          .width(74)
          .height(74)
          .borderRadius(37)
          .linearGradient({
            angle: 135,
            colors: [['rgba(34,211,238,0.28)', 0.0], ['rgba(168,85,247,0.28)', 1.0]]
          })
        Text('权限')
          .fontSize(15)
          .fontWeight(FontWeight.Bold)
          .fontColor('#FFFFFF')
      }

      Text($r('app.string.camera_permission_title'))
        .fontSize(21)
        .fontWeight(FontWeight.Bold)
        .fontColor('#F5F7FA')

      Text($r('app.string.camera_permission_desc'))
        .fontSize(12)
        .fontColor('#98A3BC')
        .textAlign(TextAlign.Center)
        .lineHeight(19)

      Button($r('app.string.camera_grant'))
        .width('78%')
        .height(48)
        .fontSize(15)
        .fontWeight(FontWeight.Medium)
        .fontColor('#071016')
        .backgroundColor('#22D3EE')
        .borderRadius(24)
        .onClick(() => {
          this.requestCameraPermission();
        })

      Button($r('app.string.camera_open_settings'))
        .width('78%')
        .height(46)
        .fontSize(14)
        .fontColor('#DCE3F2')
        .backgroundColor('rgba(255,255,255,0.08)')
        .borderRadius(23)
        .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
        .onClick(() => {
          this.openSettings();
        })

      Text('提示：若曾永久拒绝权限，请在系统设置中重新开启。')
        .fontSize(10)
        .fontColor('#6E7891')
        .textAlign(TextAlign.Center)
    }
    .width('100%')
    .height('100%')
    .padding({ left: 34 + this.safeLeft, right: 34 + this.safeRight })
    .justifyContent(FlexAlign.Center)
    .backgroundColor('rgba(6,8,12,0.94)')
  }

  @Builder
  ErrorOverlay() {
    Column({ space: 15 }) {
      Stack({ alignContent: Alignment.Center }) {
        Row()
          .width(70)
          .height(70)
          .borderRadius(35)
          .backgroundColor('rgba(248,113,113,0.16)')
        Text('!')
          .fontSize(30)
          .fontWeight(FontWeight.Bold)
          .fontColor('#F87171')
      }

      Text($r('app.string.camera_error_title'))
        .fontSize(21)
        .fontWeight(FontWeight.Bold)
        .fontColor('#F5F7FA')

      Text(this.cameraError.length > 0 ? this.cameraError : '请稍后重试，或检查相机是否被其他应用占用。')
        .fontSize(12)
        .fontColor('#98A3BC')
        .textAlign(TextAlign.Center)
        .lineHeight(19)

      Button($r('app.string.common_retry'))
        .width('72%')
        .height(46)
        .fontSize(15)
        .fontWeight(FontWeight.Medium)
        .fontColor('#071016')
        .backgroundColor('#22D3EE')
        .borderRadius(23)
        .onClick(() => {
          this.retryCamera();
        })

      Row({ space: 10 }) {
        Button($r('app.string.camera_check_permission'))
          .layoutWeight(1)
          .height(48)
          .fontSize(13)
          .fontColor('#DCE3F2')
          .backgroundColor('rgba(255,255,255,0.08)')
          .borderRadius(22)
          .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
          .onClick(() => {
            this.requestCameraPermission();
          })

        Button($r('app.string.camera_open_gallery'))
          .layoutWeight(1)
          .height(48)
          .fontSize(13)
          .fontColor('#DCE3F2')
          .backgroundColor('rgba(255,255,255,0.08)')
          .borderRadius(22)
          .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
          .onClick(() => {
            this.openGallery();
          })
      }
      .width('80%')
    }
    .width('100%')
    .height('100%')
    .padding({ left: 34 + this.safeLeft, right: 34 + this.safeRight })
    .justifyContent(FlexAlign.Center)
    .backgroundColor('rgba(6,8,12,0.92)')
  }

  @Builder
  ProcessingOverlay() {
    Column() {
      Column({ space: 13 }) {
        Row({ space: 8 }) {
          LoadingProgress()
            .width(20)
            .height(20)
            .color('#22D3EE')
          Text(this.processingTitle)
            .fontSize(16)
            .fontWeight(FontWeight.Medium)
            .fontColor('#F5F7FA')
        }

        Text('优化/调色副本按 2.5MP 像素预算等比降采样，原始照片始终保留；' +
          '可随时取消，取消或失败不会覆盖原图。')
          .fontSize(11)
          .fontColor('#8B96B2')
          .lineHeight(17)

        Progress({ value: this.progress, total: 100, type: ProgressType.Linear })
          .width('100%')
          .height(6)
          .color('#22D3EE')
          .backgroundColor('rgba(255,255,255,0.10)')

        Text(`${this.progress}%`)
          .fontSize(12)
          .fontColor('#C7D0E4')

        Button('取消处理')
          .width('100%')
          .height(48)
          .fontSize(13)
          .fontColor('#DCE3F2')
          .backgroundColor('rgba(255,255,255,0.08)')
          .borderRadius(20)
          .border({ width: 1, color: 'rgba(255,255,255,0.12)' })
          .onClick(() => {
            this.cancelProcessing();
          })
      }
      .width('84%')
      .padding({ left: 20, right: 20, top: 20, bottom: 20 })
      .borderRadius(22)
      .backgroundColor('#151924')
      .border({ width: 1, color: 'rgba(255,255,255,0.10)' })
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
    .backgroundColor('rgba(4,6,10,0.72)')
  }

  /** 隐藏模式：除半透明快门外的控件全部隐藏；双击空白退出。 */
  @Builder
  StealthOverlay() {
    Stack({ alignContent: Alignment.Bottom }) {
      Row()
        .width('100%')
        .height('100%')
        .backgroundColor('rgba(0,0,0,0.01)')
        .gesture(
          TapGesture({ count: 2 })
            .onAction((_event: GestureEvent) => {
              this.exitStealthMode();
            })
        )

      Column() {
        this.ShutterButton()
      }
      .opacity(0.45)
      .margin({ bottom: 48 + this.safeBottom })
    }
    .width('100%')
    .height('100%')
  }

  /** 顶部青色相机提示；半透明底、不拦截触摸，替代隐藏模式下的白色 Snackbar。 */
  @Builder
  CameraHint() {
    Column() {
      Text(this.hintText)
        .fontSize(13)
        .fontColor('#22D3EE')
        .maxLines(2)
        .textAlign(TextAlign.Center)
        .padding({ left: 16, right: 16, top: 8, bottom: 8 })
        .borderRadius(18)
        .backgroundColor('rgba(0,0,0,0.42)')
        .constraintSize({ maxWidth: this.windowWidth > 0 ? this.windowWidth - 48 : 320 })
    }
    .width('100%')
    .alignItems(HorizontalAlign.Center)
    .padding({ left: 16, right: 16 })
    .position({ x: 0, y: this.safeTop + 70 })
    .hitTestBehavior(HitTestMode.None)
  }

  build() {
    Stack({ alignContent: Alignment.Center }) {
      Column() {
        if (!this.stealthMode) {
          this.TopBar()
        }

        if (this.isSideLayout()) {
          Row() {
            Column() {
              this.PreviewArea()
            }
            .layoutWeight(1)
            .height('100%')

            if (!this.stealthMode) {
              Column() {
                this.SidePanel()
              }
              .width(this.sidePanelWidth())
              .height('100%')
            }
          }
          .width('100%')
          .layoutWeight(1)
        } else {
          this.PreviewArea()
          if (!this.stealthMode) {
            this.BottomPanel()
          }
        }
      }
      .width('100%')
      .height('100%')
      .backgroundColor('#0B0D12')

      if (this.stealthMode) {
        this.StealthOverlay()
      }

      if (this.aspectPickerOpen && !this.stealthMode) {
        this.AspectMenuOverlay()
      }

      if (this.permissionChecked && !this.permissionGranted) {
        this.PermissionOverlay()
      }

      if (this.permissionGranted && this.cameraState === STATE_ERROR) {
        this.ErrorOverlay()
      }

      if (this.processing && !this.stealthMode) {
        this.ProcessingOverlay()
      }

      if (this.hintVisible) {
        this.CameraHint()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor('#0B0D12')
    .onAreaChange((_oldArea: Area, newArea: Area) => {
      this.onRootAreaChange(newArea);
    })
    .bindSheet($$this.showSettings, this.SettingsSheet(), {
      height: SheetSize.LARGE,
      dragBar: true,
      onDisappear: () => {
        this.showSettings = false;
      }
    })
  }
}

/**
 * 三分法网格 + 中心对焦参考线。
 * 用 Canvas 绘制而不是引入图片，避免额外资源；网格关闭时组件被条件移除。
 */
@Component
struct GridOverlay {
  private settings: RenderingContextSettings = new RenderingContextSettings(true);
  private canvasContext: CanvasRenderingContext2D = new CanvasRenderingContext2D(this.settings);

  build() {
    Canvas(this.canvasContext)
      .width('100%')
      .height('100%')
      .hitTestBehavior(HitTestMode.None)
      .onReady(() => {
        const width: number = this.canvasContext.width;
        const height: number = this.canvasContext.height;
        this.canvasContext.fillStyle = 'rgba(255,255,255,0.26)';
        this.canvasContext.fillRect(width / 3 - 0.5, 0, 1, height);
        this.canvasContext.fillRect(width * 2 / 3 - 0.5, 0, 1, height);
        this.canvasContext.fillRect(0, height / 3 - 0.5, width, 1);
        this.canvasContext.fillRect(0, height * 2 / 3 - 0.5, width, 1);
        this.canvasContext.fillStyle = 'rgba(34,211,238,0.72)';
        this.canvasContext.fillRect(width / 2 - 0.5, height / 2 - 10, 1, 20);
        this.canvasContext.fillRect(width / 2 - 10, height / 2 - 0.5, 20, 1);
      })
  }
}

/**
 * 水平仪：按加速度计横滚角绘制横纵两条参考线（十字），
 * 横线判断左右倾斜，纵线提供前后方向的视觉参照，不再只画一条横线。
 * 贴近水平时青色；倾斜超过 5° 时琥珀色提醒。
 * 角度经过低通平滑：小抖动慢速收敛，真实转动时快速追赶，避免线条快速晃动。
 * 页面固定竖屏，因此无需像 Android 那样按 display rotation 重映射坐标；
 * 传感器缺失、权限拒绝或订阅失败时保持不绘制，绝不影响相机。
 */
function levelOneEuroAlpha(cutoff: number, dt: number): number {
  const tau: number = 1 / (2 * Math.PI * Math.max(0.01, cutoff));
  return Math.min(1, Math.max(0, 1 / (1 + tau / dt)));
}

@Component
struct LevelOverlay {
  private settings: RenderingContextSettings = new RenderingContextSettings(true);
  private canvasContext: CanvasRenderingContext2D = new CanvasRenderingContext2D(this.settings);
  private ready: boolean = false;
  private hasGravity: boolean = false;
  private rollRadians: number = 0;
  private smoothedDegrees: number = 0;
  private hasSmoothed: boolean = false;
  private filterDerivative: number = 0;
  private filterLastMs: number = 0;
  private filterValue: number = Number.NaN;

  private onSensorData = (data: sensor.AccelerometerResponse): void => {
    const ax: number = Number(data.x);
    const ay: number = Number(data.y);
    if (!Number.isFinite(ax) || !Number.isFinite(ay)) {
      return;
    }
    // 平放桌面时重力几乎不在屏幕平面内，隐藏参考线避免角度抖动。
    if (ax * ax + ay * ay < 1) {
      this.hasGravity = false;
      this.draw();
      return;
    }
    let raw: number = Math.atan2(ax, ay) * 180 / Math.PI;
    // 水平线旋转 180° 视觉等价，折叠到 [-90, 90] 防止跨 ±90° 时突然翻转。
    while (raw > 90) {
      raw -= 180;
    }
    while (raw < -90) {
      raw += 180;
    }
    // 1€ 自适应低通：静止时截止频率低、几乎不抖；转动时按速度提高截止频率跟随。
    const nowMs: number = Date.now();
    if (!this.hasSmoothed || !Number.isFinite(this.filterValue)) {
      this.filterValue = raw;
      this.filterDerivative = 0;
      this.filterLastMs = nowMs;
      this.smoothedDegrees = raw;
      this.hasSmoothed = true;
    } else {
      const dt: number = Math.min(0.5, Math.max(0.001, (nowMs - this.filterLastMs) / 1000));
      const rawDerivative: number = (raw - this.filterValue) / dt;
      const dAlpha: number = levelOneEuroAlpha(1.0, dt);
      this.filterDerivative += dAlpha * (rawDerivative - this.filterDerivative);
      const cutoff: number = 0.45 + 0.012 * Math.abs(this.filterDerivative);
      const alpha: number = levelOneEuroAlpha(cutoff, dt);
      this.filterValue += alpha * (raw - this.filterValue);
      this.filterLastMs = nowMs;
      this.smoothedDegrees = this.filterValue;
    }
    this.rollRadians = this.smoothedDegrees * Math.PI / 180;
    this.hasGravity = true;
    this.draw();
  };

  aboutToAppear(): void {
    try {
      sensor.on(sensor.SensorId.ACCELEROMETER, this.onSensorData, { interval: 100000000 });
    } catch (error) {
      this.hasGravity = false;
      Logger.warn('LevelOverlay', `订阅加速度传感器失败：${formatError(error as Object)}`);
    }
  }

  aboutToDisappear(): void {
    try {
      sensor.off(sensor.SensorId.ACCELEROMETER, this.onSensorData);
    } catch (error) {
      // 页面销毁/能力不支持时忽略。
    }
  }

  build() {
    Canvas(this.canvasContext)
      .width('100%')
      .height('100%')
      .hitTestBehavior(HitTestMode.None)
      .onReady(() => {
        this.ready = true;
        this.draw();
      })
  }

  private draw(): void {
    if (!this.ready) {
      return;
    }
    const width: number = this.canvasContext.width;
    const height: number = this.canvasContext.height;
    this.canvasContext.clearRect(0, 0, width, height);
    if (!this.hasGravity || width <= 0 || height <= 0) {
      return;
    }
    const degrees: number = Math.abs(this.rollRadians * 180 / Math.PI);
    const level: boolean = degrees < 1;
    const warning: boolean = degrees >= 5;
    this.canvasContext.save();
    // 以取景器中心旋转，横纵两条线组成十字水平仪。
    this.canvasContext.translate(width / 2, height / 2);
    this.canvasContext.rotate(this.rollRadians);
    this.canvasContext.strokeStyle = level ? '#22D3EE'
      : (warning ? '#FBBF24' : 'rgba(255,255,255,0.72)');
    this.canvasContext.lineWidth = warning ? 2.2 : (level ? 2 : 1.4);
    // 画一条足够长的横线，由画布边界裁剪：只画 width 在旋转后两端会缩进
    // width/2*(1-cosθ)，导致线没有贯穿、左右留白随手机角度变化。
    const reach: number = 0.5 * Math.sqrt(width * width + height * height);
    this.canvasContext.beginPath();
    this.canvasContext.moveTo(-reach, 0);
    this.canvasContext.lineTo(reach, 0);
    this.canvasContext.stroke();
    this.canvasContext.restore();
  }
}

/** 隐藏模式入口的小眼睛图标（纯 Canvas，无二进制资源）。 */
@Component
struct EyeGlyph {
  private settings: RenderingContextSettings = new RenderingContextSettings(true);
  private canvasContext: CanvasRenderingContext2D = new CanvasRenderingContext2D(this.settings);

  build() {
    Canvas(this.canvasContext)
      .width(24)
      .height(24)
      .hitTestBehavior(HitTestMode.None)
      .onReady(() => {
        const width: number = this.canvasContext.width;
        const height: number = this.canvasContext.height;
        this.canvasContext.clearRect(0, 0, width, height);
        this.canvasContext.strokeStyle = '#22D3EE';
        this.canvasContext.lineWidth = 1.6;
        this.canvasContext.beginPath();
        this.canvasContext.moveTo(width * 0.1, height * 0.5);
        this.canvasContext.quadraticCurveTo(width * 0.5, height * 0.08, width * 0.9, height * 0.5);
        this.canvasContext.quadraticCurveTo(width * 0.5, height * 0.92, width * 0.1, height * 0.5);
        this.canvasContext.stroke();
        this.canvasContext.beginPath();
        this.canvasContext.arc(width * 0.5, height * 0.5, width * 0.14, 0, Math.PI * 2);
        this.canvasContext.fillStyle = '#22D3EE';
        this.canvasContext.fill();
      })
  }
}
