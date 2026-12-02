package com.lumacraft.gallery.batch

import android.content.Context
import android.graphics.Bitmap
import android.net.Uri
import com.lumacraft.gallery.editor.AutoGradeEngine
import com.lumacraft.gallery.editor.BitmapLoader
import com.lumacraft.gallery.editor.EditPipeline
import com.lumacraft.gallery.editor.EditRecipe
import com.lumacraft.gallery.editor.EditorLuts
import com.lumacraft.gallery.editor.LogProfile
import com.lumacraft.shared.lut.Lut3D
import com.lumacraft.shared.media.MediaStoreRepository
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext

/** 批量输出格式。 */
enum class BatchFormat(val mimeType: String, val extension: String) {
    JPEG("image/jpeg", "jpg"),
    PNG("image/png", "png"),
    WEBP("image/webp", "webp")
}

/** 批量导出参数。longEdge=0 表示在内存上限内保留原图尺寸。 */
data class BatchOptions(
    val lutId: String? = null,
    val lutStrength: Float = 1f,
    val longEdge: Int = 0,
    val format: BatchFormat = BatchFormat.JPEG,
    val quality: Int = 92,
    val autoGrade: Boolean = false
)

/**
 * 批量导出处理器（App 内实现，shared 尚无 BatchProcessor）。
 *
 * 逐张处理：解码（按长边或内存上限）→ 可选的自动调色建议 → LUT → 编码保存到
 * Pictures/LumaCraft/Batch。单张失败只记录并继续，不中断整批；取消立即停止，
 * 已写出的文件保留。
 */
object BatchProcessor {

    const val OUTPUT_RELATIVE_PATH = "Pictures/LumaCraft/Batch"

    data class Failure(val uri: String, val message: String)

    data class Result(val success: Int, val failures: List<Failure>)

    data class Progress(val index: Int, val total: Int, val displayName: String)

    suspend fun process(
        context: Context,
        repository: MediaStoreRepository,
        uris: List<String>,
        options: BatchOptions,
        onProgress: (Progress) -> Unit
    ): Result {
        val failures = ArrayList<Failure>()
        var success = 0
        if (uris.isEmpty()) return Result(0, failures)

        val safeOptions = options.copy(
            lutStrength = if (options.lutStrength.isFinite()) {
                options.lutStrength.coerceIn(0f, 1f)
            } else {
                1f
            },
            longEdge = options.longEdge.coerceIn(0, 8192),
            quality = options.quality.coerceIn(1, 100)
        )
        // 33³ LUT 生成约需几十毫秒，放到 Default 线程避免占用主线程。
        val lut: Lut3D? = withContext(Dispatchers.Default) {
            safeOptions.lutId?.let { id ->
                try {
                    EditorLuts.find(id)?.let { EditorLuts.fullLut(it) }
                } catch (e: Exception) {
                    null
                }
            }
        }
        val maxPixels = BitmapLoader.maxExportPixels(context)

        for ((index, uriString) in uris.withIndex()) {
            currentCoroutineContext().ensureActive()
            val displayName = safeDisplayName(uriString, index)
            onProgress(Progress(index + 1, uris.size, displayName))

            var source: Bitmap? = null
            var output: Bitmap? = null
            try {
                val uri = Uri.parse(uriString)
                val decoded = if (safeOptions.longEdge > 0) {
                    BitmapLoader.decodePreview(context, uri, safeOptions.longEdge)
                } else {
                    BitmapLoader.decodeForExport(context, uri, maxPixels)?.bitmap
                } ?: throw IllegalStateException("无法解码图片")

                source = decoded
                var recipe = EditRecipe(
                    lutId = safeOptions.lutId?.let { "builtin:$it" },
                    lutStrength = safeOptions.lutStrength,
                    logProfile = LogProfile.NONE
                )
                if (safeOptions.autoGrade) {
                    val suggestion = AutoGradeEngine.analyze(decoded).firstOrNull()
                    if (suggestion != null) {
                        recipe = recipe.copy(adjustments = suggestion.adjustments)
                    }
                }
                currentCoroutineContext().ensureActive()
                val rendered = withContext(Dispatchers.Default) {
                    EditPipeline.render(decoded, recipe, lut, null)
                }
                output = rendered
                val saved = repository.saveBitmap(
                    rendered,
                    "$displayName.${safeOptions.format.extension}",
                    OUTPUT_RELATIVE_PATH,
                    safeOptions.format.mimeType,
                    safeOptions.quality
                )
                if (saved == null) {
                    throw IllegalStateException("写入 MediaStore 失败")
                }
                success++
            } catch (e: CancellationException) {
                throw e
            } catch (oom: OutOfMemoryError) {
                failures.add(Failure(uriString, "内存不足"))
            } catch (e: Exception) {
                failures.add(Failure(uriString, e.message ?: "未知错误"))
            } finally {
                output?.let { if (!it.isRecycled) it.recycle() }
                source?.let { if (!it.isRecycled) it.recycle() }
            }
        }
        return Result(success, failures)
    }

    private fun safeDisplayName(uriString: String, index: Int): String {
        val raw = try {
            Uri.parse(uriString).lastPathSegment ?: "LumaCraft"
        } catch (e: Exception) {
            "LumaCraft"
        }
        val base = raw.substringBeforeLast('.')
            .replace(Regex("[\\\\/:*?\"<>|\\s]+"), "_")
            .trim('_', '.', ' ')
            .take(48)
            .ifBlank { "LumaCraft" }
        return "${base}_batch_${index + 1}"
    }
}
