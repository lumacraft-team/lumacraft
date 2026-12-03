package com.lumacraft.camera.export

import android.content.ContentProvider
import android.content.ContentValues
import android.content.pm.PackageManager
import android.database.Cursor
import android.database.MatrixCursor
import android.net.Uri
import android.os.Environment
import android.os.ParcelFileDescriptor
import java.io.File
import java.io.FileNotFoundException

/**
 * 只读导出录像旁车（陀螺仪 CSV / 拍摄元数据 JSON），供同签名的相册应用在
 * 局域网同步时读取，用于生成 SLAM 数据集。
 *
 * 为什么需要 Provider：相机把旁车写在自身应用外部目录
 * `Android/data/com.lumacraft.camera/files/Movies/LumaCraft`，Android 11+ 的
 * 分区存储下相册无法直接访问。Provider 通过 signature 级权限只向同证书应用开放，
 * 不申请存储权限，也不暴露绝对路径。
 *
 * URI：
 * - `content://com.lumacraft.camera.sidecars/list?base=<baseName>` 列出该录像的旁车；
 * - `content://com.lumacraft.camera.sidecars/file/<fileName>` 读取单个文件。
 */
class CaptureSidecarProvider : ContentProvider() {

    override fun onCreate(): Boolean = true

    override fun query(
        uri: Uri,
        projection: Array<out String>?,
        selection: String?,
        selectionArgs: Array<out String>?,
        sortOrder: String?
    ): Cursor? {
        if (!isTrustedCaller()) return null
        if (uri.pathSegments.firstOrNull() != PATH_LIST) return null
        val base = uri.getQueryParameter("base")?.trim().orEmpty()
        if (!isSafeBase(base)) return null
        val root = captureRoot() ?: return null
        val columns: Array<String> = projection?.takeIf { it.isNotEmpty() }
            ?.map { it }
            ?.toTypedArray()
            ?: arrayOf(COLUMN_NAME, COLUMN_SIZE, COLUMN_LAST_MODIFIED)
        val cursor = MatrixCursor(columns)
        val prefix = "$base."
        for (directory in sidecarDirectories(root)) {
            val files = directory.listFiles() ?: continue
            for (file in files) {
                if (!file.isFile) continue
                val name = file.name
                if (!name.startsWith(prefix)) continue
                if (!isAllowedName(name)) continue
                val row = arrayOfNulls<Any>(columns.size)
                for (index in columns.indices) {
                    row[index] = when (columns[index]) {
                        COLUMN_NAME -> name
                        COLUMN_SIZE -> file.length()
                        COLUMN_LAST_MODIFIED -> file.lastModified()
                        else -> null
                    }
                }
                cursor.addRow(row)
                if (cursor.count >= MAX_LISTED_FILES) return cursor
            }
        }
        return cursor
    }

    override fun getType(uri: Uri): String? = when {
        !isTrustedCaller() -> null
        uri.pathSegments.firstOrNull() != PATH_FILE -> null
        else -> when (uri.lastPathSegment?.substringAfterLast('.')?.lowercase()) {
            "csv" -> "text/csv"
            "json" -> "application/json"
            "yaml", "yml" -> "application/x-yaml"
            else -> "application/octet-stream"
        }
    }

    override fun openFile(uri: Uri, mode: String): ParcelFileDescriptor {
        if (!isTrustedCaller()) throw FileNotFoundException("无权限读取旁车")
        if (mode != "r") throw FileNotFoundException("只读 Provider")
        val segments = uri.pathSegments
        if (segments.size != 2 || segments[0] != PATH_FILE) {
            throw FileNotFoundException("路径无效")
        }
        val name = segments[1]
        if (!isAllowedName(name)) throw FileNotFoundException("文件不可导出")
        val root = captureRoot() ?: throw FileNotFoundException("旁车目录不可用")
        for (directory in sidecarDirectories(root)) {
            val file = File(directory, name)
            if (!file.isFile) continue
            val canonicalParent = try {
                file.canonicalFile.parentFile
            } catch (e: Exception) {
                null
            }
            val canonicalRoot = try {
                directory.canonicalFile
            } catch (e: Exception) {
                null
            }
            if (canonicalParent == null || canonicalParent != canonicalRoot) continue
            return ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY)
        }
        throw FileNotFoundException("旁车不存在")
    }

    override fun insert(uri: Uri, values: ContentValues?): Uri? =
        throw UnsupportedOperationException("只读 Provider")

    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int =
        throw UnsupportedOperationException("只读 Provider")

    override fun update(
        uri: Uri,
        values: ContentValues?,
        selection: String?,
        selectionArgs: Array<out String>?
    ): Int = throw UnsupportedOperationException("只读 Provider")

    /**
     * Provider 导出为 exported，但只接受同签名应用（LumaCamera/LumaGallery 共用发布证书）。
     * 不依赖 signature 权限的安装顺序，避免相册先装时权限未授予。
     */
    private fun isTrustedCaller(): Boolean {
        val app = context ?: return false
        val caller = callingPackage ?: return false
        if (caller == app.packageName) return true
        return try {
            app.packageManager.checkSignatures(app.packageName, caller) ==
                PackageManager.SIGNATURE_MATCH
        } catch (e: Exception) {
            false
        }
    }

    private fun captureRoot(): File? {
        val app = context ?: return null
        val external = app.getExternalFilesDir(Environment.DIRECTORY_MOVIES) ?: return null
        return File(external, "LumaCraft")
    }

    private fun sidecarDirectories(root: File): List<File> = listOf(root, File(root, "gyro"))

    private fun isSafeBase(base: String): Boolean {
        if (base.length !in 1..MAX_BASE_LENGTH) return false
        return base.all { it.isLetterOrDigit() || it == '_' || it == '-' }
    }

    private fun isAllowedName(name: String): Boolean {
        if (name.length !in 1..MAX_NAME_LENGTH) return false
        if (name.contains('/') || name.contains('\\') || name.contains("..")) return false
        if (name.any { it.isISOControl() }) return false
        return ALLOWED_SUFFIXES.any { name.endsWith(it, ignoreCase = true) }
    }

    private companion object {
        const val PATH_LIST = "list"
        const val PATH_FILE = "file"
        const val COLUMN_NAME = "name"
        const val COLUMN_SIZE = "size"
        const val COLUMN_LAST_MODIFIED = "last_modified"
        const val MAX_BASE_LENGTH = 120
        const val MAX_NAME_LENGTH = 180
        const val MAX_LISTED_FILES = 32
        val ALLOWED_SUFFIXES = listOf(
            ".gyro.csv",
            ".meta.json",
            ".slam.json",
            ".frames.csv",
            ".imu.csv",
            ".sensor.yaml"
        )
    }
}
