package com.lumacraft.shared.batch

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withTimeout
import java.io.File
import java.util.Locale

/** 导出格式。扩展名与 MIME 供 MediaStore/Intent 使用。 */
enum class BatchFormat(val extension: String, val mimeType: String) {
    JPEG("jpg", "image/jpeg"),
    PNG("png", "image/png"),
    WEBP("webp", "image/webp")
}

/**
 * 批量导出选项。
 *
 * - [maxLongEdge]：长边上限；null 或 <=0 表示保持原始尺寸；过大值会被钳制到 65536。
 * - [quality]：JPEG/WebP 质量 1..100；PNG 忽略该值。
 * - [suffix]：输出文件名后缀；仅保留字母/数字/下划线/连字符，防止路径注入。
 * - [outputDirectory]：目标目录（App 层解析到 Pictures/LumaCraft/Batch）；null 由编码器决定。
 */
data class BatchOptions(
    val maxLongEdge: Int? = 4096,
    val format: BatchFormat = BatchFormat.JPEG,
    val quality: Int = 90,
    val suffix: String = "_lumacraft",
    val outputDirectory: String? = null
) {
    fun sanitized(): BatchOptions {
        val edge = maxLongEdge?.let { if (it <= 0) null else it.coerceIn(64, 65536) }
        val cleanSuffix = suffix
            .filter { it.isLetterOrDigit() || it == '_' || it == '-' }
            .take(32)
        return copy(
            maxLongEdge = edge,
            quality = quality.coerceIn(1, 100),
            suffix = cleanSuffix,
            outputDirectory = outputDirectory?.trim()?.takeIf { it.isNotEmpty() }
        )
    }
}

/** 单个批量任务。id 由调用方保证唯一，用于进度与失败汇总。 */
data class BatchItem(
    val id: String,
    val displayName: String,
    /** 源文件路径（可选）。用于保留原图文件名，确保输出永不覆盖源文件。 */
    val sourcePath: String? = null
)

/** 编码器收到的输出描述。真正写文件由编码器完成，但文件名由处理器统一分配以保证唯一。 */
data class BatchOutput(
    val itemId: String,
    val fileName: String,
    val format: BatchFormat,
    val quality: Int,
    val maxLongEdge: Int?,
    val outputDirectory: String?
)

data class BatchProgress(
    val completed: Int,
    val total: Int,
    /** 当前正在处理的任务 id；两条进度回调之间为 null。 */
    val currentItemId: String?
) {
    val fraction: Float
        get() = if (total <= 0) 0f else (completed.toFloat() / total).coerceIn(0f, 1f)
}

data class BatchFailure(
    val itemId: String,
    val displayName: String,
    /** 用户可读的失败原因（中文前缀 + 异常信息）。 */
    val reason: String
)

data class BatchResult(
    val total: Int,
    val succeeded: List<String>,
    val failures: List<BatchFailure>,
    val cancelled: Boolean
) {
    val successCount: Int get() = succeeded.size
    val failureCount: Int get() = failures.size
    val processedCount: Int get() = successCount + failureCount
}

/**
 * UI 侧取消令牌。与协程取消互补：
 * - 用户在对话框点「取消」→ [cancel]，处理器在下一张开始前停止并返回 `cancelled=true`；
 * - 页面销毁导致协程作用域取消 → 处理器抛 CancellationException，由协程框架统一回收。
 */
class BatchCancellation {

    @Volatile
    private var cancelled = false

    fun cancel() {
        cancelled = true
    }

    fun reset() {
        cancelled = false
    }

    fun isCancelled(): Boolean = cancelled
}

/**
 * 批量导出处理器：统一下发输出文件名、进度、取消与失败汇总；具体解码/套配方/压缩由
 * [process] 的 `encode` 回调完成（App 层用 Bitmap/MediaStore 实现，单测用假编码器）。
 *
 * 高鲁棒性：
 * - 单张失败不中断整批，异常信息汇总到 [BatchResult.failures]；
 * - 每张默认 120 秒超时（可配置，0 关闭），防止坏文件卡死队列；
 * - 输出文件名在整批范围内唯一，并预留源文件名，绝不覆盖原图；
 * - 取消只停止后续任务，已经完成的输出保留。
 *
 * 线程模型：`encode` 在调用方协程上下文中顺序执行（默认串行，避免显存/内存争用）；
 * 调用方负责把 [process] 放到 Dispatchers.Default/IO。
 */
class BatchProcessor(
    private val itemTimeoutMs: Long = 120_000L,
    private val maxNameAttempts: Int = 1000
) {

    init {
        require(itemTimeoutMs >= 0) { "itemTimeoutMs 不能为负数" }
        require(maxNameAttempts > 0) { "maxNameAttempts 必须大于 0" }
    }

    /**
     * 顺序处理 [items]。
     *
     * @param encode 单张处理回调：解码、套用配方、按 [BatchOutput] 的格式/质量/长边导出。
     *   抛出的任何异常都会被记录为该任务失败；协程取消异常会继续向上传播。
     * @param onProgress 进度回调（在调用线程上同步回调，UI 需自行切主线程）。
     * @return 成功 id、失败明细与是否被用户取消。
     */
    suspend fun process(
        items: List<BatchItem>,
        options: BatchOptions = BatchOptions(),
        cancellation: BatchCancellation = BatchCancellation(),
        onProgress: (BatchProgress) -> Unit = {},
        encode: suspend (BatchItem, BatchOutput) -> Unit
    ): BatchResult {
        val cleanOptions = options.sanitized()
        val total = items.size
        if (total == 0) {
            onProgress(BatchProgress(0, 0, null))
            return BatchResult(0, emptyList(), emptyList(), cancelled = false)
        }

        // 预留源文件名（不区分大小写），即使输出目录与源目录相同也不会覆盖原图。
        val usedNames = HashSet<String>(total * 2)
        for (item in items) {
            val path = item.sourcePath
            if (!path.isNullOrBlank()) {
                val name = try {
                    File(path).name
                } catch (e: Exception) {
                    ""
                }
                if (name.isNotBlank()) usedNames.add(name.lowercase(Locale.US))
            }
        }

        val succeeded = ArrayList<String>(total)
        val failures = ArrayList<BatchFailure>()
        var completed = 0
        var cancelled = false

        onProgress(BatchProgress(0, total, null))

        for ((index, item) in items.withIndex()) {
            if (cancellation.isCancelled()) {
                cancelled = true
                break
            }
            // 协程被外部取消时立即退出，不吞掉 CancellationException。
            currentCoroutineContext().ensureActive()

            val displayName = resolveDisplayName(item, index)
            if (item.id.isBlank()) {
                failures.add(BatchFailure(item.id, displayName, "任务 ID 为空"))
                completed++
                onProgress(BatchProgress(completed, total, null))
                continue
            }

            val fileName = allocateFileName(displayName, cleanOptions, usedNames)
            if (fileName == null) {
                failures.add(BatchFailure(item.id, displayName, "无法生成唯一的输出文件名"))
                completed++
                onProgress(BatchProgress(completed, total, null))
                continue
            }

            val output = BatchOutput(
                itemId = item.id,
                fileName = fileName,
                format = cleanOptions.format,
                quality = cleanOptions.quality,
                maxLongEdge = cleanOptions.maxLongEdge,
                outputDirectory = cleanOptions.outputDirectory
            )
            onProgress(BatchProgress(completed, total, item.id))

            try {
                if (itemTimeoutMs > 0) {
                    withTimeout(itemTimeoutMs) { encode(item, output) }
                } else {
                    encode(item, output)
                }
                succeeded.add(item.id)
            } catch (e: TimeoutCancellationException) {
                failures.add(BatchFailure(item.id, displayName, "处理超时（${itemTimeoutMs}ms）"))
            } catch (e: CancellationException) {
                // 外部协程取消：保留已完成结果，交给上层处理。
                throw e
            } catch (t: Exception) {
                // 单张失败不影响后续任务。
                failures.add(BatchFailure(item.id, displayName, readableReason(t)))
            }

            completed++
            onProgress(BatchProgress(completed, total, null))

            if (cancellation.isCancelled()) {
                cancelled = true
                break
            }
        }

        return BatchResult(total, succeeded, failures, cancelled)
    }

    // ------------------------------------------------------------------
    // 文件名分配
    // ------------------------------------------------------------------

    private fun resolveDisplayName(item: BatchItem, index: Int): String {
        val trimmed = item.displayName.trim()
        if (trimmed.isNotEmpty()) return trimmed
        val id = item.id.trim()
        if (id.isNotEmpty()) return id
        return "image_${index + 1}"
    }

    /**
     * 分配唯一文件名：清洗非法字符 → 加后缀 → 追加 `_1/_2...` 解决冲突。
     * 只负责命名，不创建文件。
     */
    private fun allocateFileName(
        displayName: String,
        options: BatchOptions,
        usedNames: MutableSet<String>
    ): String? {
        val extension = options.format.extension
        val rawBase = displayName.substringBeforeLast('.', displayName)
        val cleaned = rawBase
            .replace(ILLEGAL_CHARS, "_")
            .replace(WHITESPACE, "_")
            .trim { it == ' ' || it == '.' || it == '_' || it == '-' }
        val base = if (cleaned.isEmpty()) "image" else cleaned

        // 文件名总长度（不含目录）留出余量，避免超过文件系统限制。
        val budget = (120 - options.suffix.length - extension.length - 1).coerceAtLeast(8)
        val trimmedBase = base.take(budget)
        val suffix = options.suffix

        for (attempt in 0 until maxNameAttempts) {
            val stem = if (attempt == 0) {
                trimmedBase
            } else {
                "${trimmedBase}_$attempt".take(budget)
            }
            val candidate = "$stem$suffix.$extension"
            if (usedNames.add(candidate.lowercase(Locale.US))) return candidate
        }
        return null
    }

    private fun readableReason(t: Throwable): String {
        val message = t.message?.trim()?.take(200)
        return if (message.isNullOrEmpty()) {
            "处理失败：${t.javaClass.simpleName}"
        } else {
            "处理失败：$message"
        }
    }

    private companion object {
        val ILLEGAL_CHARS = Regex("[\\\\/:*?\"<>|\\u0000-\\u001F]+")
        val WHITESPACE = Regex("\\s+")
    }
}
