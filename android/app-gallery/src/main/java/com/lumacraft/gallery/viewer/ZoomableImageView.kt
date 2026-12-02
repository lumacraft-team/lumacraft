package com.lumacraft.gallery.viewer

import android.content.Context
import android.graphics.Matrix
import android.graphics.drawable.Drawable
import android.util.AttributeSet
import android.view.GestureDetector
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import androidx.appcompat.widget.AppCompatImageView
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/**
 * 支持双指缩放、拖动、双击放大的 ImageView。
 *
 * 与 ViewPager2 的协作：
 * - 缩放为 1 时不拦截父容器，水平滑动交给 ViewPager2 翻页；
 * - 放大后 requestDisallowInterceptTouchEvent(true)，拖动查看细节；
 * - 双击恢复/放大；单击回调用于显隐工具栏。
 *
 * 使用 MATRIX 缩放并做边界钳制，避免图片被拖出屏幕。
 */
class ZoomableImageView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : AppCompatImageView(context, attrs, defStyleAttr),
    ScaleGestureDetector.OnScaleGestureListener,
    GestureDetector.OnGestureListener,
    GestureDetector.OnDoubleTapListener {

    var onSingleTap: (() -> Unit)? = null

    private val transform = Matrix()
    private val scaleDetector = ScaleGestureDetector(context, this)
    private val gestureDetector = GestureDetector(context, this).apply {
        setOnDoubleTapListener(this@ZoomableImageView)
    }
    private val touchSlop = (context.resources.displayMetrics.density * 6f)

    private var baseScale = 1f
    /** 用户相对适配尺寸的缩放倍数，1 表示适配屏幕。 */
    private var userScale = 1f
    private var lastX = 0f
    private var lastY = 0f
    private var dragging = false

    init {
        scaleType = ScaleType.MATRIX
        isClickable = true
    }

    override fun setImageDrawable(drawable: Drawable?) {
        super.setImageDrawable(drawable)
        post { configureBaseMatrix() }
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        configureBaseMatrix()
    }

    /** 恢复适配屏幕的初始缩放与位置。 */
    fun resetTransform() {
        configureBaseMatrix()
    }

    private fun configureBaseMatrix() {
        val drawable = drawable ?: return
        val viewWidth = width - paddingLeft - paddingRight
        val viewHeight = height - paddingTop - paddingBottom
        val drawableWidth = drawable.intrinsicWidth
        val drawableHeight = drawable.intrinsicHeight
        if (viewWidth <= 0 || viewHeight <= 0 || drawableWidth <= 0 || drawableHeight <= 0) {
            android.util.Log.d(
                "ZoomableImageView",
                "skip matrix v=$viewWidth x $viewHeight d=$drawableWidth x $drawableHeight"
            )
            return
        }

        baseScale = min(viewWidth.toFloat() / drawableWidth, viewHeight.toFloat() / drawableHeight)
        android.util.Log.d(
            "ZoomableImageView",
            "matrix v=$viewWidth x $viewHeight d=$drawableWidth x $drawableHeight base=$baseScale"
        )
        userScale = 1f
        transform.reset()
        transform.postScale(baseScale, baseScale)
        val dx = paddingLeft + (viewWidth - drawableWidth * baseScale) / 2f
        val dy = paddingTop + (viewHeight - drawableHeight * baseScale) / 2f
        transform.postTranslate(dx, dy)
        imageMatrix = transform
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (drawable == null) return super.onTouchEvent(event)
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                lastX = event.x
                lastY = event.y
                dragging = false
                if (userScale > 1.01f) {
                    parent?.requestDisallowInterceptTouchEvent(true)
                }
            }

            MotionEvent.ACTION_POINTER_DOWN -> {
                parent?.requestDisallowInterceptTouchEvent(true)
            }

            MotionEvent.ACTION_POINTER_UP -> {
                // 双指抬起一指后继续单指拖动时，用剩余手指位置重置基准点，避免跳变。
                val index = event.actionIndex
                if (index in 0 until event.pointerCount) {
                    lastX = event.getX(index)
                    lastY = event.getY(index)
                }
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                parent?.requestDisallowInterceptTouchEvent(false)
            }
        }

        scaleDetector.onTouchEvent(event)
        gestureDetector.onTouchEvent(event)

        when (event.actionMasked) {
            MotionEvent.ACTION_MOVE -> {
                if (!scaleDetector.isInProgress && userScale > 1.01f && event.pointerCount == 1) {
                    val dx = event.x - lastX
                    val dy = event.y - lastY
                    if (!dragging && abs(dx) + abs(dy) > touchSlop) dragging = true
                    if (dragging) {
                        transform.postTranslate(dx, dy)
                        clampTransform()
                        imageMatrix = transform
                        parent?.requestDisallowInterceptTouchEvent(true)
                    }
                }
                lastX = event.x
                lastY = event.y
            }
        }
        return true
    }

    // ---------------------------------------------------------------------
    // 缩放
    // ---------------------------------------------------------------------

    override fun onScaleBegin(detector: ScaleGestureDetector): Boolean {
        parent?.requestDisallowInterceptTouchEvent(true)
        return true
    }

    override fun onScale(detector: ScaleGestureDetector): Boolean {
        val factor = detector.scaleFactor
        if (!factor.isFinite() || factor <= 0f) return true
        val target = (userScale * factor).coerceIn(MIN_USER_SCALE, MAX_USER_SCALE)
        val applied = target / userScale
        if (applied == 1f) return true
        userScale = target
        transform.postScale(applied, applied, detector.focusX, detector.focusY)
        clampTransform()
        imageMatrix = transform
        return true
    }

    override fun onScaleEnd(detector: ScaleGestureDetector) {
        if (userScale < 1.01f) {
            parent?.requestDisallowInterceptTouchEvent(false)
        }
    }

    /** 把图片边界限制在视图内（放大时）；小于视图时自动居中。 */
    private fun clampTransform() {
        val drawable = drawable ?: return
        val values = FloatArray(9)
        transform.getValues(values)
        val scaleX = values[Matrix.MSCALE_X]
        val scaleY = values[Matrix.MSCALE_Y]
        if (!scaleX.isFinite() || !scaleY.isFinite() || scaleX <= 0f || scaleY <= 0f) return

        val contentWidth = drawable.intrinsicWidth * scaleX
        val contentHeight = drawable.intrinsicHeight * scaleY
        val viewWidth = width - paddingLeft - paddingRight
        val viewHeight = height - paddingTop - paddingBottom
        var transX = values[Matrix.MTRANS_X]
        var transY = values[Matrix.MTRANS_Y]

        transX = if (contentWidth <= viewWidth) {
            paddingLeft + (viewWidth - contentWidth) / 2f
        } else {
            transX.coerceIn(width - paddingRight - contentWidth, paddingLeft.toFloat())
        }
        transY = if (contentHeight <= viewHeight) {
            paddingTop + (viewHeight - contentHeight) / 2f
        } else {
            transY.coerceIn(height - paddingBottom - contentHeight, paddingTop.toFloat())
        }

        values[Matrix.MTRANS_X] = transX
        values[Matrix.MTRANS_Y] = transY
        transform.setValues(values)
    }

    // ---------------------------------------------------------------------
    // 手势
    // ---------------------------------------------------------------------

    override fun onDoubleTap(e: MotionEvent): Boolean {
        parent?.requestDisallowInterceptTouchEvent(true)
        if (userScale > 1.05f) {
            userScale = 1f
            configureBaseMatrix()
            parent?.requestDisallowInterceptTouchEvent(false)
        } else {
            val target = DOUBLE_TAP_SCALE.coerceAtMost(MAX_USER_SCALE)
            val factor = target / userScale
            userScale = target
            transform.postScale(factor, factor, e.x, e.y)
            clampTransform()
            imageMatrix = transform
        }
        return true
    }

    override fun onDoubleTapEvent(e: MotionEvent): Boolean = true

    override fun onSingleTapConfirmed(e: MotionEvent): Boolean {
        onSingleTap?.invoke()
        return true
    }

    override fun onDown(e: MotionEvent): Boolean = true

    override fun onShowPress(e: MotionEvent) = Unit

    override fun onSingleTapUp(e: MotionEvent): Boolean = false

    override fun onScroll(
        e1: MotionEvent?,
        e2: MotionEvent,
        distanceX: Float,
        distanceY: Float
    ): Boolean = false

    override fun onLongPress(e: MotionEvent) = Unit

    override fun onFling(
        e1: MotionEvent?,
        e2: MotionEvent,
        velocityX: Float,
        velocityY: Float
    ): Boolean = false

    companion object {
        private const val MIN_USER_SCALE = 1f
        private const val MAX_USER_SCALE = 6f
        private const val DOUBLE_TAP_SCALE = 2.5f
    }
}
