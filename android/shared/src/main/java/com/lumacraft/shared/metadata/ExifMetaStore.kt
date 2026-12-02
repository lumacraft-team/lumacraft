package com.lumacraft.shared.metadata

import android.content.Context
import android.media.ExifInterface
import android.net.Uri
import android.util.Log
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File
import java.io.InputStream

/**
 * `LC_META` 的 EXIF UserComment 读写。
 *
 * 写入格式：`LC_META:{JSON}`（JSON 为 ASCII 转义，避免部分设备的字节解析问题）。
 * 读取时兼容：
 * - 带 EXIF 规范字符集前缀（如 `ASCII\0\0\0LC_META:...`）或 NUL 填充；
 * - 前缀前后存在其他文本；
 * - JSON 损坏/截断/版本不识别 → 返回 null，调用方退回标准 EXIF，不影响成片与信息页。
 *
 * 为什么写失败不能影响拍照：EXIF 写入依赖 OEM 的 ExifInterface 实现，部分机型会重写
 * EXIF 段甚至失败；本类所有 IO 都捕获异常与 OOM 并返回 false/null，相机端应继续成片，
 * 并可选把 `CaptureMetadata.toJsonString()` 写入 `.meta.json` 旁车（见 docs 8.3）。
 *
 * TODO：UserComment 的 UNICODE 编码（UTF-16 字节流）在少数设备上存在，当前按 ASCII 处理；
 * 若后续真机发现乱码，可在 [extractPayload] 增加 UTF-16 探测。
 */
object ExifMetaStore {

    /** UserComment 中拍摄元数据的前缀；相册/Windows 端按同一常量解析。 */
    const val PREFIX = "LC_META:"

    /** UserComment 最大字符数，防止异常 EXIF 占用内存。 */
    private const val MAX_USER_COMMENT_CHARS = 64 * 1024

    private const val TAG = "ExifMetaStore"

    /** 构造 UserComment 文本（纯函数，可单测）。 */
    fun buildUserComment(metadata: CaptureMetadata): String =
        PREFIX + metadata.toAsciiJsonString()

    /**
     * 从 UserComment 原始值中提取 `LC_META:` 后的 JSON 载荷。
     *
     * 会先去掉 NUL 与 BOM（EXIF 字符集前缀/填充），再定位前缀；找不到或载荷为空返回 null。
     */
    fun extractPayload(userComment: String?): String? {
        if (userComment.isNullOrEmpty()) return null
        if (userComment.length > MAX_USER_COMMENT_CHARS) return null
        val cleaned = StringBuilder(userComment.length)
        for (ch in userComment) {
            // EXIF UserComment 的 8 字节字符集标识常带 \0 填充；部分解析器还会带 BOM。
            if (ch != '\u0000' && ch != '﻿') cleaned.append(ch)
        }
        val text = cleaned.toString()
        val index = text.indexOf(PREFIX)
        if (index < 0) return null
        val payload = text.substring(index + PREFIX.length).trim()
        return payload.takeIf { it.isNotEmpty() }
    }

    /** 解析 UserComment 中的 `LC_META`；无前缀/损坏 JSON/未知版本均返回 null。 */
    fun decodeUserComment(userComment: String?): CaptureMetadata? {
        val payload = extractPayload(userComment) ?: return null
        return CaptureMetadata.fromJsonStringOrNull(payload)
    }

    /**
     * 从输入流读取 EXIF UserComment。流由调用方关闭（这里不关闭）。
     * 读取失败/无 LC_META 返回 null。
     */
    fun readFromStream(stream: InputStream): CaptureMetadata? {
        return try {
            val exif = ExifInterface(stream)
            decodeUserComment(readUserComment(exif))
        } catch (e: Exception) {
            Log.w(TAG, "读取 LC_META 失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "读取 LC_META 内存不足", oom)
            null
        }
    }

    /** 从 JPEG/WebP 等支持 EXIF 的文件读取；文件不存在/不可读返回 null。 */
    fun readFromFile(file: File): CaptureMetadata? {
        if (!file.isFile || !file.canRead()) return null
        return try {
            val exif = ExifInterface(file.absolutePath)
            decodeUserComment(readUserComment(exif))
        } catch (e: Exception) {
            Log.w(TAG, "读取文件 LC_META 失败：${file.name}", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "读取文件 LC_META 内存不足", oom)
            null
        }
    }

    /** 从 content:// Uri 读取；IO 在 Dispatchers.IO 执行，失败返回 null。 */
    suspend fun readFromUri(context: Context, uri: Uri): CaptureMetadata? =
        withContext(Dispatchers.IO) {
            try {
                context.contentResolver.openInputStream(uri)?.use { stream ->
                    readFromStream(stream)
                }
            } catch (e: Exception) {
                Log.w(TAG, "从 Uri 读取 LC_META 失败：$uri", e)
                null
            } catch (oom: OutOfMemoryError) {
                Log.w(TAG, "从 Uri 读取 LC_META 内存不足", oom)
                null
            }
        }

    /**
     * 把 `LC_META` 写入文件 EXIF UserComment，保留其他标准 EXIF。
     *
     * 无法写入（非图片、只读、OEM 实现异常、内存不足）时返回 false，调用方不得因此中断拍摄。
     */
    fun writeToFile(file: File, metadata: CaptureMetadata): Boolean {
        if (!file.isFile || !file.canWrite()) return false
        return try {
            val exif = ExifInterface(file.absolutePath)
            exif.setAttribute(ExifInterface.TAG_USER_COMMENT, buildUserComment(metadata))
            exif.saveAttributes()
            true
        } catch (e: Exception) {
            Log.w(TAG, "写入文件 LC_META 失败（不影响成片）：${file.name}", e)
            false
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "写入文件 LC_META 内存不足", oom)
            false
        }
    }

    /**
     * 把 `LC_META` 写入 MediaStore 返回的 content:// Uri（需要以 rw 模式打开且可 seek）。
     *
     * 非 JPEG 直接跳过（Android ExifInterface 对 HEIC 等格式写入支持不一致）；
     * 所有失败仅记录日志并返回 false。
     */
    suspend fun writeToUri(
        context: Context,
        uri: Uri,
        metadata: CaptureMetadata
    ): Boolean = withContext(Dispatchers.IO) {
        try {
            val mime = try {
                context.contentResolver.getType(uri)
            } catch (e: Exception) {
                null
            }
            if (mime != null && !mime.equals("image/jpeg", ignoreCase = true)) {
                Log.w(TAG, "跳过 LC_META 写入：非 JPEG（$mime）")
                return@withContext false
            }
            val descriptor = context.contentResolver.openFileDescriptor(uri, "rw")
                ?: return@withContext false
            descriptor.use { pfd ->
                val exif = ExifInterface(pfd.fileDescriptor)
                exif.setAttribute(
                    ExifInterface.TAG_USER_COMMENT,
                    buildUserComment(metadata)
                )
                exif.saveAttributes()
            }
            true
        } catch (e: Exception) {
            Log.w(TAG, "写入 Uri LC_META 失败（不影响成片）：$uri", e)
            false
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "写入 Uri LC_META 内存不足", oom)
            false
        }
    }

    private fun readUserComment(exif: ExifInterface): String? = try {
        exif.getAttribute(ExifInterface.TAG_USER_COMMENT)
    } catch (e: Exception) {
        Log.w(TAG, "读取 EXIF UserComment 失败", e)
        null
    }
}
