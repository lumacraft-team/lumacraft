package com.lumacraft.camera.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.util.AttributeSet
import android.view.View
import kotlin.math.max

/**
 * 预览直方图：显示亮度填充与 RGB 曲线。
 *
 * 数据来源为 GL 预览的 128×128 中心区域读回（每 6 帧、约 5Hz），
 * 属于辅助监看而非精确测光；数据为空时绘制中线占位。
 */
class HistogramView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    private var luma: IntArray? = null
    private var red: IntArray? = null
    private var green: IntArray? = null
    private var blue: IntArray? = null

    private val density = resources.displayMetrics.density
    private val backgroundPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = 0xB3000000.toInt()
    }
    private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1f)
        color = 0x4DFFFFFF
    }
    private val lumaFillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = 0x40FFFFFF
    }
    private val redPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1f)
        color = 0xCCFF6B6B.toInt()
    }
    private val greenPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1f)
        color = 0xCC34D399.toInt()
    }
    private val bluePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1f)
        color = 0xCC60A5FA.toInt()
    }
    // 外框画笔预分配，避免 onDraw 中分配对象造成掉帧。
    private val framePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = dp(1f)
        color = 0x33FFFFFF
    }
    private val path = Path()

    fun setHistogram(
        lumaValues: IntArray?,
        redValues: IntArray?,
        greenValues: IntArray?,
        blueValues: IntArray?
    ) {
        luma = lumaValues
        red = redValues
        green = greenValues
        blue = blueValues
        invalidate()
    }

    fun clear() {
        luma = null
        red = null
        green = null
        blue = null
        invalidate()
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val radius = dp(8f)
        canvas.drawRoundRect(0f, 0f, width.toFloat(), height.toFloat(), radius, radius, backgroundPaint)
        val padding = dp(4f)
        val left = padding
        val top = padding
        val right = width - padding
        val bottom = height - padding
        if (right <= left || bottom <= top) return

        canvas.save()
        canvas.clipRect(left, top, right, bottom)

        val values = luma
        if (values == null) {
            val midY = (top + bottom) / 2f
            canvas.drawLine(left, midY, right, midY, strokePaint)
            canvas.restore()
            return
        }

        // 避免 onDraw 中创建临时集合；直接对四个数组求最大值。
        var maximum = 1
        luma?.let { for (value in it) maximum = max(maximum, value) }
        red?.let { for (value in it) maximum = max(maximum, value) }
        green?.let { for (value in it) maximum = max(maximum, value) }
        blue?.let { for (value in it) maximum = max(maximum, value) }
        val widthSpan = right - left
        val heightSpan = bottom - top

        // 亮度区域填充。
        path.reset()
        path.moveTo(left, bottom)
        for (i in 0 until 256) {
            val x = left + widthSpan * (i / 255f)
            val value = luma?.getOrNull(i) ?: 0
            val y = bottom - heightSpan * (value.toFloat() / maximum)
            path.lineTo(x, y)
        }
        path.lineTo(right, bottom)
        path.close()
        canvas.drawPath(path, lumaFillPaint)

        drawCurve(canvas, red, maximum, left, right, bottom, top, redPaint)
        drawCurve(canvas, green, maximum, left, right, bottom, top, greenPaint)
        drawCurve(canvas, blue, maximum, left, right, bottom, top, bluePaint)

        canvas.restore()
        // 外框。
        canvas.drawRoundRect(
            0f, 0f, width.toFloat(), height.toFloat(), radius, radius, framePaint
        )
    }

    private fun drawCurve(
        canvas: Canvas,
        values: IntArray?,
        maximum: Int,
        left: Float,
        right: Float,
        bottom: Float,
        top: Float,
        paint: Paint
    ) {
        val array = values ?: return
        path.reset()
        val widthSpan = right - left
        val heightSpan = bottom - top
        for (i in 0 until 256) {
            val x = left + widthSpan * (i / 255f)
            val value = array.getOrNull(i) ?: 0
            val y = bottom - heightSpan * (value.toFloat() / maximum)
            if (i == 0) path.moveTo(x, y) else path.lineTo(x, y)
        }
        canvas.drawPath(path, paint)
    }

    private fun dp(value: Float): Float = value * density
}
