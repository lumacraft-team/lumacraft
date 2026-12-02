package com.lumacraft.camera.gl

import android.content.Context
import android.graphics.SurfaceTexture
import android.opengl.GLES11Ext
import android.opengl.GLES30
import android.opengl.GLSurfaceView
import android.os.SystemClock
import android.util.AttributeSet
import android.util.Log
import android.view.Surface
import androidx.camera.core.Preview
import androidx.camera.core.SurfaceRequest
import androidx.core.content.ContextCompat
import com.lumacraft.shared.lut.Lut3D
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicLong
import javax.microedition.khronos.egl.EGLConfig
import javax.microedition.khronos.opengles.GL10
import kotlin.math.min

/**
 * 实时 LUT 预览视图。
 *
 * 作为 [Preview.SurfaceProvider] 使用时：
 * 1. 在 GL 线程创建 OES 外部纹理，并用它构造 [SurfaceTexture] 与 [Surface]；
 * 2. 把 Surface 交给 CameraX（[SurfaceRequest.provideSurface]）；
 * 3. `onFrameAvailable` 只调用 `requestRender()`，配合 `RENDERMODE_WHEN_DIRTY` 按需渲染；
 * 4. 片元着色器完成旋转/镜像/宽高比裁切、平化预览、峰值对焦、3D LUT 与斑马纹。
 *
 * 发布约束：GLES 3.0 不可用、着色器编译失败等情况通过 [Listener.onGlUnavailable]
 * 通知 Activity 回退到标准 PreviewView；本视图不主动崩溃。
 *
 * TODO：不同 OEM 的 SurfaceTexture 变换矩阵对旋转/镜像的编码略有差异，
 * 当前依赖 CameraX 提供的 TransformationInfo.rotationDegrees 计算宽高比，
 * 并对前摄做水平镜像；极少数设备如出现的镜像/方向异常，需要真机调试矩阵。
 */
class GlLutPreviewView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : GLSurfaceView(context, attrs), Preview.SurfaceProvider {

    interface Listener {
        fun onGlReady()
        fun onGlUnavailable(reason: String)
        fun onLutUploadFailed(reason: String)

        /** 预览降采样直方图；数组长度均为 256。 */
        fun onHistogram(luma: IntArray, red: IntArray, green: IntArray, blue: IntArray)

        /**
         * 低频场景采样（约每 2.5 秒一次），pixels 为 ARGB 降采样图。
         * 仅用于相机端侧 AI 滤镜，不阻塞预览；默认空实现便于其他 Listener 复用。
         */
        fun onSceneSample(pixels: IntArray, width: Int, height: Int) {}
    }

    @Volatile
    private var listener: Listener? = null

    private val renderer = LutRenderer()
    private val mainExecutor = ContextCompat.getMainExecutor(context)

    @Volatile
    private var pendingRequest: SurfaceRequest? = null

    private val surfaceLock = Any()
    private var surfaceTexture: SurfaceTexture? = null
    private var cameraSurface: Surface? = null

    @Volatile
    private var surfaceWidth: Int = 0

    @Volatile
    private var surfaceHeight: Int = 0

    @Volatile
    private var released = false

    @Volatile
    var mirrorHorizontally: Boolean = false

    /** 当前拍摄比例（宽/高，显示方向）；>0 时预览按该比例居中并留黑边。 */
    @Volatile
    private var previewAspect: Float = 0f

    @Volatile
    private var lutData: Lut3D? = null

    /** 平化 Log 预览 LUT；与调色 LUT 分开上传，避免切换风格时重复生成。 */
    @Volatile
    private var flattenLutData: Lut3D? = null

    @Volatile
    private var lutStrengthValue: Float = 1f

    @Volatile
    private var histogramEnabled: Boolean = false

    @Volatile
    private var peakingEnabled: Boolean = false

    @Volatile
    private var zebraEnabled: Boolean = false

    /** AI 滤镜开启时低频读回一帧缩小画面供 SceneAnalyzer 分类。 */
    @Volatile
    private var sceneSamplingEnabled: Boolean = false

    @Volatile
    var peakingThreshold: Float = 0.12f

    @Volatile
    var zebraThreshold: Float = 0.95f

    @Volatile
    private var flattenStrength: Float = 0f

    @Volatile
    private var lutUploadOk: Boolean = false

    @Volatile
    private var flattenLutUploadOk: Boolean = false

    private val unavailableNotified = java.util.concurrent.atomic.AtomicBoolean(false)

    init {
        // 只有 Activity 已确认设备支持 GLES 3 时才会显示本视图；仍在此设置客户端版本，
        // 由 GL 线程再次校验实际上下文版本，失败时回退标准预览。
        setEGLContextClientVersion(3)
        preserveEGLContextOnPause = true
        setRenderer(renderer)
        // 按需渲染：相机每帧到达时 requestRender，避免空闲时持续占用 GPU/电量。
        setRenderMode(RENDERMODE_WHEN_DIRTY)
    }

    fun setListener(listener: Listener?) {
        this.listener = listener
    }

    fun frameCount(): Long = renderer.frameCount.get()

    fun setLut(lut: Lut3D?, strength: Float = lutStrengthValue) {
        // 同一 Lut3D 对象（catalog 缓存命中）且纹理已上传时不重复传输 33³ 数据；
        // 只更新强度，显著减少快速点击 LUT / 拖动强度时的 GL 上传与 GC 压力。
        val unchanged = lut != null && lut === lutData && lutUploadOk
        lutData = lut
        lutStrengthValue = strength.coerceIn(0f, 1f)
        if (unchanged) {
            requestRender()
            return
        }
        lutUploadOk = false
        queueEvent {
            renderer.uploadLutIfReady()
            requestRender()
        }
    }

    /** 设置平化 Log LUT（模拟）；同一对象已上传时复用纹理。 */
    fun setFlattenLut(lut: Lut3D?) {
        val unchanged = lut != null && lut === flattenLutData && flattenLutUploadOk
        flattenLutData = lut
        if (unchanged) {
            requestRender()
            return
        }
        flattenLutUploadOk = false
        queueEvent {
            renderer.uploadFlattenLutIfReady()
            requestRender()
        }
    }

    fun setLutStrength(strength: Float) {
        lutStrengthValue = strength.coerceIn(0f, 1f)
        requestRender()
    }

    fun setHistogramEnabled(enabled: Boolean) {
        histogramEnabled = enabled
        requestRender()
    }

    fun setPeakingEnabled(enabled: Boolean) {
        peakingEnabled = enabled
        requestRender()
    }

    fun setZebraEnabled(enabled: Boolean) {
        zebraEnabled = enabled
        requestRender()
    }

    /**
     * 开关场景采样。只在相机端侧 AI 滤镜开启时启用；读回频率约 2.5 秒一次，
     * 失败 3 次后自动停用，避免异常驱动上持续同步等待。
     */
    fun setSceneSamplingEnabled(enabled: Boolean) {
        sceneSamplingEnabled = enabled
        requestRender()
    }

    fun setFlattenStrength(strength: Float) {
        flattenStrength = strength.coerceIn(0f, 1f)
        requestRender()
    }

    fun setMirror(mirror: Boolean) {
        mirrorHorizontally = mirror
        requestRender()
    }

    /** 设置拍摄比例；切换 4:3 / 16:9 / 1:1 / 3:2 时取景框立即按该比例变化。 */
    fun setTargetAspect(aspect: Float) {
        previewAspect = if (aspect.isFinite() && aspect > 0f) {
            aspect.coerceIn(0.2f, 5f)
        } else {
            0f
        }
        requestRender()
    }

    override fun onSurfaceRequested(request: SurfaceRequest) {
        if (released) {
            runCatching { request.willNotProvideSurface() }
            return
        }
        val previous = pendingRequest
        pendingRequest = request
        if (previous != null && previous !== request) {
            runCatching { previous.willNotProvideSurface() }
        }
        request.setTransformationInfoListener(mainExecutor) { info ->
            renderer.rotationDegrees = info.rotationDegrees
            requestRender()
        }
        request.addRequestCancellationListener(mainExecutor) {
            if (pendingRequest === request) pendingRequest = null
        }
        if (renderer.isReady) {
            queueEvent { serviceRequestIfCurrent(request) }
        }
        // 未就绪时由 onSurfaceCreated 完成后统一调度。
    }

    /** 释放 SurfaceTexture / Surface / GL 纹理；Activity 在销毁前调用。 */
    fun releaseGl() {
        released = true
        pendingRequest?.let { runCatching { it.willNotProvideSurface() } }
        pendingRequest = null
        releaseCurrentSurface("releaseGl")
        queueEvent { renderer.releaseAll() }
    }

    // 注意：不在 onPause 主动释放相机 SurfaceTexture。Activity 仅 onPause 而仍处于
    // STARTED 时 CameraX 可能保持会话，提前释放会导致回前台黑屏；会话结束时
    // provideSurface 的结果回调会释放资源，销毁时由 releaseGl 兜底。

    override fun onDetachedFromWindow() {
        releaseGl()
        super.onDetachedFromWindow()
    }

    // ---------------------------------------------------------------------
    // Surface 生命周期（GL 线程 / 主线程共同访问，使用锁保护）
    // ---------------------------------------------------------------------

    private fun schedulePendingRequest() {
        val request = pendingRequest ?: return
        if (!renderer.isReady) return
        queueEvent { serviceRequestIfCurrent(request) }
    }

    private fun serviceRequestIfCurrent(request: SurfaceRequest) {
        if (released || request.isServiced || pendingRequest !== request) return
        val textureId = renderer.oesTextureId
        if (textureId == 0) {
            runCatching { request.willNotProvideSurface() }
            return
        }
        synchronized(surfaceLock) { releaseCurrentSurfaceLocked() }
        surfaceWidth = request.resolution.width
        surfaceHeight = request.resolution.height
        try {
            val texture = SurfaceTexture(textureId)
            texture.setDefaultBufferSize(
                request.resolution.width.coerceAtLeast(1),
                request.resolution.height.coerceAtLeast(1)
            )
            texture.setOnFrameAvailableListener {
                // 只请求渲染；帧计数在 GL 线程实际绘制时增加，避免 GPU 卡顿时高估 FPS。
                requestRender()
            }
            val surface = Surface(texture)
            synchronized(surfaceLock) {
                surfaceTexture = texture
                cameraSurface = surface
            }
            request.provideSurface(surface, mainExecutor) { _ ->
                // Surface 不再被相机使用：只释放本请求对应的这一对资源。
                // 若期间已切换到新请求，旧 Surface 已由 serviceRequestIfCurrent 释放，不能误删新资源。
                if (pendingRequest === request) pendingRequest = null
                queueEvent {
                    synchronized(surfaceLock) {
                        if (cameraSurface === surface) {
                            surfaceTexture = null
                            cameraSurface = null
                            try {
                                surface.release()
                            } catch (t: Throwable) {
                                Log.w(TAG, "释放旧 Surface 失败", t)
                            }
                            try {
                                texture.release()
                            } catch (t: Throwable) {
                                Log.w(TAG, "释放旧 SurfaceTexture 失败", t)
                            }
                        }
                    }
                }
            }
        } catch (t: Throwable) {
            Log.w(TAG, "向 CameraX 提供 GL Surface 失败", t)
            runCatching { request.willNotProvideSurface() }
            notifyUnavailable("创建相机 GL Surface 失败")
        }
    }

    private fun releaseCurrentSurface(stage: String) {
        synchronized(surfaceLock) {
            if (surfaceTexture != null || cameraSurface != null) {
                Log.d(TAG, "释放预览 Surface（$stage）")
            }
            releaseCurrentSurfaceLocked()
        }
    }

    private fun releaseCurrentSurfaceLocked() {
        val texture = surfaceTexture
        val surface = cameraSurface
        surfaceTexture = null
        cameraSurface = null
        try {
            surface?.release()
        } catch (t: Throwable) {
            Log.w(TAG, "释放 Surface 失败", t)
        }
        try {
            texture?.release()
        } catch (t: Throwable) {
            Log.w(TAG, "释放 SurfaceTexture 失败", t)
        }
    }

    private fun notifyUnavailable(reason: String) {
        if (unavailableNotified.compareAndSet(false, true)) {
            val request = pendingRequest
            pendingRequest = null
            request?.let { runCatching { it.willNotProvideSurface() } }
            post { listener?.onGlUnavailable(reason) }
        }
    }

    // ---------------------------------------------------------------------
    // 渲染器
    // ---------------------------------------------------------------------

    private inner class LutRenderer : GLSurfaceView.Renderer {

        val frameCount = AtomicLong(0L)

        @Volatile
        var isReady: Boolean = false

        @Volatile
        var rotationDegrees: Int = 0

        @Volatile
        var oesTextureId: Int = 0
            private set

        private var program: LutShaderProgram? = null
        private var lutTexture: LutTexture? = null
        private var flattenTexture: LutTexture? = null
        private var viewWidth = 0
        private var viewHeight = 0
        private var frameIndex = 0L
        private var lastHistogramMs = 0L
        private var histogramFailures = 0
        private var histogramDisabled = false
        private var lastFrameNs = 0L

        private val transformMatrix = FloatArray(16)
        private val histogramBuffer: ByteBuffer =
            ByteBuffer.allocateDirect(HISTOGRAM_SIZE * HISTOGRAM_SIZE * 4)
                .order(ByteOrder.nativeOrder())
        private val histogramBytes = ByteArray(HISTOGRAM_SIZE * HISTOGRAM_SIZE * 4)

        // 场景采样：32×32 RGBA 读回，代价远低于 128×128 直方图，约 2.5 秒一次。
        private val sceneBuffer: ByteBuffer =
            ByteBuffer.allocateDirect(SCENE_SAMPLE_SIZE * SCENE_SAMPLE_SIZE * 4)
                .order(ByteOrder.nativeOrder())
        private val sceneBytes = ByteArray(SCENE_SAMPLE_SIZE * SCENE_SAMPLE_SIZE * 4)
        private val scenePixels = IntArray(SCENE_SAMPLE_SIZE * SCENE_SAMPLE_SIZE)
        private var lastSceneSampleMs = 0L
        private var sceneSampleFailures = 0
        private var sceneSampleDisabled = false

        override fun onSurfaceCreated(gl: GL10?, config: EGLConfig?) {
            if (released) return
            val major = IntArray(1)
            try {
                GLES30.glGetIntegerv(GLES30.GL_MAJOR_VERSION, major, 0)
            } catch (t: Throwable) {
                notifyUnavailable("无法读取 GLES 版本")
                return
            }
            if (major[0] < 3) {
                notifyUnavailable("GLES 3.0 不可用（当前 ${major[0]}.x）")
                return
            }
            // 上下文可能已重建：旧 SurfaceTexture/Surface 与旧 GL 句柄全部失效。
            // 主线程侧会在 onGlReady 中触发一次用例重建，让 CameraX 重新请求 Surface。
            releaseCurrentSurface("onSurfaceCreated")
            discardReferences()
            try {
                program = LutShaderProgram()
                oesTextureId = createOesTexture()
                if (oesTextureId == 0) throw IllegalStateException("创建 OES 纹理失败")
                lutTexture = LutTexture()
                flattenTexture = LutTexture()
                lutUploadOk = false
                flattenLutUploadOk = false
                uploadLutIfReady()
                uploadFlattenLutIfReady()
                isReady = true
                post {
                    listener?.onGlReady()
                    schedulePendingRequest()
                }
                requestRender()
            } catch (t: Throwable) {
                Log.e(TAG, "GL 预览初始化失败", t)
                releaseAll()
                notifyUnavailable("实时预览初始化失败：${t.message ?: "未知错误"}")
            }
        }

        override fun onSurfaceChanged(gl: GL10?, width: Int, height: Int) {
            viewWidth = width
            viewHeight = height
            GLES30.glViewport(0, 0, width, height)
            requestRender()
        }

        override fun onDrawFrame(gl: GL10?) {
            // 画面外区域用纯黑留边，切换拍摄比例时取景框会真实变化而不是只改输出尺寸。
            GLES30.glClearColor(0f, 0f, 0f, 1f)
            GLES30.glClear(GLES30.GL_COLOR_BUFFER_BIT)
            val shader = program
            if (!isReady || shader == null) return
            val currentTexture = synchronized(surfaceLock) { surfaceTexture } ?: return
            try {
                currentTexture.updateTexImage()
                currentTexture.getTransformMatrix(transformMatrix)
            } catch (t: Throwable) {
                // 帧尚未到达或 Surface 已释放：跳过本帧，不崩溃。
                return
            }
            frameCount.incrementAndGet()

            GLES30.glActiveTexture(GLES30.GL_TEXTURE0)
            GLES30.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTextureId)
            GLES30.glActiveTexture(GLES30.GL_TEXTURE1)
            GLES30.glBindTexture(GLES30.GL_TEXTURE_3D, lutTexture?.id ?: 0)
            GLES30.glActiveTexture(GLES30.GL_TEXTURE2)
            GLES30.glBindTexture(GLES30.GL_TEXTURE_3D, flattenTexture?.id ?: 0)

            val viewAspect = if (viewHeight > 0) viewWidth.toFloat() / viewHeight else 1f
            val contentAspect = contentAspect()
            // 拍摄比例按传感器横向定义（4:3 等）；竖屏取景时转换为 3:4，避免出现横向黑条。
            val rawAspect = if (previewAspect > 0f) previewAspect else viewAspect
            val displayAspect = if (viewWidth >= viewHeight) {
                if (rawAspect >= 1f) rawAspect else 1f / rawAspect
            } else {
                if (rawAspect >= 1f) 1f / rawAspect else rawAspect
            }
            val cropX: Float
            val cropY: Float
            if (contentAspect > displayAspect) {
                cropX = (displayAspect / contentAspect).coerceIn(0.05f, 1f)
                cropY = 1f
            } else {
                cropX = 1f
                cropY = (contentAspect / displayAspect).coerceIn(0.05f, 1f)
            }

            // 把目标比例的画面居中放进视口，比例不符时上下/左右留黑边。
            var viewportWidth = viewWidth
            var viewportHeight = viewHeight
            if (displayAspect > viewAspect) {
                viewportHeight = (viewWidth / displayAspect).toInt()
            } else {
                viewportWidth = (viewHeight * displayAspect).toInt()
            }
            viewportWidth = viewportWidth.coerceIn(1, viewWidth)
            viewportHeight = viewportHeight.coerceIn(1, viewHeight)
            val viewportX = (viewWidth - viewportWidth) / 2
            val viewportY = (viewHeight - viewportHeight) / 2
            GLES30.glViewport(viewportX, viewportY, viewportWidth, viewportHeight)

            val lutReady = lutData != null && lutUploadOk && (lutTexture?.id ?: 0) != 0
            val flattenReady = flattenLutData != null && flattenLutUploadOk &&
                (flattenTexture?.id ?: 0) != 0
            shader.draw(
                textureMatrix = transformMatrix,
                cropX = cropX,
                cropY = cropY,
                lutEnabled = lutReady,
                lutStrength = lutStrengthValue,
                mirror = mirrorHorizontally,
                flattenStrength = flattenStrength,
                flattenLutEnabled = flattenReady,
                peakingEnabled = peakingEnabled,
                peakingThreshold = peakingThreshold,
                zebraEnabled = zebraEnabled,
                zebraThreshold = zebraThreshold,
                texelStepX = if (surfaceWidth > 0) 1f / surfaceWidth else 0.001f,
                texelStepY = if (surfaceHeight > 0) 1f / surfaceHeight else 0.001f
            )

            frameIndex++
            // 帧间隔用于判断 GL 是否已处于掉帧状态：GPU 紧张时跳过直方图读回，
            // 避免 glReadPixels 同步等待进一步拖慢预览（低频统计，约 3-4Hz）。
            val frameNowNs = System.nanoTime()
            val frameIntervalNs = if (lastFrameNs == 0L) 0L else frameNowNs - lastFrameNs
            lastFrameNs = frameNowNs
            if (histogramEnabled && !histogramDisabled) {
                val now = SystemClock.elapsedRealtime()
                val intervalOk = now - lastHistogramMs >= HISTOGRAM_INTERVAL_MS
                val frameHealthy = frameIntervalNs in 1L..HISTOGRAM_MAX_FRAME_NS
                if (frameIndex % 6L == 0L && intervalOk && (frameHealthy || lastHistogramMs == 0L)) {
                    lastHistogramMs = now
                    sampleHistogram()
                }
            }
            // AI 滤镜场景采样：低频、低分辨率，只在开关打开时读回。
            if (sceneSamplingEnabled && !sceneSampleDisabled) {
                val now = SystemClock.elapsedRealtime()
                val intervalOk = now - lastSceneSampleMs >= SCENE_SAMPLE_INTERVAL_MS
                val frameHealthy = frameIntervalNs in 1L..HISTOGRAM_MAX_FRAME_NS
                if (frameIndex % 4L == 0L && intervalOk &&
                    (frameHealthy || lastSceneSampleMs == 0L)
                ) {
                    lastSceneSampleMs = now
                    sampleScene(viewportX, viewportY, viewportWidth, viewportHeight)
                }
            }
            // 恢复全屏视口，避免下一帧清屏/直方图读回受裁剪视口影响。
            GLES30.glViewport(0, 0, viewWidth, viewHeight)
        }

        fun uploadLutIfReady() {
            val texture = lutTexture ?: return
            val lut = lutData
            if (lut == null) {
                lutUploadOk = false
                return
            }
            try {
                texture.upload(lut)
                lutUploadOk = true
            } catch (t: Throwable) {
                Log.e(TAG, "上传 LUT 纹理失败", t)
                lutUploadOk = false
                post { listener?.onLutUploadFailed(t.message ?: "LUT 纹理上传失败") }
            }
        }

        fun uploadFlattenLutIfReady() {
            val texture = flattenTexture ?: return
            val lut = flattenLutData
            if (lut == null) {
                flattenLutUploadOk = false
                return
            }
            try {
                texture.upload(lut)
                flattenLutUploadOk = true
            } catch (t: Throwable) {
                // 平化 LUT 失败只降级为着色器内的通用平化，不打断拍摄。
                Log.w(TAG, "上传平化 Log LUT 失败", t)
                flattenLutUploadOk = false
            }
        }

        fun releaseAll() {
            val texture = lutTexture
            val flatTexture = flattenTexture
            program?.release()
            program = null
            texture?.release()
            lutTexture = null
            flatTexture?.release()
            flattenTexture = null
            if (oesTextureId != 0) {
                GLES30.glDeleteTextures(1, intArrayOf(oesTextureId), 0)
                oesTextureId = 0
            }
            isReady = false
            lutUploadOk = false
            flattenLutUploadOk = false
            histogramDisabled = false
            lastHistogramMs = 0L
            sceneSampleDisabled = false
            sceneSampleFailures = 0
            lastSceneSampleMs = 0L
        }

        private fun discardReferences() {
            program = null
            lutTexture = null
            flattenTexture = null
            oesTextureId = 0
            isReady = false
            lutUploadOk = false
            flattenLutUploadOk = false
        }

        private fun createOesTexture(): Int {
            val ids = IntArray(1)
            GLES30.glGenTextures(1, ids, 0)
            val id = ids[0]
            if (id == 0) return 0
            GLES30.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, id)
            GLES30.glTexParameteri(
                GLES11Ext.GL_TEXTURE_EXTERNAL_OES,
                GLES30.GL_TEXTURE_MIN_FILTER,
                GLES30.GL_LINEAR
            )
            GLES30.glTexParameteri(
                GLES11Ext.GL_TEXTURE_EXTERNAL_OES,
                GLES30.GL_TEXTURE_MAG_FILTER,
                GLES30.GL_LINEAR
            )
            GLES30.glTexParameteri(
                GLES11Ext.GL_TEXTURE_EXTERNAL_OES,
                GLES30.GL_TEXTURE_WRAP_S,
                GLES30.GL_CLAMP_TO_EDGE
            )
            GLES30.glTexParameteri(
                GLES11Ext.GL_TEXTURE_EXTERNAL_OES,
                GLES30.GL_TEXTURE_WRAP_T,
                GLES30.GL_CLAMP_TO_EDGE
            )
            GLES30.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, 0)
            return id
        }

        private fun contentAspect(): Float {
            val w = surfaceWidth
            val h = surfaceHeight
            if (w <= 0 || h <= 0) return 1f
            val rotated = rotationDegrees % 180 != 0
            val width = if (rotated) h else w
            val height = if (rotated) w else h
            return if (height > 0) width.toFloat() / height else 1f
        }

        private fun sampleHistogram() {
            if (viewWidth <= 0 || viewHeight <= 0) return
            val rw = min(HISTOGRAM_SIZE, viewWidth)
            val rh = min(HISTOGRAM_SIZE, viewHeight)
            if (rw <= 0 || rh <= 0) return
            val x = (viewWidth - rw) / 2
            val y = (viewHeight - rh) / 2
            histogramBuffer.clear()
            try {
                GLES30.glReadPixels(
                    x, y, rw, rh,
                    GLES30.GL_RGBA, GLES30.GL_UNSIGNED_BYTE,
                    histogramBuffer
                )
            } catch (t: Throwable) {
                onHistogramFailure(t.message ?: t.javaClass.simpleName)
                return
            }
            val error = GLES30.glGetError()
            if (error != GLES30.GL_NO_ERROR) {
                onHistogramFailure("glReadPixels 0x${Integer.toHexString(error)}")
                return
            }
            val count = rw * rh * 4
            if (count > histogramBytes.size) return
            histogramBuffer.position(0)
            histogramBuffer.get(histogramBytes, 0, count)

            val luma = IntArray(256)
            val red = IntArray(256)
            val green = IntArray(256)
            val blue = IntArray(256)
            val pixelCount = rw * rh
            for (i in 0 until pixelCount) {
                val index = i * 4
                val r = histogramBytes[index].toInt() and 0xFF
                val g = histogramBytes[index + 1].toInt() and 0xFF
                val b = histogramBytes[index + 2].toInt() and 0xFF
                red[r]++
                green[g]++
                blue[b]++
                val lumaValue = (0.2126f * r + 0.7152f * g + 0.0722f * b)
                    .toInt().coerceIn(0, 255)
                luma[lumaValue]++
            }
            post { listener?.onHistogram(luma, red, green, blue) }
        }

        /** 连续失败 3 次后停用直方图读回，避免在异常驱动上持续同步等待。 */
        private fun onHistogramFailure(reason: String) {
            histogramFailures++
            if (histogramFailures == 1) {
                Log.w(TAG, "直方图读回失败：$reason")
            }
            if (histogramFailures >= HISTOGRAM_MAX_FAILURES) {
                histogramDisabled = true
                histogramEnabled = false
                Log.w(TAG, "直方图读回连续失败，已停用至下次 GL 上下文重建")
            }
        }

        /**
         * 读回视口中央的 32×32 画面，转换为 ARGB 后交给主线程做场景分类。
         * 在视口内采样可避开拍摄比例的黑色留边。
         */
        private fun sampleScene(
            viewportX: Int,
            viewportY: Int,
            viewportWidth: Int,
            viewportHeight: Int
        ) {
            val rw = min(SCENE_SAMPLE_SIZE, viewportWidth)
            val rh = min(SCENE_SAMPLE_SIZE, viewportHeight)
            if (rw <= 0 || rh <= 0) return
            val x = viewportX + (viewportWidth - rw) / 2
            val y = viewportY + (viewportHeight - rh) / 2
            sceneBuffer.clear()
            try {
                GLES30.glReadPixels(
                    x, y, rw, rh,
                    GLES30.GL_RGBA, GLES30.GL_UNSIGNED_BYTE,
                    sceneBuffer
                )
            } catch (t: Throwable) {
                onSceneSampleFailure(t.message ?: t.javaClass.simpleName)
                return
            }
            val error = GLES30.glGetError()
            if (error != GLES30.GL_NO_ERROR) {
                onSceneSampleFailure("glReadPixels 0x${Integer.toHexString(error)}")
                return
            }
            val count = rw * rh * 4
            if (count > sceneBytes.size) return
            sceneBuffer.position(0)
            sceneBuffer.get(sceneBytes, 0, count)
            val pixelCount = rw * rh
            for (i in 0 until pixelCount) {
                val index = i * 4
                val r = sceneBytes[index].toInt() and 0xFF
                val g = sceneBytes[index + 1].toInt() and 0xFF
                val b = sceneBytes[index + 2].toInt() and 0xFF
                scenePixels[i] = (0xFF shl 24) or (r shl 16) or (g shl 8) or b
            }
            val pixels = scenePixels.copyOf(pixelCount)
            post { listener?.onSceneSample(pixels, rw, rh) }
        }

        private fun onSceneSampleFailure(reason: String) {
            sceneSampleFailures++
            if (sceneSampleFailures == 1) {
                Log.w(TAG, "场景采样读回失败：$reason")
            }
            if (sceneSampleFailures >= SCENE_SAMPLE_MAX_FAILURES) {
                sceneSampleDisabled = true
                Log.w(TAG, "场景采样连续失败，已停用至下次 GL 上下文重建")
            }
        }
    }

    companion object {
        private const val TAG = "GlLutPreviewView"
        private const val HISTOGRAM_SIZE = 128
        private const val HISTOGRAM_INTERVAL_MS = 300L
        private const val HISTOGRAM_MAX_FRAME_NS = 40_000_000L
        private const val HISTOGRAM_MAX_FAILURES = 3
        private const val SCENE_SAMPLE_SIZE = 32
        private const val SCENE_SAMPLE_INTERVAL_MS = 2_500L
        private const val SCENE_SAMPLE_MAX_FAILURES = 3
    }
}
