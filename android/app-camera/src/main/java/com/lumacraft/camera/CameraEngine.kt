package com.lumacraft.camera

import android.Manifest
import android.app.Activity
import android.content.ContentValues
import android.content.Context
import android.content.pm.PackageManager
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.CaptureResult
import android.hardware.camera2.TotalCaptureResult
import android.hardware.camera2.params.RggbChannelVector
import android.graphics.Bitmap
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.MediaStore
import android.util.Log
import android.util.Size
import android.view.Display
import android.view.Surface
import androidx.camera.camera2.interop.Camera2CameraInfo
import androidx.camera.camera2.interop.Camera2CameraControl
import androidx.camera.camera2.interop.Camera2Interop
import androidx.camera.camera2.interop.CaptureRequestOptions
import androidx.camera.camera2.interop.ExperimentalCamera2Interop
import androidx.camera.core.Camera
import androidx.camera.core.CameraInfoUnavailableException
import androidx.camera.core.CameraSelector
import androidx.camera.core.CameraState
import androidx.camera.core.DisplayOrientedMeteringPointFactory
import androidx.camera.core.ExtendableBuilder
import androidx.camera.core.FocusMeteringAction
import androidx.camera.core.ImageCapture
import androidx.camera.core.ImageCaptureException
import androidx.camera.core.Preview
import androidx.camera.core.UseCase
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.camera.video.MediaStoreOutputOptions
import androidx.camera.video.Quality
import androidx.camera.video.QualitySelector
import androidx.camera.video.Recorder
import androidx.camera.video.Recording
import androidx.camera.video.VideoCapture
import androidx.camera.video.VideoRecordEvent
import androidx.core.content.ContextCompat
import androidx.core.util.Consumer
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.Observer
import com.lumacraft.camera.ai.AiLook
import com.lumacraft.camera.ai.CameraRawState
import com.lumacraft.camera.ai.SceneType
import com.lumacraft.camera.capture.AutoOptimizer
import com.lumacraft.camera.capture.CaptureMetadata
import com.lumacraft.camera.capture.ExifMetaStore
import com.lumacraft.camera.capture.GpsLocation
import com.lumacraft.camera.capture.GyroRecorder
import com.lumacraft.camera.capture.PhotoPostProcessor
import com.lumacraft.shared.camera.CameraCapabilitySource
import com.lumacraft.shared.camera.DeviceCapabilities
import com.lumacraft.shared.lut.Lut3D
import com.lumacraft.shared.media.ExifMetadata
import com.lumacraft.shared.media.ExifUtils
import com.lumacraft.shared.media.MediaStoreRepository
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.abs
import kotlin.math.sqrt

/** 拍照 / 录像模式。 */
enum class CaptureMode { PHOTO, VIDEO }

/** 可展示给用户的相机错误（已本地化）。 */
data class CameraErrorInfo(
    val title: String,
    val message: String,
    val permissionRelated: Boolean = false,
    val cause: Throwable? = null
)

/**
 * 相机引擎：封装 CameraX 用例绑定、Camera2Interop 手动参数、拍照/录像、元数据、硬件自适应。
 *
 * 线程模型：
 * - 所有 CameraX 绑定/解绑操作与 UI 回调在主线程；
 * - 能力探测与文件 IO 在单线程 [cameraExecutor] / 协程 IO；
 * - GL 预览自身的线程由 GlLutPreviewView 管理；
 * - 相机状态 LiveData 观察者绑定到 Activity lifecycle。
 *
 * 高鲁棒性：
 * - 绑定失败按“手动→自动、1080p→720p→默认→仅预览”逐级回退；
 * - 相机被占用/禁用/硬件错误展示错误页，可手动重试；
 * - 手动参数全部按 DeviceCapabilities 钳制，失败后保持自动并在会话内禁用；
 * - 拍照/录像/后处理均有异常捕获，失败不崩溃；资源在 release 中释放。
 */
class CameraEngine(
    private val context: Context,
    private val lifecycleOwner: LifecycleOwner,
    scope: CoroutineScope,
    private val callback: Callback
) {

    interface Callback {
        fun onCapabilitiesReady(report: ManualCapabilityReport)
        fun onCameraReady(caps: DeviceCapabilities, previewOnly: Boolean)
        fun onCameraError(error: CameraErrorInfo)
        fun onManualSettingsApplied(report: ManualCapabilityReport)
        fun onInfo(message: String)
        fun onPhotoSaved(uri: Uri)
        fun onPhotoFailed(message: String)
        fun onLutBakeStarted()
        fun onLutBakeProgress(progress: Float)
        fun onLutBakeSaved(uri: Uri)
        fun onLutBakeFailed(message: String)
        fun onLutBakeCancelled()
        fun onAutoOptimizeStarted()
        fun onAutoOptimizeProgress(progress: Float)
        fun onAutoOptimizeSaved(uri: Uri)
        fun onAutoOptimizeFailed(message: String)
        fun onAutoOptimizeCancelled()
        fun onAiEnhanceStarted()
        fun onAiEnhanceProgress(progress: Float)
        fun onAiEnhanceSaved(uri: Uri)
        fun onAiEnhanceFailed(message: String)
        fun onAiEnhanceCancelled()
        fun onRecordingStarted()
        fun onRecordingStopped(uri: Uri?)
        fun onRecordingFailed(message: String)
        fun onFocusResult(success: Boolean)
    }

    private data class BindingPlan(
        val previewSize: Size?,
        val photoSize: Size?,
        val photoHighest: Boolean,
        val videoQualities: List<Quality>?,
        val useManual: Boolean,
        val previewOnly: Boolean
    )

    /**
     * 绑定相机时一次性读取的 Camera2 内参/镜头能力快照。
     * 所有字段可空；缺失时自动优化跳过对应阶段并记录原因。
     */
    private data class LensIntrinsics(
        val focalLengthPxX: Float? = null,
        val focalLengthPxY: Float? = null,
        val principalPointX: Float? = null,
        val principalPointY: Float? = null,
        val skew: Float? = null,
        val distortion: List<Float>? = null,
        val sensorWidthMm: Float? = null,
        val sensorHeightMm: Float? = null,
        val pixelArrayWidth: Int? = null,
        val pixelArrayHeight: Int? = null,
        val intrinsicReferenceWidth: Int? = null,
        val intrinsicReferenceHeight: Int? = null,
        val distortionAlreadyCorrected: Boolean = false,
        val apertures: List<Float> = emptyList(),
        val focalLengthsMm: List<Float> = emptyList(),
        val minFocusDistanceDiopters: Float? = null,
        val isoRange: IntRange? = null,
        val exposureTimeRangeNs: LongRange? = null
    )

    private val mainHandler = Handler(Looper.getMainLooper())
    private val mainExecutor = ContextCompat.getMainExecutor(context)
    private val cameraExecutor = Executors.newSingleThreadExecutor()
    private val workScope = CoroutineScope(
        scope.coroutineContext + SupervisorJob(scope.coroutineContext[Job])
    )
    private val mediaRepository = MediaStoreRepository(context)
    private val gyroRecorder = GyroRecorder(context)

    /** Activity 提供 GL 预览或标准 PreviewView；在每次绑定时回调。 */
    var surfaceProviderFactory: ((DeviceCapabilities) -> Preview.SurfaceProvider?)? = null

    /** GL 预览帧计数来源；回退标准预览时传 null，掉帧监测自动跳过。 */
    private var frameStatsProvider: (() -> Long)? = null

    var lensFacing: Int = CameraSelector.LENS_FACING_BACK
        private set

    var mode: CaptureMode = CaptureMode.PHOTO
        private set

    private var provider: ProcessCameraProvider? = null
    private var camera: Camera? = null
    private var camera2Control: Camera2CameraControl? = null
    private var aiEvBiasSteps = 0
    private var previewUseCase: Preview? = null
    private var imageCapture: ImageCapture? = null
    private var videoCapture: VideoCapture<Recorder>? = null

    private var capabilities: DeviceCapabilities? = null
    private var extras: CameraExtras = CameraExtras()
    private var currentReport: ManualCapabilityReport? = null

    private var rawSettings: ManualSettings = ManualSettings()
    private var effectiveSettings: ManualSettings = ManualSettings()
    private var manualBlocked = false
    private var pendingManualBlock = false

    private var targetRotation: Int = Surface.ROTATION_0
    private var flashMode: Int = ImageCapture.FLASH_MODE_AUTO
    private var photoTargetSize: Size? = null
    private var prefer4k: Boolean = false
    private var gyroRecordingEnabled: Boolean = false

    private var previewLongSide: Int = 0
    private var previewLongSideOverride: Int? = null

    private var started = false
    private var binding = false
    private var bound = false
    private var pendingRebind = false
    private var pendingPrepare = false
    private var released = false
    private var foreground = false

    private var cameraStateObserver: Observer<CameraState>? = null
    private var lastCameraErrorCode: Int = Int.MIN_VALUE
    private var lastCameraErrorAtMs: Long = 0L

    private val captureInFlight = AtomicBoolean(false)
    private var flashTorchOn = false

    // 相机实际拍摄结果（自动模式下用于元数据记录）。
    @Volatile
    private var latestIso: Int? = null

    @Volatile
    private var latestExposureNs: Long? = null

    @Volatile
    private var latestFocusDiopters: Float? = null

    // LUT 后处理与拍摄信息。
    @Volatile
    private var bakeLut: Lut3D? = null

    @Volatile
    private var bakeStrength: Float = 1f

    @Volatile
    private var saveLutCopy: Boolean = false

    @Volatile
    private var flattenStrength: Float = 0f

    /** 逐通道平化 Log LUT（模拟）；仅在保存 LUT 副本时用于 CPU 后处理。 */
    @Volatile
    private var flattenLut: Lut3D? = null

    @Volatile
    private var currentLutId: String? = null

    @Volatile
    private var bakeJob: Job? = null

    // 本地自动优化（_AUTO 副本）。
    @Volatile
    private var autoOptimizeEnabled: Boolean = true

    @Volatile
    private var autoOptimizeJob: Job? = null

    // AI 自动滤镜增强副本（_AI）：场景/ LUT 在快门时快照，避免后处理期间换滤镜。
    @Volatile
    private var aiEnhanceEnabled: Boolean = false

    @Volatile
    private var aiEnhanceScene: SceneType? = null

    @Volatile
    private var aiEnhanceLook: AiLook? = null

    @Volatile
    private var aiEnhanceStrength: Float = 0f

    @Volatile
    private var aiEnhancePresetId: String? = null

    @Volatile
    private var aiEnhanceJob: Job? = null

    /** 拍摄瞬间的横滚角（地平线倾斜，顺时针为正）；来自水平仪/加速度计，可为空。 */
    var rollDegreesProvider: (() -> Float?)? = null

    // Camera2 内参与最近一帧捕获结果（自动优化用）。
    @Volatile
    private var lensIntrinsics: LensIntrinsics? = null

    @Volatile
    private var latestSceneMode: Int? = null

    @Volatile
    private var latestWbGainR: Float? = null

    @Volatile
    private var latestWbGainB: Float? = null

    /** 最近一帧实际的畸变校正模式（0=OFF）；null 表示设备/版本不提供。 */
    @Volatile
    private var latestDistortionCorrectionMode: Int? = null

    // 录像状态。
    private var recording: Recording? = null
    private var recordingBaseName: String? = null
    private var recordingSnapshot: CaptureMetadata? = null
    private var recordingGyroFile: File? = null
    private var recordingStarted = false
    private var recordingStartElapsedNs = 0L
    private var recordingStartWallMs = 0L

    // 掉帧监测。
    private var lastFrameCount: Long = 0L
    private var monitorStartedAtMs: Long = 0L
    private var lowFpsStreak: Int = 0
    private val frameMonitorRunnable = object : Runnable {
        override fun run() {
            if (released) return
            if (!foreground || !bound || mode != CaptureMode.PHOTO) {
                mainHandler.postDelayed(this, FRAME_MONITOR_INTERVAL_MS)
                return
            }
            val stats = frameStatsProvider
            if (stats == null) {
                mainHandler.postDelayed(this, FRAME_MONITOR_INTERVAL_MS)
                return
            }
            val current = stats()
            val delta = (current - lastFrameCount).coerceAtLeast(0L)
            lastFrameCount = current
            if (SystemClock.elapsedRealtime() - monitorStartedAtMs > FRAME_MONITOR_GRACE_MS) {
                if (delta < LOW_FPS_THRESHOLD) lowFpsStreak++ else lowFpsStreak = 0
                val currentLongSide = previewLongSideOverride ?: previewLongSide
                val nextLongSide = nextLowerPreviewLongSide(currentLongSide)
                if (lowFpsStreak >= 2 && nextLongSide != null && !captureInFlight.get()) {
                    lowFpsStreak = 0
                    previewLongSideOverride = nextLongSide
                    callback.onInfo(getString(R.string.camera_frame_drop))
                    // 分辨率分级降级：1920 → 1280 → 960，每档连续 2 个监测窗口低帧率才降。
                    // 仅在拍照模式下执行，录像中降分辨率会中断录制。
                    bindWithFallback(0)
                    return
                }
            }
            mainHandler.postDelayed(this, FRAME_MONITOR_INTERVAL_MS)
        }
    }

    /**
     * CPU 读取会话拍摄结果。Camera2Interop 的 SessionCaptureCallback 由 CameraX 在相机会话中调用；
     * 只保存几个标量，不阻塞相机线程。
     */
    private val sessionCaptureCallback = object : CameraCaptureSession.CaptureCallback() {
        override fun onCaptureCompleted(
            session: CameraCaptureSession,
            request: CaptureRequest,
            result: TotalCaptureResult
        ) {
            try {
                latestIso = result.get(CaptureResult.SENSOR_SENSITIVITY)
                latestExposureNs = result.get(CaptureResult.SENSOR_EXPOSURE_TIME)
                latestFocusDiopters = result.get(CaptureResult.LENS_FOCUS_DISTANCE)
            } catch (e: Exception) {
                // 个别设备缺字段时忽略。
            }
            try {
                latestSceneMode = result.get(CaptureResult.CONTROL_SCENE_MODE)
            } catch (e: Exception) {
                latestSceneMode = null
            }
            try {
                val gains = result.get(CaptureResult.COLOR_CORRECTION_GAINS)
                if (gains != null) {
                    val green = (gains.greenEven + gains.greenOdd) / 2f
                    if (green.isFinite() && green > 0f) {
                        latestWbGainR = (gains.red / green).takeIf { it.isFinite() }
                        latestWbGainB = (gains.blue / green).takeIf { it.isFinite() }
                    }
                }
            } catch (e: Exception) {
                // 部分设备不提供 COLOR_CORRECTION_GAINS；仅影响诊断记录。
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                try {
                    latestDistortionCorrectionMode =
                        result.get(CaptureResult.DISTORTION_CORRECTION_MODE)
                } catch (e: Exception) {
                    latestDistortionCorrectionMode = null
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // 配置入口（Activity 在启动前调用）
    // ---------------------------------------------------------------------

    fun setInitialManualSettings(settings: ManualSettings) {
        rawSettings = settings
    }

    fun setMetadataLut(id: String?, strength: Float) {
        currentLutId = id
        bakeStrength = strength.coerceIn(0f, 1f)
    }

    fun setBakeLut(lut: Lut3D?, strength: Float) {
        bakeLut = lut
        bakeStrength = strength.coerceIn(0f, 1f)
    }

    fun setSaveLutCopy(enabled: Boolean) {
        saveLutCopy = enabled
    }

    /** 本地自动优化开关：拍照后另存 `_AUTO` 副本，原图不变。 */
    fun setAutoOptimizeEnabled(enabled: Boolean) {
        autoOptimizeEnabled = enabled
    }

    /**
     * AI 智能风格增强副本：拍照后另存 `_AI`，包含自动修补（降噪/高光/白平衡/锐化/
     * 清晰度）与按成片统计动态生成的风格 LUT。开启时取代同一次拍摄的 `_AUTO`/`_LUT` 副本。
     */
    fun setAiEnhance(
        enabled: Boolean,
        scene: SceneType?,
        look: AiLook?,
        strength: Float,
        presetId: String?
    ) {
        aiEnhanceEnabled = enabled
        aiEnhanceScene = scene
        aiEnhanceLook = look
        aiEnhanceStrength = strength.coerceIn(0f, 1f)
        aiEnhancePresetId = presetId
    }

    fun setFlattenStrength(strength: Float) {
        flattenStrength = strength.coerceIn(0f, 1f)
    }

    /** 与 GL 预览共用同一平化 Log LUT，保证 LUT 副本的一致性与可复现性。 */
    fun setFlattenLut(lut: Lut3D?) {
        flattenLut = lut
    }

    fun setFlashMode(value: Int) {
        flashMode = value
        imageCapture?.setFlashMode(value)
    }

    fun setTargetRotation(rotation: Int) {
        if (targetRotation == rotation) return
        targetRotation = rotation
        try {
            previewUseCase?.setTargetRotation(rotation)
            imageCapture?.setTargetRotation(rotation)
            videoCapture?.setTargetRotation(rotation)
        } catch (e: Exception) {
            Log.w(TAG, "更新目标旋转失败", e)
        }
    }

    fun setPhotoTargetSize(size: Size?) {
        if (captureInFlight.get()) {
            callback.onInfo(getString(R.string.capture_in_progress))
            return
        }
        photoTargetSize = size
        if (mode == CaptureMode.PHOTO && bound) {
            bindWithFallback(0)
        }
    }

    /**
     * 只更新下一次绑定使用的照片尺寸，不触发重建。
     * 能力回调（如切换镜头）之后必定跟随一次 [bindWithFallback]，可避免重复绑定。
     */
    fun setPhotoTargetSizeForNextBind(size: Size?) {
        photoTargetSize = size
    }

    fun setPrefer4k(enabled: Boolean) {
        if (captureInFlight.get()) {
            callback.onInfo(getString(R.string.capture_in_progress))
            return
        }
        prefer4k = enabled
        if (mode == CaptureMode.VIDEO && bound) {
            bindWithFallback(0)
        }
    }

    fun setGyroRecordingEnabled(enabled: Boolean) {
        gyroRecordingEnabled = enabled
    }

    fun setFrameStatsProvider(provider: (() -> Long)?) {
        frameStatsProvider = provider
    }

    /** 拍照是否仍在进行（供界面在 onResume 后恢复忙碌状态）。 */
    val isCapturing: Boolean
        get() = captureInFlight.get()

    fun setForeground(value: Boolean) {
        foreground = value
        if (!value && isRecording) {
            // 退到后台立即结束录像，避免录像文件句柄与传感器在后台泄漏。
            stopRecording()
        }
        if (value && bound) startFrameMonitor() else stopFrameMonitor()
    }

    // ---------------------------------------------------------------------
    // 启动 / 重试 / 释放
    // ---------------------------------------------------------------------

    fun start() {
        if (released || started) return
        started = true
        if (!hasPermission(Manifest.permission.CAMERA)) {
            started = false
            reportError(permissionError())
            return
        }
        val future = try {
            ProcessCameraProvider.getInstance(context)
        } catch (e: Exception) {
            started = false
            reportError(bindError(e))
            return
        }
        future.addListener({
            if (released) return@addListener
            val processProvider = try {
                future.get()
            } catch (e: Exception) {
                started = false
                reportError(bindError(e))
                return@addListener
            }
            provider = processProvider
            prepareCamera()
        }, mainExecutor)
    }

    /** 预览组件切换（GL 失败回退标准预览）后重建用例，保留当前相机与手动设置。 */
    fun rebindPreview() {
        if (released || binding) {
            if (binding) pendingRebind = true
            return
        }
        if (provider != null && capabilities != null) {
            bindWithFallback(0)
        }
    }

    fun retry() {
        if (released) return
        if (!hasPermission(Manifest.permission.CAMERA)) {
            reportError(permissionError())
            return
        }
        manualBlocked = false
        pendingManualBlock = false
        previewLongSideOverride = null
        if (provider != null) {
            prepareCamera()
        } else {
            started = false
            start()
        }
    }

    fun release() {
        if (released) return
        released = true
        mainHandler.removeCallbacksAndMessages(null)
        stopFrameMonitor()
        cameraStateObserver?.let { observer ->
            try {
                camera?.cameraInfo?.cameraState?.removeObserver(observer)
            } catch (e: Exception) {
                // 忽略。
            }
        }
        cameraStateObserver = null
        try {
            recording?.close()
        } catch (e: Exception) {
            Log.w(TAG, "关闭录像失败", e)
        }
        recording = null
        recordingStarted = false
        gyroRecorder.release()
        bakeJob?.cancel()
        bakeJob = null
        autoOptimizeJob?.cancel()
        autoOptimizeJob = null
        aiEnhanceJob?.cancel()
        aiEnhanceJob = null
        try {
            provider?.unbindAll()
        } catch (e: Exception) {
            Log.w(TAG, "释放相机用例失败", e)
        }
        bound = false
        camera = null
        camera2Control = null
        lensIntrinsics = null
        previewUseCase = null
        imageCapture = null
        videoCapture = null
        // 延迟关闭回调线程：CameraX 的 Photo/Video 回调可能在本方法返回后仍投递，
        // 立即 shutdown 会让其 execute 抛 RejectedExecutionException。线程 3 秒后空闲退出。
        mainHandler.postDelayed({
            try {
                cameraExecutor.shutdown()
            } catch (e: Exception) {
                // 忽略。
            }
        }, 3000L)
        workScope.coroutineContext[Job]?.cancel()
    }

    // ---------------------------------------------------------------------
    // 模式与镜头
    // ---------------------------------------------------------------------

    fun setMode(newMode: CaptureMode) {
        if (mode == newMode) return
        if (captureInFlight.get()) {
            callback.onInfo(getString(R.string.capture_in_progress))
            return
        }
        if (isRecording) {
            callback.onInfo(getString(R.string.recording_busy))
            return
        }
        mode = newMode
        manualBlocked = false
        pendingManualBlock = false
        val caps = capabilities
        if (caps != null) {
            // 切换模式后重新评估手动能力，并让 UI 同步解除/恢复 Pro 控件禁用。
            val report = buildManualReport(caps, extras, rawSettings, manualBlocked)
            effectiveSettings = report.settings
            currentReport = report
            callback.onManualSettingsApplied(report)
        }
        if (started && provider != null && caps != null) {
            bindWithFallback(0)
        }
    }

    fun switchLens(facing: Int) {
        if (lensFacing == facing) return
        if (captureInFlight.get()) {
            callback.onInfo(getString(R.string.capture_in_progress))
            return
        }
        if (isRecording) {
            callback.onInfo(getString(R.string.recording_busy))
            return
        }
        lensFacing = facing
        previewLongSideOverride = null
        manualBlocked = false
        flashTorchOn = false
        if (!started) return
        if (provider != null) {
            prepareCamera()
        } else {
            started = false
            start()
        }
    }

    fun applyManualSettings(settings: ManualSettings) {
        rawSettings = settings
        val caps = capabilities
        if (caps == null) return
        val report = buildManualReport(caps, extras, settings, manualBlocked)
        val previous = effectiveSettings
        effectiveSettings = report.settings
        currentReport = report
        callback.onManualSettingsApplied(report)

        val onlyEv = onlyEvChanged(previous, report.settings) && !report.settings.exposureManual
        if (onlyEv) {
            applyExposureCompensation(report.settings.evIndex)
            return
        }
        if (isRecording) {
            callback.onInfo(getString(R.string.recording_busy))
            return
        }
        if (bound) {
            bindWithFallback(0)
        }
    }

    // ---------------------------------------------------------------------
    // 能力探测与绑定
    // ---------------------------------------------------------------------

    private fun prepareCamera() {
        if (released) return
        if (!hasPermission(Manifest.permission.CAMERA)) {
            started = false
            reportError(permissionError())
            return
        }
        if (binding) {
            pendingPrepare = true
            return
        }
        val processProvider = provider
        if (processProvider == null) {
            started = false
            start()
            return
        }
        // 新的启动/重试允许再次上报相同错误码，避免 5 秒去重把重试失败静默吞掉。
        lastCameraErrorCode = Int.MIN_VALUE
        lastCameraErrorAtMs = 0L
        var cameraId = findCameraId(lensFacing)
        if (cameraId == null) {
            val fallbackFacing = if (lensFacing == CameraSelector.LENS_FACING_BACK) {
                CameraSelector.LENS_FACING_FRONT
            } else {
                CameraSelector.LENS_FACING_BACK
            }
            val fallbackId = findCameraId(fallbackFacing)
            if (fallbackId != null) {
                lensFacing = fallbackFacing
                callback.onInfo(
                    getString(
                        if (fallbackFacing == CameraSelector.LENS_FACING_FRONT) {
                            R.string.camera_back_unavailable
                        } else {
                            R.string.camera_front_unavailable
                        }
                    )
                )
                cameraId = fallbackId
            }
        }
        if (cameraId == null) {
            started = false
            reportError(noCameraError())
            return
        }
        val idForRead = cameraId
        binding = true
        try {
            cameraExecutor.execute {
                val caps = CameraCapabilitySource.read(context, idForRead)
                val readExtras = CameraExtrasSource.read(context, caps?.cameraId ?: idForRead)
                mainHandler.post {
                if (released) return@post
                binding = false
                if (caps == null) {
                    started = false
                    reportError(noCameraError())
                    return@post
                }
                capabilities = caps
                extras = readExtras
                previewLongSide = caps.recommendedPreviewLongSide
                // 切换镜头后清空旧相机的捕获结果，避免第一张照片写入上一颗镜头的 ISO/快门。
                latestIso = null
                latestExposureNs = null
                latestFocusDiopters = null
                latestSceneMode = null
                latestWbGainR = null
                latestWbGainB = null
                latestDistortionCorrectionMode = null
                lensIntrinsics = null
                val report = buildManualReport(caps, readExtras, rawSettings, manualBlocked)
                effectiveSettings = report.settings
                currentReport = report
                    callback.onCapabilitiesReady(report)
                    bindWithFallback(0)
                }
            }
        } catch (e: Exception) {
            binding = false
            Log.w(TAG, "调度相机能力探测失败", e)
            reportError(bindError(e))
        }
    }

    private fun bindWithFallback(planIndex: Int) {
        if (released) return
        if (binding) {
            pendingRebind = true
            return
        }
        val processProvider = provider ?: return
        val caps = capabilities ?: return
        val plans = buildBindingPlans(caps)
        if (planIndex >= plans.size) {
            pendingRebind = false
            if (pendingPrepare) {
                pendingPrepare = false
                prepareCamera()
                return
            }
            try {
                processProvider.unbindAll()
            } catch (e: Exception) {
                Log.w(TAG, "降级失败后解绑用例失败", e)
            }
            bound = false
            camera = null
            camera2Control = null
            lensIntrinsics = null
            previewUseCase = null
            imageCapture = null
            videoCapture = null
            reportError(bindError(null))
            return
        }

        binding = true
        pendingRebind = false
        removeCameraStateObserver()
        bound = false
        camera = null
        camera2Control = null
        lensIntrinsics = null
        previewUseCase = null
        imageCapture = null
        videoCapture = null
        try {
            processProvider.unbindAll()
        } catch (e: Exception) {
            Log.w(TAG, "解绑旧用例失败", e)
        }

        val plan = plans[planIndex]
        val selector = CameraSelector.Builder().requireLensFacing(lensFacing).build()
        val hasCamera = try {
            processProvider.hasCamera(selector)
        } catch (e: CameraInfoUnavailableException) {
            false
        } catch (e: Exception) {
            false
        }
        if (!hasCamera) {
            binding = false
            val fallbackFacing = if (lensFacing == CameraSelector.LENS_FACING_BACK) {
                CameraSelector.LENS_FACING_FRONT
            } else {
                CameraSelector.LENS_FACING_BACK
            }
            if (findCameraId(fallbackFacing) != null) {
                lensFacing = fallbackFacing
                callback.onInfo(
                    getString(
                        if (fallbackFacing == CameraSelector.LENS_FACING_FRONT) {
                            R.string.camera_back_unavailable
                        } else {
                            R.string.camera_front_unavailable
                        }
                    )
                )
                prepareCamera()
            } else {
                started = false
                reportError(noCameraError())
            }
            return
        }

        try {
            val preview = buildPreview(plan)
            val photo = if (mode == CaptureMode.PHOTO && !plan.previewOnly) {
                buildImageCapture(plan)
            } else {
                null
            }
            val video = if (mode == CaptureMode.VIDEO && !plan.previewOnly) {
                buildVideoCapture(plan)
            } else {
                null
            }
            if (!plan.previewOnly && mode == CaptureMode.PHOTO && photo == null) {
                throw IllegalStateException("拍照用例构建失败")
            }
            if (!plan.previewOnly && mode == CaptureMode.VIDEO && video == null) {
                throw IllegalStateException("录像用例构建失败")
            }

            val useCases = ArrayList<UseCase>(3)
            useCases.add(preview)
            photo?.let { useCases.add(it) }
            video?.let { useCases.add(it) }
            val boundCamera = processProvider.bindToLifecycle(
                lifecycleOwner,
                selector,
                *useCases.toTypedArray()
            )

            previewUseCase = preview
            imageCapture = photo
            videoCapture = video
            camera = boundCamera
            // Camera2 内参/镜头能力只在绑定时读取一次；任何字段缺失都由 AutoOptimizer 降级。
            lensIntrinsics = readLensIntrinsics(boundCamera)
            bound = true
            binding = false
            // 新相机会话默认关闭常亮灯，避免切换镜头/重建用例后图标状态与实际不符。
            flashTorchOn = false

            observeCameraState(boundCamera)
            imageCapture?.setFlashMode(flashMode)
            if (!effectiveSettings.exposureManual) {
                applyExposureCompensation(effectiveSettings.evIndex)
            }

            if (pendingManualBlock && !plan.useManual && hasManualRequest(rawSettings)) {
                pendingManualBlock = false
                manualBlocked = true
                val fallbackReport = buildManualReport(caps, extras, rawSettings, true)
                effectiveSettings = fallbackReport.settings
                currentReport = fallbackReport
                callback.onInfo(getString(R.string.camera_manual_fallback))
                callback.onManualSettingsApplied(fallbackReport)
            }
            pendingManualBlock = false

            startFrameMonitor()
            if (planIndex > 0) callback.onInfo(getString(R.string.camera_degraded))
            if (plan.previewOnly) callback.onInfo(getString(R.string.camera_preview_only))
            callback.onCameraReady(caps, plan.previewOnly)

            if (pendingPrepare) {
                pendingPrepare = false
                prepareCamera()
                return
            }
            if (pendingRebind) {
                pendingRebind = false
                bindWithFallback(0)
            }
        } catch (e: Exception) {
            binding = false
            if (plan.useManual && hasManualRequest(rawSettings)) {
                pendingManualBlock = true
            } else if (!plan.useManual) {
                // 同一分辨率下“自动参数”方案也失败，说明不是手动键导致，不能误判为手动不支持。
                pendingManualBlock = false
            }
            Log.w(TAG, "绑定相机失败（方案 $planIndex）", e)
            mainHandler.post {
                if (!released) bindWithFallback(planIndex + 1)
            }
        } catch (e: OutOfMemoryError) {
            binding = false
            Log.e(TAG, "绑定相机内存不足", e)
            reportError(
                CameraErrorInfo(
                    title = getString(R.string.error_camera_unknown_title),
                    message = getString(R.string.error_camera_unknown_message),
                    cause = e
                )
            )
        }
    }

    private fun buildBindingPlans(caps: DeviceCapabilities): List<BindingPlan> {
        val basePreview = effectivePreviewSize()
        return if (mode == CaptureMode.PHOTO) {
            val userPhoto = photoTargetSize
            listOf(
                BindingPlan(basePreview, userPhoto, userPhoto == null, null, !manualBlocked, false),
                BindingPlan(basePreview, userPhoto, userPhoto == null, null, false, false),
                BindingPlan(
                    basePreview,
                    userPhoto ?: Size(1920, 1080),
                    false,
                    null,
                    !manualBlocked,
                    false
                ),
                BindingPlan(
                    basePreview,
                    userPhoto ?: Size(1920, 1080),
                    false,
                    null,
                    false,
                    false
                ),
                BindingPlan(Size(1280, 720), Size(1920, 1080), false, null, false, false),
                BindingPlan(null, null, false, null, false, false),
                BindingPlan(null, null, false, null, false, true)
            )
        } else {
            val preferred = videoQualityList(caps, include4k = true, includeFhd = true)
            val secondary = videoQualityList(caps, include4k = false, includeFhd = true)
            val lower = videoQualityList(caps, include4k = false, includeFhd = false)
            listOf(
                BindingPlan(basePreview, null, false, preferred, !manualBlocked, false),
                BindingPlan(basePreview, null, false, preferred, false, false),
                BindingPlan(basePreview, null, false, secondary, !manualBlocked, false),
                BindingPlan(basePreview, null, false, secondary, false, false),
                BindingPlan(Size(1280, 720), null, false, lower, false, false),
                BindingPlan(null, null, false, listOf(Quality.HD, Quality.SD), false, false),
                BindingPlan(null, null, false, null, false, true)
            )
        }
    }

    private fun videoQualityList(
        caps: DeviceCapabilities,
        include4k: Boolean,
        includeFhd: Boolean
    ): List<Quality> {
        val qualities = ArrayList<Quality>(4)
        if (include4k && prefer4k && caps.is4kVideoSupported) qualities.add(Quality.UHD)
        if (includeFhd && caps.is1080pVideoSupported) qualities.add(Quality.FHD)
        qualities.add(Quality.HD)
        qualities.add(Quality.SD)
        return qualities
    }

    private fun effectivePreviewSize(): Size? {
        val longSide = previewLongSideOverride ?: previewLongSide
        if (longSide <= 0) return null
        return Size(longSide, (longSide * 9 / 16).coerceAtLeast(1))
    }

    private fun buildPreview(plan: BindingPlan): Preview {
        val builder = Preview.Builder().setTargetRotation(targetRotation)
        plan.previewSize?.let {
            builder.setResolutionSelector(
                resolutionSelector(it, preferHighResolution = false)
            )
        }
        if (plan.useManual) {
            applyManualOptions(builder, effectiveSettings)
        }
        applyCommonOptions(builder, forVideo = false)
        // 所有绑定都注册捕获结果回调，用于记录自动模式下的真实 ISO/快门/对焦距离。
        Camera2Interop.Extender(builder).setSessionCaptureCallback(sessionCaptureCallback)
        val preview = builder.build()
        val surfaceProvider = surfaceProviderFactory?.invoke(capabilities ?: throw IllegalStateException("相机能力为空"))
            ?: throw IllegalStateException("预览 SurfaceProvider 未就绪")
        preview.setSurfaceProvider(surfaceProvider)
        return preview
    }

    private fun buildImageCapture(plan: BindingPlan): ImageCapture? {
        val builder = ImageCapture.Builder()
            .setCaptureMode(ImageCapture.CAPTURE_MODE_MINIMIZE_LATENCY)
            .setFlashMode(flashMode)
            .setJpegQuality(95)
            .setTargetRotation(targetRotation)
        when {
            plan.photoSize != null -> builder.setResolutionSelector(
                resolutionSelector(plan.photoSize, preferHighResolution = true)
            )
            plan.photoHighest -> builder.setResolutionSelector(
                ResolutionSelector.Builder()
                    .setResolutionStrategy(ResolutionStrategy.HIGHEST_AVAILABLE_STRATEGY)
                    .setAllowedResolutionMode(
                        ResolutionSelector.PREFER_HIGHER_RESOLUTION_OVER_CAPTURE_RATE
                    )
                    .build()
            )
        }
        if (plan.useManual) {
            applyManualOptions(builder, effectiveSettings)
        }
        applyCommonOptions(builder, forVideo = false)
        return try {
            builder.build()
        } catch (e: Exception) {
            Log.w(TAG, "构建 ImageCapture 失败", e)
            null
        }
    }

    private fun buildVideoCapture(plan: BindingPlan): VideoCapture<Recorder>? {
        val qualities = plan.videoQualities ?: return null
        if (qualities.isEmpty()) return null
        val selector = try {
            QualitySelector.fromOrderedList(qualities)
        } catch (e: Exception) {
            Log.w(TAG, "构建视频质量选择器失败", e)
            return null
        }
        val recorder = Recorder.Builder().setQualitySelector(selector).build()
        val builder = VideoCapture.Builder<Recorder>(recorder).setTargetRotation(targetRotation)
        if (plan.useManual) {
            applyManualOptions(builder, effectiveSettings)
        }
        applyCommonOptions(builder, forVideo = true)
        return try {
            val video = builder.build()
            video
        } catch (e: Exception) {
            Log.w(TAG, "构建 VideoCapture 失败", e)
            null
        }
    }

    private fun resolutionSelector(size: Size, preferHighResolution: Boolean): ResolutionSelector {
        return ResolutionSelector.Builder()
            .setResolutionStrategy(
                ResolutionStrategy(
                    size,
                    ResolutionStrategy.FALLBACK_RULE_CLOSEST_LOWER_THEN_HIGHER
                )
            )
            .setAllowedResolutionMode(
                if (preferHighResolution) {
                    ResolutionSelector.PREFER_HIGHER_RESOLUTION_OVER_CAPTURE_RATE
                } else {
                    ResolutionSelector.PREFER_CAPTURE_RATE_OVER_HIGHER_RESOLUTION
                }
            )
            .build()
    }

    /**
     * 写入 Camera2Interop 手动键。仅当对应模式启用时才设置；切回自动时新用例不再写入这些键，
     * CameraX 的默认 AE/AWB/AF 配置即生效（满足“切回自动清理手动键”）。
     */
    private fun <T> applyManualOptions(
        builder: ExtendableBuilder<T>,
        settings: ManualSettings
    ) {
        val extender = Camera2Interop.Extender(builder)
        if (settings.exposureManual) {
            extender.setCaptureRequestOption(
                CaptureRequest.CONTROL_AE_MODE, CameraMetadata.CONTROL_AE_MODE_OFF
            )
            extender.setCaptureRequestOption(CaptureRequest.SENSOR_SENSITIVITY, settings.iso)
            extender.setCaptureRequestOption(
                CaptureRequest.SENSOR_EXPOSURE_TIME, settings.shutterNs
            )
        }
        if (settings.wbManual) {
            extender.setCaptureRequestOption(
                CaptureRequest.CONTROL_AWB_MODE, CameraMetadata.CONTROL_AWB_MODE_OFF
            )
            extender.setCaptureRequestOption(
                CaptureRequest.COLOR_CORRECTION_MODE,
                CameraMetadata.COLOR_CORRECTION_MODE_TRANSFORM_MATRIX
            )
            val gains = WhiteBalanceApproximation.gainsForKelvin(settings.wbKelvin)
            extender.setCaptureRequestOption(
                CaptureRequest.COLOR_CORRECTION_GAINS,
                RggbChannelVector(gains.red, 1f, 1f, gains.blue)
            )
        }
        if (settings.focusManual) {
            val maxFocus = capabilities?.minimumFocusDistanceDiopters ?: 0f
            if (maxFocus > 0f) {
                extender.setCaptureRequestOption(
                    CaptureRequest.CONTROL_AF_MODE, CameraMetadata.CONTROL_AF_MODE_OFF
                )
                val distance = (maxFocus * settings.focusPosition).coerceIn(0f, maxFocus)
                extender.setCaptureRequestOption(CaptureRequest.LENS_FOCUS_DISTANCE, distance)
            }
        }
    }

    /**
     * 抗闪烁与视频防抖不依赖手动曝光/白平衡，即使手动参数被禁用也应始终生效。
     */
    private fun <T> applyCommonOptions(builder: ExtendableBuilder<T>, forVideo: Boolean) {
        val extender = Camera2Interop.Extender(builder)
        effectiveSettings.antiBandingMode
            ?.takeIf { extras.antiBandingModes.contains(it) }
            ?.let {
                extender.setCaptureRequestOption(
                    CaptureRequest.CONTROL_AE_ANTIBANDING_MODE, it
                )
            }
        if (forVideo) {
            effectiveSettings.videoStabilizationMode
                ?.takeIf { extras.videoStabilizationModes.contains(it) }
                ?.let {
                    extender.setCaptureRequestOption(
                        CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE, it
                    )
                }
        }
    }

    // ---------------------------------------------------------------------
    // 相机状态 / 曝光 / 对焦 / 闪光
    // ---------------------------------------------------------------------

    private fun observeCameraState(cam: Camera) {
        removeCameraStateObserver()
        val observer = Observer<CameraState> { state ->
            val error = state.error ?: return@Observer
            val now = SystemClock.elapsedRealtime()
            if (error.code == lastCameraErrorCode && now - lastCameraErrorAtMs < ERROR_DEDUP_MS) {
                return@Observer
            }
            lastCameraErrorCode = error.code
            lastCameraErrorAtMs = now
            try {
                recording?.stop()
            } catch (e: Exception) {
                Log.w(TAG, "相机错误后停止录像失败", e)
            }
            try {
                provider?.unbindAll()
            } catch (e: Exception) {
                Log.w(TAG, "相机错误后解绑失败", e)
            }
            bound = false
            callback.onCameraError(mapCameraStateError(error))
        }
        cameraStateObserver = observer
        try {
            cam.cameraInfo.cameraState.observe(lifecycleOwner, observer)
        } catch (e: Exception) {
            Log.w(TAG, "观察相机状态失败", e)
        }
    }

    private fun removeCameraStateObserver() {
        val observer = cameraStateObserver ?: return
        try {
            camera?.cameraInfo?.cameraState?.removeObserver(observer)
        } catch (e: Exception) {
            // 忽略。
        }
        cameraStateObserver = null
    }

    private fun mapCameraStateError(error: CameraState.StateError): CameraErrorInfo {
        return when (error.code) {
            CameraState.ERROR_CAMERA_IN_USE, CameraState.ERROR_MAX_CAMERAS_IN_USE ->
                cameraError(
                    R.string.error_camera_in_use_title,
                    R.string.error_camera_in_use_message,
                    error.cause
                )
            CameraState.ERROR_CAMERA_DISABLED ->
                cameraError(
                    R.string.error_camera_disabled_title,
                    R.string.error_camera_disabled_message,
                    error.cause
                )
            CameraState.ERROR_CAMERA_FATAL_ERROR ->
                cameraError(
                    R.string.error_camera_fatal_title,
                    R.string.error_camera_fatal_message,
                    error.cause
                )
            CameraState.ERROR_STREAM_CONFIG ->
                cameraError(
                    R.string.error_stream_config_title,
                    R.string.error_stream_config_message,
                    error.cause
                )
            else ->
                cameraError(
                    R.string.error_camera_unknown_title,
                    R.string.error_camera_unknown_message,
                    error.cause
                )
        }
    }

    /** 最近一帧的 ISO/快门，供 AI 相机顾问判断噪声与运动风险。 */
    fun latestRawState(): CameraRawState = CameraRawState(
        iso = latestIso,
        exposureNs = latestExposureNs
    )

    /** 拖动 EV 滑条时直接下发；仅改曝光补偿，不触发整组手动参数重建。 */
    fun setExposureCompensationIndex(index: Int) {
        applyExposureCompensation(index)
    }

    private fun applyExposureCompensation(index: Int) {
        val cam = camera ?: return
        try {
            val state = cam.cameraInfo.exposureState
            if (!state.isExposureCompensationSupported) return
            val range = state.exposureCompensationRange
            val safe = if (effectiveSettings.exposureManual) {
                index.coerceIn(range.lower, range.upper)
            } else {
                (index + aiEvBiasSteps).coerceIn(range.lower, range.upper)
            }
            val future = cam.cameraControl.setExposureCompensationIndex(safe)
            future.addListener({ runCatching { future.get() } }, mainExecutor)
        } catch (e: Exception) {
            Log.w(TAG, "设置曝光补偿失败", e)
        }
    }

    /**
     * AI 原始管线辅助：根据场景统计与端侧质量分调整曝光补偿偏移，并设置 Camera2 的
     * NOISE_REDUCTION_MODE / EDGE_MODE。只改拍照前的相机出帧策略，不替代用户的
     * 手动 ISO/快门；普通模式仍由系统 AE 保证正确曝光。
     */
    @OptIn(ExperimentalCamera2Interop::class)
    fun applyAiCaptureAssist(evBiasSteps: Int, preferDenoise: Boolean, preferSharpness: Boolean) {
        val safeBias = evBiasSteps.coerceIn(-2, 2)
        val changed = safeBias != aiEvBiasSteps
        aiEvBiasSteps = safeBias
        if (!effectiveSettings.exposureManual && changed) {
            applyExposureCompensation(effectiveSettings.evIndex)
        }

        val cam = camera ?: return
        try {
            val control = camera2Control
                ?: Camera2CameraControl.from(cam.cameraControl).also { camera2Control = it }
            val builder = CaptureRequestOptions.Builder()
            builder.setCaptureRequestOption(
                CaptureRequest.NOISE_REDUCTION_MODE,
                if (preferDenoise) {
                    CameraMetadata.NOISE_REDUCTION_MODE_HIGH_QUALITY
                } else {
                    CameraMetadata.NOISE_REDUCTION_MODE_FAST
                }
            )
            builder.setCaptureRequestOption(
                CaptureRequest.EDGE_MODE,
                if (preferSharpness) {
                    CameraMetadata.EDGE_MODE_HIGH_QUALITY
                } else {
                    CameraMetadata.EDGE_MODE_FAST
                }
            )
            val future = control.setCaptureRequestOptions(builder.build())
            future.addListener({ runCatching { future.get() } }, mainExecutor)
        } catch (e: Exception) {
            // 部分设备不支持高质量 NR/EDGE，忽略即可，不影响拍照。
            Log.w(TAG, "AI 相机管线参数下发失败", e)
        }
    }

    /** 关闭 AI 相机辅助：撤销 EV 偏移与 Camera2 降噪/锐化覆盖，恢复系统默认。 */
    @OptIn(ExperimentalCamera2Interop::class)
    fun clearAiCaptureAssist() {
        val hadAdvice = aiEvBiasSteps != 0
        aiEvBiasSteps = 0
        if (hadAdvice && !effectiveSettings.exposureManual) {
            applyExposureCompensation(effectiveSettings.evIndex)
        }
        val control = camera2Control ?: return
        try {
            val future = control.clearCaptureRequestOptions()
            future.addListener({ runCatching { future.get() } }, mainExecutor)
        } catch (e: Exception) {
            Log.w(TAG, "清除 AI 相机管线参数失败", e)
        }
    }

    fun focusAt(
        x: Float,
        y: Float,
        viewWidth: Int,
        viewHeight: Int,
        autoCancelSeconds: Long = 3L
    ) {
        if (effectiveSettings.focusManual) {
            callback.onInfo(getString(R.string.focus_manual_hint))
            return
        }
        val cam = camera ?: return
        if (viewWidth <= 0 || viewHeight <= 0) return
        val display = displayForMetering() ?: return
        try {
            // TODO：GL 预览为居中裁剪填满视图，点击坐标与内容坐标存在小幅偏差；
            // DisplayOrientedMeteringPointFactory 按视图尺寸映射，拍向边缘时需真机微调。
            val factory = DisplayOrientedMeteringPointFactory(
                display,
                cam.cameraInfo,
                viewWidth.toFloat(),
                viewHeight.toFloat()
            )
            val point = factory.createPoint(
                x.coerceIn(0f, viewWidth.toFloat()),
                y.coerceIn(0f, viewHeight.toFloat())
            )
            val action = FocusMeteringAction.Builder(
                point,
                FocusMeteringAction.FLAG_AF or FocusMeteringAction.FLAG_AE
            ).setAutoCancelDuration(
                autoCancelSeconds.coerceAtLeast(1L),
                TimeUnit.SECONDS
            ).build()
            val future = cam.cameraControl.startFocusAndMetering(action)
            future.addListener({
                val success = try {
                    future.get().isFocusSuccessful
                } catch (e: Exception) {
                    false
                }
                callback.onFocusResult(success)
                if (!success) callback.onInfo(getString(R.string.focus_failed))
            }, mainExecutor)
        } catch (e: Exception) {
            Log.w(TAG, "点击对焦失败", e)
            callback.onInfo(getString(R.string.focus_failed))
        }
    }

    private fun displayForMetering(): Display? {
        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                context.display
            } else {
                @Suppress("DEPRECATION")
                (context as? Activity)?.windowManager?.defaultDisplay
            }
        } catch (e: Exception) {
            null
        }
    }

    fun setTorch(on: Boolean) {
        val cam = camera ?: return
        try {
            if (!cam.cameraInfo.hasFlashUnit()) {
                callback.onInfo(getString(R.string.flash_unavailable))
                return
            }
            flashTorchOn = on
            val future = cam.cameraControl.enableTorch(on)
            future.addListener({ runCatching { future.get() } }, mainExecutor)
        } catch (e: Exception) {
            Log.w(TAG, "切换常亮灯失败", e)
        }
    }

    fun hasFlash(): Boolean = camera?.cameraInfo?.hasFlashUnit() ?: false

    fun isTorchOn(): Boolean = flashTorchOn

    /** 当前镜头的变焦范围；相机未就绪时退化为 1x。 */
    fun zoomLimits(): Pair<Float, Float> {
        val state = camera?.cameraInfo?.zoomState?.value ?: return 1f to 1f
        return state.minZoomRatio.coerceAtLeast(1f) to state.maxZoomRatio
    }

    fun currentZoomRatio(): Float =
        camera?.cameraInfo?.zoomState?.value?.zoomRatio ?: 1f

    /** 设置变焦并返回实际生效值；越界自动夹在镜头支持范围内。 */
    fun setZoomRatio(ratio: Float): Float {
        val cam = camera ?: return ratio
        val state = cam.cameraInfo.zoomState.value ?: return ratio
        val clamped = ratio.coerceIn(state.minZoomRatio, state.maxZoomRatio)
        try {
            cam.cameraControl.setZoomRatio(clamped)
        } catch (e: Exception) {
            Log.w(TAG, "设置变焦失败", e)
        }
        return clamped
    }

    // ---------------------------------------------------------------------
    // 拍照
    // ---------------------------------------------------------------------

    fun takePhoto() {
        if (released) return
        if (isRecording) {
            callback.onPhotoFailed(getString(R.string.recording_busy))
            return
        }
        val capture = imageCapture
        if (capture == null) {
            callback.onPhotoFailed(getString(R.string.camera_preview_only))
            return
        }
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.P &&
            !hasPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE)
        ) {
            callback.onPhotoFailed(getString(R.string.storage_permission_needed))
            return
        }
        if (!captureInFlight.compareAndSet(false, true)) {
            callback.onInfo(getString(R.string.capture_in_progress))
            return
        }
        val photoBaseName = buildFileBase()
        val options = try {
            createPhotoOutputOptions(photoBaseName)
        } catch (e: Exception) {
            Log.w(TAG, "创建照片输出选项失败", e)
            null
        }
        if (options == null) {
            captureInFlight.set(false)
            callback.onPhotoFailed(getString(R.string.photo_storage_error))
            return
        }
        val snapshot = try {
            buildCaptureMetadata()
        } catch (e: Exception) {
            Log.w(TAG, "构建拍摄信息失败", e)
            captureInFlight.set(false)
            callback.onPhotoFailed(getString(R.string.photo_capture_failed, getString(R.string.photo_error_unknown)))
            return
        }
        // 在按下快门时固定 LUT 副本参数，避免后处理期间用户换 LUT 导致副本与拍摄信息不一致。
        val copyLut = bakeLut
        val copyStrength = bakeStrength
        val copyFlatten = flattenStrength
        val copyFlattenLut = flattenLut
        // AI 增强参数同样在快门时快照；开启 AI 副本时它已包含自动优化与场景 LUT，
        // 因此同一次拍摄不再重复生成 `_AUTO` / `_LUT`。
        val aiOptions = if (aiEnhanceEnabled) {
            AutoOptimizer.AiOptions(
                sceneHint = aiEnhanceScene,
                look = aiEnhanceLook,
                lutStrength = aiEnhanceStrength,
                presetId = aiEnhancePresetId
            )
        } else {
            null
        }
        val wantLutCopy = aiOptions == null &&
            saveLutCopy && copyLut != null && copyStrength > 0f
        // 自动优化参数在快门按下时快照，避免后处理期间用户改设置影响本次成片。
        val wantAutoOptimize = aiOptions == null && autoOptimizeEnabled
        val rollSnapshot = try {
            rollDegreesProvider?.invoke()?.takeIf { it.isFinite() }
        } catch (e: Exception) {
            null
        }
        // 拍照也记录陀螺仪 CSV（与录像共用 GyroRecorder；仅快门到落盘窗口）。
        val photoGyroFile = if (gyroRecordingEnabled && gyroRecorder.isSupported) {
            if (gyroRecorder.start(photoBaseName)) gyroRecorder.currentFile else null
        } else {
            null
        }
        try {
            capture.takePicture(
                options,
                cameraExecutor,
                object : ImageCapture.OnImageSavedCallback {
                    override fun onImageSaved(results: ImageCapture.OutputFileResults) {
                        captureInFlight.set(false)
                        val gyroFile = if (photoGyroFile != null) {
                            runCatching { gyroRecorder.stop() }.getOrNull()
                        } else {
                            null
                        }
                        val uri = results.savedUri
                        if (uri == null) {
                            gyroFile?.delete()
                            mainHandler.post {
                                callback.onPhotoFailed(getString(R.string.photo_error_unknown))
                            }
                            return
                        }
                        mainHandler.post { callback.onPhotoSaved(uri) }
                        postProcessPhoto(
                            uri, snapshot, photoBaseName,
                            wantLutCopy, copyLut, copyStrength, copyFlatten, copyFlattenLut,
                            wantAutoOptimize, rollSnapshot, gyroFile, aiOptions
                        )
                    }

                    override fun onError(exception: ImageCaptureException) {
                        captureInFlight.set(false)
                        if (photoGyroFile != null) {
                            runCatching { gyroRecorder.stop() }.getOrNull()?.delete()
                        }
                        val message = imageCaptureErrorMessage(exception)
                        mainHandler.post {
                            callback.onPhotoFailed(
                                getString(R.string.photo_capture_failed, message)
                            )
                        }
                    }
                }
            )
        } catch (e: Exception) {
            captureInFlight.set(false)
            if (photoGyroFile != null) {
                runCatching { gyroRecorder.stop() }.getOrNull()?.delete()
            }
            callback.onPhotoFailed(
                getString(R.string.photo_capture_failed, e.message ?: getString(R.string.photo_error_unknown))
            )
        }
    }

    @Suppress("DEPRECATION")
    private fun createPhotoOutputOptions(baseName: String): ImageCapture.OutputFileOptions? {
        val name = "$baseName.jpg"
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, name)
            put(MediaStore.MediaColumns.MIME_TYPE, "image/jpeg")
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            values.put(MediaStore.MediaColumns.RELATIVE_PATH, "Pictures/LumaCraft")
        } else {
            val directory = File(
                Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES),
                "LumaCraft"
            )
            if (!directory.exists() && !directory.mkdirs()) {
                Log.w(TAG, "无法创建照片目录：${directory.absolutePath}")
                return null
            }
            values.put(MediaStore.MediaColumns.DATA, File(directory, name).absolutePath)
        }
        return ImageCapture.OutputFileOptions.Builder(
            context.contentResolver,
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            values
        ).build()
    }

    private fun imageCaptureErrorMessage(exception: ImageCaptureException): String {
        return when (exception.imageCaptureError) {
            ImageCapture.ERROR_FILE_IO -> getString(R.string.photo_storage_error)
            ImageCapture.ERROR_CAMERA_CLOSED -> getString(R.string.photo_camera_closed)
            else -> exception.message ?: getString(R.string.photo_error_unknown)
        }
    }

    private fun postProcessPhoto(
        uri: Uri,
        snapshot: CaptureMetadata,
        baseName: String,
        wantLutCopy: Boolean,
        copyLut: Lut3D?,
        copyStrength: Float,
        copyFlatten: Float,
        copyFlattenLut: Lut3D?,
        wantAutoOptimize: Boolean,
        rollDegrees: Float?,
        gyroFile: File?,
        aiOptions: AutoOptimizer.AiOptions?
    ) {
        workScope.launch(Dispatchers.IO) {
            val exif = try {
                ExifUtils.readFromUri(context, uri)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "读取照片 EXIF 失败（自动优化将降级）", e)
                null
            }
            val metadata = try {
                val bounds = PhotoPostProcessor.readBounds(context, uri)
                val width = exif?.width ?: bounds?.width ?: 0
                val height = exif?.height ?: bounds?.height ?: 0
                val exifRotation = if (exif != null) {
                    ExifUtils.rotationDegrees(exif.orientation)
                } else {
                    0
                }
                val orientation = if (exifRotation in intArrayOf(90, 180, 270)) {
                    exifRotation
                } else {
                    snapshot.orientation
                }
                val latitude = exif?.latitude
                val longitude = exif?.longitude
                val gps = if (latitude != null && longitude != null) {
                    GpsLocation(latitude, longitude)
                } else {
                    snapshot.gps
                }
                // EXIF Flash 位域（bit0=已闪光）比快门前的“请求模式”更准确。
                val actualFlash = exif?.flash?.let { (it and 1) == 1 }
                snapshot.copy(
                    width = width,
                    height = height,
                    orientation = orientation,
                    gps = gps,
                    flash = actualFlash ?: snapshot.flash,
                    focusDistanceMeters = snapshot.focusDistanceMeters
                        ?: snapshot.focusDistance,
                    gyroCsv = gyroFile?.name
                )
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "读取照片尺寸/位置失败（不影响成片）", e)
                snapshot
            }

            try {
                val written = ExifMetaStore.write(context, uri, metadata)
                if (!written) {
                    ExifMetaStore.writePhotoSidecar(context, baseName, metadata)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "照片元数据后处理失败（不影响成片）", e)
            }

            // _AUTO 与 _LUT 副本相互独立；二者都不阻塞 onPhotoSaved，也不改原图。
            // 先启动 LUT，再启动 AUTO：AUTO 会等待同一次拍摄的 LUT 完成，
            // 避免两个 4096px 位图管线同时占用内存（用户仍可分别取消）。
            if (aiOptions != null) {
                runAiEnhance(uri, baseName, metadata, exif, rollDegrees, aiOptions)
            } else {
                if (wantLutCopy && copyLut != null) {
                    runLutBake(uri, baseName, copyLut, copyStrength, copyFlatten, copyFlattenLut)
                }
                if (wantAutoOptimize) {
                    runAutoOptimize(uri, baseName, metadata, exif, rollDegrees)
                }
            }
        }
    }

    private fun runLutBake(
        sourceUri: Uri,
        baseName: String,
        lut: Lut3D,
        strength: Float,
        flatten: Float,
        flattenLut: Lut3D?
    ) {
        if (bakeJob?.isActive == true) {
            mainHandler.post { callback.onInfo(getString(R.string.lut_bake_busy)) }
            return
        }
        mainHandler.post { callback.onLutBakeStarted() }
        // 与上一张仍在进行的 AUTO 副本串行，降低峰值内存；join 可被取消。
        val waitForAuto = autoOptimizeJob
        val job = workScope.launch(Dispatchers.IO) {
            try {
                waitForAuto?.join()
                val bitmap: Bitmap? = PhotoPostProcessor.bakeLutCopy(
                    context = context,
                    sourceUri = sourceUri,
                    lut = lut,
                    strength = strength,
                    flatten = flatten,
                    flattenLut = flattenLut
                ) { progress ->
                    mainHandler.post { callback.onLutBakeProgress(progress) }
                }
                if (bitmap == null) {
                    mainHandler.post {
                        callback.onLutBakeFailed(
                            getString(R.string.lut_bake_failed, getString(R.string.photo_error_unknown))
                        )
                    }
                    return@launch
                }
                try {
                    val saved = mediaRepository.saveBitmap(
                        bitmap,
                        "${baseName}_LUT",
                        MediaStoreRepository.DEFAULT_SAVE_RELATIVE_PATH,
                        "image/jpeg",
                        95
                    )
                    if (saved != null) {
                        mainHandler.post {
                            callback.onLutBakeProgress(1f)
                            callback.onLutBakeSaved(saved)
                        }
                    } else {
                        mainHandler.post {
                            callback.onLutBakeFailed(
                                getString(R.string.lut_bake_failed, getString(R.string.photo_storage_error))
                            )
                        }
                    }
                } finally {
                    if (!bitmap.isRecycled) bitmap.recycle()
                }
            } catch (e: CancellationException) {
                mainHandler.post { callback.onLutBakeCancelled() }
                throw e
            } catch (e: Throwable) {
                Log.w(TAG, "生成 LUT 副本失败", e)
                mainHandler.post {
                    callback.onLutBakeFailed(
                        getString(
                            R.string.lut_bake_failed,
                            e.message ?: e.javaClass.simpleName
                        )
                    )
                }
            }
        }
        bakeJob = job
        job.invokeOnCompletion {
            if (bakeJob === job) bakeJob = null
        }
    }

    fun cancelLutBake() {
        val job = bakeJob ?: return
        bakeJob = null
        job.cancel()
    }

    /**
     * 生成 `_AUTO` 本地优化副本。单个自动优化任务门控：上一张仍在处理时只保存原图并提示。
     * 任何失败都不会影响原图/EXIF；回调仅做非阻塞状态展示。
     */
    private fun runAutoOptimize(
        sourceUri: Uri,
        baseName: String,
        metadata: CaptureMetadata,
        exif: ExifMetadata?,
        rollDegrees: Float?
    ) {
        if (autoOptimizeJob?.isActive == true) {
            mainHandler.post { callback.onInfo(getString(R.string.auto_optimize_busy)) }
            return
        }
        // 与仍在进行的 LUT 副本串行，避免两条全尺寸管线同时占用内存；join 可被取消。
        val waitForBake = bakeJob
        val job = workScope.launch(Dispatchers.IO) {
            try {
                waitForBake?.join()
                // 等前序 LUT 副本结束后再显示进度卡，避免两张进度卡叠在同一位置。
                mainHandler.post { callback.onAutoOptimizeStarted() }
                val result = AutoOptimizer.optimize(
                    context = context,
                    sourceUri = sourceUri,
                    metadata = metadata,
                    exif = exif,
                    rollDegrees = rollDegrees,
                    maxDimension = AutoOptimizer.MAX_DIMENSION
                ) { progress ->
                    mainHandler.post { callback.onAutoOptimizeProgress(progress) }
                }
                if (result == null) {
                    mainHandler.post {
                        callback.onAutoOptimizeFailed(
                            getString(
                                R.string.auto_optimize_failed,
                                getString(R.string.photo_error_unknown)
                            )
                        )
                    }
                    return@launch
                }
                val bitmap = result.bitmap
                try {
                    val saved = mediaRepository.saveBitmap(
                        bitmap,
                        "$baseName${AutoOptimizer.OUTPUT_SUFFIX}",
                        MediaStoreRepository.DEFAULT_SAVE_RELATIVE_PATH,
                        "image/jpeg",
                        AutoOptimizer.JPEG_QUALITY
                    )
                    if (saved != null) {
                        // 只在副本上写入优化快照；原图 UserComment/EXIF 保持拍摄时内容。
                        val copyMetadata = metadata.copy(
                            width = bitmap.width,
                            height = bitmap.height,
                            orientation = 0,
                            focusDistanceMeters = metadata.focusDistanceMeters
                                ?: metadata.focusDistance,
                            autoOptimizeApplied = true,
                            autoOptimizeProfile = result.profileJson
                        )
                        if (!ExifMetaStore.write(context, saved, copyMetadata)) {
                            ExifMetaStore.writePhotoSidecar(
                                context,
                                "$baseName${AutoOptimizer.OUTPUT_SUFFIX}",
                                copyMetadata
                            )
                        }
                        mainHandler.post {
                            callback.onAutoOptimizeProgress(1f)
                            callback.onAutoOptimizeSaved(saved)
                        }
                    } else {
                        mainHandler.post {
                            callback.onAutoOptimizeFailed(
                                getString(
                                    R.string.auto_optimize_failed,
                                    getString(R.string.photo_storage_error)
                                )
                            )
                        }
                    }
                } finally {
                    if (!bitmap.isRecycled) bitmap.recycle()
                }
            } catch (e: CancellationException) {
                mainHandler.post { callback.onAutoOptimizeCancelled() }
                throw e
            } catch (e: Throwable) {
                Log.w(TAG, "生成自动优化副本失败", e)
                mainHandler.post {
                    callback.onAutoOptimizeFailed(
                        getString(
                            R.string.auto_optimize_failed,
                            e.message ?: e.javaClass.simpleName
                        )
                    )
                }
            }
        }
        autoOptimizeJob = job
        job.invokeOnCompletion {
            if (autoOptimizeJob === job) autoOptimizeJob = null
        }
    }

    fun cancelAutoOptimize() {
        val job = autoOptimizeJob ?: return
        autoOptimizeJob = null
        job.cancel()
    }

    /**
     * 生成 `_AI` 增强副本：场景化降噪/高光保护/白平衡/锐化/清晰度/输出曲线，
     * 最后叠加场景 LUT（若可用）。原图与 EXIF 不被修改；失败只影响副本。
     */
    private fun runAiEnhance(
        sourceUri: Uri,
        baseName: String,
        metadata: CaptureMetadata,
        exif: ExifMetadata?,
        rollDegrees: Float?,
        aiOptions: AutoOptimizer.AiOptions
    ) {
        if (aiEnhanceJob?.isActive == true) {
            mainHandler.post { callback.onInfo(getString(R.string.ai_enhance_busy)) }
            return
        }
        mainHandler.post { callback.onAiEnhanceStarted() }
        val job = workScope.launch(Dispatchers.IO) {
            try {
                val result = AutoOptimizer.optimize(
                    context = context,
                    sourceUri = sourceUri,
                    metadata = metadata,
                    exif = exif,
                    rollDegrees = rollDegrees,
                    maxDimension = AutoOptimizer.MAX_DIMENSION,
                    ai = aiOptions
                ) { progress ->
                    mainHandler.post { callback.onAiEnhanceProgress(progress) }
                }
                if (result == null) {
                    mainHandler.post {
                        callback.onAiEnhanceFailed(
                            getString(
                                R.string.ai_enhance_failed,
                                getString(R.string.photo_error_unknown)
                            )
                        )
                    }
                    return@launch
                }
                val bitmap = result.bitmap
                try {
                    val saved = mediaRepository.saveBitmap(
                        bitmap,
                        "$baseName${AutoOptimizer.AI_OUTPUT_SUFFIX}",
                        MediaStoreRepository.DEFAULT_SAVE_RELATIVE_PATH,
                        "image/jpeg",
                        AutoOptimizer.JPEG_QUALITY
                    )
                    if (saved == null) {
                        mainHandler.post {
                            callback.onAiEnhanceFailed(
                                getString(
                                    R.string.ai_enhance_failed,
                                    getString(R.string.photo_storage_error)
                                )
                            )
                        }
                        return@launch
                    }
                    // 只在副本上写入 AI 快照；原图元数据保持拍摄时内容。
                    val copyMetadata = metadata.copy(
                        width = bitmap.width,
                        height = bitmap.height,
                        orientation = 0,
                        focusDistanceMeters = metadata.focusDistanceMeters
                            ?: metadata.focusDistance,
                        aiEnhanceApplied = true,
                        aiEnhanceProfile = result.profileJson
                    )
                    if (!ExifMetaStore.write(context, saved, copyMetadata)) {
                        ExifMetaStore.writePhotoSidecar(
                            context,
                            "$baseName${AutoOptimizer.AI_OUTPUT_SUFFIX}",
                            copyMetadata
                        )
                    }
                    mainHandler.post {
                        callback.onAiEnhanceProgress(1f)
                        callback.onAiEnhanceSaved(saved)
                    }
                } finally {
                    if (!bitmap.isRecycled) bitmap.recycle()
                }
            } catch (e: CancellationException) {
                mainHandler.post { callback.onAiEnhanceCancelled() }
                throw e
            } catch (e: Throwable) {
                Log.w(TAG, "生成 AI 增强副本失败", e)
                mainHandler.post {
                    callback.onAiEnhanceFailed(
                        getString(
                            R.string.ai_enhance_failed,
                            e.message ?: e.javaClass.simpleName
                        )
                    )
                }
            }
        }
        aiEnhanceJob = job
        job.invokeOnCompletion {
            if (aiEnhanceJob === job) aiEnhanceJob = null
        }
    }

    fun cancelAiEnhance() {
        val job = aiEnhanceJob ?: return
        aiEnhanceJob = null
        job.cancel()
    }

    // ---------------------------------------------------------------------
    // 录像
    // ---------------------------------------------------------------------

    val isRecording: Boolean
        get() = recording != null

    fun startRecording() {
        if (released || mode != CaptureMode.VIDEO) return
        if (recording != null) {
            callback.onInfo(getString(R.string.recording_busy))
            return
        }
        val capture = videoCapture
        if (capture == null) {
            callback.onRecordingFailed(getString(R.string.camera_preview_only))
            return
        }
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.P &&
            !hasPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE)
        ) {
            callback.onRecordingFailed(getString(R.string.storage_permission_needed))
            return
        }
        recordingBaseName = buildFileBase()
        val options = try {
            createVideoOutputOptions()
        } catch (e: Exception) {
            Log.w(TAG, "创建录像输出选项失败", e)
            null
        }
        if (options == null) {
            callback.onRecordingFailed(getString(R.string.photo_storage_error))
            return
        }
        val recorder = capture.output
        val pending = try {
            recorder.prepareRecording(context, options)
        } catch (e: Exception) {
            callback.onRecordingFailed(
                getString(R.string.recording_failed, e.message ?: getString(R.string.video_error_unknown))
            )
            return
        }
        val prepared = if (hasPermission(Manifest.permission.RECORD_AUDIO)) {
            pending.withAudioEnabled()
        } else {
            callback.onInfo(getString(R.string.recording_no_audio))
            pending
        }
        recordingSnapshot = try {
            buildCaptureMetadata()
        } catch (e: Exception) {
            Log.w(TAG, "构建录像拍摄信息失败", e)
            null
        }
        recordingStarted = false
        val consumer = Consumer<VideoRecordEvent> { event -> handleVideoEvent(event) }
        try {
            recording = prepared.start(cameraExecutor, consumer)
        } catch (e: Exception) {
            recording = null
            callback.onRecordingFailed(
                getString(R.string.recording_failed, e.message ?: getString(R.string.video_error_unknown))
            )
        }
    }

    fun stopRecording() {
        val active = recording ?: return
        try {
            active.stop()
        } catch (e: Exception) {
            Log.w(TAG, "停止录像失败", e)
            mainHandler.post {
                callback.onRecordingFailed(
                    getString(R.string.recording_failed, e.message ?: getString(R.string.video_error_unknown))
                )
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun createVideoOutputOptions(): MediaStoreOutputOptions? {
        val name = "${recordingBaseName ?: buildFileBase()}.mp4"
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, name)
            put(MediaStore.MediaColumns.MIME_TYPE, "video/mp4")
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            values.put(MediaStore.MediaColumns.RELATIVE_PATH, "Movies/LumaCraft")
        } else {
            val directory = File(
                Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_MOVIES),
                "LumaCraft"
            )
            if (!directory.exists() && !directory.mkdirs()) {
                Log.w(TAG, "无法创建录像目录：${directory.absolutePath}")
                return null
            }
            values.put(MediaStore.MediaColumns.DATA, File(directory, name).absolutePath)
        }
        return MediaStoreOutputOptions.Builder(
            context.contentResolver,
            MediaStore.Video.Media.EXTERNAL_CONTENT_URI
        ).setContentValues(values).build()
    }

    private fun handleVideoEvent(event: VideoRecordEvent) {
        when (event) {
            is VideoRecordEvent.Start -> {
                recordingStarted = true
                // 与 SensorEvent.timestamp 同一时钟；SLAM 导出用它把 IMU 对齐到视频起点。
                recordingStartElapsedNs = SystemClock.elapsedRealtimeNanos()
                recordingStartWallMs = System.currentTimeMillis()
                if (gyroRecordingEnabled && gyroRecorder.isSupported) {
                    val base = recordingBaseName ?: buildFileBase()
                    val success = gyroRecorder.start(base)
                    recordingGyroFile = if (success) gyroRecorder.currentFile else null
                    if (!success) {
                        mainHandler.post {
                            callback.onInfo(getString(R.string.settings_no_gyroscope))
                        }
                    }
                }
                mainHandler.post { callback.onRecordingStarted() }
            }
            is VideoRecordEvent.Finalize -> finalizeVideo(event)
            else -> Unit
        }
    }

    private fun finalizeVideo(event: VideoRecordEvent.Finalize) {
        // 无论开关当前状态如何都尝试停止，防止录像中途切换开关导致传感器/文件句柄泄漏。
        val gyroFile = gyroRecorder.stop()
        recordingGyroFile = gyroFile
        val snapshot = recordingSnapshot
        val baseName = recordingBaseName ?: buildFileBase()
        val outputUri = runCatching { event.outputResults.outputUri }.getOrNull()
        val durationNs = runCatching {
            event.recordingStats.recordedDurationNanos
        }.getOrDefault(0L)
        // Start 事件缺失时用“当前时刻 - 时长”兜底，仍尽量给出可对齐的时间基准。
        val startElapsedNs = recordingStartElapsedNs.takeIf { it > 0L }
            ?: (SystemClock.elapsedRealtimeNanos() - durationNs).takeIf { durationNs > 0L }
        val startWallMs = recordingStartWallMs.takeIf { it > 0L }
            ?: (System.currentTimeMillis() - durationNs / 1_000_000L)
                .takeIf { durationNs > 0L }
        try {
            recording?.close()
        } catch (e: Exception) {
            // 忽略重复关闭。
        }
        recording = null
        recordingStarted = false
        recordingSnapshot = null
        recordingBaseName = null
        recordingStartElapsedNs = 0L
        recordingStartWallMs = 0L

        if (!event.hasError() && outputUri != null) {
            writeVideoSidecar(
                outputUri,
                snapshot,
                gyroFile,
                baseName,
                startElapsedNs,
                startWallMs,
                durationNs
            )
            mainHandler.post { callback.onRecordingStopped(outputUri) }
        } else {
            val message = videoErrorMessage(event)
            mainHandler.post { callback.onRecordingFailed(message) }
        }
    }

    private fun videoErrorMessage(event: VideoRecordEvent.Finalize): String {
        val raw = when (event.error) {
            VideoRecordEvent.Finalize.ERROR_INSUFFICIENT_STORAGE ->
                getString(R.string.photo_storage_error)
            VideoRecordEvent.Finalize.ERROR_SOURCE_INACTIVE ->
                getString(R.string.photo_camera_closed)
            VideoRecordEvent.Finalize.ERROR_ENCODING_FAILED ->
                getString(R.string.video_error_encoding)
            VideoRecordEvent.Finalize.ERROR_NO_VALID_DATA ->
                getString(R.string.video_error_no_data)
            else -> event.cause?.message ?: getString(R.string.video_error_unknown)
        }
        return getString(R.string.recording_failed, raw)
    }

    private fun writeVideoSidecar(
        uri: Uri,
        snapshot: CaptureMetadata?,
        gyroFile: File?,
        baseName: String,
        startElapsedNs: Long?,
        startWallMs: Long?,
        durationNs: Long
    ) {
        if (snapshot == null) return
        workScope.launch(Dispatchers.IO) {
            try {
                val bounds = PhotoPostProcessor.readVideoBounds(context, uri)
                val metadata = snapshot.copy(
                    width = bounds?.width ?: 0,
                    height = bounds?.height ?: 0,
                    gyroCsv = gyroFile?.name,
                    videoStartElapsedNs = startElapsedNs,
                    videoStartWallMs = startWallMs,
                    videoDurationNs = durationNs.takeIf { it > 0L }
                )
                // 视频无法写入 EXIF UserComment（ExifInterface 不支持 MP4），
                // 因此写入应用外部目录的 .meta.json 旁车；相册/Windows 需按目录读取。
                ExifMetaStore.writeVideoSidecar(context, baseName, metadata)
            } catch (e: Exception) {
                Log.w(TAG, "写入视频元数据旁车失败", e)
            }
        }
    }

    // ---------------------------------------------------------------------
    // 元数据
    // ---------------------------------------------------------------------

    /**
     * 通过 CameraX `Camera2CameraInfo` 读取内参/镜头特性。
     * 每个字段独立容错：个别 OEM 缺字段或抛异常只让该字段为空，不阻断绑定/拍照。
     */
    private fun readLensIntrinsics(camera: Camera): LensIntrinsics {
        return try {
            val info = Camera2CameraInfo.from(camera.cameraInfo)
            val calibration = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.LENS_INTRINSIC_CALIBRATION)
            }.getOrNull()
            val distortion = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                runCatching {
                    info.getCameraCharacteristic(CameraCharacteristics.LENS_DISTORTION)
                }.getOrNull()
            } else {
                null
            }
            val physicalSize = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.SENSOR_INFO_PHYSICAL_SIZE)
            }.getOrNull()
            val pixelArray = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.SENSOR_INFO_PIXEL_ARRAY_SIZE)
            }.getOrNull()
            val activeArray = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE)
            }.getOrNull()
            val preCorrectionArray = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                runCatching {
                    info.getCameraCharacteristic(
                        CameraCharacteristics.SENSOR_INFO_PRE_CORRECTION_ACTIVE_ARRAY_SIZE
                    )
                }.getOrNull()
            } else {
                null
            }
            val apertures = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.LENS_INFO_AVAILABLE_APERTURES)
            }.getOrNull()
            val focalLengths = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS)
            }.getOrNull()
            val minFocus = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE)
            }.getOrNull()
            val isoRange = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE)
            }.getOrNull()
            val exposureRange = runCatching {
                info.getCameraCharacteristic(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE)
            }.getOrNull()

            // Camera2 LENS_DISTORTION（API 28+）为 5 项 [k1, k2, k3, p1, p2]；
            // 少数 OEM 可能返回旧 radialDistortion 风格 6 项 [κ0, k1..k3, p1, p2]，
            // 此时校验常数项 κ0≈1 后去掉；无法判断时不猜测。
            val distortionValues = distortion?.let { raw ->
                val values = raw.toList()
                when {
                    values.size >= 6 && values.take(6).all { it.isFinite() } -> {
                        val kappa0 = values[0]
                        if (abs(kappa0 - 1f) <= 0.25f) {
                            values.subList(1, 6).toList()
                        } else {
                            null
                        }
                    }
                    values.size >= 5 && values.take(5).all { it.isFinite() } ->
                        values.take(5)
                    else -> null
                }
            }
            // 处理后 JPEG 的参考坐标系是 PRE_CORRECTION_ACTIVE_ARRAY（内参定义域）；
            // ACTIVE_ARRAY 与之不同说明 HAL 已做几何校正，本地不再重复校正。
            val intrinsicReference = preCorrectionArray ?: activeArray
            val alreadyCorrected = preCorrectionArray != null && activeArray != null &&
                (activeArray.left != preCorrectionArray.left ||
                    activeArray.top != preCorrectionArray.top ||
                    activeArray.width() != preCorrectionArray.width() ||
                    activeArray.height() != preCorrectionArray.height())

            LensIntrinsics(
                focalLengthPxX = calibration?.getOrNull(0)?.takeIf { it.isFinite() && it > 1f },
                focalLengthPxY = calibration?.getOrNull(1)?.takeIf { it.isFinite() && it > 1f },
                principalPointX = calibration?.getOrNull(2)?.takeIf { it.isFinite() },
                principalPointY = calibration?.getOrNull(3)?.takeIf { it.isFinite() },
                skew = calibration?.getOrNull(4)?.takeIf { it.isFinite() },
                distortion = distortionValues,
                sensorWidthMm = physicalSize?.width?.takeIf { it.isFinite() && it > 0f },
                sensorHeightMm = physicalSize?.height?.takeIf { it.isFinite() && it > 0f },
                pixelArrayWidth = pixelArray?.width?.takeIf { it > 0 },
                pixelArrayHeight = pixelArray?.height?.takeIf { it > 0 },
                intrinsicReferenceWidth = intrinsicReference?.width()?.takeIf { it > 0 },
                intrinsicReferenceHeight = intrinsicReference?.height()?.takeIf { it > 0 },
                distortionAlreadyCorrected = alreadyCorrected,
                apertures = apertures?.asSequence()
                    ?.filter { it.isFinite() && it > 0f }?.toList() ?: emptyList(),
                focalLengthsMm = focalLengths?.asSequence()
                    ?.filter { it.isFinite() && it > 0f }?.toList() ?: emptyList(),
                minFocusDistanceDiopters = minFocus?.takeIf { it.isFinite() && it > 0f },
                isoRange = isoRange?.let { range ->
                    if (range.lower >= 0 && range.upper > range.lower) {
                        IntRange(range.lower, range.upper)
                    } else {
                        null
                    }
                },
                exposureTimeRangeNs = exposureRange?.let { range ->
                    if (range.lower >= 0L && range.upper > range.lower) {
                        LongRange(range.lower, range.upper)
                    } else {
                        null
                    }
                }
            )
        } catch (e: Exception) {
            Log.w(TAG, "读取相机内参失败（自动优化将降级）", e)
            LensIntrinsics()
        }
    }

    private fun buildCaptureMetadata(): CaptureMetadata {
        val caps = capabilities
        val intrinsics = lensIntrinsics
        val rawIso = if (effectiveSettings.exposureManual) effectiveSettings.iso else latestIso
        val iso = rawIso?.let { value ->
            intrinsics?.isoRange?.let { range -> value.coerceIn(range.first, range.last) } ?: value
        }
        val rawShutter = if (effectiveSettings.exposureManual) {
            effectiveSettings.shutterNs
        } else {
            latestExposureNs
        }
        val shutter = rawShutter?.let { value ->
            intrinsics?.exposureTimeRangeNs?.let { range ->
                value.coerceIn(range.first, range.last)
            } ?: value
        }
        val maxFocusDiopters = intrinsics?.minFocusDistanceDiopters
            ?: caps?.minimumFocusDistanceDiopters ?: 0f
        val focusDiopters = if (effectiveSettings.focusManual) {
            maxFocusDiopters * effectiveSettings.focusPosition
        } else {
            latestFocusDiopters
        }
        val focusMeters = focusDiopters?.takeIf { it.isFinite() && it > 0.001f }
            ?.let { 1f / it }
        val zoom = try {
            camera?.cameraInfo?.zoomState?.value?.zoomRatio
        } catch (e: Exception) {
            null
        }
        val evStep = currentReport?.evStep ?: 0f
        val ev = if (evStep > 0f && !effectiveSettings.exposureManual) {
            effectiveSettings.evIndex * evStep
        } else {
            null
        }
        val aperture = extras.apertures.firstOrNull()
            ?: intrinsics?.apertures?.firstOrNull()
        val focalLengthMm = extras.focalLengthsMm.firstOrNull()
            ?: intrinsics?.focalLengthsMm?.firstOrNull()
        val focalLength35mm = estimateFocalLength35mm(
            focalLengthMm = focalLengthMm,
            sensorWidthMm = intrinsics?.sensorWidthMm,
            sensorHeightMm = intrinsics?.sensorHeightMm,
            zoomRatio = zoom
        )
        return CaptureMetadata(
            capturedAt = System.currentTimeMillis(),
            device = "${Build.MANUFACTURER} ${Build.MODEL}".trim(),
            lens = if (lensFacing == CameraSelector.LENS_FACING_FRONT) "front" else "back",
            iso = iso?.takeIf { it > 0 },
            shutterNs = shutter?.takeIf { it > 0 },
            aperture = aperture,
            focalLengthMm = focalLengthMm,
            zoomRatio = zoom,
            whiteBalanceKelvin = if (effectiveSettings.wbManual) {
                effectiveSettings.wbKelvin
            } else {
                // TODO：自动白平衡下未从 CaptureResult 反推色温（不同厂商增益语义不一致）。
                null
            },
            exposureCompensation = ev,
            // 快门时已知的是请求模式；拍后由 EXIF Flash 位域回填实际是否闪光。
            flash = flashMode == ImageCapture.FLASH_MODE_ON,
            focusDistance = focusMeters,
            focusDistanceMeters = focusMeters,
            focalLength35mm = focalLength35mm,
            sensorWidthMm = intrinsics?.sensorWidthMm,
            sensorHeightMm = intrinsics?.sensorHeightMm,
            sensorPixelArrayWidth = intrinsics?.pixelArrayWidth,
            sensorPixelArrayHeight = intrinsics?.pixelArrayHeight,
            intrinsicReferenceWidth = intrinsics?.intrinsicReferenceWidth,
            intrinsicReferenceHeight = intrinsics?.intrinsicReferenceHeight,
            // 捕获结果明确报告非 OFF，或 ACTIVE/PRE_CORRECTION 阵列不一致时，
            // 认为 HAL 已做几何校正，AutoOptimizer 不再重复套用系数。
            distortionAlreadyCorrected = when (val mode = latestDistortionCorrectionMode) {
                null -> intrinsics?.distortionAlreadyCorrected
                else -> mode != 0 || intrinsics?.distortionAlreadyCorrected == true
            },
            principalPointX = intrinsics?.principalPointX,
            principalPointY = intrinsics?.principalPointY,
            focalLengthPxX = intrinsics?.focalLengthPxX,
            focalLengthPxY = intrinsics?.focalLengthPxY,
            skew = intrinsics?.skew,
            distortion = intrinsics?.distortion,
            minFocusDistanceDiopters = maxFocusDiopters.takeIf { it > 0f },
            wbGainR = latestWbGainR,
            wbGainB = latestWbGainB,
            sceneMode = latestSceneMode,
            orientation = rotationToDegrees(targetRotation),
            lut = currentLutId,
            flatProfile = flattenStrength > 0.01f,
            app = CaptureMetadata.APP_NAME
        )
    }

    /** 35mm 等效焦距 = 物理焦距 × 变焦 / 传感器对角线 × 43.27。 */
    private fun estimateFocalLength35mm(
        focalLengthMm: Float?,
        sensorWidthMm: Float?,
        sensorHeightMm: Float?,
        zoomRatio: Float?
    ): Float? {
        if (focalLengthMm == null || sensorWidthMm == null || sensorHeightMm == null) return null
        if (!focalLengthMm.isFinite() || focalLengthMm <= 0f) return null
        if (!sensorWidthMm.isFinite() || !sensorHeightMm.isFinite()) return null
        if (sensorWidthMm <= 0f || sensorHeightMm <= 0f) return null
        val diagonal = sqrt(sensorWidthMm * sensorWidthMm + sensorHeightMm * sensorHeightMm)
        if (!diagonal.isFinite() || diagonal <= 0f) return null
        val zoom = zoomRatio?.takeIf { it.isFinite() && it > 0f } ?: 1f
        val equivalent = focalLengthMm * zoom / diagonal * 43.27f
        return equivalent.takeIf { it.isFinite() && it in 1f..100_000f }
    }

    // ---------------------------------------------------------------------
    // 掉帧监测
    // ---------------------------------------------------------------------

    /** 下一档更低的预览长边；已到最低档返回 null，避免无效重建。 */
    private fun nextLowerPreviewLongSide(current: Int): Int? = when {
        current > LOW_PREVIEW_LONG_SIDE -> LOW_PREVIEW_LONG_SIDE
        current > MIN_PREVIEW_LONG_SIDE -> MIN_PREVIEW_LONG_SIDE
        else -> null
    }

    private fun startFrameMonitor() {
        stopFrameMonitor()
        val stats = frameStatsProvider ?: return
        lastFrameCount = stats()
        monitorStartedAtMs = SystemClock.elapsedRealtime()
        lowFpsStreak = 0
        mainHandler.postDelayed(frameMonitorRunnable, FRAME_MONITOR_INTERVAL_MS)
    }

    private fun stopFrameMonitor() {
        mainHandler.removeCallbacks(frameMonitorRunnable)
    }

    // ---------------------------------------------------------------------
    // 工具
    // ---------------------------------------------------------------------

    private fun onlyEvChanged(old: ManualSettings, new: ManualSettings): Boolean {
        return old.exposureManual == new.exposureManual &&
            old.iso == new.iso &&
            old.shutterNs == new.shutterNs &&
            old.wbManual == new.wbManual &&
            old.wbKelvin == new.wbKelvin &&
            old.focusManual == new.focusManual &&
            old.focusPosition == new.focusPosition &&
            old.antiBandingMode == new.antiBandingMode &&
            old.videoStabilizationMode == new.videoStabilizationMode &&
            old.evIndex != new.evIndex
    }

    private fun hasManualRequest(settings: ManualSettings): Boolean =
        settings.exposureManual || settings.wbManual || settings.focusManual

    private fun findCameraId(facing: Int): String? {
        val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
            ?: return null
        val target = if (facing == CameraSelector.LENS_FACING_FRONT) {
            CameraCharacteristics.LENS_FACING_FRONT
        } else {
            CameraCharacteristics.LENS_FACING_BACK
        }
        return try {
            manager.cameraIdList.firstOrNull { id ->
                try {
                    manager.getCameraCharacteristics(id)
                        .get(CameraCharacteristics.LENS_FACING) == target
                } catch (e: Exception) {
                    false
                }
            }
        } catch (e: Exception) {
            null
        }
    }

    private fun hasPermission(permission: String): Boolean {
        return ContextCompat.checkSelfPermission(context, permission) ==
            PackageManager.PERMISSION_GRANTED
    }

    private fun buildFileBase(): String {
        val format = SimpleDateFormat("yyyyMMdd_HHmmss_SSS", Locale.US)
        return "LumaCamera_${format.format(Date())}"
    }

    private fun rotationToDegrees(rotation: Int): Int = when (rotation) {
        Surface.ROTATION_90 -> 90
        Surface.ROTATION_180 -> 180
        Surface.ROTATION_270 -> 270
        else -> 0
    }

    private fun getString(resId: Int, vararg args: Any): String {
        return if (args.isEmpty()) context.getString(resId) else context.getString(resId, *args)
    }

    private fun cameraError(titleRes: Int, messageRes: Int, cause: Throwable?): CameraErrorInfo {
        return CameraErrorInfo(
            title = getString(titleRes),
            message = getString(messageRes),
            cause = cause
        )
    }

    private fun permissionError(): CameraErrorInfo = CameraErrorInfo(
        title = getString(R.string.error_permission_title),
        message = getString(R.string.error_permission_message),
        permissionRelated = true
    )

    private fun noCameraError(): CameraErrorInfo = CameraErrorInfo(
        title = getString(R.string.error_no_camera_title),
        message = getString(R.string.error_no_camera_message)
    )

    private fun bindError(cause: Throwable?): CameraErrorInfo = CameraErrorInfo(
        title = getString(R.string.error_bind_title),
        message = getString(R.string.error_bind_message),
        cause = cause
    )

    private fun reportError(error: CameraErrorInfo) {
        mainHandler.post {
            if (!released) callback.onCameraError(error)
        }
    }

    companion object {
        private const val TAG = "CameraEngine"
        private const val FRAME_MONITOR_INTERVAL_MS = 1000L
        private const val FRAME_MONITOR_GRACE_MS = 3000L
        private const val LOW_FPS_THRESHOLD = 18L
        private const val LOW_PREVIEW_LONG_SIDE = 1280
        private const val MIN_PREVIEW_LONG_SIDE = 960
        private const val ERROR_DEDUP_MS = 5000L
    }
}
