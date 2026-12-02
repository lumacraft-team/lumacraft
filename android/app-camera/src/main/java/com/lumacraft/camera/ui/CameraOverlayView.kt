package com.lumacraft.camera.ui

import android.animation.ValueAnimator
import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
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
    private var rollDegrees = 0f
    private var hasGravity = false

    private var focusX = -1f
    private var focusY = -1f
    private var focusScale = 1f
    private var focusVisible = false
    private var focusLocked = false

    private var focusAnimator: ValueAnimator? = null

    private val sensorListener = object : SensorEventListener {
        override fun onSensorChanged(event: SensorEvent) {
            if (!levelEnabled || event.sensor.type != Sensor.TYPE_ACCELEROMETER) return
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
            invalidate()
        }

        override fun onAccuracyChanged(sensor: Sensor?, accuracy: Int) {
            // 无需处理。
        }
    }

    val isLevelAvailable: Boolean get() = accelerometer != null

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
        if (levelEnabled && isAttachedToWindow) {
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
        val centerX = width / 2f
        val centerY = height / 2f
        // 水平仪横贯整个画面，两侧不留空；旋转后由画布边界自然裁切。
        val halfLength = width / 2f
        val level = abs(rollDegrees) < 1.0f
        val paint = if (level) levelAccentPaint else levelPaint
        canvas.save()
        canvas.rotate(rollDegrees, centerX, centerY)
        canvas.drawLine(centerX - halfLength, centerY, centerX + halfLength, centerY, paint)
        // 两端短刻度，帮助判断水平。
        val tick = dp(7f)
        canvas.drawLine(centerX - halfLength, centerY - tick, centerX - halfLength, centerY + tick, paint)
        canvas.drawLine(centerX + halfLength, centerY - tick, centerX + halfLength, centerY + tick, paint)
        canvas.drawCircle(centerX, centerY, dp(2.5f), focusDotPaint)
        canvas.restore()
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
    }
}
