package com.lumacraft.camera

import android.Manifest
import android.content.ComponentCallbacks2
import android.content.Intent
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.hardware.Sensor
import android.hardware.SensorManager
import android.graphics.Bitmap
import android.hardware.camera2.CameraMetadata
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.text.TextUtils
import android.util.Log
import android.util.Size
import android.util.TypedValue
import android.view.GestureDetector
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.HorizontalScrollView
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.PopupMenu
import android.widget.TextView
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageCapture
import androidx.camera.core.Preview
import androidx.camera.view.PreviewView
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.isVisible
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import com.google.android.material.chip.Chip
import com.google.android.material.chip.ChipGroup
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.progressindicator.LinearProgressIndicator
import com.google.android.material.slider.Slider
import com.google.android.material.snackbar.Snackbar
import com.google.android.material.switchmaterial.SwitchMaterial
import com.lumacraft.camera.ai.AiLutChoice
import com.lumacraft.camera.ai.SceneAnalyzer
import com.lumacraft.camera.ai.SceneLutMapper
import com.lumacraft.camera.ai.SceneType
import com.lumacraft.camera.capture.ExifMetaStore
import com.lumacraft.camera.capture.PhotoPostProcessor
import com.lumacraft.camera.gl.GlLutPreviewView
import com.lumacraft.camera.lut.CameraLutCatalog
import com.lumacraft.camera.lut.CameraLutPreset
import com.lumacraft.camera.lut.LogFlattenCatalog
import com.lumacraft.camera.lut.LutCategory
import com.lumacraft.camera.ui.CameraOverlayView
import com.lumacraft.camera.ui.HistogramView
import com.lumacraft.camera.ui.LutStripAdapter
import com.lumacraft.camera.ui.ShutterButton
import com.lumacraft.shared.camera.DeviceCapabilities
import com.lumacraft.shared.camera.PreviewSize
import com.lumacraft.shared.color.LogProfile
import com.lumacraft.shared.interop.InteropContract
import com.lumacraft.shared.lut.Lut3D
import com.lumacraft.shared.media.MediaPermissions
import com.lumacraft.shared.media.MediaStoreRepository
import com.lumacraft.shared.metadata.CaptureMetadata as SharedCaptureMetadata
import com.lumacraft.shared.smart.AutoGradeEngine
import com.lumacraft.shared.smart.AutoGradeResult
import com.lumacraft.shared.smart.StyleSuggestion
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import kotlin.coroutines.coroutineContext
import java.util.Locale
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.roundToInt

/**
 * LumaCamera 主界面。相机绑定与拍摄在 CameraEngine，本类只负责视图、权限、
 * 偏好持久化、LUT 选择与用户反馈；所有引擎回调都在主线程，并做销毁后保护。
 */
class CameraActivity : AppCompatActivity(), CameraEngine.Callback, GlLutPreviewView.Listener {

    private lateinit var root: FrameLayout
    private lateinit var previewFallback: PreviewView
    private lateinit var glPreview: GlLutPreviewView
    private lateinit var overlay: CameraOverlayView
    private lateinit var topBar: LinearLayout
    private lateinit var bottomPanel: LinearLayout
    private lateinit var histogram: HistogramView
    private lateinit var countdown: TextView
    private lateinit var recordingTimer: TextView
    private lateinit var badgeCapability: TextView

    private lateinit var btnFlash: ImageButton
    private lateinit var btnTimer: ImageButton
    private lateinit var photoResolutionPill: TextView
    private lateinit var btnSettings: ImageButton
    private lateinit var btnSwitchCamera: ImageButton
    private lateinit var btnPro: ImageButton
    private lateinit var photoAspectGroup: ChipGroup
    private lateinit var btnShutter: ShutterButton
    private lateinit var galleryCard: MaterialCardView
    private lateinit var galleryThumb: ImageView
    private lateinit var modePhoto: TextView
    private lateinit var modeVideo: TextView
    private lateinit var lutHeader: LinearLayout
    private lateinit var lutSelectedName: TextView
    private lateinit var aiFilterChip: TextView
    private lateinit var btnLutCollapse: ImageButton
    private lateinit var evRow: LinearLayout
    private lateinit var btnEvHide: ImageButton
    private lateinit var evRestoreBadge: TextView
    private var evBarVisible = true
    private lateinit var lutCategoriesScroll: HorizontalScrollView
    private lateinit var lutCategories: ChipGroup
    private lateinit var lutStrip: RecyclerView
    private lateinit var lutRestoreNote: TextView
    private lateinit var lutStrengthContainer: LinearLayout
    private lateinit var lutStrengthSlider: Slider
    private lateinit var lutStrengthValue: TextView
    private var lutExpanded = true

    private lateinit var btnStealth: ImageButton
    private lateinit var zoomBadge: TextView
    private lateinit var cameraToast: TextView
    private val cameraToastHide = Runnable {
        cameraToast.animate().alpha(0f).setDuration(180L).withEndAction {
            cameraToast.isVisible = false
            cameraToast.alpha = 1f
        }
    }
    private lateinit var stealthCatcher: View
    private var stealthMode = false
    private var zoomScale = 1f
    private var wasZooming = false
    private lateinit var zoomDetector: ScaleGestureDetector
    private val zoomHideRunnable = Runnable { zoomBadge.isVisible = false }

    private lateinit var proPanel: MaterialCardView
    private lateinit var btnClosePro: ImageButton
    private lateinit var switchExposure: SwitchMaterial
    private lateinit var sliderIso: Slider
    private lateinit var labelIso: TextView
    private lateinit var sliderShutter: Slider
    private lateinit var labelShutter: TextView
    private lateinit var switchWb: SwitchMaterial
    private lateinit var sliderWb: Slider
    private lateinit var labelWb: TextView
    private lateinit var switchFocus: SwitchMaterial
    private lateinit var sliderFocus: Slider
    private lateinit var labelFocus: TextView
    private lateinit var sliderEv: Slider
    private lateinit var labelEv: TextView
    private lateinit var proHint: TextView

    private lateinit var settingsContainer: FrameLayout
    private lateinit var btnCloseSettings: ImageButton
    private lateinit var switchGrid: SwitchMaterial
    private lateinit var switchLevel: SwitchMaterial
    private lateinit var switchHistogram: SwitchMaterial
    private lateinit var switchSimple: SwitchMaterial
    private lateinit var simpleLockHint: TextView
    private lateinit var switchPeaking: SwitchMaterial
    private lateinit var switchZebra: SwitchMaterial
    private lateinit var switchFlatten: SwitchMaterial
    private lateinit var switchSaveLutCopy: SwitchMaterial
    private lateinit var switchAutoOptimize: SwitchMaterial
    private lateinit var switchAutoGrade: SwitchMaterial
    private lateinit var switchAiFilter: SwitchMaterial
    private lateinit var switchAiLutCopy: SwitchMaterial
    private lateinit var switchStabilization: SwitchMaterial
    private lateinit var switchGyro: SwitchMaterial
    private lateinit var sliderPeakingThreshold: Slider
    private lateinit var labelPeakingThreshold: TextView
    private lateinit var sliderZebraThreshold: Slider
    private lateinit var labelZebraThreshold: TextView
    private lateinit var btnPhotoResolution: MaterialButton
    private lateinit var btnVideoQuality: MaterialButton
    private lateinit var antibandingContainer: LinearLayout
    private lateinit var antibandingGroup: ChipGroup
    private lateinit var logProfileGroup: ChipGroup

    private lateinit var autoGradeCard: MaterialCardView
    private lateinit var autoGradeScroll: HorizontalScrollView
    private lateinit var autoGradeList: LinearLayout
    private lateinit var autoGradeStatus: TextView
    private lateinit var btnAutoGradeGallery: MaterialButton
    private lateinit var btnCloseAutoGrade: ImageButton

    private lateinit var permissionContainer: FrameLayout
    private lateinit var btnGrantPermission: MaterialButton
    private lateinit var btnPermissionSettings: MaterialButton
    private lateinit var errorContainer: FrameLayout
    private lateinit var errorTitle: TextView
    private lateinit var errorMessage: TextView
    private lateinit var btnRetry: MaterialButton
    private lateinit var btnErrorSettings: MaterialButton
    private lateinit var bakeProgressContainer: MaterialCardView
    private lateinit var bakeProgressText: TextView
    private lateinit var bakeProgress: LinearProgressIndicator
    private lateinit var btnCancelBake: MaterialButton
    private lateinit var autoProgressContainer: MaterialCardView
    private lateinit var autoProgressText: TextView
    private lateinit var autoProgress: LinearProgressIndicator
    private lateinit var btnCancelAuto: MaterialButton

    private lateinit var engine: CameraEngine
    private lateinit var settingsStore: CameraSettingsStore
    private lateinit var lutCatalog: CameraLutCatalog
    private lateinit var logFlattenCatalog: LogFlattenCatalog
    private lateinit var lutAdapter: LutStripAdapter
    private lateinit var mediaRepository: MediaStoreRepository

    private val mainHandler = Handler(Looper.getMainLooper())
    private val gyroSupported: Boolean by lazy {
        val manager = getSystemService(SensorManager::class.java)
        manager?.getDefaultSensor(Sensor.TYPE_GYROSCOPE) != null
    }

    private var useGl = false
    private var glFailed = false
    private var glResumed = false
    private var compactLandscape = false
    private var glReadyNotified = false
    private var launchLutIdWasApplied = false
    private var presetRequestId = 0
    private var cameraReady = false
    private var previewOnly = false
    private var activityDestroyed = false
    private var proOpen = false
    private var simpleMode = false
    private var isRecordingUi = false
    private var photoCaptureBusy = false
    private var pendingRecordAfterAudio = false
    private var videoLutHintShown = false

    private var currentCaps: DeviceCapabilities? = null
    private var photoAspect = PhotoAspect.ORIGINAL
    private val photoAspectChipIds = HashMap<PhotoAspect, Int>()
    /** 已按哪颗摄像头解析过拍摄比例：切换前后摄时需按新机型的尺寸重新匹配。 */
    private var photoAspectCameraId: String? = null
    private var currentReport: ManualCapabilityReport? = null
    private var manualSettings = ManualSettings()

    private var selectedPreset: CameraLutPreset? = null
    private var currentLut: Lut3D? = null
    private var selectedCategory: LutCategory = LutCategory.HOT
    private var lutStrength = 1f

    // AI 自动滤镜：session 开关可由手动选择 LUT / 点击胶囊临时关闭；
    // 设置中的显式开关会持久化（aiFilterPrefEnabled）。
    private var aiFilterEnabled = false
    private var aiLutCopyEnabled = true
    private var aiAppliedScene: SceneType? = null
    private var aiAppliedPresetId: String? = null
    private var aiAppliedStrength = 0f

    private var mode = CaptureMode.PHOTO
    private var flashMode = ImageCapture.FLASH_MODE_AUTO
    private var timerSeconds = 0
    private var gridEnabled = false
    private var levelEnabled = true
    private var histogramEnabled = false
    private var peakingEnabled = false
    private var zebraEnabled = false
    private var flattenEnabled = false
    private var logProfile: LogProfile = LogProfile.S_LOG3
    private var flattenLut: Lut3D? = null
    private var flattenLutJob: Job? = null
    private var autoGradeEnabled = true
    private var autoGradeJob: Job? = null
    private var saveLutCopy = false
    private var autoOptimizeEnabled = true
    private var gyroEnabled = false
    private var prefer4k = false
    private var photoTargetSize: Size? = null
    private var peakingThresholdPercent = 12
    private var zebraThresholdPercent = 95

    private var latestMediaUri: Uri? = null
    private var thumbnailJob: Job? = null
    private var countdownJob: Job? = null
    private var appliedManualJob: Runnable? = null
    private var recordingTimerRunnable: Runnable? = null
    private var recordingStartedAtMs = 0L

    private var suppressSettingListeners = false
    private var proUiUpdating = false
    private val antiBandingChips = mutableMapOf<Int, Chip>()

    private var downX = 0f
    private var downY = 0f
    private var downTime = 0L
    private var focusLongX = 0f
    private var focusLongY = 0f
    private var focusViewWidth = 1
    private var focusViewHeight = 1
    private var focusLockTriggered = false
    private val focusLongPressRunnable = Runnable {
        focusLockTriggered = true
        overlay.showFocus(focusLongX, focusLongY, locked = true)
        overlay.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
        engine.focusAt(
            focusLongX,
            focusLongY,
            focusViewWidth,
            focusViewHeight,
            autoCancelSeconds = 600L
        )
        showMessage(getString(R.string.focus_locked))
    }

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { _ ->
        if (!isAlive()) return@registerForActivityResult
        if (hasCameraPermission()) {
            permissionContainer.isVisible = false
            startCameraIfPossible()
        } else {
            showPermissionOverlay()
        }
        refreshGalleryThumbnail()
    }

    private val audioPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (!isAlive()) return@registerForActivityResult
        if (!granted) showMessage(getString(R.string.recording_audio_denied))
        if (pendingRecordAfterAudio) {
            pendingRecordAfterAudio = false
            if (mode == CaptureMode.VIDEO && cameraReady && !previewOnly) {
                btnShutter.busy = true
                engine.startRecording()
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_camera)
        bindViews()
        applyWindowInsets()
        compactLandscape = resources.configuration.orientation == Configuration.ORIENTATION_LANDSCAPE
        // 竖屏默认展开滤镜；横屏高度有限强制收起，转回竖屏自动恢复展开。
        lutExpanded = !compactLandscape
        if (compactLandscape) {
            val params = lutStrip.layoutParams
            params.height = dp(78)
            lutStrip.layoutParams = params
            findViewById<View>(R.id.pro_scroll).layoutParams.height = dp(190)
            val bakeParams = bakeProgressContainer.layoutParams as? FrameLayout.LayoutParams
            if (bakeParams != null) {
                bakeParams.bottomMargin = dp(120)
                bakeProgressContainer.layoutParams = bakeParams
            }
            val gradeCard = findViewById<View>(R.id.auto_grade_card)
            val gradeParams = gradeCard.layoutParams as? FrameLayout.LayoutParams
            if (gradeParams != null) {
                // 横屏高度有限：结果卡贴近底部，避免遮住顶部设置/闪光入口。
                gradeParams.bottomMargin = dp(12)
                gradeCard.layoutParams = gradeParams
            }
        }

        settingsStore = CameraSettingsStore(this)
        lutCatalog = CameraLutCatalog()
        logFlattenCatalog = LogFlattenCatalog()
        mediaRepository = MediaStoreRepository(this)

        loadPreferences()
        setupOverlay()
        setupEngine()
        setupLutArea()
        setupProPanel()
        setupPhotoAspectChips()
        setupSettingsPanel()
        setupBottomControls()
        setupAutoGradePanel()
        setupPermissionAndError()
        setupBackCallback()

        applySimpleMode()
        updateModeUi()
        updateTimerIcon()
        updateFlashIcon()
        applyAssistSettings()
        selectedPreset?.let {
            applyPreset(
                it,
                persist = launchLutIdWasApplied,
                disableAi = launchLutIdWasApplied
            )
        }
        if (launchLutIdWasApplied) {
            // 只消费一次：旋转重建时不再用旧 Intent 覆盖用户后来选择的 LUT。
            intent?.removeExtra(InteropContract.EXTRA_LUT_ID)
        }
        refreshLutList()
        refreshGalleryThumbnail()
        // 冷启动不阻塞：只有用户已开启平化时才在后台生成 LUT，GL 首帧退化为通用平化。
        refreshFlattenLut()

        if (hasCameraPermission()) startCameraIfPossible() else showPermissionOverlay()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putBoolean(STATE_LUT_EXPANDED, lutExpanded)
    }

    override fun onResume() {
        super.onResume()
        if (!isAlive()) return
        if (useGl && !glResumed) {
            glPreview.onResume()
            glResumed = true
        }
        engine.setForeground(true)
        // onPause 会关闭水平仪传感器，回前台后按用户偏好恢复网格/水平仪。
        applyOverlayState()
        refreshGalleryThumbnail()
        if (!hasCameraPermission()) {
            // 运行中被系统回收权限时回到权限引导页，而不是停留在不可用的相机界面。
            cameraReady = false
            showPermissionOverlay()
            refreshControls()
        } else {
            if (permissionContainer.isVisible) permissionContainer.isVisible = false
            if (!cameraReady && !errorContainer.isVisible) startCameraIfPossible()
        }
        if (useGl && !glReadyNotified) scheduleGlWatchdog()
    }

    override fun onPause() {
        pendingRecordAfterAudio = false
        cancelCountdown()
        overlay.levelEnabled = false
        if (::engine.isInitialized) engine.setForeground(false)
        if (glResumed) {
            glPreview.onPause()
            glResumed = false
        }
        super.onPause()
    }

    override fun onDestroy() {
        activityDestroyed = true
        thumbnailJob?.cancel()
        countdownJob?.cancel()
        autoGradeJob?.cancel()
        flattenLutJob?.cancel()
        mainHandler.removeCallbacksAndMessages(null)
        if (::engine.isInitialized) engine.release()
        glPreview.setListener(null)
        glPreview.releaseGl()
        if (::lutCatalog.isInitialized) lutCatalog.clearCache()
        if (::logFlattenCatalog.isInitialized) logFlattenCatalog.clearCache()
        super.onDestroy()
    }

    override fun onTrimMemory(level: Int) {
        super.onTrimMemory(level)
        if (level >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW && ::lutCatalog.isInitialized) {
            // 只清未使用的 LUT 缓存；当前预览的 Lut3D 仍由 currentLut 持有。
            lutCatalog.clearCache()
            if (::logFlattenCatalog.isInitialized) logFlattenCatalog.clearCache()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIntentLut(intent)
    }

    private fun bindViews() {
        root = findViewById(R.id.root)
        previewFallback = findViewById(R.id.preview_view_fallback)
        glPreview = findViewById(R.id.gl_preview)
        overlay = findViewById(R.id.overlay)
        topBar = findViewById(R.id.top_bar)
        bottomPanel = findViewById(R.id.bottom_panel)
        histogram = findViewById(R.id.histogram)
        countdown = findViewById(R.id.countdown)
        recordingTimer = findViewById(R.id.recording_timer)
        badgeCapability = findViewById(R.id.badge_capability)
        btnFlash = findViewById(R.id.btn_flash)
        btnTimer = findViewById(R.id.btn_timer)
        photoResolutionPill = findViewById(R.id.photo_resolution_pill)
        btnSettings = findViewById(R.id.btn_settings)
        btnSwitchCamera = findViewById(R.id.btn_switch_camera)
        btnPro = findViewById(R.id.btn_pro)
        photoAspectGroup = findViewById(R.id.photo_aspect_group)
        btnShutter = findViewById(R.id.btn_shutter)
        galleryCard = findViewById(R.id.gallery_card)
        galleryThumb = findViewById(R.id.gallery_thumb)
        modePhoto = findViewById(R.id.mode_photo)
        modeVideo = findViewById(R.id.mode_video)
        lutHeader = findViewById(R.id.lut_header)
        lutSelectedName = findViewById(R.id.lut_selected_name)
        aiFilterChip = findViewById(R.id.ai_filter_chip)
        btnLutCollapse = findViewById(R.id.btn_lut_collapse)
        evRow = findViewById(R.id.ev_row)
        btnEvHide = findViewById(R.id.btn_ev_hide)
        evRestoreBadge = findViewById(R.id.ev_restore_badge)
        btnStealth = findViewById(R.id.btn_stealth)
        zoomBadge = findViewById(R.id.zoom_badge)
        cameraToast = findViewById(R.id.camera_toast)
        stealthCatcher = findViewById(R.id.stealth_catcher)
        lutCategoriesScroll = findViewById(R.id.lut_categories_scroll)
        lutCategories = findViewById(R.id.lut_categories)
        lutStrip = findViewById(R.id.lut_strip)
        lutRestoreNote = findViewById(R.id.lut_restore_note)
        lutStrengthContainer = findViewById(R.id.lut_strength_container)
        lutStrengthSlider = findViewById(R.id.lut_strength_slider)
        lutStrengthValue = findViewById(R.id.lut_strength_value)
        proPanel = findViewById(R.id.pro_panel)
        btnClosePro = findViewById(R.id.btn_close_pro)
        switchExposure = findViewById(R.id.switch_exposure)
        sliderIso = findViewById(R.id.slider_iso)
        labelIso = findViewById(R.id.label_iso)
        sliderShutter = findViewById(R.id.slider_shutter)
        labelShutter = findViewById(R.id.label_shutter)
        switchWb = findViewById(R.id.switch_wb)
        sliderWb = findViewById(R.id.slider_wb)
        labelWb = findViewById(R.id.label_wb)
        switchFocus = findViewById(R.id.switch_focus)
        sliderFocus = findViewById(R.id.slider_focus)
        labelFocus = findViewById(R.id.label_focus)
        sliderEv = findViewById(R.id.slider_ev)
        labelEv = findViewById(R.id.label_ev)
        proHint = findViewById(R.id.pro_hint)
        settingsContainer = findViewById(R.id.settings_container)
        btnCloseSettings = findViewById(R.id.btn_close_settings)
        switchGrid = findViewById(R.id.switch_grid)
        switchLevel = findViewById(R.id.switch_level)
        switchHistogram = findViewById(R.id.switch_histogram)
        switchSimple = findViewById(R.id.switch_simple)
        simpleLockHint = findViewById(R.id.simple_lock_hint)
        switchPeaking = findViewById(R.id.switch_peaking)
        switchZebra = findViewById(R.id.switch_zebra)
        switchFlatten = findViewById(R.id.switch_flatten)
        switchSaveLutCopy = findViewById(R.id.switch_save_lut_copy)
        switchAutoOptimize = findViewById(R.id.switch_auto_optimize)
        switchAutoGrade = findViewById(R.id.switch_auto_grade)
        switchAiFilter = findViewById(R.id.switch_ai_filter)
        switchAiLutCopy = findViewById(R.id.switch_ai_lut_copy)
        logProfileGroup = findViewById(R.id.log_profile_group)
        autoGradeCard = findViewById(R.id.auto_grade_card)
        autoGradeScroll = findViewById(R.id.auto_grade_scroll)
        autoGradeList = findViewById(R.id.auto_grade_list)
        autoGradeStatus = findViewById(R.id.auto_grade_status)
        btnAutoGradeGallery = findViewById(R.id.btn_auto_grade_gallery)
        btnCloseAutoGrade = findViewById(R.id.btn_close_auto_grade)
        switchStabilization = findViewById(R.id.switch_stabilization)
        switchGyro = findViewById(R.id.switch_gyro)
        sliderPeakingThreshold = findViewById(R.id.slider_peaking_threshold)
        labelPeakingThreshold = findViewById(R.id.label_peaking_threshold)
        sliderZebraThreshold = findViewById(R.id.slider_zebra_threshold)
        labelZebraThreshold = findViewById(R.id.label_zebra_threshold)
        btnPhotoResolution = findViewById(R.id.btn_photo_resolution)
        btnVideoQuality = findViewById(R.id.btn_video_quality)
        antibandingContainer = findViewById(R.id.antibanding_container)
        antibandingGroup = findViewById(R.id.antibanding_group)
        permissionContainer = findViewById(R.id.permission_container)
        btnGrantPermission = findViewById(R.id.btn_grant_permission)
        btnPermissionSettings = findViewById(R.id.btn_permission_settings)
        errorContainer = findViewById(R.id.error_container)
        errorTitle = findViewById(R.id.error_title)
        errorMessage = findViewById(R.id.error_message)
        btnRetry = findViewById(R.id.btn_retry)
        btnErrorSettings = findViewById(R.id.btn_error_settings)
        bakeProgressContainer = findViewById(R.id.bake_progress_container)
        bakeProgressText = findViewById(R.id.bake_progress_text)
        bakeProgress = findViewById(R.id.bake_progress)
        btnCancelBake = findViewById(R.id.btn_cancel_bake)
        autoProgressContainer = findViewById(R.id.auto_progress_container)
        autoProgressText = findViewById(R.id.auto_progress_text)
        autoProgress = findViewById(R.id.auto_progress)
        btnCancelAuto = findViewById(R.id.btn_cancel_auto)
    }

    private fun applyWindowInsets() {
        ViewCompat.setOnApplyWindowInsetsListener(root) { _, insets ->
            val bars = insets.getInsets(
                WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout()
            )
            topBar.setPadding(dp(12) + bars.left, bars.top + dp(12), dp(12) + bars.right, dp(8))
            bottomPanel.setPadding(
                dp(16) + bars.left, dp(8), dp(16) + bars.right, bars.bottom + dp(16)
            )
            settingsContainer.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            permissionContainer.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            errorContainer.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            // 底部悬浮卡片避开手势导航条。
            proPanel.translationY = -bars.bottom.toFloat()
            bakeProgressContainer.translationY = -bars.bottom.toFloat()
            insets
        }
        ViewCompat.requestApplyInsets(root)
    }

    private fun loadPreferences() {
        lutStrength = settingsStore.lutStrength
        gridEnabled = settingsStore.gridEnabled
        levelEnabled = settingsStore.levelEnabled && overlay.isLevelAvailable
        histogramEnabled = settingsStore.histogramEnabled
        simpleMode = settingsStore.simpleMode
        peakingEnabled = settingsStore.peakingEnabled
        zebraEnabled = settingsStore.zebraEnabled
        flattenEnabled = settingsStore.flattenEnabled
        logProfile = runCatching { LogProfile.valueOf(settingsStore.logProfileName) }
            .getOrDefault(LogProfile.S_LOG3)
        autoGradeEnabled = settingsStore.autoGradeEnabled
        saveLutCopy = settingsStore.saveLutCopy
        autoOptimizeEnabled = settingsStore.autoOptimizeEnabled
        aiFilterEnabled = settingsStore.aiFilterEnabled
        aiLutCopyEnabled = settingsStore.aiLutCopyEnabled
        gyroEnabled = settingsStore.gyroRecordingEnabled && gyroSupported
        prefer4k = settingsStore.use4kVideo
        timerSeconds = settingsStore.timerSeconds
        manualSettings = settingsStore.loadManualSettings()
        peakingThresholdPercent = settingsStore.peakingThresholdPercent
        zebraThresholdPercent = settingsStore.zebraThresholdPercent

        val storedFlash = settingsStore.flashMode
        flashMode = if (storedFlash == ImageCapture.FLASH_MODE_OFF ||
            storedFlash == ImageCapture.FLASH_MODE_AUTO ||
            storedFlash == ImageCapture.FLASH_MODE_ON
        ) {
            storedFlash
        } else {
            ImageCapture.FLASH_MODE_AUTO
        }

        photoTargetSize = if (settingsStore.photoTargetWidth > 0 &&
            settingsStore.photoTargetHeight > 0
        ) {
            Size(settingsStore.photoTargetWidth, settingsStore.photoTargetHeight)
        } else {
            null
        }

        latestMediaUri = settingsStore.lastMediaUri?.let {
            runCatching { Uri.parse(it) }.getOrNull()
        }

        val intentLutId = intent?.getStringExtra(InteropContract.EXTRA_LUT_ID)
        val intentPreset = lutCatalog.find(intentLutId)
        launchLutIdWasApplied = intentPreset != null
        if (intentPreset != null) settingsStore.lutId = intentPreset.id
        selectedPreset = intentPreset
            ?: lutCatalog.find(settingsStore.lutId)
            ?: lutCatalog.find(CameraLutCatalog.IDENTITY)
        selectedCategory = selectedPreset?.category ?: LutCategory.HOT
    }

    private fun setupOverlay() {
        applyOverlayState()
        glPreview.setListener(this)
        glPreview.setFlattenStrength(if (flattenEnabled) 1f else 0f)
    }

    /** 简单模式与水平仪能力共同决定叠加层是否显示；退出简单模式后恢复用户偏好。 */
    private fun applyOverlayState() {
        overlay.gridEnabled = gridEnabled && !simpleMode
        overlay.levelEnabled = levelEnabled && !simpleMode && overlay.isLevelAvailable
        // 自动优化横滚不依赖水平仪是否显示；简易模式与 Harmony 一致不应用。
        overlay.rollTrackingEnabled = autoOptimizeEnabled && !simpleMode && overlay.isLevelAvailable
    }

    private fun setupEngine() {
        engine = CameraEngine(this, this, lifecycleScope, this)
        engine.surfaceProviderFactory = { caps -> providePreviewSurface(caps) }
        engine.setInitialManualSettings(manualSettings)
        engine.setTargetRotation(currentDisplayRotation())
        engine.setFlashMode(flashMode)
        engine.setPhotoTargetSize(photoTargetSize)
        engine.setPrefer4k(prefer4k)
        engine.setGyroRecordingEnabled(gyroEnabled)
        engine.setSaveLutCopy(saveLutCopy)
        engine.setAutoOptimizeEnabled(autoOptimizeEnabled && !simpleMode)
        // 照片横滚校正使用同一加速度计快照（自动优化开启即采样，与水平仪显示解耦）。
        engine.rollDegreesProvider = { overlay.currentRollDegrees }
        engine.setFlattenStrength(if (flattenEnabled) 1f else 0f)
        engine.setMetadataLut(selectedPreset?.id, lutStrength)
        engine.setFrameStatsProvider(null)
    }

    private fun providePreviewSurface(caps: DeviceCapabilities): Preview.SurfaceProvider? {
        currentCaps = caps
        useGl = !glFailed && caps.isRealtimeLutSupported && caps.glesMajorVersion >= 3
        if (useGl) {
            previewFallback.isVisible = false
            glPreview.isVisible = true
            if (!glResumed) {
                glPreview.onResume()
                glResumed = true
            }
            scheduleGlWatchdog()
            glPreview.setMirror(engine.lensFacing == CameraSelector.LENS_FACING_FRONT)
            glPreview.setLut(currentLut, lutStrength)
            glPreview.setSceneSamplingEnabled(
                aiFilterEnabled && !simpleMode && mode == CaptureMode.PHOTO
            )
            updatePreviewAspect()
            engine.setFrameStatsProvider { glPreview.frameCount() }
            histogram.isVisible = histogramEnabled && !simpleMode
            return glPreview
        }
        glPreview.isVisible = false
        glPreview.setSceneSamplingEnabled(false)
        previewFallback.isVisible = true
        // 回退 PreviewView 使用 fillCenter 铺满屏幕；水平仪按整个取景区域绘制。
        overlay.viewfinderAspect = 0f
        engine.setFrameStatsProvider(null)
        histogram.isVisible = false
        updateCapabilityBadge()
        return previewFallback.surfaceProvider
    }

    /**
     * GLES 3 上下文创建失败时 GLSurfaceView 不会回调任何错误；用超时兜底切换标准预览。
     * 仅在视图已 resume 且尚未收到 onGlReady 时生效。
     */
    private fun scheduleGlWatchdog() {
        mainHandler.postDelayed({
            if (!isAlive() || glFailed || !useGl || glReadyNotified || !glResumed) return@postDelayed
            glFailed = true
            useGl = false
            glPreview.isVisible = false
            if (glResumed) {
                glPreview.releaseGl()
                glPreview.onPause()
                glResumed = false
            }
            previewFallback.isVisible = true
            glPreview.setSceneSamplingEnabled(false)
            aiFilterChip.isVisible = false
            engine.setFrameStatsProvider(null)
            histogram.isVisible = false
            updateCapabilityBadge()
            updateAssistAvailability()
            showMessage(getString(R.string.lut_runtime_fallback))
            engine.rebindPreview()
        }, 5000L)
    }

    private fun setupLutArea() {
        val toggleLut = View.OnClickListener { toggleLutPanel() }
        lutHeader.setOnClickListener(toggleLut)
        btnLutCollapse.setOnClickListener(toggleLut)
        lutAdapter = LutStripAdapter(
            favoritesProvider = { settingsStore.favorites() },
            onClick = { preset -> applyPreset(preset, persist = true, disableAi = true) },
            onLongClick = { preset -> toggleFavorite(preset) }
        )
        lutStrip.layoutManager = LinearLayoutManager(this, RecyclerView.HORIZONTAL, false)
        lutStrip.adapter = lutAdapter
        buildCategoryChips()
        lutStrengthSlider.value = (lutStrength * 100f).roundToInt().toFloat().coerceIn(0f, 100f)
        lutStrengthValue.text = getString(
            R.string.lut_strength_percent, (lutStrength * 100f).roundToInt()
        )
        lutStrengthSlider.addOnChangeListener { _, value, fromUser ->
            if (!fromUser) return@addOnChangeListener
            lutStrength = (value / 100f).coerceIn(0f, 1f)
            lutStrengthValue.text = getString(
                R.string.lut_strength_percent, (lutStrength * 100f).roundToInt()
            )
            updateLutHeader()
            glPreview.setLutStrength(lutStrength)
            engine.setMetadataLut(selectedPreset?.id, lutStrength)
            updateEngineBakeLut()
        }
        lutStrengthSlider.addOnSliderTouchListener(object : Slider.OnSliderTouchListener {
            override fun onStartTrackingTouch(slider: Slider) = Unit
            override fun onStopTrackingTouch(slider: Slider) {
                settingsStore.lutStrength = lutStrength
            }
        })
        aiFilterChip.setOnClickListener { turnOffAiFromChip() }
    }

    private fun buildCategoryChips() {
        lutCategories.removeAllViews()
        for (category in lutCatalog.filterCategories) {
            val chip = Chip(this).apply {
                id = View.generateViewId()
                text = getString(category.titleRes)
                isCheckable = true
                tag = category
                isChecked = category == selectedCategory
            }
            chip.setOnClickListener {
                if (isRecordingUi) {
                    showMessage(getString(R.string.recording_busy))
                    return@setOnClickListener
                }
                selectCategory(category)
            }
            lutCategories.addView(chip)
        }
        refreshCategoryChips()
    }

    private fun refreshCategoryChips() {
        for (index in 0 until lutCategories.childCount) {
            val chip = lutCategories.getChildAt(index) as? Chip ?: continue
            chip.isChecked = chip.tag == selectedCategory
        }
    }

    private fun selectCategory(category: LutCategory) {
        if (isRecordingUi) return
        selectedCategory = category
        refreshLutList()
        updateLutRestoreNote()
        if (category == LutCategory.FAVORITES &&
            lutCatalog.presetsFor(category, settingsStore.favorites()).isEmpty()
        ) {
            showMessage(getString(R.string.lut_favorites_empty))
        }
    }

    private fun refreshLutList() {
        if (!::lutAdapter.isInitialized) return
        lutAdapter.submit(
            lutCatalog.presetsFor(selectedCategory, settingsStore.favorites()),
            selectedPreset?.id
        )
    }

    private fun toggleFavorite(preset: CameraLutPreset) {
        val added = settingsStore.toggleFavorite(preset.id)
        showMessage(
            getString(
                if (added) R.string.favorite_added else R.string.favorite_removed,
                preset.displayName
            )
        )
        refreshLutList()
    }

    /**
     * 应用 LUT 预设。
     *
     * @param disableAi 用户手动选择滤镜时置 true：暂停本次拍摄的 AI 自动滤镜；
     * @param strengthOverride AI 场景映射建议的强度，null 表示沿用用户强度；
     * @param aiScene 非空表示本次由 AI 自动滤镜触发，成功后更新场景胶囊。
     */
    private fun applyPreset(
        preset: CameraLutPreset,
        persist: Boolean,
        disableAi: Boolean = false,
        strengthOverride: Float? = null,
        aiScene: SceneType? = null
    ) {
        if (isRecordingUi) {
            showMessage(getString(R.string.recording_busy))
            return
        }
        if (disableAi) {
            val wasAiEnabled = aiFilterEnabled
            disableAiForSession()
            if (wasAiEnabled) showMessage(getString(R.string.ai_filter_manual_override))
        }
        val targetStrength = (strengthOverride ?: lutStrength).coerceIn(0f, 1f)
        val requestId = ++presetRequestId
        lifecycleScope.launch {
            val lut = withContext(Dispatchers.Default) {
                runCatching { lutCatalog.lut(preset) }.getOrNull()
            }
            if (!isAlive()) return@launch
            // 连续快速点击多个 LUT 时，只接受最后一次请求的结果。
            if (requestId != presetRequestId) return@launch
            if (lut == null) {
                showMessage(getString(R.string.lut_bake_failed, "LUT 生成失败"))
                return@launch
            }
            selectedPreset = preset
            currentLut = lut
            if (strengthOverride != null) lutStrength = targetStrength
            // 选择 Log 还原工具时同步平化曲线，保证「平化 → 还原」使用同一组近似公式。
            preset.logProfile?.let { profile ->
                if (profile != logProfile) {
                    logProfile = profile
                    settingsStore.logProfileName = profile.name
                    refreshLogProfileChipChecks()
                    refreshFlattenLut()
                }
            }
            // 简单模式下保留用户选择，但不把 LUT 应用到实时预览与拍摄元数据。
            glPreview.setLut(if (simpleMode) null else lut, if (simpleMode) 0f else targetStrength)
            engine.setMetadataLut(
                if (simpleMode) null else preset.id,
                if (simpleMode) 0f else targetStrength
            )
            if (aiScene != null) {
                aiAppliedScene = aiScene
                aiAppliedPresetId = preset.id
                aiAppliedStrength = targetStrength
                updateAiFilterChip(preset, aiScene)
            }
            updateEngineBakeLut()
            if (persist) settingsStore.lutId = preset.id
            if (preset.isIdentity && saveLutCopy) {
                saveLutCopy = false
                settingsStore.saveLutCopy = false
                engine.setSaveLutCopy(false)
                setSwitchSilently(switchSaveLutCopy, false)
                showMessage(getString(R.string.lut_identity_no_copy))
            }
            updateLutSelectionUi()
            refreshLutList()
            if (mode == CaptureMode.VIDEO && !preset.isIdentity && !videoLutHintShown) {
                videoLutHintShown = true
                showMessage(getString(R.string.lut_video_preview_only_hint))
            } else if (preset.restore && !flattenEnabled) {
                showMessage(getString(R.string.lut_restore_hint))
            }
        }
    }

    private fun updateEngineBakeLut() {
        val preset = selectedPreset
        val hasLut = !simpleMode && preset != null && !preset.isIdentity
        engine.setBakeLut(if (hasLut) currentLut else null, if (simpleMode) 0f else lutStrength)
        // AI 增强副本：AI 滤镜开启且“AI 滤镜写入照片”开启时生成 `_AI`。
        // `_AI` 已包含自动修补与 AI 选中的 LUT，因此本次拍摄不再重复生成 `_AUTO`/`_LUT`。
        val aiActive = aiFilterEnabled && aiLutCopyEnabled && !simpleMode &&
            mode == CaptureMode.PHOTO
        val aiLut = if (aiActive && aiAppliedPresetId != null) currentLut else null
        engine.setAiEnhance(
            enabled = aiActive,
            scene = aiAppliedScene,
            lut = aiLut,
            strength = if (aiLut != null) aiAppliedStrength else 0f,
            presetId = if (aiLut != null) aiAppliedPresetId else null
        )
        engine.setSaveLutCopy(if (simpleMode) false else saveLutCopy)
    }

    private fun updateLutSelectionUi() {
        lutStrengthSlider.value = (lutStrength * 100f).roundToInt().toFloat().coerceIn(0f, 100f)
        lutStrengthValue.text = getString(
            R.string.lut_strength_percent, (lutStrength * 100f).roundToInt()
        )
        applyBottomUi()
        updateSettingsAvailability()
    }

    // ---------------------------------------------------------------------
    // AI 自动滤镜
    // ---------------------------------------------------------------------

    /**
     * GL 预览低频场景采样回调（主线程）。只在拍照模式、AI 开关开启且非简单模式时生效；
     * 分类结果与当前已应用的场景一致时直接跳过，避免频繁切换 LUT。
     */
    override fun onSceneSample(pixels: IntArray, width: Int, height: Int) {
        if (!isAlive() || !aiFilterEnabled || simpleMode || stealthMode ||
            mode != CaptureMode.PHOTO || !useGl
        ) {
            return
        }
        val result = SceneAnalyzer.analyze(pixels, width, height)
        val choice = SceneLutMapper.choiceFor(result) ?: return
        if (aiAppliedScene == choice.scene &&
            aiAppliedPresetId == choice.presetId &&
            abs(aiAppliedStrength - choice.strength) < 0.01f
        ) {
            return
        }
        applyAiPreset(choice)
    }

    private fun applyAiPreset(choice: AiLutChoice) {
        val preset = lutCatalog.find(choice.presetId) ?: return
        applyPreset(
            preset = preset,
            persist = false,
            strengthOverride = choice.strength,
            aiScene = choice.scene
        )
    }

    private fun updateAiFilterChip(preset: CameraLutPreset, scene: SceneType) {
        aiFilterChip.text = getString(
            R.string.ai_filter_chip,
            getString(sceneLabelRes(scene)),
            preset.displayName
        )
        aiFilterChip.isVisible = aiChipShouldShow()
    }

    private fun aiChipShouldShow(): Boolean =
        useGl && aiFilterEnabled && aiAppliedScene != null && !simpleMode && !proOpen &&
            !stealthMode && mode == CaptureMode.PHOTO

    private fun sceneLabelRes(scene: SceneType): Int = when (scene) {
        SceneType.PORTRAIT -> R.string.ai_scene_portrait
        SceneType.FOOD -> R.string.ai_scene_food
        SceneType.LANDSCAPE -> R.string.ai_scene_landscape
        SceneType.SUNSET -> R.string.ai_scene_sunset
        SceneType.NIGHT -> R.string.ai_scene_night
        SceneType.DOCUMENT -> R.string.ai_scene_document
        SceneType.OTHER -> R.string.ai_scene_other
    }

    /**
     * 暂停本次拍摄的 AI 自动滤镜（不修改持久化偏好）：
     * 手动选择 LUT、点击场景胶囊或关闭开关时调用。已应用的 LUT 保留，由用户继续调整。
     */
    private fun disableAiForSession() {
        aiFilterEnabled = false
        aiAppliedScene = null
        aiAppliedPresetId = null
        aiAppliedStrength = 0f
        aiFilterChip.isVisible = false
        glPreview.setSceneSamplingEnabled(false)
        setSwitchSilently(switchAiFilter, false)
        updateEngineBakeLut()
    }

    private fun turnOffAiFromChip() {
        if (!aiFilterEnabled) return
        disableAiForSession()
        showMessage(getString(R.string.ai_filter_off))
        updateSettingsAvailability()
    }

    private fun zoomByFactor(factor: Float) {
        if (!factor.isFinite() || factor <= 0f) return
        applyZoom(zoomScale * factor)
    }

    private fun zoomByDelta(delta: Float) {
        if (!delta.isFinite() || delta == 0f) return
        applyZoom(zoomScale * (1f + delta / 420f))
    }

    private fun applyZoom(target: Float) {
        val (min, max) = engine.zoomLimits()
        val clamped = target.coerceIn(min, max)
        zoomScale = engine.setZoomRatio(clamped)
        showZoomBadge()
    }

    private fun showZoomBadge() {
        if (stealthMode) {
            zoomBadge.isVisible = false
            return
        }
        zoomBadge.text = getString(R.string.zoom_format, zoomScale)
        zoomBadge.isVisible = true
        mainHandler.removeCallbacks(zoomHideRunnable)
        mainHandler.postDelayed(zoomHideRunnable, 900L)
    }

    /** 隐藏模式：只留快门；双击空白处或按返回键退出。 */
    private fun enterStealthMode() {
        if (stealthMode || !cameraReady) return
        setProOpen(false)
        closeSettings()
        hideAutoGradePanel()
        stealthMode = true
        applyStealthUi()
        showMessage(getString(R.string.stealth_mode_on))
    }

    private fun exitStealthMode() {
        if (!stealthMode) return
        stealthMode = false
        applyStealthUi()
        showMessage(getString(R.string.stealth_mode_off))
    }

    private fun applyStealthUi() {
        topBar.isVisible = !stealthMode
        overlay.isVisible = !stealthMode
        findViewById<View>(R.id.top_scrim).isVisible = !stealthMode
        findViewById<View>(R.id.bottom_scrim).isVisible = !stealthMode
        stealthCatcher.isVisible = stealthMode
        btnShutter.alpha = if (stealthMode) 0.45f else 1f
        findViewById<View>(R.id.mode_switch).isVisible = !stealthMode
        val galleryParent = galleryCard.parent as? View
        val proParent = btnPro.parent as? View
        // INVISIBLE 而不是 GONE：保留两侧占位，让快门保持屏幕中央。
        galleryParent?.visibility = if (stealthMode) View.INVISIBLE else View.VISIBLE
        proParent?.visibility = if (stealthMode) View.INVISIBLE else View.VISIBLE

        if (stealthMode) {
            lutHeader.isVisible = false
            lutCategoriesScroll.isVisible = false
            lutStrip.isVisible = false
            lutStrengthContainer.isVisible = false
            lutRestoreNote.isVisible = false
            evRow.isVisible = false
            histogram.isVisible = false
            recordingTimer.isVisible = false
            badgeCapability.isVisible = false
            countdown.isVisible = false
            zoomBadge.isVisible = false
            proPanel.isVisible = false
            settingsContainer.isVisible = false
            autoGradeCard.isVisible = false
        } else {
            histogram.isVisible = histogramEnabled && !simpleMode
            recordingTimer.isVisible = isRecordingUi
            applyBottomUi()
            applyOverlayState()
            updateAssistAvailability()
            updateCapabilityBadge()
            refreshControls()
        }
    }

    private fun applyBottomUi() {
        if (stealthMode) {
            lutHeader.isVisible = false
            lutCategoriesScroll.isVisible = false
            lutStrip.isVisible = false
            lutStrengthContainer.isVisible = false
            evRow.isVisible = false
            return
        }
        val showLut = !simpleMode && !proOpen
        val expanded = showLut && lutExpanded
        lutHeader.isVisible = showLut
        updateLutHeader()
        lutCategoriesScroll.isVisible = expanded
        lutStrip.isVisible = expanded
        lutStrengthContainer.isVisible = expanded && selectedPreset?.isIdentity == false
        // 曝光补偿常驻主界面（仅拍照模式），专家面板打开时让位给面板。
        evRow.isVisible = evBarVisible && !simpleMode && !proOpen &&
            mode == CaptureMode.PHOTO
        evRestoreBadge.isVisible = !evBarVisible && !simpleMode && !proOpen &&
            mode == CaptureMode.PHOTO
        btnPro.isVisible = !simpleMode
        proPanel.isVisible = proOpen
        aiFilterChip.isVisible = aiChipShouldShow()
        updateLutRestoreNote()
    }

    /** 让取景框跟随拍摄比例：照片用所选比例，视频固定 16:9。 */
    private fun updatePreviewAspect() {
        val ratio = if (mode == CaptureMode.VIDEO) {
            16f / 9f
        } else {
            photoAspect.ratio ?: (4f / 3f)
        }
        glPreview.setTargetAspect(ratio)
        // 水平仪按同一取景框比例绘制，避免线贴到屏幕/黑边边缘。
        overlay.viewfinderAspect = ratio
    }

    /** 滤镜面板展开/收起；收起后保留标题行与当前滤镜摘要。 */
    private fun toggleLutPanel() {
        if (simpleMode || proOpen) return
        lutExpanded = !lutExpanded
        applyBottomUi()
    }

    private fun updateLutHeader() {
        if (!::lutSelectedName.isInitialized) return
        val preset = selectedPreset
        lutSelectedName.text = if (preset == null || preset.isIdentity) {
            getString(R.string.lut_panel_original)
        } else {
            getString(
                R.string.lut_panel_summary,
                preset.displayName,
                (lutStrength * 100f).roundToInt()
            )
        }
        // 展开时箭头朝下（内容在标题下方），收起时箭头朝上（点击向上展开）。
        btnLutCollapse.rotation = if (lutExpanded) 0f else 180f
        btnLutCollapse.contentDescription = getString(
            if (lutExpanded) R.string.cd_lut_collapse else R.string.cd_lut_expand
        )
    }

    /** Log 还原工具组固定显示「模拟/非官方」声明，不随用户点击消失。 */
    private fun updateLutRestoreNote() {
        if (!::lutRestoreNote.isInitialized) return
        val restoreContext = selectedCategory == LutCategory.LOG_RESTORE ||
            selectedPreset?.restore == true
        lutRestoreNote.isVisible = restoreContext && !simpleMode && !proOpen && lutExpanded
    }

    private fun handleIntentLut(intent: Intent?) {
        val preset = lutCatalog.find(intent?.getStringExtra(InteropContract.EXTRA_LUT_ID)) ?: return
        if (isRecordingUi) return
        selectedCategory = preset.category ?: LutCategory.HOT
        refreshCategoryChips()
        refreshLutList()
        applyPreset(preset, persist = true, disableAi = true)
        // 消费后移除 extra，避免旋转重建时覆盖用户后续选择。
        intent?.removeExtra(InteropContract.EXTRA_LUT_ID)
    }

    private fun setupProPanel() {
        proUiUpdating = true
        switchExposure.isChecked = manualSettings.exposureManual
        switchWb.isChecked = manualSettings.wbManual
        switchFocus.isChecked = manualSettings.focusManual
        sliderIso.value = 0.5f
        sliderShutter.value = 0.5f
        sliderWb.value = wbKelvinToSlider(manualSettings.wbKelvin)
        sliderFocus.value = manualSettings.focusPosition
        sliderEv.value = 0.5f
        proUiUpdating = false

        btnClosePro.setOnClickListener { setProOpen(false) }
        switchExposure.setOnCheckedChangeListener { _, _ ->
            if (proUiUpdating) return@setOnCheckedChangeListener
            onProSettingsChanged()
        }
        switchWb.setOnCheckedChangeListener { _, _ ->
            if (proUiUpdating) return@setOnCheckedChangeListener
            onProSettingsChanged()
        }
        switchFocus.setOnCheckedChangeListener { _, _ ->
            if (proUiUpdating) return@setOnCheckedChangeListener
            onProSettingsChanged()
        }
        sliderIso.addOnChangeListener { _, _, fromUser -> if (fromUser) onProSettingsChanged() }
        sliderShutter.addOnChangeListener { _, _, fromUser -> if (fromUser) onProSettingsChanged() }
        sliderWb.addOnChangeListener { _, _, fromUser -> if (fromUser) onProSettingsChanged() }
        sliderFocus.addOnChangeListener { _, _, fromUser -> if (fromUser) onProSettingsChanged() }
        sliderEv.addOnChangeListener { _, value, fromUser ->
            if (fromUser) {
                updateEvLabelFromSlider(value)
                // 拖动过程中立即下发 EV，避免 260ms 防抖导致松手才看到预览变化。
                val range = currentReport?.evIndexRange
                if (range != null) {
                    val index = normalizedToInt(value, range.first, range.last)
                    manualSettings = manualSettings.copy(evIndex = index)
                    engine.setExposureCompensationIndex(index)
                }
                onProSettingsChanged()
            }
        }
        updateProLabels(manualSettings)
        updateProEnabledStates()
    }

    private fun onProSettingsChanged() {
        if (proUiUpdating || !isAlive()) return
        if (!cameraReady) return
        manualSettings = readProSettings()
        settingsStore.saveManualSettings(manualSettings)
        updateProLabels(manualSettings)
        updateProEnabledStates()
        applyManualSettingsDebounced()
    }

    private fun readProSettings(): ManualSettings {
        val report = currentReport ?: return manualSettings
        val isoRange = report.isoRange
        val shutterRange = report.shutterRangeNs
        val evRange = report.evIndexRange
        val iso = if (isoRange != null) {
            normalizedToInt(sliderIso.value, isoRange.first, isoRange.last)
        } else {
            manualSettings.iso
        }
        val shutter = if (shutterRange != null) {
            normalizedToLong(sliderShutter.value, shutterRange.first, shutterRange.last)
        } else {
            manualSettings.shutterNs
        }
        // 白平衡按 100 K 步进显示与下发，避免滑杆连续值产生 5237 K 这类不可复现数值。
        val kelvin = (((2000f + sliderWb.value * 8000f) / 100f).roundToInt() * 100)
            .coerceIn(2000, 10000)
        val ev = if (evRange != null) {
            normalizedToInt(sliderEv.value, evRange.first, evRange.last)
        } else {
            0
        }
        return manualSettings.copy(
            exposureManual = switchExposure.isChecked,
            iso = iso,
            shutterNs = shutter,
            wbManual = switchWb.isChecked,
            wbKelvin = kelvin,
            focusManual = switchFocus.isChecked,
            focusPosition = sliderFocus.value.coerceIn(0f, 1f),
            evIndex = ev
        )
    }

    /** 把 Kelvin 吸附到 100 K 步进并映射到滑杆 0..1，保证与 XML stepSize 兼容。 */
    private fun wbKelvinToSlider(kelvin: Int): Float {
        val snapped = (kelvin.coerceIn(2000, 10000) / 100f).roundToInt() * 100
        return ((snapped - 2000) / 8000f).coerceIn(0f, 1f)
    }

    private fun applyManualSettingsDebounced() {
        appliedManualJob?.let { mainHandler.removeCallbacks(it) }
        val runnable = Runnable {
            appliedManualJob = null
            if (isAlive()) engine.applyManualSettings(manualSettings)
        }
        appliedManualJob = runnable
        mainHandler.postDelayed(runnable, 260L)
    }

    private fun updateProPanel(report: ManualCapabilityReport) {
        currentReport = report
        manualSettings = report.settings
        settingsStore.saveManualSettings(manualSettings)
        proUiUpdating = true
        switchExposure.isChecked = manualSettings.exposureManual
        switchWb.isChecked = manualSettings.wbManual
        switchFocus.isChecked = manualSettings.focusManual
        val isoRange = report.isoRange
        if (isoRange != null) {
            sliderIso.value = intToNormalized(manualSettings.iso, isoRange.first, isoRange.last)
        }
        val shutterRange = report.shutterRangeNs
        if (shutterRange != null) {
            sliderShutter.value = longToNormalized(
                manualSettings.shutterNs, shutterRange.first, shutterRange.last
            )
        }
        sliderWb.value = wbKelvinToSlider(manualSettings.wbKelvin)
        sliderFocus.value = manualSettings.focusPosition.coerceIn(0f, 1f)
        val evRange = report.evIndexRange
        if (evRange != null) {
            sliderEv.value = intToNormalized(manualSettings.evIndex, evRange.first, evRange.last)
        } else {
            sliderEv.value = 0.5f
        }
        proUiUpdating = false
        updateProLabels(manualSettings)
        updateProEnabledStates()
        proHint.text = buildProHint(report)
    }

    /** EV 拖动时立即刷新数值，不等 260ms 的相机下发防抖。 */
    private fun updateEvLabelFromSlider(normalized: Float) {
        val report = currentReport ?: return
        val range = report.evIndexRange ?: return
        val step = report.evStep
        if (step <= 0f) return
        val index = normalizedToInt(normalized, range.first, range.last)
        labelEv.text = getString(
            R.string.pro_ev_format,
            String.format(Locale.US, "%+.1f", index * step)
        )
    }

    private fun updateProEnabledStates() {
        val report = currentReport
        val ready = cameraReady && !previewOnly && !isRecordingUi
        if (report == null) {
            switchExposure.isEnabled = false
            switchWb.isEnabled = false
            switchFocus.isEnabled = false
            sliderIso.isEnabled = false
            sliderShutter.isEnabled = false
            sliderWb.isEnabled = false
            sliderFocus.isEnabled = false
            sliderEv.isEnabled = false
            return
        }
        val blocked = report.limitations.contains(ManualLimitation.MANUAL_BLOCKED)
        switchExposure.isEnabled = ready && report.exposureSupported && !blocked
        switchWb.isEnabled = ready && report.wbSupported && !blocked
        switchFocus.isEnabled = ready && report.focusSupported && !blocked
        sliderIso.isEnabled = ready && report.exposureSupported && !blocked &&
            switchExposure.isChecked
        sliderShutter.isEnabled = ready && report.exposureSupported && !blocked &&
            switchExposure.isChecked
        sliderWb.isEnabled = ready && report.wbSupported && !blocked && switchWb.isChecked
        sliderFocus.isEnabled = ready && report.focusSupported && !blocked && switchFocus.isChecked
        sliderEv.isEnabled = ready && report.evIndexRange != null && !switchExposure.isChecked
    }

    private fun updateProLabels(settings: ManualSettings) {
        val report = currentReport
        val isoRange = report?.isoRange
        labelIso.text = if (isoRange != null) {
            getString(R.string.pro_iso_format, settings.iso)
        } else {
            getString(R.string.pro_unsupported_exposure)
        }
        labelShutter.text = formatShutterNs(settings.shutterNs)
        labelWb.text = if (report?.wbSupported == true) {
            getString(R.string.pro_wb_format, settings.wbKelvin)
        } else {
            getString(R.string.pro_unsupported_wb)
        }
        val maxFocus = report?.maxFocusDiopters ?: 0f
        labelFocus.text = when {
            report?.focusSupported != true -> getString(R.string.pro_unsupported_focus)
            settings.focusPosition <= 0.02f -> getString(R.string.pro_focus_infinity)
            maxFocus <= 0f -> "—"
            else -> {
                val meters = 1f / (maxFocus * settings.focusPosition)
                getString(R.string.pro_focus_meters, String.format(Locale.US, "%.2f", meters))
            }
        }
        val evStep = report?.evStep ?: 0f
        labelEv.text = if (report?.evIndexRange == null || evStep <= 0f) {
            "—"
        } else {
            val ev = settings.evIndex * evStep
            getString(R.string.pro_ev_format, String.format(Locale.US, "%+.1f", ev))
        }
    }

    private fun buildProHint(report: ManualCapabilityReport): String {
        val parts = report.limitations.mapNotNull { limitation ->
            when (limitation) {
                ManualLimitation.EXPOSURE_UNSUPPORTED -> getString(R.string.pro_unsupported_exposure)
                ManualLimitation.WB_UNSUPPORTED -> getString(R.string.pro_unsupported_wb)
                ManualLimitation.FOCUS_UNSUPPORTED -> getString(R.string.pro_unsupported_focus)
                ManualLimitation.MANUAL_BLOCKED -> getString(R.string.manual_blocked)
                else -> getString(R.string.manual_clamped)
            }
        }.distinct()
        return if (parts.isEmpty()) getString(R.string.pro_hint) else parts.joinToString(" · ")
    }

    private fun setupSettingsPanel() {
        suppressSettingListeners = true
        switchGrid.isChecked = gridEnabled
        switchLevel.isChecked = levelEnabled && overlay.isLevelAvailable
        switchLevel.isEnabled = overlay.isLevelAvailable
        switchHistogram.isChecked = histogramEnabled
        switchSimple.isChecked = simpleMode
        switchPeaking.isChecked = peakingEnabled
        switchZebra.isChecked = zebraEnabled
        switchFlatten.isChecked = flattenEnabled
        switchAutoGrade.isChecked = autoGradeEnabled
        switchSaveLutCopy.isChecked = saveLutCopy
        switchAutoOptimize.isChecked = autoOptimizeEnabled
        switchAiFilter.isChecked = aiFilterEnabled
        switchAiLutCopy.isChecked = aiLutCopyEnabled
        switchStabilization.isChecked = manualSettings.videoStabilizationMode ==
            CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
        switchStabilization.isEnabled = false
        switchGyro.isChecked = gyroEnabled && gyroSupported
        switchGyro.isEnabled = false
        sliderPeakingThreshold.value = peakingThresholdPercent.toFloat()
        sliderZebraThreshold.value = zebraThresholdPercent.toFloat()
        suppressSettingListeners = false
        setupLogProfileChips()
        updateThresholdLabels()

        btnCloseSettings.setOnClickListener { closeSettings() }
        settingsContainer.setOnClickListener { closeSettings() }

        switchGrid.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            gridEnabled = checked
            settingsStore.gridEnabled = checked
            applyOverlayState()
        }
        switchLevel.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (!overlay.isLevelAvailable) {
                setSwitchSilently(switchLevel, false)
                showMessage(getString(R.string.settings_no_accelerometer))
                return@setOnCheckedChangeListener
            }
            levelEnabled = checked
            settingsStore.levelEnabled = checked
            applyOverlayState()
        }
        switchHistogram.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (checked && !useGl) {
                setSwitchSilently(switchHistogram, false)
                showMessage(getString(R.string.settings_histogram_requires_gl))
                return@setOnCheckedChangeListener
            }
            histogramEnabled = checked
            settingsStore.histogramEnabled = checked
            updateAssistAvailability()
        }
        switchSimple.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            simpleMode = checked
            settingsStore.simpleMode = checked
            applySimpleMode(announce = true)
        }
        switchPeaking.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (checked && !useGl) {
                setSwitchSilently(switchPeaking, false)
                showMessage(getString(R.string.settings_requires_gl))
                return@setOnCheckedChangeListener
            }
            peakingEnabled = checked
            settingsStore.peakingEnabled = checked
            updateAssistAvailability()
        }
        switchZebra.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (checked && !useGl) {
                setSwitchSilently(switchZebra, false)
                showMessage(getString(R.string.settings_requires_gl))
                return@setOnCheckedChangeListener
            }
            zebraEnabled = checked
            settingsStore.zebraEnabled = checked
            updateAssistAvailability()
        }
        switchFlatten.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            flattenEnabled = checked
            settingsStore.flattenEnabled = checked
            glPreview.setFlattenStrength(if (checked && !simpleMode) 1f else 0f)
            engine.setFlattenStrength(if (checked && !simpleMode) 1f else 0f)
            updateLogProfileAvailability()
            refreshFlattenLut()
        }
        switchAutoGrade.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            autoGradeEnabled = checked
            settingsStore.autoGradeEnabled = checked
            if (!checked) hideAutoGradePanel()
        }
        switchSaveLutCopy.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (checked && selectedPreset?.isIdentity != false) {
                setSwitchSilently(switchSaveLutCopy, false)
                showMessage(getString(R.string.lut_copy_requires_lut))
                return@setOnCheckedChangeListener
            }
            saveLutCopy = checked
            settingsStore.saveLutCopy = checked
            updateEngineBakeLut()
        }
        switchAutoOptimize.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            autoOptimizeEnabled = checked
            settingsStore.autoOptimizeEnabled = checked
            engine.setAutoOptimizeEnabled(checked && !simpleMode)
            applyOverlayState()
        }
        switchAiFilter.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (checked && !useGl) {
                setSwitchSilently(switchAiFilter, false)
                showMessage(getString(R.string.settings_ai_requires_gl))
                return@setOnCheckedChangeListener
            }
            aiFilterEnabled = checked
            settingsStore.aiFilterEnabled = checked
            if (!checked) {
                aiAppliedScene = null
                aiAppliedPresetId = null
                aiAppliedStrength = 0f
                aiFilterChip.isVisible = false
            } else {
                // 重新开启后等待下一帧场景采样，避免沿用旧的场景胶囊。
                aiAppliedScene = null
                aiAppliedPresetId = null
                aiAppliedStrength = 0f
            }
            glPreview.setSceneSamplingEnabled(
                checked && !simpleMode && useGl && mode == CaptureMode.PHOTO
            )
            updateEngineBakeLut()
            updateSettingsAvailability()
        }
        switchAiLutCopy.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            aiLutCopyEnabled = checked
            settingsStore.aiLutCopyEnabled = checked
            updateEngineBakeLut()
        }
        switchStabilization.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            val report = currentReport
            if (report?.stabilizationSupported != true) {
                setSwitchSilently(switchStabilization, false)
                showMessage(getString(R.string.settings_unsupported))
                return@setOnCheckedChangeListener
            }
            manualSettings = manualSettings.copy(
                videoStabilizationMode = if (checked) {
                    CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
                } else {
                    CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_OFF
                }
            )
            settingsStore.saveManualSettings(manualSettings)
            engine.applyManualSettings(manualSettings)
            if (checked && mode != CaptureMode.VIDEO) {
                showMessage(getString(R.string.settings_video_only_hint))
            }
        }
        switchGyro.setOnCheckedChangeListener { _, checked ->
            if (suppressSettingListeners) return@setOnCheckedChangeListener
            if (!gyroSupported) {
                setSwitchSilently(switchGyro, false)
                showMessage(getString(R.string.settings_no_gyroscope))
                return@setOnCheckedChangeListener
            }
            gyroEnabled = checked
            settingsStore.gyroRecordingEnabled = checked
            engine.setGyroRecordingEnabled(checked)
            if (checked && mode != CaptureMode.VIDEO) {
                showMessage(getString(R.string.settings_video_only_hint))
            }
        }
        sliderPeakingThreshold.addOnChangeListener { _, value, fromUser ->
            if (!fromUser) return@addOnChangeListener
            peakingThresholdPercent = value.roundToInt().coerceIn(1, 40)
            glPreview.peakingThreshold = peakingThresholdPercent / 100f
            settingsStore.peakingThresholdPercent = peakingThresholdPercent
            updateThresholdLabels()
        }
        sliderZebraThreshold.addOnChangeListener { _, value, fromUser ->
            if (!fromUser) return@addOnChangeListener
            zebraThresholdPercent = value.roundToInt().coerceIn(80, 100)
            glPreview.zebraThreshold = zebraThresholdPercent / 100f
            settingsStore.zebraThresholdPercent = zebraThresholdPercent
            updateThresholdLabels()
        }
        btnPhotoResolution.setOnClickListener { showPhotoResolutionDialog() }
        btnVideoQuality.setOnClickListener { toggleVideoQuality() }
        btnEvHide.setOnClickListener {
            // 仅收起滑条，曝光补偿值仍然生效；点滤镜标题行的 EV 徽标恢复。
            evBarVisible = false
            applyBottomUi()
        }
        evRestoreBadge.setOnClickListener {
            evBarVisible = true
            applyBottomUi()
        }
        updateSettingsAvailability()
    }

    private fun updateThresholdLabels() {
        labelPeakingThreshold.text = getString(
            R.string.settings_peaking_threshold_value, peakingThresholdPercent
        )
        labelZebraThreshold.text = getString(
            R.string.settings_zebra_threshold_value, zebraThresholdPercent
        )
        sliderPeakingThreshold.isEnabled = useGl && !simpleMode && peakingEnabled
        sliderZebraThreshold.isEnabled = useGl && !simpleMode && zebraEnabled
    }

    private fun setupBottomControls() {
        btnFlash.setOnClickListener { onFlashClicked() }
        btnTimer.setOnClickListener { onTimerClicked() }
        // 顶部分辨率胶囊：拍照模式弹出独立比例下拉；录像模式进入视频档位设置。
        photoResolutionPill.setOnClickListener {
            if (mode == CaptureMode.VIDEO) openSettings() else showAspectMenu()
        }
        btnSettings.setOnClickListener { openSettings() }
        btnSwitchCamera.setOnClickListener { onSwitchCameraClicked() }
        galleryCard.setOnClickListener { openGallery() }
        btnPro.setOnClickListener { setProOpen(!proOpen) }
        btnShutter.setOnClickListener { onShutterClicked() }
        modePhoto.setOnClickListener { setMode(CaptureMode.PHOTO) }
        modeVideo.setOnClickListener { setMode(CaptureMode.VIDEO) }
        btnRetry.setOnClickListener {
            errorContainer.isVisible = false
            cameraReady = false
            btnShutter.busy = true
            engine.retry()
        }
        btnErrorSettings.setOnClickListener { MediaPermissions.openAppSettings(this) }
        btnGrantPermission.setOnClickListener {
            if (hasCameraPermission()) {
                permissionContainer.isVisible = false
                startCameraIfPossible()
                return@setOnClickListener
            }
            if (permissionRequestedBefore() &&
                !ActivityCompat.shouldShowRequestPermissionRationale(
                    this, Manifest.permission.CAMERA
                )
            ) {
                MediaPermissions.openAppSettings(this)
            } else {
                requestCameraPermissions()
            }
        }
        btnPermissionSettings.setOnClickListener { MediaPermissions.openAppSettings(this) }
        // 同一个进度卡同时服务 `_LUT` 与 `_AI` 副本，取消时两者都尝试终止。
        btnCancelBake.setOnClickListener {
            engine.cancelLutBake()
            engine.cancelAiEnhance()
        }
        btnCancelAuto.setOnClickListener { engine.cancelAutoOptimize() }

        btnStealth.setOnClickListener { enterStealthMode() }
        btnShutter.onZoomStart = {
            zoomScale = engine.currentZoomRatio()
            showZoomBadge()
        }
        btnShutter.onZoom = { delta -> zoomByDelta(delta) }
        btnShutter.onZoomEnd = {
            mainHandler.removeCallbacks(zoomHideRunnable)
            mainHandler.postDelayed(zoomHideRunnable, 700L)
        }
        zoomDetector = ScaleGestureDetector(
            this,
            object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
                override fun onScaleBegin(detector: ScaleGestureDetector): Boolean {
                    wasZooming = true
                    return true
                }

                override fun onScale(detector: ScaleGestureDetector): Boolean {
                    zoomByFactor(detector.scaleFactor)
                    return true
                }
            }
        )
        val stealthTapDetector = GestureDetector(
            this,
            object : GestureDetector.SimpleOnGestureListener() {
                override fun onDoubleTap(e: MotionEvent): Boolean {
                    exitStealthMode()
                    return true
                }
            }
        )
        stealthCatcher.setOnTouchListener { _, event ->
            stealthTapDetector.onTouchEvent(event)
            true
        }

        val previewTouch = View.OnTouchListener { view, event ->
            zoomDetector.onTouchEvent(event)
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downX = event.x
                    downY = event.y
                    downTime = event.eventTime
                    focusLongX = event.x
                    focusLongY = event.y
                    focusViewWidth = view.width.coerceAtLeast(1)
                    focusViewHeight = view.height.coerceAtLeast(1)
                    focusLockTriggered = false
                    wasZooming = false
                    mainHandler.removeCallbacks(focusLongPressRunnable)
                    mainHandler.postDelayed(focusLongPressRunnable, 480L)
                    true
                }
                MotionEvent.ACTION_POINTER_DOWN -> {
                    mainHandler.removeCallbacks(focusLongPressRunnable)
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    if (hypot(event.x - focusLongX, event.y - focusLongY) > dp(24)) {
                        mainHandler.removeCallbacks(focusLongPressRunnable)
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    mainHandler.removeCallbacks(focusLongPressRunnable)
                    val dx = event.x - downX
                    val dy = event.y - downY
                    if (!focusLockTriggered && !wasZooming &&
                        event.eventTime - downTime < 600L &&
                        hypot(dx, dy) < dp(18).toFloat()
                    ) {
                        // 轻点：解锁上一次长按锁定，并在新位置重新对焦。
                        overlay.showFocus(event.x, event.y, locked = false)
                        engine.focusAt(event.x, event.y, view.width, view.height)
                    }
                    focusLockTriggered = false
                    wasZooming = false
                    true
                }
                MotionEvent.ACTION_CANCEL -> {
                    mainHandler.removeCallbacks(focusLongPressRunnable)
                    focusLockTriggered = false
                    wasZooming = false
                    true
                }
                else -> true
            }
        }
        glPreview.setOnTouchListener(previewTouch)
        previewFallback.setOnTouchListener(previewTouch)
    }

    // ---------------------------------------------------------------------
    // 平化 Log 模拟与 Log 还原工具
    // ---------------------------------------------------------------------

    /** 构建模拟 Log 曲线 Chip（S-Log3 / V-Log / LogC / HLG）；关闭平化时禁用。 */
    private fun setupLogProfileChips() {
        logProfileGroup.removeAllViews()
        for (profile in LOG_PROFILES) {
            val chip = Chip(this).apply {
                id = View.generateViewId()
                text = profile.displayName
                isCheckable = true
                tag = profile.name
                isChecked = profile == logProfile
            }
            chip.setOnClickListener { selectLogProfile(profile) }
            logProfileGroup.addView(chip)
        }
        updateLogProfileAvailability()
    }

    private fun refreshLogProfileChipChecks() {
        for (index in 0 until logProfileGroup.childCount) {
            val chip = logProfileGroup.getChildAt(index) as? Chip ?: continue
            chip.isChecked = chip.tag == logProfile.name
        }
    }

    private fun selectLogProfile(profile: LogProfile) {
        if (isRecordingUi || profile == logProfile) {
            updateLogProfileAvailability()
            return
        }
        logProfile = profile
        settingsStore.logProfileName = profile.name
        // LUT 生成放在后台线程；生成期间 GL 继续用通用平化，不阻塞预览。
        refreshFlattenLut()
        if (!flattenEnabled) {
            showMessage(getString(R.string.settings_log_profile_requires_flatten))
        }
    }

    private fun updateLogProfileAvailability() {
        val enabled = flattenEnabled && !simpleMode && !isRecordingUi
        logProfileGroup.isEnabled = enabled
        logProfileGroup.alpha = if (enabled) 1f else 0.45f
        for (index in 0 until logProfileGroup.childCount) {
            logProfileGroup.getChildAt(index).isEnabled = enabled
        }
    }

    /**
     * 后台生成当前曲线的平化 LUT；关闭平化时释放引用。冷启动/切换曲线均不阻塞 UI。
     * 生成失败时保留通用着色器平化作为降级路径。
     */
    private fun refreshFlattenLut() {
        flattenLutJob?.cancel()
        flattenLutJob = null
        if (!flattenEnabled) {
            flattenLut = null
            glPreview.setFlattenLut(null)
            engine.setFlattenLut(null)
            return
        }
        val profile = logProfile
        flattenLutJob = lifecycleScope.launch {
            val lut = withContext(Dispatchers.Default) {
                runCatching { logFlattenCatalog.flattenLut(profile) }.getOrNull()
            }
            if (!isAlive() || profile != logProfile) return@launch
            flattenLut = lut
            glPreview.setFlattenLut(lut)
            engine.setFlattenLut(lut)
        }
    }

    // ---------------------------------------------------------------------
    // 拍摄后 AutoGrade 3 条建议
    // ---------------------------------------------------------------------

    private fun setupAutoGradePanel() {
        autoGradeCard.isVisible = false
        btnCloseAutoGrade.setOnClickListener { hideAutoGradePanel() }
        btnAutoGradeGallery.setOnClickListener {
            hideAutoGradePanel()
            openGallery()
        }
    }

    private fun hideAutoGradePanel() {
        autoGradeJob?.cancel()
        autoGradeJob = null
        autoGradeCard.isVisible = false
        autoGradeList.removeAllViews()
        autoGradeStatus.isVisible = false
        autoGradeScroll.isVisible = false
    }

    private fun showAutoGradeLoading() {
        autoGradeList.removeAllViews()
        autoGradeStatus.text = getString(R.string.auto_grade_loading)
        autoGradeStatus.isVisible = true
        autoGradeScroll.isVisible = false
        autoGradeCard.isVisible = true
    }

    /**
     * 拍摄完成后分析降采样图（最长边 1024）。整个流程 3 秒超时、可取消；
     * 解码在 IO、统计在 Default，主线程只更新建议卡片。关闭开关或简单模式下直接跳过。
     */
    private fun maybeStartAutoGrade(uri: Uri) {
        if (!autoGradeEnabled || simpleMode || !isAlive()) return
        autoGradeJob?.cancel()
        autoGradeJob = lifecycleScope.launch {
            showAutoGradeLoading()
            val job = coroutineContext[Job]
            var failureText: String? = null
            val result: AutoGradeResult? = try {
                withTimeout(AUTO_GRADE_TIMEOUT_MS) {
                    analyzeCapturedPhoto(uri)
                }
            } catch (e: TimeoutCancellationException) {
                failureText = getString(R.string.auto_grade_timeout)
                null
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "拍摄后自动调色分析失败", e)
                failureText = getString(R.string.auto_grade_failed)
                null
            }
            if (!isAlive() || !autoGradeEnabled || simpleMode) return@launch
            val suggestions = result?.suggestions.orEmpty()
            if (suggestions.isEmpty()) {
                autoGradeList.removeAllViews()
                autoGradeScroll.isVisible = false
                autoGradeStatus.text = failureText ?: getString(R.string.auto_grade_empty)
                autoGradeStatus.isVisible = true
                autoGradeCard.isVisible = true
            } else {
                showAutoGradeSuggestions(suggestions)
            }
            if (autoGradeJob === job) autoGradeJob = null
        }
    }

    private suspend fun analyzeCapturedPhoto(uri: Uri): AutoGradeResult? {
        // 使用 withTimeout 子作用域的 Job 判断取消/超时，确保 CPU 统计能及时中止。
        val analysisJob = coroutineContext[Job]
        val sample = withContext(Dispatchers.IO) {
            var bitmap: Bitmap? = null
            try {
                bitmap = PhotoPostProcessor.decodeSampled(
                    this@CameraActivity, uri, AUTO_GRADE_MAX_DIMENSION
                )
                val source = bitmap ?: return@withContext null
                val width = source.width
                val height = source.height
                if (width <= 0 || height <= 0) return@withContext null
                val pixels = IntArray(width * height)
                source.getPixels(pixels, 0, width, 0, 0, width, height)
                val metadata = readSharedMetadata(uri)
                AutoGradeSample(pixels, width, height, metadata)
            } finally {
                bitmap?.recycle()
            }
        } ?: return null
        if (analysisJob?.isActive == false) return null
        return withContext(Dispatchers.Default) {
            AutoGradeEngine.analyze(
                pixels = sample.pixels,
                width = sample.width,
                height = sample.height,
                metadata = sample.metadata,
                isCancelled = { analysisJob?.isActive == false }
            )
        }
    }

    /** 把相机侧 LC_META 转成 shared 的元数据模型，供 AutoGrade 的 EXIF 先验使用。 */
    private fun readSharedMetadata(uri: Uri): SharedCaptureMetadata? {
        val meta = try {
            ExifMetaStore.read(this, uri)
        } catch (e: Exception) {
            Log.w(TAG, "读取拍摄信息失败（自动建议将仅使用图像统计）", e)
            null
        } ?: return null
        return SharedCaptureMetadata(
            capturedAt = meta.capturedAt,
            device = meta.device,
            lens = meta.lens,
            iso = meta.iso,
            shutterNs = meta.shutterNs,
            aperture = meta.aperture,
            focalLengthMm = meta.focalLengthMm,
            zoomRatio = meta.zoomRatio,
            whiteBalanceKelvin = meta.whiteBalanceKelvin,
            exposureCompensation = meta.exposureCompensation,
            flash = meta.flash,
            focusDistance = meta.focusDistance,
            width = meta.width,
            height = meta.height,
            orientation = meta.orientation,
            gps = meta.gps?.let {
                com.lumacraft.shared.metadata.GpsLocation(it.latitude, it.longitude)
            },
            lut = meta.lut,
            flatProfile = meta.flatProfile,
            gyroCsv = meta.gyroCsv,
            app = meta.app
        )
    }

    private fun showAutoGradeSuggestions(suggestions: List<StyleSuggestion>) {
        autoGradeList.removeAllViews()
        autoGradeStatus.isVisible = false
        autoGradeScroll.isVisible = true
        for (suggestion in suggestions.take(AutoGradeEngine.SUGGESTION_COUNT)) {
            autoGradeList.addView(buildSuggestionCard(suggestion))
        }
        autoGradeCard.isVisible = true
    }

    private fun buildSuggestionCard(suggestion: StyleSuggestion): View {
        val confidence = (suggestion.score.coerceIn(0f, 1f) * 100f)
            .roundToInt().coerceIn(1, 97)
        val card = MaterialCardView(this).apply {
            layoutParams = LinearLayout.LayoutParams(dp(232), ViewGroup.LayoutParams.WRAP_CONTENT)
                .apply { marginEnd = dp(8) }
            radius = dp(12).toFloat()
            strokeWidth = dp(1)
            setStrokeColor(ContextCompat.getColor(context, R.color.lc_outline))
            setCardBackgroundColor(ContextCompat.getColor(context, R.color.lc_surface_elevated))
            isClickable = true
            isFocusable = true
            contentDescription = getString(
                R.string.cd_auto_grade_card,
                suggestion.name,
                getString(R.string.auto_grade_confidence, confidence)
            )
            setOnClickListener {
                hideAutoGradePanel()
                openGallery()
            }
        }
        val content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(10), dp(8), dp(10), dp(8))
        }
        val title = TextView(this).apply {
            text = getString(
                R.string.auto_grade_confidence,
                confidence
            ).let { "${suggestion.name} · $it" }
            setTextColor(ContextCompat.getColor(context, R.color.lc_text_primary))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
            typeface = android.graphics.Typeface.DEFAULT_BOLD
        }
        val category = TextView(this).apply {
            text = suggestion.category
            setTextColor(ContextCompat.getColor(context, R.color.lc_cyan))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
        }
        val reason = TextView(this).apply {
            text = suggestion.reasons.joinToString("；")
            setTextColor(ContextCompat.getColor(context, R.color.lc_text_secondary))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 11f)
            maxLines = 4
            ellipsize = TextUtils.TruncateAt.END
            setPadding(0, dp(4), 0, 0)
        }
        content.addView(title)
        content.addView(category)
        content.addView(reason)
        card.addView(content)
        return card
    }

    private data class AutoGradeSample(
        val pixels: IntArray,
        val width: Int,
        val height: Int,
        val metadata: SharedCaptureMetadata?
    )

    private fun setProOpen(open: Boolean) {
        if (open && (!cameraReady || previewOnly || isRecordingUi)) return
        if (open) cancelCountdown()
        proOpen = open
        if (open) updateProEnabledStates()
        applyBottomUi()
    }

    private fun openSettings() {
        cancelCountdown()
        if (isRecordingUi) {
            showMessage(getString(R.string.recording_busy))
            return
        }
        hideAutoGradePanel()
        settingsContainer.isVisible = true
    }

    private fun closeSettings() {
        settingsContainer.isVisible = false
    }

    private fun onFlashClicked() {
        if (!isAlive()) return
        if (!engine.hasFlash()) {
            showMessage(getString(R.string.flash_unavailable))
            return
        }
        if (mode == CaptureMode.VIDEO) {
            val next = !engine.isTorchOn()
            engine.setTorch(next)
            updateFlashIcon()
            return
        }
        flashMode = when (flashMode) {
            ImageCapture.FLASH_MODE_OFF -> ImageCapture.FLASH_MODE_AUTO
            ImageCapture.FLASH_MODE_AUTO -> ImageCapture.FLASH_MODE_ON
            else -> ImageCapture.FLASH_MODE_OFF
        }
        settingsStore.flashMode = flashMode
        engine.setFlashMode(flashMode)
        updateFlashIcon()
        showMessage(
            getString(
                when (flashMode) {
                    ImageCapture.FLASH_MODE_OFF -> R.string.flash_mode_off
                    ImageCapture.FLASH_MODE_AUTO -> R.string.flash_mode_auto
                    else -> R.string.flash_mode_on
                }
            )
        )
    }

    private fun onTimerClicked() {
        timerSeconds = when (timerSeconds) {
            0 -> 3
            3 -> 10
            else -> 0
        }
        settingsStore.timerSeconds = timerSeconds
        updateTimerIcon()
        showMessage(
            if (timerSeconds == 0) {
                getString(R.string.timer_off)
            } else {
                getString(R.string.timer_seconds, timerSeconds)
            }
        )
    }

    private fun onSwitchCameraClicked() {
        if (isRecordingUi || !cameraReady) return
        if (photoCaptureBusy) {
            showMessage(getString(R.string.capture_in_progress))
            return
        }
        cancelCountdown()
        val next = if (engine.lensFacing == CameraSelector.LENS_FACING_BACK) {
            CameraSelector.LENS_FACING_FRONT
        } else {
            CameraSelector.LENS_FACING_BACK
        }
        showMessage(getString(R.string.camera_switching))
        engine.switchLens(next)
    }

    private fun openGallery() {
        val uri = latestMediaUri
            ?: settingsStore.lastMediaUri?.let { runCatching { Uri.parse(it) }.getOrNull() }
        val galleryIntent = if (uri != null) {
            InteropContract.viewInGalleryIntent(uri)
        } else {
            InteropContract.openGalleryLatestIntent()
        }
        if (InteropContract.isGalleryInstalled(this) &&
            InteropContract.canResolve(this, galleryIntent)
        ) {
            try {
                startActivity(galleryIntent)
                return
            } catch (e: Exception) {
                // 继续尝试系统 ACTION_VIEW。
            }
        }
        if (uri == null) {
            showMessage(getString(R.string.gallery_empty))
            return
        }
        val mime = try {
            contentResolver.getType(uri)
        } catch (e: Exception) {
            null
        } ?: "image/*"
        val viewIntent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, mime)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        try {
            startActivity(viewIntent)
        } catch (e: Exception) {
            showMessage(getString(R.string.gallery_unavailable))
        }
    }

    private fun setMode(newMode: CaptureMode) {
        if (mode == newMode) return
        cancelCountdown()
        if (photoCaptureBusy) {
            showMessage(getString(R.string.capture_in_progress))
            return
        }
        if (isRecordingUi || (::engine.isInitialized && engine.isRecording)) {
            showMessage(getString(R.string.recording_busy))
            return
        }
        mode = newMode
        if (newMode == CaptureMode.PHOTO && ::engine.isInitialized && engine.isTorchOn()) {
            engine.setTorch(false)
        }
        engine.setMode(newMode)
        updateModeUi()
        // AI 增强只在拍照模式生效；切换模式后立即同步给引擎，避免录像期间误生成副本。
        updateEngineBakeLut()
        refreshControls()
        updateAssistAvailability()
        if (newMode == CaptureMode.VIDEO) {
            ensureAudioPermission()
            if (!videoLutHintShown && !simpleMode && selectedPreset?.isIdentity == false) {
                videoLutHintShown = true
                showMessage(getString(R.string.lut_video_preview_only_hint))
            }
        }
    }

    private fun onShutterClicked() {
        if (!isAlive()) return
        if (!cameraReady || previewOnly) {
            showMessage(getString(R.string.camera_preview_only))
            return
        }
        if (mode == CaptureMode.PHOTO) {
            if (isRecordingUi || countdownJob?.isActive == true) return
            hideAutoGradePanel()
            if (timerSeconds > 0) {
                startCountdown()
            } else {
                photoCaptureBusy = true
                btnShutter.busy = true
                refreshControls()
                engine.takePhoto()
            }
        } else {
            if (engine.isRecording) {
                btnShutter.busy = true
                engine.stopRecording()
            } else {
                if (!hasPermission(Manifest.permission.RECORD_AUDIO)) {
                    pendingRecordAfterAudio = true
                    audioPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
                    return
                }
                btnShutter.busy = true
                engine.startRecording()
            }
        }
    }

    private fun ensureAudioPermission() {
        if (!hasPermission(Manifest.permission.RECORD_AUDIO)) {
            audioPermissionLauncher.launch(Manifest.permission.RECORD_AUDIO)
        }
    }

    private fun startCountdown() {
        cancelCountdown()
        btnShutter.busy = true
        countdownJob = lifecycleScope.launch {
            try {
                for (remaining in timerSeconds downTo 1) {
                    countdown.text = remaining.toString()
                    countdown.isVisible = true
                    delay(1000L)
                }
                countdown.text = getString(R.string.countdown_go)
                delay(220L)
                countdown.isVisible = false
                if (isAlive() && cameraReady && !previewOnly) {
                    hideAutoGradePanel()
                    photoCaptureBusy = true
                    btnShutter.busy = true
                    refreshControls()
                    engine.takePhoto()
                } else {
                    btnShutter.busy = false
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                btnShutter.busy = false
                showMessage(getString(R.string.photo_error_unknown))
            }
        }
    }

    private fun cancelCountdown() {
        countdownJob?.cancel()
        countdownJob = null
        countdown.isVisible = false
        if (!isRecordingUi && !photoCaptureBusy && ::btnShutter.isInitialized) {
            btnShutter.busy = false
        }
    }

    override fun onCapabilitiesReady(report: ManualCapabilityReport) {
        if (!isAlive()) return
        currentCaps = report.caps
        currentReport = report
        manualSettings = report.settings
        settingsStore.saveManualSettings(manualSettings)
        ensurePhotoAspectApplied()
        updateProPanel(report)
        buildAntiBandingChips(report.antiBandingModes)
        setSwitchSilently(
            switchStabilization,
            report.settings.videoStabilizationMode ==
                CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
        )
        updateSettingsAvailability()
        updatePhotoResolutionButton()
        updateVideoQualityButton()
        refreshControls()
    }

    override fun onCameraReady(caps: DeviceCapabilities, previewOnly: Boolean) {
        if (!isAlive()) return
        currentCaps = caps
        cameraReady = true
        this.previewOnly = previewOnly
        permissionContainer.isVisible = false
        errorContainer.isVisible = false
        photoCaptureBusy = false
        btnShutter.busy = false
        updateSettingsAvailability()
        updateProEnabledStates()
        updateAssistAvailability()
        updateCapabilityBadge()
        updatePhotoResolutionButton()
        updateVideoQualityButton()
        updateFlashIcon()
        refreshControls()
        if (previewOnly) showMessage(getString(R.string.camera_preview_only))
    }

    override fun onCameraError(error: CameraErrorInfo) {
        if (!isAlive()) return
        cameraReady = false
        previewOnly = false
        photoCaptureBusy = false
        btnShutter.busy = false
        cancelCountdown()
        setRecordingUi(false)
        errorTitle.text = error.title
        errorMessage.text = error.message
        btnErrorSettings.isVisible = error.permissionRelated
        permissionContainer.isVisible = false
        errorContainer.isVisible = true
        refreshControls()
    }

    override fun onManualSettingsApplied(report: ManualCapabilityReport) {
        if (!isAlive()) return
        currentReport = report
        currentCaps = report.caps
        manualSettings = report.settings
        settingsStore.saveManualSettings(manualSettings)
        updateProPanel(report)
        refreshAntiBandingChecks()
        setSwitchSilently(
            switchStabilization,
            report.settings.videoStabilizationMode ==
                CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
        )
        updateSettingsAvailability()
        refreshControls()
    }

    override fun onInfo(message: String) {
        if (!isAlive()) return
        showMessage(message)
    }

    override fun onPhotoSaved(uri: Uri) {
        if (!isAlive()) return
        photoCaptureBusy = false
        btnShutter.busy = false
        latestMediaUri = uri
        settingsStore.lastMediaUri = uri.toString()
        refreshGalleryThumbnail()
        refreshControls()
        showMessage(getString(R.string.photo_saved))
        maybeStartAutoGrade(uri)
    }

    override fun onPhotoFailed(message: String) {
        if (!isAlive()) return
        photoCaptureBusy = false
        btnShutter.busy = false
        refreshControls()
        showMessage(message)
    }

    override fun onLutBakeStarted() {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = true
        bakeProgress.progress = 0
        bakeProgressText.text = getString(R.string.lut_bake_progress, 0)
    }

    override fun onLutBakeProgress(progress: Float) {
        if (!isAlive()) return
        val percent = (progress.coerceIn(0f, 1f) * 100f).roundToInt()
        bakeProgress.progress = percent
        bakeProgressText.text = getString(R.string.lut_bake_progress, percent)
    }

    override fun onLutBakeSaved(uri: Uri) {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = false
        latestMediaUri = uri
        settingsStore.lastMediaUri = uri.toString()
        refreshGalleryThumbnail()
        showMessage(getString(R.string.lut_bake_saved))
    }

    override fun onLutBakeFailed(message: String) {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = false
        showMessage(message)
    }

    override fun onLutBakeCancelled() {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = false
        showMessage(getString(R.string.lut_bake_cancelled))
    }

    override fun onAutoOptimizeStarted() {
        if (!isAlive()) return
        autoProgressContainer.isVisible = true
        autoProgress.progress = 0
        autoProgressText.text = getString(R.string.auto_optimize_progress, 0)
    }

    override fun onAutoOptimizeProgress(progress: Float) {
        if (!isAlive()) return
        val percent = (progress.coerceIn(0f, 1f) * 100f).roundToInt()
        autoProgress.progress = percent
        autoProgressText.text = getString(R.string.auto_optimize_progress, percent)
    }

    override fun onAutoOptimizeSaved(uri: Uri) {
        if (!isAlive()) return
        autoProgressContainer.isVisible = false
        latestMediaUri = uri
        settingsStore.lastMediaUri = uri.toString()
        refreshGalleryThumbnail()
        showMessage(getString(R.string.auto_optimize_saved))
    }

    override fun onAutoOptimizeFailed(message: String) {
        if (!isAlive()) return
        autoProgressContainer.isVisible = false
        showMessage(message)
    }

    override fun onAutoOptimizeCancelled() {
        if (!isAlive()) return
        autoProgressContainer.isVisible = false
        showMessage(getString(R.string.auto_optimize_cancelled))
    }

    override fun onAiEnhanceStarted() {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = true
        bakeProgress.progress = 0
        bakeProgressText.text = getString(R.string.ai_enhance_progress, 0)
    }

    override fun onAiEnhanceProgress(progress: Float) {
        if (!isAlive()) return
        val percent = (progress.coerceIn(0f, 1f) * 100f).roundToInt()
        bakeProgress.progress = percent
        bakeProgressText.text = getString(R.string.ai_enhance_progress, percent)
    }

    override fun onAiEnhanceSaved(uri: Uri) {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = false
        latestMediaUri = uri
        settingsStore.lastMediaUri = uri.toString()
        refreshGalleryThumbnail()
        showMessage(getString(R.string.ai_enhance_saved))
    }

    override fun onAiEnhanceFailed(message: String) {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = false
        showMessage(message)
    }

    override fun onAiEnhanceCancelled() {
        if (!isAlive()) return
        bakeProgressContainer.isVisible = false
        showMessage(getString(R.string.ai_enhance_cancelled))
    }

    override fun onRecordingStarted() {
        if (!isAlive()) return
        setRecordingUi(true)
        showMessage(getString(R.string.recording_started))
    }

    override fun onRecordingStopped(uri: Uri?) {
        if (!isAlive()) return
        setRecordingUi(false)
        if (uri != null) {
            latestMediaUri = uri
            settingsStore.lastMediaUri = uri.toString()
            refreshGalleryThumbnail()
        }
        showMessage(getString(R.string.recording_stopped))
    }

    override fun onRecordingFailed(message: String) {
        if (!isAlive()) return
        setRecordingUi(false)
        showMessage(message)
    }

    override fun onFocusResult(success: Boolean) {
        // 对焦失败由 Engine 的 onInfo 提示；此处保留回调以便后续绘制成功动效。
    }

    override fun onGlReady() {
        if (!isAlive()) return
        applyAssistSettings()
        // 第二次及以后收到 onGlReady，说明 EGL 上下文重建（旧 Surface 已失效），
        // 需要重建 CameraX 用例以获得新的 SurfaceRequest。
        if (glReadyNotified && cameraReady) {
            engine.rebindPreview()
        }
        glReadyNotified = true
    }

    override fun onGlUnavailable(reason: String) {
        if (!isAlive()) return
        glFailed = true
        useGl = false
        glPreview.isVisible = false
        if (glResumed) {
            glPreview.releaseGl()
            glPreview.onPause()
            glResumed = false
        }
        previewFallback.isVisible = true
        glPreview.setSceneSamplingEnabled(false)
        aiFilterChip.isVisible = false
        engine.setFrameStatsProvider(null)
        histogram.isVisible = false
        updateCapabilityBadge()
        updateAssistAvailability()
        showMessage(getString(R.string.lut_runtime_fallback))
        engine.rebindPreview()
    }

    override fun onLutUploadFailed(reason: String) {
        if (!isAlive()) return
        glPreview.setLut(null, 0f)
        showMessage(getString(R.string.lut_preview_upload_failed, reason))
    }

    override fun onHistogram(luma: IntArray, red: IntArray, green: IntArray, blue: IntArray) {
        if (!isAlive() || !histogram.isVisible) return
        histogram.setHistogram(luma, red, green, blue)
    }

    private fun setRecordingUi(active: Boolean) {
        if (!active) btnShutter.busy = false
        if (isRecordingUi == active) {
            if (!active) stopRecordingTimer()
            refreshControls()
            return
        }
        isRecordingUi = active
        btnShutter.busy = false
        btnShutter.recording = active
        if (active) {
            hideAutoGradePanel()
            setProOpen(false)
            startRecordingTimer()
        } else {
            stopRecordingTimer()
        }
        refreshControls()
        updateAssistAvailability()
    }

    private fun startRecordingTimer() {
        stopRecordingTimer()
        recordingStartedAtMs = SystemClock.elapsedRealtime()
        recordingTimer.isVisible = true
        recordingTimer.contentDescription = getString(R.string.recording_timer_cd)
        recordingTimer.text = getString(
            R.string.recording_timer_format, formatDuration(0L)
        )
        val runnable = object : Runnable {
            override fun run() {
                if (!isRecordingUi || !isAlive()) return
                val elapsed = SystemClock.elapsedRealtime() - recordingStartedAtMs
                recordingTimer.text = getString(
                    R.string.recording_timer_format, formatDuration(elapsed)
                )
                mainHandler.postDelayed(this, 500L)
            }
        }
        recordingTimerRunnable = runnable
        mainHandler.post(runnable)
    }

    private fun stopRecordingTimer() {
        recordingTimerRunnable?.let { mainHandler.removeCallbacks(it) }
        recordingTimerRunnable = null
        recordingTimer.isVisible = false
    }

    private fun formatDuration(elapsedMs: Long): String {
        val totalSeconds = (elapsedMs.coerceAtLeast(0L) / 1000L)
        val hours = totalSeconds / 3600L
        val minutes = (totalSeconds % 3600L) / 60L
        val seconds = totalSeconds % 60L
        return String.format(Locale.US, "%02d:%02d:%02d", hours, minutes, seconds)
    }

    private fun updateModeUi() {
        val photoSelected = mode == CaptureMode.PHOTO
        modePhoto.setBackgroundResource(
            if (photoSelected) R.drawable.bg_mode_selected else 0
        )
        modeVideo.setBackgroundResource(
            if (photoSelected) 0 else R.drawable.bg_mode_selected
        )
        modePhoto.setTextColor(
            ContextCompat.getColor(
                this, if (photoSelected) R.color.lc_cyan else R.color.lc_text_secondary
            )
        )
        modeVideo.setTextColor(
            ContextCompat.getColor(
                this, if (photoSelected) R.color.lc_text_secondary else R.color.lc_cyan
            )
        )
        btnShutter.videoMode = mode == CaptureMode.VIDEO
        btnShutter.recording = isRecordingUi
        updateShutterDescription()
        updateFlashIcon()
        glPreview.setSceneSamplingEnabled(
            useGl && !simpleMode && aiFilterEnabled && mode == CaptureMode.PHOTO
        )
        applyBottomUi()
        updatePreviewAspect()
    }

    private fun updateShutterDescription() {
        btnShutter.contentDescription = getString(
            when {
                isRecordingUi -> R.string.cd_shutter_stop
                mode == CaptureMode.VIDEO -> R.string.cd_shutter_record
                else -> R.string.cd_shutter_photo
            }
        )
    }

    private fun refreshControls() {
        val ready = cameraReady && !previewOnly
        val idle = !isRecordingUi && !photoCaptureBusy
        btnShutter.isEnabled = isRecordingUi || (ready && !photoCaptureBusy)
        btnShutter.videoMode = mode == CaptureMode.VIDEO
        btnShutter.recording = isRecordingUi
        updateShutterDescription()
        btnPro.isEnabled = ready && idle
        modePhoto.isEnabled = ready && idle
        modeVideo.isEnabled = ready && idle
        btnSwitchCamera.isEnabled = ready && idle
        btnSettings.isEnabled = idle
        btnTimer.isEnabled = idle
        galleryCard.isEnabled = idle
        btnFlash.isEnabled = cameraReady && engine.hasFlash() && !photoCaptureBusy
        val dim = 0.45f
        btnSettings.alpha = if (idle) 1f else dim
        btnTimer.alpha = if (idle) 1f else dim
        btnSwitchCamera.alpha = if (ready && idle) 1f else dim
        btnPro.alpha = if (ready && idle) 1f else dim
        btnFlash.alpha = if (btnFlash.isEnabled) 1f else dim
        galleryCard.alpha = if (idle) 1f else dim
        modePhoto.alpha = if (ready && idle) 1f else dim
        modeVideo.alpha = if (ready && idle) 1f else dim
        updateProEnabledStates()
        updateSettingsAvailability()
        updateAssistAvailability()
    }

    private fun updateFlashIcon() {
        if (!::engine.isInitialized) return
        val iconRes: Int
        val descriptionRes: Int
        if (mode == CaptureMode.VIDEO) {
            val torchOn = engine.isTorchOn()
            iconRes = if (torchOn) R.drawable.ic_flash_on else R.drawable.ic_flash_off
            descriptionRes = if (torchOn) R.string.torch_on else R.string.flash_mode_off
        } else {
            when (flashMode) {
                ImageCapture.FLASH_MODE_OFF -> {
                    iconRes = R.drawable.ic_flash_off
                    descriptionRes = R.string.flash_mode_off
                }
                ImageCapture.FLASH_MODE_ON -> {
                    iconRes = R.drawable.ic_flash_on
                    descriptionRes = R.string.flash_mode_on
                }
                else -> {
                    iconRes = R.drawable.ic_flash_auto
                    descriptionRes = R.string.flash_mode_auto
                }
            }
        }
        btnFlash.setImageResource(iconRes)
        btnFlash.contentDescription = getString(descriptionRes)
    }

    private fun updateTimerIcon() {
        btnTimer.imageTintList = ColorStateList.valueOf(
            ContextCompat.getColor(
                this, if (timerSeconds > 0) R.color.lc_cyan else R.color.lc_text_primary
            )
        )
        btnTimer.contentDescription = if (timerSeconds > 0) {
            getString(R.string.timer_seconds, timerSeconds)
        } else {
            getString(R.string.timer_off)
        }
    }

    private fun updateAssistAvailability() {
        val glAvailable = useGl && !simpleMode && !isRecordingUi
        switchHistogram.isEnabled = glAvailable
        switchPeaking.isEnabled = glAvailable
        switchZebra.isEnabled = glAvailable
        // 无 GL/简单模式下显示为关闭，但保留用户偏好；恢复可用后自动回显。
        setSwitchSilently(switchHistogram, histogramEnabled && useGl && !simpleMode)
        setSwitchSilently(switchPeaking, peakingEnabled && useGl && !simpleMode)
        setSwitchSilently(switchZebra, zebraEnabled && useGl && !simpleMode)
        sliderPeakingThreshold.isEnabled = glAvailable && peakingEnabled
        sliderZebraThreshold.isEnabled = glAvailable && zebraEnabled
        switchAiFilter.isEnabled = glAvailable
        if (!glAvailable) {
            glPreview.setSceneSamplingEnabled(false)
        } else {
            glPreview.setSceneSamplingEnabled(
                aiFilterEnabled && mode == CaptureMode.PHOTO
            )
        }
        applyAssistSettings()
    }

    private fun applyAssistSettings() {
        val effective = useGl && !simpleMode
        glPreview.setHistogramEnabled(effective && histogramEnabled)
        glPreview.setPeakingEnabled(effective && peakingEnabled)
        glPreview.setZebraEnabled(effective && zebraEnabled)
        glPreview.setSceneSamplingEnabled(
            effective && aiFilterEnabled && mode == CaptureMode.PHOTO
        )
        // 简单模式不展示平化预览，但保留用户开关，退出后恢复。
        glPreview.setFlattenStrength(if (!simpleMode && flattenEnabled) 1f else 0f)
        glPreview.peakingThreshold = peakingThresholdPercent / 100f
        glPreview.zebraThreshold = zebraThresholdPercent / 100f
        histogram.isVisible = effective && histogramEnabled
    }

    private fun updateSettingsAvailability() {
        val report = currentReport
        val idle = !isRecordingUi
        val advancedEnabled = idle && !simpleMode
        switchGrid.isEnabled = !simpleMode
        switchLevel.isEnabled = overlay.isLevelAvailable && !simpleMode
        switchStabilization.isEnabled = advancedEnabled &&
            report?.stabilizationSupported == true && mode == CaptureMode.VIDEO
        // 陀螺仪 CSV 现在同时支持拍照与录像；硬件防抖仍仅录像（照片由 OIS 自动处理）。
        switchGyro.isEnabled = advancedEnabled && gyroSupported
        switchSaveLutCopy.isEnabled = advancedEnabled && selectedPreset?.isIdentity == false
        switchAutoOptimize.isEnabled = advancedEnabled
        setSwitchSilently(switchAutoOptimize, autoOptimizeEnabled)
        switchFlatten.isEnabled = advancedEnabled
        switchAutoGrade.isEnabled = advancedEnabled
        switchAiFilter.isEnabled = advancedEnabled && useGl
        switchAiLutCopy.isEnabled = advancedEnabled
        setSwitchSilently(switchAiFilter, aiFilterEnabled)
        setSwitchSilently(switchAiLutCopy, aiLutCopyEnabled)
        switchSimple.isEnabled = idle
        simpleLockHint.isVisible = simpleMode
        btnPhotoResolution.isEnabled = advancedEnabled && report != null
        photoAspectGroup.isEnabled = advancedEnabled && report != null
        photoAspectGroup.alpha = if (photoAspectGroup.isEnabled) 1f else 0.5f
        btnVideoQuality.isEnabled = advancedEnabled && currentCaps?.is4kVideoSupported == true
        // 抗闪烁属于拍摄高级项：简单模式与录像中不可改。
        antiBandingChips.values.forEach { it.isEnabled = advancedEnabled }
        setSwitchSilently(
            switchStabilization,
            manualSettings.videoStabilizationMode ==
                CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
        )
        setSwitchSilently(switchGyro, gyroEnabled && gyroSupported)
        updateLogProfileAvailability()
        updatePhotoResolutionButton()
        updateVideoQualityButton()
    }

    private fun updatePhotoResolutionButton() {
        val aspectLabel = getString(photoAspect.labelRes)
        val label = if (photoAspect == PhotoAspect.ORIGINAL) {
            aspectLabel
        } else {
            photoTargetSize?.let {
                "$aspectLabel · ${it.width}×${it.height}"
            } ?: aspectLabel
        }
        btnPhotoResolution.text = getString(
            R.string.settings_button_value,
            getString(R.string.settings_photo_resolution),
            label
        )
        // 顶部胶囊按规范显示“比例 · 百万像素”；原画即设备最高 JPEG。
        val megapixels = photoTargetSize?.let {
            (it.width.toLong() * it.height / 1_000_000.0).roundToInt().coerceAtLeast(1)
        }
        val pillText = when {
            photoAspect == PhotoAspect.ORIGINAL -> getString(R.string.resolution_pill_original)
            megapixels == null -> getString(
                R.string.resolution_pill_format,
                aspectLabel,
                getString(R.string.settings_value_highest)
            )
            else -> getString(
                R.string.resolution_pill_format,
                aspectLabel,
                getString(R.string.resolution_pill_mp, megapixels)
            )
        }
        photoResolutionPill.text = pillText
        photoResolutionPill.contentDescription = getString(R.string.cd_resolution_pill, label)
    }

    private fun updateVideoQualityButton() {
        val caps = currentCaps
        val label = when {
            prefer4k && caps?.is4kVideoSupported == true -> getString(R.string.settings_value_4k)
            caps?.is1080pVideoSupported == true -> getString(R.string.settings_value_1080p)
            else -> getString(R.string.settings_value_auto)
        }
        btnVideoQuality.text = getString(
            R.string.settings_button_value,
            getString(R.string.settings_video_quality),
            label
        )
        // 录像模式下顶部胶囊改为视频档位，避免仍显示照片分辨率造成误解。
        if (mode == CaptureMode.VIDEO) {
            photoResolutionPill.text = getString(
                R.string.resolution_pill_format,
                getString(R.string.mode_video),
                label
            )
            photoResolutionPill.contentDescription =
                getString(R.string.cd_resolution_pill, label)
        }
    }

    private fun updateCapabilityBadge() {
        if (simpleMode) {
            badgeCapability.isVisible = false
            return
        }
        when {
            glFailed -> {
                badgeCapability.text = getString(R.string.lut_runtime_fallback)
                badgeCapability.isVisible = true
            }
            !useGl -> {
                badgeCapability.text = getString(R.string.lut_realtime_unavailable_badge)
                badgeCapability.isVisible = true
            }
            else -> badgeCapability.isVisible = false
        }
    }

    private fun setupPermissionAndError() {
        errorContainer.isVisible = false
        permissionContainer.isVisible = false
        bakeProgressContainer.isVisible = false
        btnErrorSettings.isVisible = false
        btnGrantPermission.isEnabled = true
    }

    private fun requestCameraPermissions() {
        settingsStore.permissionRequestedBefore = true
        val permissions = LinkedHashSet<String>()
        permissions.add(Manifest.permission.CAMERA)
        if (Build.VERSION.SDK_INT <= Build.VERSION_CODES.P) {
            permissions.add(Manifest.permission.WRITE_EXTERNAL_STORAGE)
        }
        permissions.addAll(MediaPermissions.requiredMediaPermissions().toList())
        permissionLauncher.launch(permissions.toTypedArray())
    }

    private fun permissionRequestedBefore(): Boolean = settingsStore.permissionRequestedBefore

    private fun showPermissionOverlay() {
        permissionContainer.isVisible = true
        errorContainer.isVisible = false
        val permanentlyDenied = !hasCameraPermission() &&
            permissionRequestedBefore() &&
            !ActivityCompat.shouldShowRequestPermissionRationale(
                this, Manifest.permission.CAMERA
            )
        btnGrantPermission.text = getString(
            if (permanentlyDenied) R.string.permission_open_settings else R.string.permission_grant
        )
    }

    private fun startCameraIfPossible() {
        if (!isAlive()) return
        if (!hasCameraPermission()) {
            showPermissionOverlay()
            return
        }
        permissionContainer.isVisible = false
        if (cameraReady || errorContainer.isVisible) return
        btnShutter.busy = true
        engine.start()
    }

    /**
     * 简单模式：隐藏专家面板/LUT/辅助叠加，实时预览与拍摄均不套用 LUT；
     * 用户选择与开关偏好原样保留，退出后恢复（不丢失用户此前的 LUT 与辅助设置）。
     */
    private fun applySimpleMode(announce: Boolean = false) {
        if (simpleMode) {
            setProOpen(false)
            // 简单模式不展示拍摄后建议卡，避免覆盖核心控件。
            hideAutoGradePanel()
        }
        // 实时预览与成片参数：简单模式下不应用 LUT/平化，也不生成 LUT 副本。
        if (simpleMode) engine.cancelLutBake()
        val effectiveStrength = if (simpleMode) 0f else lutStrength
        glPreview.setLut(if (simpleMode) null else currentLut, effectiveStrength)
        engine.setMetadataLut(
            if (simpleMode) null else selectedPreset?.id,
            effectiveStrength
        )
        engine.setFlattenStrength(if (!simpleMode && flattenEnabled) 1f else 0f)
        glPreview.setSceneSamplingEnabled(
            useGl && !simpleMode && aiFilterEnabled && mode == CaptureMode.PHOTO
        )
        updateEngineBakeLut()
        // 简易模式与 Harmony 对齐：不生成 _AUTO 副本，退出简易模式后恢复用户开关。
        engine.setAutoOptimizeEnabled(autoOptimizeEnabled && !simpleMode)
        applyOverlayState()
        btnPro.isVisible = !simpleMode
        applyBottomUi()
        updateAssistAvailability()
        updateSettingsAvailability()
        updateCapabilityBadge()
        if (announce) {
            showMessage(
                getString(
                    if (simpleMode) R.string.settings_simple_on else R.string.settings_simple_off
                )
            )
        }
    }

    /** 像系统相机一样，从比例胶囊直接弹出独立比例下拉，不与其他设置混在一起。 */
    private fun showAspectMenu() {
        if (isRecordingUi) {
            showMessage(getString(R.string.recording_busy))
            return
        }
        val popup = PopupMenu(this, photoResolutionPill)
        val sizes = currentReport?.extras?.photoSizes.orEmpty()
        PhotoAspect.entries.forEachIndexed { index, aspect ->
            val prefix = if (aspect == photoAspect) "✓ " else ""
            val ratio = aspect.ratio
            val supported = ratio == null || sizes.any {
                it.longSide >= 1280 && matchesAspect(it, ratio)
            }
            val suffix = if (ratio != null && !supported) "（当前镜头不支持）" else ""
            val item = popup.menu.add(0, index, index, "$prefix${getString(aspect.labelRes)}$suffix")
            item.isEnabled = supported
        }
        popup.setOnMenuItemClickListener { item ->
            val aspect = PhotoAspect.entries.getOrNull(item.itemId)
            if (aspect != null) {
                selectPhotoAspect(aspect, announce = true)
                true
            } else {
                false
            }
        }
        popup.show()
    }

    private fun showPhotoResolutionDialog() {
        val sizes = currentReport?.extras?.photoSizes
            ?.filter { it.longSide >= 1280 }
            ?.take(10)
            .orEmpty()
        val labels = ArrayList<String>(sizes.size + 1)
        labels.add(getString(R.string.settings_resolution_highest))
        for (size in sizes) {
            labels.add(getString(R.string.settings_resolution_size, size.width, size.height))
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.settings_photo_resolution_dialog)
            .setItems(labels.toTypedArray()) { _, which ->
                val selectedSize = if (which == 0) null else sizes[which - 1]
                photoTargetSize = selectedSize?.let { Size(it.width, it.height) }
                photoAspect = selectedSize?.let { size ->
                    PhotoAspect.entries.firstOrNull { aspect ->
                        aspect.ratio != null &&
                            matchesAspect(PreviewSize(size.width, size.height), aspect.ratio)
                    }
                } ?: PhotoAspect.ORIGINAL
                settingsStore.photoTargetWidth = photoTargetSize?.width ?: 0
                settingsStore.photoTargetHeight = photoTargetSize?.height ?: 0
                settingsStore.photoAspectKey = photoAspect.key
                engine.setPhotoTargetSize(photoTargetSize)
                updatePhotoResolutionButton()
                updatePhotoAspectChips()
            }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    private fun setupPhotoAspectChips() {
        photoAspectGroup.removeAllViews()
        photoAspectChipIds.clear()
        photoAspect = PhotoAspect.fromKey(settingsStore.photoAspectKey)

        for (aspect in PhotoAspect.entries) {
            val chip = Chip(this).apply {
                id = View.generateViewId()
                text = getString(aspect.labelRes)
                isCheckable = true
                isClickable = true
                setOnClickListener {
                    selectPhotoAspect(aspect, announce = true)
                }
            }
            photoAspectGroup.addView(chip)
            photoAspectChipIds[aspect] = chip.id
        }

        updatePhotoAspectChips()
    }

    private fun updatePhotoAspectChips() {
        val chipId = photoAspectChipIds[photoAspect] ?: return
        if (photoAspectGroup.checkedChipId != chipId) {
            photoAspectGroup.check(chipId)
        }
    }

    /**
     * 相机能力返回后按当前摄像头重新解析已保存的比例；原画使用设备最高 JPEG。
     * 切换前后摄时两颗摄像头的 JPEG 尺寸集合可能不同，因此不能只解析一次。
     */
    private fun ensurePhotoAspectApplied() {
        val report = currentReport ?: return
        val cameraId = report.caps.cameraId
        val sameCamera = cameraId == photoAspectCameraId

        if (photoAspect == PhotoAspect.ORIGINAL) {
            if (photoTargetSize != null) {
                photoTargetSize = null
                settingsStore.photoTargetWidth = 0
                settingsStore.photoTargetHeight = 0
                engine.setPhotoTargetSizeForNextBind(null)
            }
            settingsStore.photoAspectKey = photoAspect.key
            photoAspectCameraId = cameraId
            updatePhotoResolutionButton()
            updatePhotoAspectChips()
            return
        }

        val ratio = photoAspect.ratio ?: return
        val target = report.extras.photoSizes.asSequence()
            .filter { it.longSide >= 1280 && matchesAspect(it, ratio) }
            .maxByOrNull { it.width.toLong() * it.height }
        if (target == null) {
            // 当前镜头缺少该比例的档位：退回最高分辨率，但保留用户比例以便换回支持的镜头。
            if (photoTargetSize != null) {
                photoTargetSize = null
                settingsStore.photoTargetWidth = 0
                settingsStore.photoTargetHeight = 0
                engine.setPhotoTargetSizeForNextBind(null)
            }
            if (!sameCamera && photoAspectCameraId != null) {
                showMessage(getString(R.string.photo_aspect_unavailable))
            }
            photoAspectCameraId = cameraId
            updatePhotoResolutionButton()
            updatePhotoAspectChips()
            return
        }

        val size = Size(target.width, target.height)
        if (photoTargetSize != size) {
            photoTargetSize = size
            settingsStore.photoTargetWidth = size.width
            settingsStore.photoTargetHeight = size.height
            engine.setPhotoTargetSizeForNextBind(size)
        }
        settingsStore.photoAspectKey = photoAspect.key
        photoAspectCameraId = cameraId
        updatePhotoResolutionButton()
        updatePhotoAspectChips()
    }

    /**
     * 选择拍摄比例：原画使用最高可用分辨率；其他比例从设备支持的拍照尺寸中
     * 选面积最大且比例匹配的档位。设备没有对应档位时保持原选择并提示。
     */
    private fun selectPhotoAspect(aspect: PhotoAspect, announce: Boolean) {
        if (!isAlive() || isRecordingUi) return

        if (aspect == PhotoAspect.ORIGINAL) {
            photoAspect = aspect
            photoTargetSize = null
            settingsStore.photoTargetWidth = 0
            settingsStore.photoTargetHeight = 0
            settingsStore.photoAspectKey = aspect.key
            engine.setPhotoTargetSize(null)
            updatePhotoResolutionButton()
            updatePhotoAspectChips()
            // 若当前在录像模式，保持顶部胶囊显示视频档位。
            updateVideoQualityButton()
            updatePreviewAspect()
            if (announce) {
                showMessage(getString(R.string.photo_aspect_selected, getString(aspect.labelRes)))
            }
            return
        }

        val ratio = aspect.ratio ?: return
        val target = currentReport?.extras?.photoSizes.orEmpty()
            .asSequence()
            .filter { it.longSide >= 1280 && matchesAspect(it, ratio) }
            .maxByOrNull { it.width.toLong() * it.height }
        if (target == null) {
            if (announce) showMessage(getString(R.string.photo_aspect_unavailable))
            updatePhotoAspectChips()
            return
        }

        photoAspect = aspect
        photoTargetSize = Size(target.width, target.height)
        settingsStore.photoTargetWidth = target.width
        settingsStore.photoTargetHeight = target.height
        settingsStore.photoAspectKey = aspect.key
        engine.setPhotoTargetSize(photoTargetSize)
        updatePhotoResolutionButton()
        updatePhotoAspectChips()
        updateVideoQualityButton()
        updatePreviewAspect()
        if (announce) {
            showMessage(getString(R.string.photo_aspect_selected, getString(aspect.labelRes)))
        }
    }

    private fun matchesAspect(size: PreviewSize, ratio: Float): Boolean =
        matchesPhotoAspect(size.width, size.height, ratio)

    private fun toggleVideoQuality() {
        val caps = currentCaps ?: return
        if (isRecordingUi) {
            showMessage(getString(R.string.recording_busy))
            return
        }
        if (!caps.is4kVideoSupported) {
            showMessage(getString(R.string.video_quality_unavailable))
            return
        }
        prefer4k = !prefer4k
        settingsStore.use4kVideo = prefer4k
        engine.setPrefer4k(prefer4k)
        updateVideoQualityButton()
    }

    private fun buildAntiBandingChips(modes: List<Int>) {
        antiBandingChips.clear()
        antibandingGroup.removeAllViews()
        if (modes.size <= 1) {
            // 能力不足时不隐藏入口：显示禁用项与原因，避免用户误以为功能缺失。
            antibandingContainer.isVisible = true
            val chip = Chip(this).apply {
                id = View.generateViewId()
                text = getString(R.string.antibanding_unsupported)
                isCheckable = false
                isEnabled = false
            }
            antibandingGroup.addView(chip)
            return
        }
        antibandingContainer.isVisible = true
        for (mode in modes) {
            val chip = Chip(this).apply {
                id = View.generateViewId()
                text = antiBandingLabel(mode)
                isCheckable = true
                tag = mode
            }
            chip.setOnClickListener {
                if (isRecordingUi) {
                    showMessage(getString(R.string.recording_busy))
                    return@setOnClickListener
                }
                manualSettings = manualSettings.copy(
                    antiBandingMode = if (mode == CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_AUTO) {
                        null
                    } else {
                        mode
                    }
                )
                settingsStore.saveManualSettings(manualSettings)
                engine.applyManualSettings(manualSettings)
            }
            antibandingGroup.addView(chip)
            antiBandingChips[mode] = chip
        }
        refreshAntiBandingChecks()
    }

    private fun refreshAntiBandingChecks() {
        val selected = manualSettings.antiBandingMode
            ?: CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_AUTO
        antiBandingChips.forEach { (mode, chip) ->
            chip.isChecked = mode == selected
        }
    }

    private fun antiBandingLabel(mode: Int): String = when (mode) {
        CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_50HZ -> getString(R.string.antibanding_50hz)
        CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_60HZ -> getString(R.string.antibanding_60hz)
        CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_OFF -> getString(R.string.antibanding_off)
        else -> getString(R.string.antibanding_auto)
    }

    private fun setSwitchSilently(switchView: SwitchMaterial, checked: Boolean) {
        if (switchView.isChecked == checked) return
        suppressSettingListeners = true
        switchView.isChecked = checked
        suppressSettingListeners = false
    }

    private fun refreshGalleryThumbnail() {
        thumbnailJob?.cancel()
        thumbnailJob = lifecycleScope.launch {
            val hasAccess = MediaPermissions.hasAnyAccess(this@CameraActivity)
            val items = if (hasAccess) {
                mediaRepository.queryTimelinePage(0, 1)
            } else {
                emptyList()
            }
            val timelineUri = items.firstOrNull()?.uri
                ?.let { runCatching { Uri.parse(it) }.getOrNull() }
            val uri = timelineUri
                ?: latestMediaUri
                ?: settingsStore.lastMediaUri?.let { runCatching { Uri.parse(it) }.getOrNull() }
                ?: return@launch
            val bitmap = mediaRepository.loadThumbnail(uri, 256, 256) ?: return@launch
            if (!isAlive()) {
                bitmap.recycle()
                return@launch
            }
            latestMediaUri = uri
            runOnUiThread {
                if (!isAlive()) {
                    bitmap.recycle()
                    return@runOnUiThread
                }
                galleryThumb.setImageBitmap(bitmap)
                galleryThumb.imageTintList = null
            }
        }
    }

    private fun setupBackCallback() {
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                when {
                    stealthMode -> exitStealthMode()
                    settingsContainer.isVisible -> closeSettings()
                    proPanel.isVisible -> setProOpen(false)
                    countdownJob?.isActive == true -> cancelCountdown()
                    isRecordingUi -> engine.stopRecording()
                    photoCaptureBusy -> showMessage(getString(R.string.capture_in_progress))
                    else -> {
                        isEnabled = false
                        onBackPressedDispatcher.onBackPressed()
                    }
                }
            }
        })
    }

    private fun showMessage(message: String) {
        showCameraToast(message)
    }

    /** 相机风格顶部提示：蓝字 + 半透明底，不遮挡底部操作区。 */
    private fun showCameraToast(message: String) {
        if (!isAlive() || message.isBlank() || !::cameraToast.isInitialized) return
        mainHandler.removeCallbacks(cameraToastHide)
        cameraToast.animate().cancel()
        cameraToast.text = message
        cameraToast.alpha = 1f
        cameraToast.isVisible = true
        mainHandler.postDelayed(cameraToastHide, 2200L)
    }

    private fun isAlive(): Boolean = !activityDestroyed && !isFinishing && !isDestroyed

    private fun hasCameraPermission(): Boolean =
        hasPermission(Manifest.permission.CAMERA)

    private fun hasPermission(permission: String): Boolean =
        ContextCompat.checkSelfPermission(this, permission) ==
            android.content.pm.PackageManager.PERMISSION_GRANTED

    @Suppress("DEPRECATION")
    private fun currentDisplayRotation(): Int = windowManager.defaultDisplay.rotation

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).roundToInt()

    private companion object {
        private const val TAG = "CameraActivity"
        private const val STATE_LUT_EXPANDED = "camera_lut_expanded"

        /** 平化预览支持的模拟曲线；HLG 使用 BT.2100 近似映射。 */
        private val LOG_PROFILES = arrayOf(
            LogProfile.S_LOG3,
            LogProfile.V_LOG,
            LogProfile.LOG_C,
            LogProfile.HLG
        )

        /** AutoGrade 分析图最长边；1024 平衡统计稳定性与内存/耗时。 */
        private const val AUTO_GRADE_MAX_DIMENSION = 1024

        /** 拍摄结果分析硬超时；超时后提示用户前往相册手动调色，不无限转圈。 */
        private const val AUTO_GRADE_TIMEOUT_MS = 3000L
    }

    private enum class PhotoAspect(
        val key: String,
        val ratio: Float?,
        val labelRes: Int
    ) {
        ORIGINAL("original", null, R.string.photo_aspect_original),
        RATIO_4_3("4_3", 4f / 3f, R.string.photo_aspect_4_3),
        RATIO_16_9("16_9", 16f / 9f, R.string.photo_aspect_16_9),
        SQUARE("1_1", 1f, R.string.photo_aspect_1_1),
        RATIO_3_2("3_2", 3f / 2f, R.string.photo_aspect_3_2);

        companion object {
            fun fromKey(key: String): PhotoAspect =
                entries.firstOrNull { it.key == key } ?: ORIGINAL
        }
    }
}
