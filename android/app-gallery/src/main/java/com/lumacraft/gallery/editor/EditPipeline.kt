package com.lumacraft.gallery.editor

import android.graphics.Bitmap
import com.lumacraft.shared.lut.Lut3D
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

/**
 * 编辑渲染管线：美化 → LUT → Log 还原 → 调色 + 曲线。
 *
 * 输入 Bitmap 不被修改；输出新 Bitmap 由调用方负责回收。
 * 像素数组只保留一份，LUT 阶段原地修改，降低大图 OOM 风险。
 * 取消检查：美化与调色阶段逐行/分批检查；LUT 阶段为单次数组遍历，耗时短且不可中断。
 */
object EditPipeline {

    suspend fun render(
        source: Bitmap,
        recipe: EditRecipe,
        lut: Lut3D?,
        logLut: Lut3D?
    ): Bitmap {
        require(!source.isRecycled) { "源图已回收" }
        val width = source.width
        val height = source.height
        require(width > 0 && height > 0) { "图片尺寸非法" }

        val safe = recipe.sanitized()
        val context = currentCoroutineContext()
        val pixels = IntArray(width * height)
        source.getPixels(pixels, 0, width, 0, 0, width, height)
        context.ensureActive()

        if (!safe.beautify.isIdentity()) {
            Beautify.apply(pixels, width, height, safe.beautify)
            context.ensureActive()
        }
        if (lut != null && safe.lutStrength > 0.001f) {
            lut.applyToPixels(pixels, safe.lutStrength)
        }
        if (logLut != null && safe.logStrength > 0.001f) {
            logLut.applyToPixels(pixels, safe.logStrength)
        }
        context.ensureActive()
        if (!safe.adjustments.isIdentity() || !safe.curves.isIdentity()) {
            ColorAdjustments.apply(pixels, width, height, safe.adjustments, safe.curves)
        }
        context.ensureActive()

        val output = try {
            Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        } catch (oom: OutOfMemoryError) {
            throw IllegalStateException("内存不足，无法创建 ${width}x$height 的导出位图", oom)
        }
        try {
            output.setPixels(pixels, 0, width, 0, 0, width, height)
        } catch (t: Throwable) {
            output.recycle()
            throw t
        }
        return output
    }
}
