package com.lumacraft.gallery.ui

import android.content.Context
import android.util.AttributeSet
import android.widget.FrameLayout

/**
 * 宽度决定高度的正方形容器，用于相册网格单元格。
 *
 * RecyclerView + GridLayoutManager 无法通过 XML 直接得到正方形 item
 * （ConstraintLayout 的 ratio 需要父约束），因此在测量阶段把高度固定为宽度。
 */
class SquareFrameLayout @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : FrameLayout(context, attrs, defStyleAttr) {

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val width = MeasureSpec.getSize(widthMeasureSpec)
        val exactWidth = MeasureSpec.makeMeasureSpec(width, MeasureSpec.EXACTLY)
        super.onMeasure(exactWidth, MeasureSpec.makeMeasureSpec(width, MeasureSpec.EXACTLY))
    }
}
