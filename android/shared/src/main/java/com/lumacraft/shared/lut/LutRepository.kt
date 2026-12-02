package com.lumacraft.shared.lut

import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import android.util.Log
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest
import java.util.Locale

/** LUT 列表项。id 在 repository 内唯一，可直接作为缓存键。 */
data class LutInfo(
    val id: String,
    val displayName: String,
    val source: LutSource,
    /** 内置预设为预设 id；assets 为 "luts/xxx.cube"；用户 LUT 为文件绝对路径。 */
    val location: String
) {
    enum class LutSource { BUILT_IN, ASSET, USER }
}

/** LUT 加载结果：失败时带中文原因，调用方无需捕获解析异常。 */
sealed class LutLoadResult {
    data class Success(val info: LutInfo, val lut: Lut3D) : LutLoadResult()
    data class Failure(val message: String, val cause: Throwable? = null) : LutLoadResult()
}

/**
 * LUT 仓库：内置预设 + assets/luts + 用户导入目录。
 *
 * 高鲁棒性设计：
 * - 所有文件读取有大小上限（[MAX_FILE_BYTES]）与读取超时，防止损坏/超大文件打爆内存；
 * - 解析失败返回 [LutLoadResult.Failure]，不向 UI 抛异常；
 * - 用户导入按内容哈希命名，重复导入同一文件是幂等的；
 * - LUT 缓存使用访问顺序 LRU，并按数据量（而非仅条数）限制，避免 64³ LUT 堆积占用几十 MB。
 *
 * 线程安全：缓存读写全部加锁；文件操作在 Dispatchers.IO 上执行。
 */
class LutRepository(
    private val context: Context,
    private val userDirectory: File = File(context.filesDir, "luts"),
    private val maxCacheEntries: Int = 8,
    private val maxCachedValues: Int = 4_000_000
) {

    init {
        require(maxCacheEntries > 0) { "maxCacheEntries 必须大于 0" }
        require(maxCachedValues > 0) { "maxCachedValues 必须大于 0" }
    }

    private data class CacheEntry(val lut: Lut3D, val values: Int)

    private val cache = object : LinkedHashMap<String, CacheEntry>(
        maxCacheEntries.coerceAtLeast(1),
        0.75f,
        true
    ) {}

    private var cachedValues: Int = 0

    /** 列出全部可用 LUT。无法读取的目录会被跳过，而不是让整个列表失败。 */
    suspend fun listLuts(): List<LutInfo> = withContext(Dispatchers.IO) {
        val result = ArrayList<LutInfo>(LutPresets.all().size + 8)
        for (preset in LutPresets.all()) {
            result.add(
                LutInfo(
                    id = "preset:${preset.id}",
                    displayName = preset.displayName,
                    source = LutInfo.LutSource.BUILT_IN,
                    location = preset.id
                )
            )
        }
        result.addAll(listAssetLuts())
        result.addAll(listUserLuts())
        result
    }

    /** 按 [LutInfo] 加载，内置预设直接返回内存对象，其余走缓存/解析。 */
    suspend fun load(info: LutInfo): LutLoadResult {
        return try {
            withTimeout(IO_TIMEOUT_MS) {
                withContext(Dispatchers.IO) { loadInternal(info) }
            }
        } catch (e: TimeoutCancellationException) {
            LutLoadResult.Failure("加载 LUT 超时（${IO_TIMEOUT_MS / 1000} 秒）", e)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            LutLoadResult.Failure("加载 LUT 失败：${e.message ?: e.javaClass.simpleName}", e)
        }
    }

    /** 按预设 id 加载（identity/film/teal-orange/bw/sunset/cool）。 */
    suspend fun loadPreset(id: String): LutLoadResult = withContext(Dispatchers.Default) {
        val preset = LutPresets.find(id)
            ?: return@withContext LutLoadResult.Failure("未知内置预设：$id")
        LutLoadResult.Success(
            LutInfo("preset:${preset.id}", preset.displayName, LutInfo.LutSource.BUILT_IN, preset.id),
            preset.lut
        )
    }

    /**
     * 从 SAF Uri 读取并解析 .cube，仅用于预览，不写入用户目录。
     * 导入请用 [importCube]。
     */
    suspend fun loadCube(uri: Uri): LutLoadResult {
        return try {
            withTimeout(IO_TIMEOUT_MS) {
                withContext(Dispatchers.IO) { loadCubeInternal(uri) }
            }
        } catch (e: TimeoutCancellationException) {
            LutLoadResult.Failure("读取 LUT 超时（${IO_TIMEOUT_MS / 1000} 秒）", e)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            LutLoadResult.Failure("读取 LUT 失败：${e.message ?: e.javaClass.simpleName}", e)
        }
    }

    /**
     * 从 SAF Uri 导入 .cube 到用户目录。
     * 先完整解析校验再落盘；文件名 = 清洗后的名称 + 内容哈希前缀，重复导入幂等。
     */
    suspend fun importCube(uri: Uri, displayName: String? = null): LutLoadResult {
        return try {
            withTimeout(IO_TIMEOUT_MS) {
                withContext(Dispatchers.IO) { importCubeInternal(uri, displayName) }
            }
        } catch (e: TimeoutCancellationException) {
            LutLoadResult.Failure("导入 LUT 超时（${IO_TIMEOUT_MS / 1000} 秒）", e)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            LutLoadResult.Failure("导入 LUT 失败：${e.message ?: e.javaClass.simpleName}", e)
        }
    }

    /** 删除用户目录中的 LUT；内置预设/assets 不允许删除。 */
    suspend fun deleteUserLut(info: LutInfo): Boolean = withContext(Dispatchers.IO) {
        if (info.source != LutInfo.LutSource.USER) return@withContext false
        val file = resolveUserFile(info.location) ?: return@withContext false
        try {
            val deleted = file.delete()
            if (deleted) evictUserCache(file.name)
            deleted
        } catch (e: Exception) {
            Log.w(TAG, "删除用户 LUT 失败：${file.name}", e)
            false
        }
    }

    /** 清空 LUT 缓存。UI 切换大量预设后或内存紧张时调用。 */
    fun clearCache() {
        synchronized(cache) {
            cache.clear()
            cachedValues = 0
        }
    }

    fun getUserDirectory(): File = userDirectory

    // ---------------------------------------------------------------------
    // 内部实现
    // ---------------------------------------------------------------------

    private fun loadInternal(info: LutInfo): LutLoadResult {
        when (info.source) {
            LutInfo.LutSource.BUILT_IN -> {
                val preset = LutPresets.find(info.location)
                    ?: return LutLoadResult.Failure("未知内置预设：${info.location}")
                return LutLoadResult.Success(info, preset.lut)
            }

            LutInfo.LutSource.ASSET -> {
                if (!isSafeAssetPath(info.location)) {
                    return LutLoadResult.Failure("非法的 LUT 资源路径：${info.location}")
                }
                val key = cacheKey(info)
                cached(key)?.let { return LutLoadResult.Success(info, it) }
                val bytes = try {
                    readAsset(info.location)
                } catch (e: Exception) {
                    return LutLoadResult.Failure("读取内置 LUT 失败：${e.message}", e)
                }
                val lut = try {
                    Lut3D.parseCube(String(bytes, Charsets.UTF_8))
                } catch (e: Exception) {
                    return LutLoadResult.Failure("解析内置 LUT 失败：${e.message}", e)
                }
                cachePut(key, lut)
                return LutLoadResult.Success(info, lut)
            }

            LutInfo.LutSource.USER -> {
                val file = resolveUserFile(info.location)
                    ?: return LutLoadResult.Failure("非法的用户 LUT 路径：${info.location}")
                val key = cacheKey(info)
                cached(key)?.let { return LutLoadResult.Success(info, it) }
                val bytes = try {
                    readFileCapped(file)
                } catch (e: Exception) {
                    return LutLoadResult.Failure("读取用户 LUT 失败：${e.message}", e)
                }
                val lut = try {
                    Lut3D.parseCube(String(bytes, Charsets.UTF_8))
                } catch (e: Exception) {
                    return LutLoadResult.Failure("解析用户 LUT 失败：${e.message}", e)
                }
                cachePut(key, lut)
                return LutLoadResult.Success(info, lut)
            }
        }
    }

    private fun loadCubeInternal(uri: Uri): LutLoadResult {
        val bytes = try {
            context.contentResolver.openInputStream(uri)?.use {
                readStreamCapped(it, MAX_FILE_BYTES, IO_TIMEOUT_MS)
            } ?: return LutLoadResult.Failure("无法打开所选文件")
        } catch (e: Exception) {
            return LutLoadResult.Failure("读取所选文件失败：${e.message}", e)
        }
        if (bytes.isEmpty()) return LutLoadResult.Failure("所选文件为空")
        val lut = try {
            Lut3D.parseCube(String(bytes, Charsets.UTF_8))
        } catch (e: Exception) {
            return LutLoadResult.Failure("解析 .cube 失败：${e.message}", e)
        }
        val name = queryDisplayName(uri) ?: "imported.cube"
        val info = LutInfo(
            id = "uri:$name",
            displayName = name.substringBeforeLast('.', name),
            source = LutInfo.LutSource.USER,
            location = uri.toString()
        )
        return LutLoadResult.Success(info, lut)
    }

    private fun importCubeInternal(uri: Uri, displayName: String?): LutLoadResult {
        val bytes = try {
            context.contentResolver.openInputStream(uri)?.use {
                readStreamCapped(it, MAX_FILE_BYTES, IO_TIMEOUT_MS)
            } ?: return LutLoadResult.Failure("无法打开所选文件")
        } catch (e: Exception) {
            return LutLoadResult.Failure("读取所选文件失败：${e.message}", e)
        }
        if (bytes.isEmpty()) return LutLoadResult.Failure("所选文件为空")

        // 先完整解析，确认是合法 LUT 再落盘，避免把坏文件写进用户目录。
        val lut = try {
            Lut3D.parseCube(String(bytes, Charsets.UTF_8))
        } catch (e: Exception) {
            return LutLoadResult.Failure("导入失败，文件不是合法的 .cube：${e.message}", e)
        }

        val directory = ensureUserDirectory()
            ?: return LutLoadResult.Failure("无法创建用户 LUT 目录：${userDirectory.absolutePath}")

        val rawName = displayName ?: queryDisplayName(uri)
        val baseName = sanitizeBaseName(rawName ?: "imported")
        val digest = sha256Hex(bytes).take(12)
        val fileName = "${baseName}_$digest.cube"
        val target = File(directory, fileName)

        // 原子写入：先写临时文件，再重命名覆盖，避免进程中断留下半个 .cube。
        val temp = File(directory, "$fileName.${System.nanoTime()}.tmp")
        try {
            temp.writeBytes(bytes)
            if (!temp.renameTo(target)) {
                // 某些文件系统不允许 rename 覆盖已存在文件。
                target.delete()
                if (!temp.renameTo(target)) {
                    temp.delete()
                    return LutLoadResult.Failure("保存 LUT 文件失败：无法重命名临时文件")
                }
            }
        } catch (e: Exception) {
            temp.delete()
            return LutLoadResult.Failure("保存 LUT 文件失败：${e.message}", e)
        }

        val info = LutInfo(
            id = "user:$fileName",
            displayName = baseName,
            source = LutInfo.LutSource.USER,
            location = target.absolutePath
        )
        // 内容刚解析过，直接放入缓存，列表再次加载时无需重复解析。
        cachePut(cacheKey(info), lut)
        return LutLoadResult.Success(info, lut)
    }

    private fun listAssetLuts(): List<LutInfo> {
        return try {
            val names = context.assets.list(ASSET_DIR)
            if (names.isNullOrEmpty()) return emptyList()
            names.asSequence()
                .filter { it.endsWith(".cube", ignoreCase = true) && !it.contains("..") }
                .sortedBy { it.lowercase(Locale.US) }
                .map { name ->
                    LutInfo(
                        id = "asset:$name",
                        displayName = name.substringBeforeLast('.', name),
                        source = LutInfo.LutSource.ASSET,
                        location = "$ASSET_DIR/$name"
                    )
                }
                .toList()
        } catch (e: Exception) {
            Log.w(TAG, "列出 assets/$ASSET_DIR 失败", e)
            emptyList()
        }
    }

    private fun listUserLuts(): List<LutInfo> {
        val directory = ensureUserDirectory() ?: return emptyList()
        return try {
            directory.listFiles { file -> file.isFile && file.name.endsWith(".cube", ignoreCase = true) }
                ?.sortedBy { it.name.lowercase(Locale.US) }
                ?.map { file ->
                    LutInfo(
                        id = "user:${file.name}",
                        displayName = file.name.substringBeforeLast('.', file.name),
                        source = LutInfo.LutSource.USER,
                        location = file.absolutePath
                    )
                }
                ?: emptyList()
        } catch (e: Exception) {
            Log.w(TAG, "列出用户 LUT 目录失败", e)
            emptyList()
        }
    }

    private fun ensureUserDirectory(): File? {
        return try {
            if (userDirectory.exists()) {
                if (userDirectory.isDirectory && userDirectory.canWrite()) userDirectory else null
            } else {
                val created = userDirectory.mkdirs()
                if (created || (userDirectory.isDirectory && userDirectory.canWrite())) userDirectory else null
            }
        } catch (e: Exception) {
            Log.w(TAG, "创建用户 LUT 目录失败", e)
            null
        }
    }

    private fun resolveUserFile(path: String): File? {
        return try {
            val file = File(path).canonicalFile
            val directory = userDirectory.canonicalFile
            val prefix = directory.path + File.separator
            if (!file.path.startsWith(prefix)) return null
            if (!file.isFile) return null
            if (!file.name.endsWith(".cube", ignoreCase = true)) return null
            file
        } catch (e: Exception) {
            null
        }
    }

    private fun isSafeAssetPath(path: String): Boolean {
        return path.startsWith("$ASSET_DIR/") &&
            !path.contains("..") &&
            !path.contains('\\') &&
            path.length <= 256
    }

    private fun cacheKey(info: LutInfo): String = when (info.source) {
        LutInfo.LutSource.BUILT_IN -> "preset:${info.location}"
        LutInfo.LutSource.ASSET -> "asset:${info.location}"
        LutInfo.LutSource.USER -> {
            val file = File(info.location)
            "user:${file.name}:${file.lastModified()}:${file.length()}"
        }
    }

    private fun cached(key: String): Lut3D? = synchronized(cache) {
        cache[key]?.lut
    }

    private fun cachePut(key: String, lut: Lut3D) {
        val values = lut.size * lut.size * lut.size * 3
        synchronized(cache) {
            cache.remove(key)?.let { cachedValues -= it.values }
            cache[key] = CacheEntry(lut, values)
            cachedValues += values
            val iterator = cache.entries.iterator()
            while ((cache.size > maxCacheEntries || cachedValues > maxCachedValues) && iterator.hasNext()) {
                val eldest = iterator.next()
                cachedValues -= eldest.value.values
                iterator.remove()
            }
        }
    }

    private fun evictUserCache(fileName: String) {
        synchronized(cache) {
            val prefix = "user:$fileName:"
            val iterator = cache.entries.iterator()
            while (iterator.hasNext()) {
                val entry = iterator.next()
                if (entry.key.startsWith(prefix)) {
                    cachedValues -= entry.value.values
                    iterator.remove()
                }
            }
        }
    }

    private fun readAsset(path: String): ByteArray {
        return context.assets.open(path).use {
            readStreamCapped(it, MAX_FILE_BYTES, IO_TIMEOUT_MS)
        }
    }

    private fun readFileCapped(file: File): ByteArray {
        if (!file.isFile) throw IOException("文件不存在")
        if (file.length() > MAX_FILE_BYTES) {
            throw IOException("文件超过 ${MAX_FILE_BYTES / (1024 * 1024)}MB 上限")
        }
        return file.inputStream().use {
            readStreamCapped(it, MAX_FILE_BYTES, IO_TIMEOUT_MS)
        }
    }

    private fun readStreamCapped(input: InputStream, maxBytes: Int, timeoutMs: Long): ByteArray {
        val output = ByteArrayOutputStream()
        val buffer = ByteArray(16 * 1024)
        val deadline = System.nanoTime() + timeoutMs * 1_000_000L
        var total = 0
        while (true) {
            if (System.nanoTime() > deadline) throw IOException("读取超时（${timeoutMs / 1000} 秒）")
            val read = input.read(buffer)
            if (read < 0) break
            if (read == 0) continue
            total += read
            if (total > maxBytes) {
                throw IOException("文件超过 ${maxBytes / (1024 * 1024)}MB 上限")
            }
            output.write(buffer, 0, read)
        }
        return output.toByteArray()
    }

    private fun queryDisplayName(uri: Uri): String? {
        return try {
            context.contentResolver.query(
                uri,
                arrayOf(OpenableColumns.DISPLAY_NAME),
                null,
                null,
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) cursor.getString(0) else null
            }
        } catch (e: Exception) {
            Log.w(TAG, "读取文件名失败", e)
            null
        }
    }

    private fun sanitizeBaseName(raw: String): String {
        val withoutExtension = raw.substringBeforeLast('.', raw)
        val cleaned = withoutExtension
            // 去掉路径分隔符与 Windows/Android 不允许的字符，防止目录穿越。
            .replace(Regex("[\\\\/:*?\"<>|\\s]+"), "_")
            .trim('_', '.', ' ')
            .take(48)
        return if (cleaned.isBlank()) "imported" else cleaned
    }

    private fun sha256Hex(bytes: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
        val builder = StringBuilder(digest.size * 2)
        for (b in digest) {
            val value = b.toInt() and 0xFF
            if (value < 16) builder.append('0')
            builder.append(value.toString(16))
        }
        return builder.toString()
    }

    companion object {
        private const val TAG = "LutRepository"
        const val ASSET_DIR = "luts"

        /** 单个 .cube 文件上限：64³ 标准文本约 7MB，16MB 留足余量。 */
        const val MAX_FILE_BYTES = 16 * 1024 * 1024

        /** 文件读取超时。读取循环内也会检查 deadline，防止慢速 ContentProvider 卡住。 */
        const val IO_TIMEOUT_MS = 30_000L
    }
}
