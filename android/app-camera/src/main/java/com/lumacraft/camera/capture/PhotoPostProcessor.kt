package com.lumacraft.camera.capture

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.util.Log
import com.lumacraft.shared.lut.Lut3D
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlin.math.floor

/**
 * 照片后处理：采样解码、生成 LUT 副本、读取尺寸/视频元数据。
 *
 * 为什么不用 shared 的 `Lut3D.applyToBitmap`：该方法一次性分配整张 IntArray，且不可取消，
 * 对 12MP/48MP 原图存在 OOM 风险。这里按行处理（内存上限约一行 ARGB），每行检查协程取消，
 * 并复用 shared 的 3D LUT 数据与三线性插值约定，输出结果与 GPU/相册端一致。
 */
object PhotoPostProcessor {

    private const val TAG = "PhotoPostProcessor"

    /** LUT 副本最长边上限：兼顾细节与内存（4096×3072 ARGB 约 48MB，仍需谨慎）。 */
    const val MAX_BAKE_DIMENSION = 4096

    data class ImageBounds(val width: Int, val height: Int)

    fun readBounds(context: Context, uri: Uri): ImageBounds? {
        return try {
            val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            decodeFileDescriptor(context, uri, options)
            if (options.outWidth <= 0 || options.outHeight <= 0) {
                context.contentResolver.openInputStream(uri)?.use { stream ->
                    BitmapFactory.decodeStream(stream, null, options)
                }
            }
            val width = options.outWidth
            val height = options.outHeight
            if (width > 0 && height > 0) ImageBounds(width, height) else null
        } catch (e: Exception) {
            Log.w(TAG, "读取图片尺寸失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "读取图片尺寸内存不足", oom)
            null
        }
    }

    fun readVideoBounds(context: Context, uri: Uri): ImageBounds? {
        val retriever = MediaMetadataRetriever()
        return try {
            retriever.setDataSource(context, uri)
            val width = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_VIDEO_WIDTH)
                ?.toIntOrNull()
            val height = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_VIDEO_HEIGHT)
                ?.toIntOrNull()
            if (width != null && height != null && width > 0 && height > 0) {
                ImageBounds(width, height)
            } else {
                null
            }
        } catch (e: Exception) {
            Log.w(TAG, "读取视频尺寸失败", e)
            null
        } finally {
            try {
                retriever.release()
            } catch (e: Exception) {
                // 忽略释放异常。
            }
        }
    }

    fun decodeSampled(context: Context, uri: Uri, maxDimension: Int): Bitmap? {
        val limit = maxDimension.coerceIn(256, 8192)
        return try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            decodeFileDescriptor(context, uri, bounds)
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) {
                context.contentResolver.openInputStream(uri)?.use { stream ->
                    BitmapFactory.decodeStream(stream, null, bounds)
                }
            }
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
            var sampleSize = 1
            while (bounds.outWidth / sampleSize > limit || bounds.outHeight / sampleSize > limit) {
                sampleSize *= 2
                if (sampleSize > 1024) break
            }
            val options = BitmapFactory.Options().apply {
                inSampleSize = sampleSize
                inPreferredConfig = Bitmap.Config.ARGB_8888
            }
            decodeFileDescriptor(context, uri, options)
                ?: context.contentResolver.openInputStream(uri)?.use { stream ->
                    BitmapFactory.decodeStream(stream, null, options)
                }
        } catch (e: Exception) {
            Log.w(TAG, "采样解码失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "采样解码内存不足", oom)
            null
        }
    }

    /**
     * 生成 LUT 副本并返回 Bitmap（调用方负责 recycle）。可取消：每行检查协程状态。
     *
     * @param flatten 平化预览强度 0..1，与 GL 着色器的 Log 模拟保持一致；再叠加 LUT。
     * @param flattenLut 逐通道平化 Log LUT（模拟）；为空时退化为通用降对比/降饱和公式。
     */
    suspend fun bakeLutCopy(
        context: Context,
        sourceUri: Uri,
        lut: Lut3D,
        strength: Float,
        flatten: Float,
        flattenLut: Lut3D? = null,
        maxDimension: Int = MAX_BAKE_DIMENSION,
        onProgress: (Float) -> Unit
    ): Bitmap? {
        val source = withContext(Dispatchers.IO) {
            decodeSampled(context, sourceUri, maxDimension)
        } ?: return null
        return try {
            withContext(Dispatchers.Default) {
                applyLut(source, lut, strength, flatten, flattenLut, onProgress)
            }
        } finally {
            if (!source.isRecycled) source.recycle()
        }
    }

    private suspend fun applyLut(
        source: Bitmap,
        lut: Lut3D,
        strength: Float,
        flatten: Float,
        flattenLut: Lut3D?,
        onProgress: (Float) -> Unit
    ): Bitmap {
        val width = source.width
        val height = source.height
        if (width <= 0 || height <= 0) throw IllegalStateException("图片尺寸非法")
        val target = try {
            Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        } catch (oom: OutOfMemoryError) {
            throw IllegalStateException("内存不足，无法创建 LUT 副本位图", oom)
        }
        try {
            val data = lut.copyData()
            val domainMin = lut.copyDomainMin()
            val domainMax = lut.copyDomainMax()
            val size = lut.size
            val last = (size - 1).toFloat()
            val invRangeR = 1f / (domainMax[0] - domainMin[0])
            val invRangeG = 1f / (domainMax[1] - domainMin[1])
            val invRangeB = 1f / (domainMax[2] - domainMin[2])
            val strideY = size * 3
            val strideZ = size * size * 3
            val safeStrength = strength.coerceIn(0f, 1f)
            val safeFlatten = flatten.coerceIn(0f, 1f)
            // 平化 LUT 为逐通道曲线：沿 (v,v,v) 对角线采样一次生成 256 查找表，
            // 避免每个像素再做一次三维插值；CPU 副本仍与 GL 预览使用同一组近似曲线。
            val flattenCurve = if (safeFlatten > 0.001f && flattenLut != null) {
                buildDiagonalCurve(flattenLut)
            } else {
                null
            }
            val row = IntArray(width)
            val scratch = FloatArray(3)

            for (y in 0 until height) {
                currentCoroutineContext().ensureActive()
                source.getPixels(row, 0, width, 0, y, width, 1)
                for (x in 0 until width) {
                    val color = row[x]
                    val alpha = (color ushr 24) and 0xFF
                    var r = ((color ushr 16) and 0xFF) * (1f / 255f)
                    var g = ((color ushr 8) and 0xFF) * (1f / 255f)
                    var b = (color and 0xFF) * (1f / 255f)

                    // 与 GL 片元着色器一致的平化预览（模拟 Log 监看）：
                    // 优先按平化 LUT 的逐通道曲线映射，纹理不可用时退化为通用降对比/降饱和。
                    if (safeFlatten > 0.001f) {
                        if (flattenCurve != null) {
                            r += (sampleCurve(flattenCurve, r) - r) * safeFlatten
                            g += (sampleCurve(flattenCurve, g) - g) * safeFlatten
                            b += (sampleCurve(flattenCurve, b) - b) * safeFlatten
                        } else {
                            val luma = 0.2126f * r + 0.7152f * g + 0.0722f * b
                            var fr = luma + (r - luma) * (1f - 0.45f * safeFlatten)
                            var fg = luma + (g - luma) * (1f - 0.45f * safeFlatten)
                            var fb = luma + (b - luma) * (1f - 0.45f * safeFlatten)
                            fr = (fr - 0.5f) * (1f - 0.35f * safeFlatten) + 0.5f
                            fg = (fg - 0.5f) * (1f - 0.35f * safeFlatten) + 0.5f
                            fb = (fb - 0.5f) * (1f - 0.35f * safeFlatten) + 0.5f
                            r = r + (fr - r) * safeFlatten
                            g = g + (fg - g) * safeFlatten
                            b = b + (fb - b) * safeFlatten
                        }
                    }

                    val pr = ((r - domainMin[0]) * invRangeR).coerceIn(0f, 1f) * last
                    val pg = ((g - domainMin[1]) * invRangeG).coerceIn(0f, 1f) * last
                    val pb = ((b - domainMin[2]) * invRangeB).coerceIn(0f, 1f) * last

                    val r0 = floor(pr).toInt().coerceIn(0, size - 2)
                    val g0 = floor(pg).toInt().coerceIn(0, size - 2)
                    val b0 = floor(pb).toInt().coerceIn(0, size - 2)
                    val fr = pr - r0
                    val fg = pg - g0
                    val fb = pb - b0

                    val i000 = ((b0 * size + g0) * size + r0) * 3
                    val i100 = i000 + 3
                    val i010 = i000 + strideY
                    val i110 = i010 + 3
                    val i001 = i000 + strideZ
                    val i101 = i001 + 3
                    val i011 = i001 + strideY
                    val i111 = i011 + 3

                    val w000 = (1f - fr) * (1f - fg) * (1f - fb)
                    val w100 = fr * (1f - fg) * (1f - fb)
                    val w010 = (1f - fr) * fg * (1f - fb)
                    val w110 = fr * fg * (1f - fb)
                    val w001 = (1f - fr) * (1f - fg) * fb
                    val w101 = fr * (1f - fg) * fb
                    val w011 = (1f - fr) * fg * fb
                    val w111 = fr * fg * fb

                    for (c in 0 until 3) {
                        scratch[c] = data[i000 + c] * w000 +
                            data[i100 + c] * w100 +
                            data[i010 + c] * w010 +
                            data[i110 + c] * w110 +
                            data[i001 + c] * w001 +
                            data[i101 + c] * w101 +
                            data[i011 + c] * w011 +
                            data[i111 + c] * w111
                    }

                    val outR = (r + (scratch[0] - r) * safeStrength).coerceIn(0f, 1f)
                    val outG = (g + (scratch[1] - g) * safeStrength).coerceIn(0f, 1f)
                    val outB = (b + (scratch[2] - b) * safeStrength).coerceIn(0f, 1f)
                    val nr = (outR * 255f + 0.5f).toInt().coerceIn(0, 255)
                    val ng = (outG * 255f + 0.5f).toInt().coerceIn(0, 255)
                    val nb = (outB * 255f + 0.5f).toInt().coerceIn(0, 255)
                    row[x] = (alpha shl 24) or (nr shl 16) or (ng shl 8) or nb
                }
                target.setPixels(row, 0, width, 0, y, width, 1)
                if (y % 16 == 0) {
                    onProgress(y.toFloat() / height)
                }
            }
            onProgress(1f)
            return target
        } catch (t: Throwable) {
            if (!target.isRecycled) target.recycle()
            throw t
        }
    }

    /**
     * 沿 3D LUT 对角线 (v,v,v) 采样，生成 256 项逐通道曲线。
     * 仅适用于 Log 平化这类三通道共用曲线的 LUT；用于避免逐像素三维插值。
     */
    private fun buildDiagonalCurve(lut: Lut3D): FloatArray {
        val data = lut.copyData()
        val domainMin = lut.copyDomainMin()
        val domainMax = lut.copyDomainMax()
        val size = lut.size
        val last = (size - 1).toFloat()
        val invRangeR = 1f / (domainMax[0] - domainMin[0])
        val invRangeG = 1f / (domainMax[1] - domainMin[1])
        val invRangeB = 1f / (domainMax[2] - domainMin[2])
        val strideY = size * 3
        val strideZ = size * size * 3
        val curve = FloatArray(256)
        for (i in 0 until 256) {
            val v = i / 255f
            val pr = ((v - domainMin[0]) * invRangeR).coerceIn(0f, 1f) * last
            val pg = ((v - domainMin[1]) * invRangeG).coerceIn(0f, 1f) * last
            val pb = ((v - domainMin[2]) * invRangeB).coerceIn(0f, 1f) * last
            val r0 = floor(pr).toInt().coerceIn(0, size - 2)
            val g0 = floor(pg).toInt().coerceIn(0, size - 2)
            val b0 = floor(pb).toInt().coerceIn(0, size - 2)
            val fr = pr - r0
            val fg = pg - g0
            val fb = pb - b0
            val i000 = ((b0 * size + g0) * size + r0) * 3
            val i100 = i000 + 3
            val i010 = i000 + strideY
            val i110 = i010 + 3
            val i001 = i000 + strideZ
            val i101 = i001 + 3
            val i011 = i001 + strideY
            val i111 = i011 + 3
            val w000 = (1f - fr) * (1f - fg) * (1f - fb)
            val w100 = fr * (1f - fg) * (1f - fb)
            val w010 = (1f - fr) * fg * (1f - fb)
            val w110 = fr * fg * (1f - fb)
            val w001 = (1f - fr) * (1f - fg) * fb
            val w101 = fr * (1f - fg) * fb
            val w011 = (1f - fr) * fg * fb
            val w111 = fr * fg * fb
            curve[i] = (data[i000] * w000 + data[i100] * w100 +
                data[i010] * w010 + data[i110] * w110 +
                data[i001] * w001 + data[i101] * w101 +
                data[i011] * w011 + data[i111] * w111).coerceIn(0f, 1f)
        }
        return curve
    }

    private fun sampleCurve(curve: FloatArray, value: Float): Float {
        val x = value.coerceIn(0f, 1f) * (curve.size - 1)
        val i0 = floor(x).toInt().coerceIn(0, curve.size - 2)
        val fraction = x - i0
        return curve[i0] + (curve[i0 + 1] - curve[i0]) * fraction
    }

    /** 通过可 seek 的文件描述符解码；Android 14+ 的 content 流可能不支持 BitmapFactory。 */
    private fun decodeFileDescriptor(
        context: Context,
        uri: Uri,
        options: BitmapFactory.Options
    ): Bitmap? {
        return try {
            context.contentResolver.openFileDescriptor(uri, "r")?.use { descriptor ->
                BitmapFactory.decodeFileDescriptor(descriptor.fileDescriptor, null, options)
            }
        } catch (e: Exception) {
            Log.w(TAG, "文件描述符解码失败：$uri", e)
            null
        }
    }
}
