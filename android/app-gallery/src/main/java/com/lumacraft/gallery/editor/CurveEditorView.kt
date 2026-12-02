package com.lumacraft.gallery.editor

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.View
import com.lumacraft.gallery.R
import kotlin.math.abs
import kotlin.math.max

/**
 * 曲线编辑器：显示 0..1 输入/输出网格、当前通道曲线与控制点。
 *
 * 交互：
 * - 点按空白处添加控制点（上限 12 个）；
 * - 拖动控制点调整（x 被限制在相邻点之间，避免曲线折返）；
 * - 外部通过 [setPoints] 同步（加载配方/切换通道），不会触发回调。
 *
 * 曲线使用 [CurveInterpolator] 的单调三次插值绘制，与渲染端完全一致。
 */
class CurveEditorView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : View(context, attrs, defStyleAttr) {

    var onCurveChanged: ((List<CurvePoint>) -> Unit)? = null

    private var points: List<CurvePoint> = CurveSet.IDENTITY_POINTS
    private var channel: CurveChannel = CurveChannel.LUMA
    private var dragIndex = -1

    private val density = resources.displayMetrics.density
    private val pointRadius = 6f * density
    private val touchRadius = 24f * density
    private val contentRect = RectF()

    private val gridPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#33FFFFFF")
        style = Paint.Style.STROKE
        strokeWidth = 1f * density
    }
    private val diagonalPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#22FFFFFF")
        style = Paint.Style.STROKE
        strokeWidth = 1f * density
        pathEffect = android.graphics.DashPathEffect(floatArrayOf(8f * density, 8f * density), 0f)
    }
    private val curvePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 2.4f * density
        strokeCap = Paint.Cap.ROUND
    }
    private val pointPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
    }
    private val pointStrokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.parseColor("#FF0F1115")
        style = Paint.Style.STROKE
        strokeWidth = 2f * density
    }

    init {
        setBackgroundColor(context.getColor(R.color.surface_variant))
        updateChannelColor()
    }

    fun setPoints(newPoints: List<CurvePoint>) {
        points = CurveSet.sanitizePoints(newPoints)
        dragIndex = -1
        invalidate()
    }

    fun getPoints(): List<CurvePoint> = points

    fun setCurveChannel(newChannel: CurveChannel) {
        channel = newChannel
        updateChannelColor()
        invalidate()
    }

    private fun updateChannelColor() {
        val color = when (channel) {
            CurveChannel.LUMA -> context.getColor(R.color.accent_teal)
            CurveChannel.RGB -> Color.WHITE
            CurveChannel.RED -> Color.parseColor("#F87171")
            CurveChannel.GREEN -> Color.parseColor("#34D399")
            CurveChannel.BLUE -> Color.parseColor("#60A5FA")
        }
        curvePaint.color = color
        pointPaint.color = color
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val left = paddingLeft + 14f * density
        val top = paddingTop + 14f * density
        val right = width - paddingRight - 14f * density
        val bottom = height - paddingBottom - 14f * density
        if (right <= left || bottom <= top) return
        contentRect.set(left, top, right, bottom)

        // 网格
        val gridCount = 4
        for (i in 0..gridCount) {
            val fraction = i.toFloat() / gridCount
            val x = left + (right - left) * fraction
            val y = top + (bottom - top) * fraction
            canvas.drawLine(x, top, x, bottom, gridPaint)
            canvas.drawLine(left, y, right, y, gridPaint)
        }
        // 对角参考线
        canvas.drawLine(left, bottom, right, top, diagonalPaint)

        // 曲线
        val path = Path()
        val samples = 128
        for (i in 0..samples) {
            val x = i.toFloat() / samples
            val y = CurveInterpolator.evaluate(points, x)
            val px = left + (right - left) * x
            val py = bottom - (bottom - top) * y.coerceIn(0f, 1f)
            if (i == 0) path.moveTo(px, py) else path.lineTo(px, py)
        }
        canvas.drawPath(path, curvePaint)

        // 控制点
        for (index in points.indices) {
            val point = points[index]
            val px = left + (right - left) * point.x.coerceIn(0f, 1f)
            val py = bottom - (bottom - top) * point.y.coerceIn(0f, 1f)
            val radius = if (index == dragIndex) pointRadius + 2f * density else pointRadius
            canvas.drawCircle(px, py, radius, pointPaint)
            canvas.drawCircle(px, py, radius, pointStrokePaint)
        }
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (contentRect.width() <= 0f || contentRect.height() <= 0f) return false
        val x = ((event.x - contentRect.left) / contentRect.width()).coerceIn(0f, 1f)
        val y = (1f - (event.y - contentRect.top) / contentRect.height()).coerceIn(0f, 1f)

        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                val nearest = findNearestPoint(event.x, event.y)
                if (nearest >= 0) {
                    dragIndex = nearest
                } else if (points.size < CurveSet.MAX_POINTS) {
                    val inserted = CurveSet.sanitizePoints(points + CurvePoint(x, y))
                    points = inserted
                    dragIndex = inserted.indexOfFirst {
                        abs(it.x - x) < 0.02f && abs(it.y - y) < 0.02f
                    }.coerceAtLeast(0)
                    notifyChanged()
                } else {
                    return false
                }
                invalidate()
                return true
            }

            MotionEvent.ACTION_MOVE -> {
                if (dragIndex in points.indices) {
                    val updated = points.toMutableList()
                    val minX = if (dragIndex > 0) updated[dragIndex - 1].x + 0.01f else 0f
                    val maxX = if (dragIndex < updated.size - 1) {
                        updated[dragIndex + 1].x - 0.01f
                    } else {
                        1f
                    }
                    val safeMax = max(minX, maxX)
                    val newX = x.coerceIn(minX, safeMax)
                    updated[dragIndex] = CurvePoint(newX, y)
                    points = CurveSet.sanitizePoints(updated)
                    dragIndex = dragIndex.coerceIn(0, points.size - 1)
                    notifyChanged()
                    invalidate()
                }
                return true
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                dragIndex = -1
                invalidate()
                return true
            }
        }
        return super.onTouchEvent(event)
    }

    private fun findNearestPoint(touchX: Float, touchY: Float): Int {
        var bestIndex = -1
        var bestDistance = touchRadius
        val left = contentRect.left
        val top = contentRect.top
        val right = contentRect.right
        val bottom = contentRect.bottom
        for (index in points.indices) {
            val point = points[index]
            val px = left + (right - left) * point.x
            val py = bottom - (bottom - top) * point.y
            val distance = kotlin.math.sqrt((px - touchX) * (px - touchX) + (py - touchY) * (py - touchY))
            if (distance <= bestDistance) {
                bestDistance = distance
                bestIndex = index
            }
        }
        return bestIndex
    }

    private fun notifyChanged() {
        onCurveChanged?.invoke(points)
    }
}
