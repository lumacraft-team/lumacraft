package com.lumacraft.shared.batch

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import kotlin.math.max
import kotlin.math.roundToInt

/**
 * 批量导出的 Android 位图编解码辅助。
 *
 * 与 [BatchProcessor] 分工：处理器负责队列/进度/取消/命名/失败汇总，本对象负责
 * 「采样解码 → 缩放到长边上限 → JPEG/PNG/WebP 压缩」的像素层工作。
 * App 层只需把 ContentResolver 的输出流交给 [export]，即可完成一次导出。
 *
 * 资源约定：
 * - [decodeSampled] 返回的 Bitmap 由调用方回收；
 * - [export] 内部创建的缩放副本会在 finally 中回收，源 Bitmap 不动；
 * - 所有方法都不会关闭调用方传入的流（由调用方 `use`）；
 * - OOM/损坏文件返回 null/false，不抛给 UI。
 */
object BatchImageEncoder {

    /** 单张源文件上限：避免把异常超大图片整体读入内存。 */
    const val MAX_SOURCE_BYTES = 64 * 1024 * 1024

    private const val IO_BUFFER = 32 * 1024

    /**
     * 采样解码：先读入受上限保护的字节，再用 inJustDecodeBounds 计算采样率，
     * 最后按 [maxLongEdge] 精确缩放。损坏图片/超限/内存不足返回 null。
     *
     * 注意：为支持不可 reset 的 ContentResolver 流，内部最多缓存 64MB 原始字节。
     */
    fun decodeSampled(input: InputStream, maxLongEdge: Int?): Bitmap? {
        val bytes = try {
            readAllBounded(input)
        } catch (e: Exception) {
            return null
        } ?: return null
        if (bytes.isEmpty()) return null

        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        try {
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
        } catch (e: Exception) {
            return null
        }
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null

        val sampleSize = calculateSampleSize(bounds.outWidth, bounds.outHeight, maxLongEdge)
        val options = BitmapFactory.Options().apply {
            inSampleSize = sampleSize
            inPreferredConfig = Bitmap.Config.ARGB_8888
        }
        var bitmap = try {
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size, options)
        } catch (oom: OutOfMemoryError) {
            null
        } catch (e: Exception) {
            null
        } ?: return null

        val scaled = scaleToLongEdge(bitmap, maxLongEdge)
        if (scaled == null) {
            bitmap.recycle()
            return null
        }
        if (scaled !== bitmap) {
            // 精确缩放后释放采样得到的中间位图，避免同时持有两份大图。
            bitmap.recycle()
        }
        return scaled
    }

    /** 从文件采样解码的便捷重载。 */
    fun decodeSampled(file: File, maxLongEdge: Int?): Bitmap? {
        if (!file.isFile) return null
        if (file.length() > MAX_SOURCE_BYTES) return null
        return try {
            file.inputStream().use { decodeSampled(it, maxLongEdge) }
        } catch (e: Exception) {
            null
        }
    }

    /**
     * 缩放到长边不超过 [maxLongEdge]；不需要缩放时返回原对象。
     * 失败（OOM/参数非法）返回 null，由调用方决定降级或记录失败。
     */
    fun scaleToLongEdge(source: Bitmap, maxLongEdge: Int?): Bitmap? {
        if (source.isRecycled) return null
        val limit = maxLongEdge?.takeIf { it > 0 }?.coerceAtMost(65536) ?: return source
        val width = source.width
        val height = source.height
        if (width <= 0 || height <= 0) return null
        val longest = max(width, height)
        if (longest <= limit) return source

        val scale = limit.toFloat() / longest
        val targetWidth = (width * scale).roundToInt().coerceAtLeast(1)
        val targetHeight = (height * scale).roundToInt().coerceAtLeast(1)
        return try {
            Bitmap.createScaledBitmap(source, targetWidth, targetHeight, true)
        } catch (oom: OutOfMemoryError) {
            null
        } catch (e: Exception) {
            null
        }
    }

    /**
     * 按格式压缩到输出流，不关闭流。PNG 忽略 quality；JPEG/WebP 使用 1..100 质量。
     */
    @Suppress("DEPRECATION") // Bitmap.CompressFormat.WEBP 在 API 30+ 标记 deprecated，但 minSdk 26 仍需使用。
    fun encode(
        bitmap: Bitmap,
        output: OutputStream,
        format: BatchFormat,
        quality: Int
    ): Boolean {
        if (bitmap.isRecycled) return false
        val compressFormat = when (format) {
            BatchFormat.JPEG -> Bitmap.CompressFormat.JPEG
            BatchFormat.PNG -> Bitmap.CompressFormat.PNG
            BatchFormat.WEBP -> Bitmap.CompressFormat.WEBP
        }
        val safeQuality = quality.coerceIn(1, 100)
        return try {
            val success = bitmap.compress(compressFormat, safeQuality, output)
            output.flush()
            success
        } catch (e: Exception) {
            false
        }
    }

    /**
     * 完整导出一步：按 [BatchOutput.maxLongEdge] 缩放并按格式/质量写流。
     * 源 Bitmap 不被回收；内部缩放副本在 finally 中回收。
     */
    fun export(bitmap: Bitmap, output: OutputStream, target: BatchOutput): Boolean {
        if (bitmap.isRecycled) return false
        val scaled = scaleToLongEdge(bitmap, target.maxLongEdge) ?: return false
        return try {
            encode(scaled, output, target.format, target.quality)
        } finally {
            if (scaled !== bitmap && !scaled.isRecycled) scaled.recycle()
        }
    }

    /** 计算 2 的幂采样率，先粗略降采样，再由 [scaleToLongEdge] 精确缩放。 */
    fun calculateSampleSize(width: Int, height: Int, maxLongEdge: Int?): Int {
        if (width <= 0 || height <= 0) return 1
        val limit = maxLongEdge?.takeIf { it > 0 } ?: return 1
        var sampleSize = 1
        val longest = max(width, height)
        // 留 2 倍余量，避免 inSampleSize 后尺寸过小导致放大损失细节。
        while (longest / (sampleSize * 2) >= limit) {
            sampleSize *= 2
        }
        return sampleSize
    }

    private fun readAllBounded(input: InputStream): ByteArray? {
        val output = ByteArrayOutputStream()
        val buffer = ByteArray(IO_BUFFER)
        var total = 0
        while (true) {
            val read = input.read(buffer)
            if (read < 0) break
            if (read == 0) continue
            total += read
            if (total > MAX_SOURCE_BYTES) return null
            output.write(buffer, 0, read)
        }
        return output.toByteArray()
    }
}
