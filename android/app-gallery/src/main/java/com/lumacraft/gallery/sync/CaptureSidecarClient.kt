package com.lumacraft.gallery.sync

import android.content.Context
import android.net.Uri
import android.util.Log
import java.io.File
import java.io.FileNotFoundException
import java.io.InputStream

/**
 * 读取 LumaCamera 通过同签名 ContentProvider 导出的录像旁车
 * （陀螺仪 CSV / meta JSON）。
 *
 * - 相机未安装、未更新或签名不一致时抛出的 SecurityException/FileNotFoundException
 *   都按“无旁车”降级，不影响视频本身同步；
 * - 不暴露绝对路径，日志只记录文件名。
 */
object CaptureSidecarClient {

    private const val TAG = "CaptureSidecarClient"
    private const val AUTHORITY = "com.lumacraft.camera.sidecars"
    private const val MAX_TEXT_BYTES = 512 * 1024

    /** 打开单个旁车文件；不存在/无权限返回 null。调用方负责关闭流。 */
    fun open(context: Context, fileName: String): InputStream? {
        if (!isSafeName(fileName)) return null
        val uri = Uri.Builder()
            .scheme("content")
            .authority(AUTHORITY)
            .appendPath("file")
            .appendPath(fileName)
            .build()
        return try {
            context.contentResolver.openInputStream(uri)
        } catch (e: SecurityException) {
            Log.i(TAG, "无权限读取相机旁车：$fileName")
            null
        } catch (e: FileNotFoundException) {
            Log.i(TAG, "相机旁车不存在：$fileName")
            null
        } catch (e: Exception) {
            Log.w(TAG, "读取相机旁车失败：$fileName", e)
            null
        }
    }

    /** 读取小体积 JSON/CSV 表头；超过 [MAX_TEXT_BYTES] 视为异常并返回 null。 */
    fun readText(context: Context, fileName: String): String? {
        val stream = open(context, fileName) ?: return null
        return try {
            stream.use { input ->
                val output = java.io.ByteArrayOutputStream()
                val buffer = ByteArray(8 * 1024)
                var total = 0
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    total += read
                    if (total > MAX_TEXT_BYTES) return null
                    output.write(buffer, 0, read)
                }
                output.toString(Charsets.UTF_8.name())
            }
        } catch (e: Exception) {
            Log.w(TAG, "读取相机旁车文本失败：$fileName", e)
            null
        }
    }

    /** 把旁车复制到目标文件；成功返回 true。 */
    fun copyTo(context: Context, fileName: String, target: File): Boolean {
        val stream = open(context, fileName) ?: return false
        return try {
            target.parentFile?.mkdirs()
            stream.use { input ->
                target.outputStream().use { output ->
                    input.copyTo(output, 64 * 1024)
                }
            }
            true
        } catch (e: Exception) {
            Log.w(TAG, "复制相机旁车失败：$fileName", e)
            target.delete()
            false
        }
    }

    fun isSafeName(name: String): Boolean {
        if (name.length !in 1..180) return false
        if (name.contains('/') || name.contains('\\') || name.contains("..")) return false
        return name.none { it.isISOControl() }
    }
}
