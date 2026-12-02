package com.lumacraft.camera.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.RectF
import android.os.Handler
import android.os.Looper
import android.util.AttributeSet
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.View
import androidx.core.content.ContextCompat
import com.lumacraft.camera.R
import kotlin.math.min

/**
 * 快门按钮：照片模式为白色圆环 + 白色内圆；视频模式内圆为红色，
 * 录像中变为红色圆角方块（与主流相机交互一致）。按下有轻微缩放反馈。
 */
class ShutterButton @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    var videoMode: Boolean = false
        set(value) {
            if (field != value) {
                field = value
                invalidate()
            }
        }

    var recording: Boolean = false
        set(value) {
            if (field != value) {
                field = value
                invalidate()
            }
        }

    var busy: Boolean = false
        set(value) {
            if (field != value) {
                field = value
                alpha = if (value) 0.45f else 1f
                invalidate()
            }
        }

    /** 长按快门后上下拖动变焦；长按本身不会触发拍照。 */
    var onZoomStart: (() -> Unit)? = null
    var onZoom: ((Float) -> Unit)? = null
    var onZoomEnd: (() -> Unit)? = null

    private val gestureHandler = Handler(Looper.getMainLooper())
    private var longPressActive = false
    private var movedBeforeLongPress = false
    private var downX = 0f
    private var downY = 0f
    private var lastZoomY = 0f
    private val touchSlop = resources.displayMetrics.density * 12f

    private val longPressRunnable = Runnable {
        longPressActive = true
        performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
        onZoomStart?.invoke()
        animate().scaleX(1.06f).scaleY(1.06f).setDuration(80L).start()
    }

    private val density = resources.displayMetrics.density
    private val ringPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(4f)
        color = ContextCompat.getColor(context, R.color.lc_white_60)
    }
    private val innerPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = 0xFFFFFFFF.toInt()
    }
    private val recordPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = ContextCompat.getColor(context, R.color.lc_record_red)
    }
    private val rect = RectF()

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val desired = dp(84f).toInt()
        val width = resolveSize(desired, widthMeasureSpec)
        val height = resolveSize(desired, heightMeasureSpec)
        val size = min(width, height)
        setMeasuredDimension(size, size)
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val centerX = width / 2f
        val centerY = height / 2f
        val radius = min(width, height) / 2f - dp(4f)
        if (radius <= 0f) return

        ringPaint.color = if (recording) {
            ContextCompat.getColor(context, R.color.lc_record_red)
        } else {
            ContextCompat.getColor(context, R.color.lc_white_60)
        }
        canvas.drawCircle(centerX, centerY, radius, ringPaint)

        if (recording) {
            val half = radius * 0.36f
            rect.set(centerX - half, centerY - half, centerX + half, centerY + half)
            canvas.drawRoundRect(rect, dp(8f), dp(8f), recordPaint)
        } else {
            innerPaint.color = if (videoMode) {
                ContextCompat.getColor(context, R.color.lc_record_red)
            } else {
                0xFFFFFFFF.toInt()
            }
            canvas.drawCircle(centerX, centerY, radius * 0.76f, innerPaint)
        }
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        // 禁用/忙碌时也消费触摸，避免事件穿透到预览层触发点击对焦。
        if (!isEnabled || busy) return true
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downX = event.x
                downY = event.y
                lastZoomY = event.y
                movedBeforeLongPress = false
                longPressActive = false
                animate().scaleX(0.92f).scaleY(0.92f).setDuration(90L).start()
                gestureHandler.postDelayed(longPressRunnable, LONG_PRESS_MS)
            }

            MotionEvent.ACTION_MOVE -> {
                if (longPressActive) {
                    val delta = lastZoomY - event.y
                    lastZoomY = event.y
                    if (delta != 0f) onZoom?.invoke(delta)
                } else if (!movedBeforeLongPress &&
                    (kotlin.math.abs(event.x - downX) > touchSlop ||
                        kotlin.math.abs(event.y - downY) > touchSlop)
                ) {
                    movedBeforeLongPress = true
                    gestureHandler.removeCallbacks(longPressRunnable)
                }
            }

            MotionEvent.ACTION_UP -> {
                gestureHandler.removeCallbacks(longPressRunnable)
                animate().scaleX(1f).scaleY(1f).setDuration(120L).start()
                if (longPressActive) {
                    longPressActive = false
                    onZoomEnd?.invoke()
                } else if (!movedBeforeLongPress) {
                    performClick()
                }
            }

            MotionEvent.ACTION_CANCEL -> {
                gestureHandler.removeCallbacks(longPressRunnable)
                animate().scaleX(1f).scaleY(1f).setDuration(120L).start()
                if (longPressActive) {
                    longPressActive = false
                    onZoomEnd?.invoke()
                }
            }
        }
        return true
    }

    override fun onDetachedFromWindow() {
        gestureHandler.removeCallbacks(longPressRunnable)
        super.onDetachedFromWindow()
    }

    override fun performClick(): Boolean {
        super.performClick()
        return true
    }

    private fun dp(value: Float): Float = value * density

    private companion object {
        const val LONG_PRESS_MS = 280L
    }
}
