package com.lumacraft.gallery.editor

import android.app.ActivityManager
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageDecoder
import android.net.Uri
import android.os.Build
import android.util.Log
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlin.math.max
import kotlin.math.sqrt

/**
 * 图片解码：预览用降采样解码，导出按内存上限采样。
 *
 * - API 28+ 使用 ImageDecoder，可读取头部后精确设置目标尺寸；
 * - 必须使用软件 Bitmap（硬件 Bitmap 不能 getPixels）；
 * - API 26-27 回退 BitmapFactory 采样；
 * - 任何损坏文件/权限错误/OOM 返回 null，不崩溃。
 */
object BitmapLoader {

    private const val TAG = "BitmapLoader"

    data class DecodeResult(
        val bitmap: Bitmap,
        val sampled: Boolean,
        val originalWidth: Int,
        val originalHeight: Int
    )

    /** 预览解码：最长边不超过 maxDimension。 */
    suspend fun decodePreview(
        context: Context,
        uri: Uri,
        maxDimension: Int = 1600
    ): Bitmap? = withContext(Dispatchers.IO) {
        val limit = maxDimension.coerceIn(64, 4096)
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                decodeWithImageDecoder(context, uri, maxDimension = limit)?.bitmap
            } else {
                decodeWithBitmapFactory(context, uri, maxDimension = limit)?.bitmap
            }
        } catch (e: Exception) {
            Log.w(TAG, "预览解码失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "预览解码内存不足", oom)
            null
        }
    }

    /** 导出解码：按像素总量上限采样，返回是否发生降采样。 */
    suspend fun decodeForExport(
        context: Context,
        uri: Uri,
        maxPixels: Long
    ): DecodeResult? = withContext(Dispatchers.IO) {
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                decodeWithImageDecoder(context, uri, maxPixels = maxPixels)
            } else {
                decodeWithBitmapFactory(context, uri, maxPixels = maxPixels)
            }
        } catch (e: Exception) {
            Log.w(TAG, "导出解码失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "导出解码内存不足", oom)
            null
        }
    }

    /**
     * 依据 ActivityManager.memoryClass 估算安全像素上限。
     * 12MP ARGB 约 48MB，配合像素副本与编码缓冲在 256MB 堆上仍有余量。
     */
    fun maxExportPixels(context: Context): Long {
        val memoryClassMb = try {
            val manager = context.getSystemService(Context.ACTIVITY_SERVICE) as? ActivityManager
            manager?.memoryClass ?: 256
        } catch (e: Exception) {
            256
        }
        return when {
            memoryClassMb >= 512 -> 16_000_000L
            memoryClassMb >= 256 -> 10_000_000L
            else -> 6_000_000L
        }
    }

    // ---------------------------------------------------------------------
    // ImageDecoder（API 28+）
    // ---------------------------------------------------------------------

    private fun decodeWithImageDecoder(
        context: Context,
        uri: Uri,
        maxDimension: Int = Int.MAX_VALUE,
        maxPixels: Long = Long.MAX_VALUE
    ): DecodeResult? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.P) return null
        val source = ImageDecoder.createSource(context.contentResolver, uri)
        var originalWidth = 0
        var originalHeight = 0
        var sampled = false
        val bitmap = ImageDecoder.decodeBitmap(source) { decoder, info, _ ->
            decoder.setAllocator(ImageDecoder.ALLOCATOR_SOFTWARE)
            originalWidth = info.size.width
            originalHeight = info.size.height
            if (originalWidth > 0 && originalHeight > 0) {
                val area = originalWidth.toDouble() * originalHeight.toDouble()
                val scaleByDimension = if (max(originalWidth, originalHeight) > maxDimension) {
                    maxDimension.toDouble() / max(originalWidth, originalHeight)
                } else {
                    1.0
                }
                val scaleByPixels = if (area > maxPixels) {
                    sqrt(maxPixels.toDouble() / area)
                } else {
                    1.0
                }
                val scale = minOf(scaleByDimension, scaleByPixels)
                if (scale < 0.999) {
                    sampled = true
                    val targetWidth = max(1, (originalWidth * scale).toInt())
                    val targetHeight = max(1, (originalHeight * scale).toInt())
                    decoder.setTargetSize(targetWidth, targetHeight)
                }
            }
        }
        return DecodeResult(bitmap, sampled, originalWidth, originalHeight)
    }

    // ---------------------------------------------------------------------
    // BitmapFactory（API 26-27 回退）
    // ---------------------------------------------------------------------

    private fun decodeWithBitmapFactory(
        context: Context,
        uri: Uri,
        maxDimension: Int = Int.MAX_VALUE,
        maxPixels: Long = Long.MAX_VALUE
    ): DecodeResult? {
        val resolver = context.contentResolver
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        resolver.openInputStream(uri)?.use { stream ->
            BitmapFactory.decodeStream(stream, null, bounds)
        } ?: return null
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null

        val area = bounds.outWidth.toDouble() * bounds.outHeight.toDouble()
        val dimensionLimit = if (maxDimension == Int.MAX_VALUE) {
            sqrt(maxPixels.toDouble())
        } else {
            maxDimension.toDouble()
        }
        var sampleSize = 1
        while (bounds.outWidth / sampleSize > dimensionLimit ||
            bounds.outHeight / sampleSize > dimensionLimit ||
            (area / (sampleSize.toDouble() * sampleSize)) > maxPixels
        ) {
            sampleSize *= 2
            if (sampleSize > 1024) break
        }
        val options = BitmapFactory.Options().apply {
            inSampleSize = sampleSize
            inPreferredConfig = Bitmap.Config.ARGB_8888
        }
        val bitmap = resolver.openInputStream(uri)?.use { stream ->
            BitmapFactory.decodeStream(stream, null, options)
        } ?: return null
        return DecodeResult(
            bitmap = bitmap,
            sampled = sampleSize > 1,
            originalWidth = bounds.outWidth,
            originalHeight = bounds.outHeight
        )
    }
}
