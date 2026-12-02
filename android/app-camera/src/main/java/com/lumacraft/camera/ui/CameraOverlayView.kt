package com.lumacraft.camera.ui

import android.animation.ValueAnimator
import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.util.AttributeSet
import android.view.Surface
import android.view.View
import androidx.core.content.ContextCompat
import com.lumacraft.camera.R
import kotlin.math.abs
import kotlin.math.atan2
import kotlin.math.roundToInt
import kotlin.math.sqrt

/**
 * 预览叠加层：三分网格、水平仪、点击对焦环。
 *
 * - 网格 3×3，可开关；
 * - 水平仪使用加速度计计算横滚角（仅横向水平，不做俯仰提示；TODO：如需俯仰需结合陀螺仪），
 *   无加速度传感器时自动隐藏并在设置中禁用；
 * - 对焦环点击后播放一次缩放动画，1.4 秒后淡出；不拦截触摸事件。
 *
 * 传感器在 attach 时注册、detach 时注销，避免后台耗电与泄漏。
 */
class CameraOverlayView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    var gridEnabled: Boolean = false
        set(value) {
            if (field != value) {
                field = value
                invalidate()
            }
        }

    var levelEnabled: Boolean = false
        set(value) {
            if (field != value) {
                field = value
                updateSensorRegistration()
                invalidate()
            }
        }

    /**
     * 本地自动优化开启时，即使不显示水平仪也采样重力方向，
     * 供拍照瞬间的 `_AUTO` 小角度横滚校正使用；不绘制任何指示。
     */
    var rollTrackingEnabled: Boolean = false
        set(value) {
            if (field != value) {
                field = value
                updateSensorRegistration()
                invalidate()
            }
        }

    /** 取景框宽高比（传感器横向定义）；0 表示使用整个 Overlay 区域。 */
    var viewfinderAspect: Float = 0f
        set(value) {
            val safe = if (value.isFinite() && value > 0f) value.coerceIn(0.2f, 5f) else 0f
            if (field != safe) {
                field = safe
                invalidate()
            }
        }

    private val density = resources.displayMetrics.density
    private val gridPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1f)
        color = 0x66FFFFFF
    }
    private val levelPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1.5f)
        color = 0xB3FFFFFF.toInt()
    }
    private val levelAccentPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(2f)
        color = ContextCompat.getColor(context, R.color.lc_cyan)
    }
    private val levelWarningPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(2.2f)
        color = ContextCompat.getColor(context, R.color.lc_warning)
    }
    private val focusPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(2f)
        color = ContextCompat.getColor(context, R.color.lc_cyan)
    }
    private val focusDotPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = ContextCompat.getColor(context, R.color.lc_cyan)
    }

    private val sensorManager = context.getSystemService(Context.SENSOR_SERVICE) as? SensorManager
    private val accelerometer = sensorManager?.getDefaultSensor(Sensor.TYPE_ACCELEROMETER)
    @Volatile
    private var rollDegrees = 0f

    @Volatile
    private var hasGravity = false

    private var focusX = -1f
    private var focusY = -1f
    private var focusScale = 1f
    private var focusVisible = false
    private var focusLocked = false

    private var focusAnimator: ValueAnimator? = null

    private val sensorListener = object : SensorEventListener {
        override fun onSensorChanged(event: SensorEvent) {
            if (!isTrackingEnabled() || event.sensor.type != Sensor.TYPE_ACCELEROMETER) return
            val ax = event.values[0]
            val ay = event.values[1]
            // 仅当重力在屏幕平面有足够分量时才计算，避免平放桌面时角度抖动。
            if (ax * ax + ay * ay < 1.0f) {
                hasGravity = false
                return
            }
            hasGravity = true
            // 加速度计坐标固定于设备；按屏幕旋转重映射到屏幕坐标，横屏水平仪才不会错位。
            val rotation = try {
                display?.rotation ?: Surface.ROTATION_0
            } catch (e: Exception) {
                Surface.ROTATION_0
            }
            val screenX: Float
            val screenY: Float
            when (rotation) {
                Surface.ROTATION_90 -> {
                    screenX = -ay
                    screenY = ax
                }
                Surface.ROTATION_180 -> {
                    screenX = -ax
                    screenY = -ay
                }
                Surface.ROTATION_270 -> {
                    screenX = ay
                    screenY = -ax
                }
                else -> {
                    screenX = ax
                    screenY = ay
                }
            }
            var raw = Math.toDegrees(atan2(screenX.toDouble(), screenY.toDouble())).toFloat()
            // 水平线旋转 180° 视觉等价，把角度折叠到 [-90, 90]，避免到 ±90 后突然翻转。
            while (raw > 90f) raw -= 180f
            while (raw < -90f) raw += 180f
            rollDegrees = raw.takeIf { it.isFinite() } ?: 0f
            // 仅为自动优化采样时不重绘（水平仪隐藏），避免每帧无效 invalidate。
            if (levelEnabled) invalidate()
        }

        override fun onAccuracyChanged(sensor: Sensor?, accuracy: Int) {
            // 无需处理。
        }
    }

    val isLevelAvailable: Boolean get() = accelerometer != null

    /**
     * 当前画面地平线倾斜角（顺时针为正），供 `_AUTO` 副本的小角度横滚校正使用。
     * 水平仪或自动优化横滚跟踪任一开启即可；无重力分量/无加速度计时返回 null，
     * 优化器会跳过该阶段并在参数快照中记录原因。
     */
    val currentRollDegrees: Float?
        get() = if (isTrackingEnabled() && hasGravity && isLevelAvailable) rollDegrees else null

    /** 水平仪显示或自动优化横滚采样任一需要加速度计时注册传感器。 */
    private fun isTrackingEnabled(): Boolean = levelEnabled || rollTrackingEnabled

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        updateSensorRegistration()
    }

    override fun onDetachedFromWindow() {
        super.onDetachedFromWindow()
        sensorManager?.unregisterListener(sensorListener)
        removeCallbacks(hideFocusRunnable)
        focusAnimator?.cancel()
        focusAnimator = null
    }

    fun showFocus(x: Float, y: Float, locked: Boolean = false) {
        focusX = x
        focusY = y
        focusVisible = true
        focusLocked = locked
        focusScale = 1.6f
        focusAnimator?.cancel()
        focusAnimator = ValueAnimator.ofFloat(1.6f, 1f).apply {
            duration = 180L
            addUpdateListener { animation ->
                focusScale = animation.animatedValue as Float
                invalidate()
            }
            start()
        }
        removeCallbacks(hideFocusRunnable)
        if (!locked) {
            postDelayed(hideFocusRunnable, FOCUS_HIDE_DELAY_MS)
        }
        invalidate()
    }

    /** 取消锁定/对焦框；轻点画面时调用。 */
    fun clearFocusLock() {
        removeCallbacks(hideFocusRunnable)
        focusVisible = false
        focusLocked = false
        invalidate()
    }

    private val hideFocusRunnable = Runnable {
        focusVisible = false
        focusLocked = false
        invalidate()
    }

    private fun updateSensorRegistration() {
        val manager = sensorManager ?: return
        val sensor = accelerometer ?: return
        manager.unregisterListener(sensorListener)
        if (isTrackingEnabled() && isAttachedToWindow) {
            try {
                manager.registerListener(sensorListener, sensor, SensorManager.SENSOR_DELAY_UI)
            } catch (e: Exception) {
                // 传感器不可用时静默隐藏水平仪。
            }
        }
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        if (gridEnabled) drawGrid(canvas)
        if (levelEnabled && hasGravity) drawLevel(canvas)
        if (focusVisible) drawFocusRing(canvas)
    }

    private fun drawGrid(canvas: Canvas) {
        val thirdW = width / 3f
        val thirdH = height / 3f
        for (i in 1..2) {
            canvas.drawLine(thirdW * i, 0f, thirdW * i, height.toFloat(), gridPaint)
            canvas.drawLine(0f, thirdH * i, width.toFloat(), thirdH * i, gridPaint)
        }
    }

    private fun drawLevel(canvas: Canvas) {
        val rect = viewfinderRect()
        val centerX = rect.centerX()
        val centerY = rect.centerY()
        val tilt = abs(rollDegrees)
        // 只有一条连续横线；倾斜超过 5° 变琥珀色提醒。
        val paint = when {
            tilt >= LEVEL_WARNING_DEGREES -> levelWarningPaint
            tilt < LEVEL_MATCH_DEGREES -> levelAccentPaint
            else -> levelPaint
        }

        canvas.save()
        // 旋转后的线仍不得越出取景框，避免看起来贴在屏幕/UI 边缘。
        canvas.clipRect(rect)
        canvas.rotate(rollDegrees, centerX, centerY)
        // 画一条“足够长”的横线再由取景框裁剪：如果只画 rect.width，旋转后两端会
        // 各自缩进 width/2*(1-cosθ)，看起来线没有贯穿，左右留白随角度变化。
        // 半对角线长度保证任意角度下都能覆盖取景框的完整弦长。
        val reach = 0.5f * sqrt(
            rect.width() * rect.width() + rect.height() * rect.height()
        )
        canvas.drawLine(centerX - reach, centerY, centerX + reach, centerY, paint)
        canvas.restore()
    }

    /**
     * 取景框矩形：与 GlLutPreviewView 的 letterbox 逻辑一致。
     * 有拍摄比例时按比例居中显示，两侧/上下留黑边；没有比例时使用整个 Overlay 区域。
     */
    private fun viewfinderRect(): RectF {
        val viewWidth = width.toFloat()
        val viewHeight = height.toFloat()
        if (viewWidth <= 0f || viewHeight <= 0f) {
            return RectF(0f, 0f, 0f, 0f)
        }

        if (viewfinderAspect <= 0f) {
            return RectF(0f, 0f, viewWidth, viewHeight)
        }

        val viewAspect = viewWidth / viewHeight
        val displayAspect = if (viewWidth >= viewHeight) {
            if (viewfinderAspect >= 1f) viewfinderAspect else 1f / viewfinderAspect
        } else {
            if (viewfinderAspect >= 1f) 1f / viewfinderAspect else viewfinderAspect
        }

        var rectWidth = viewWidth
        var rectHeight = viewHeight
        if (displayAspect > viewAspect) {
            rectHeight = viewWidth / displayAspect
        } else {
            rectWidth = viewHeight * displayAspect
        }
        rectWidth = rectWidth.coerceIn(1f, viewWidth)
        rectHeight = rectHeight.coerceIn(1f, viewHeight)
        val left = (viewWidth - rectWidth) / 2f
        val top = (viewHeight - rectHeight) / 2f
        return RectF(left, top, left + rectWidth, top + rectHeight)
    }

    private fun drawFocusRing(canvas: Canvas) {
        if (focusX < 0f || focusY < 0f) return
        val radius = dp(34f) * focusScale
        focusPaint.alpha = (255 * (1.6f - focusScale).coerceIn(0.6f, 1f)).roundToInt()
        if (focusLocked) {
            // 长按锁定：小米相机风格的小方框 + 中心点，保持显示直到轻点解锁。
            val half = radius * 0.78f
            canvas.drawRect(focusX - half, focusY - half, focusX + half, focusY + half, focusPaint)
            canvas.drawCircle(focusX, focusY, dp(2.5f), focusDotPaint)
        } else {
            canvas.drawCircle(focusX, focusY, radius, focusPaint)
            canvas.drawCircle(focusX, focusY, dp(2f), focusDotPaint)
        }
    }

    private fun dp(value: Float): Float = value * density

    companion object {
        private const val FOCUS_HIDE_DELAY_MS = 1400L
        /** 角度小于该值视为已水平（青色）。 */
        private const val LEVEL_MATCH_DEGREES = 1.0f
        /** 角度达到该值视为明显倾斜（琥珀色提醒）。 */
        private const val LEVEL_WARNING_DEGREES = 5.0f
    }
}
