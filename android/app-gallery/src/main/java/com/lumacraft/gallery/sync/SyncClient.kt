package com.lumacraft.gallery.sync

import android.content.ContentResolver
import android.net.Uri
import android.provider.OpenableColumns
import android.util.Log
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.MalformedURLException
import java.net.SocketTimeoutException
import java.net.URL

/**
 * 电脑端 HTTP API 客户端（纯 HttpURLConnection，无第三方网络库）。
 *
 * - /api/ping、/api/pair、/api/status 返回 JSON，使用 org.json 解析；
 * - /api/upload 直接发送照片原始字节：Content-Length 取 ContentResolver 报告的
 *   文件大小，文件名 percent-encode 后放入 X-Luma-Filename；
 * - 所有请求 10 秒超时；HTTP 错误与 token 失效分别抛 [SyncHttpException] /
 *   [SyncAuthException]，网络错误统一 [SyncNetworkException]，便于 UI 分别提示。
 *
 * 方法本身是 suspend + Dispatchers.IO，调用方（Activity/Manager）无需再切线程。
 */
class SyncClient(private val contentResolver: ContentResolver) {

    // ---------------------------------------------------------------------
    // 公开 API
    // ---------------------------------------------------------------------

    suspend fun ping(host: String, port: Int): PingInfo = withContext(Dispatchers.IO) {
        val raw = requestJson(
            method = "GET",
            host = host,
            port = port,
            path = "/api/ping",
            token = null
        )
        SyncProtocol.parsePingResponse(raw)
    }

    suspend fun pair(
        host: String,
        port: Int,
        code: String,
        deviceName: String,
        clientKey: String? = null,
        bleTicket: String? = null,
        deviceId: String? = null
    ): PairCredentials = withContext(Dispatchers.IO) {
        val body = SyncProtocol.encodePairRequest(
            code = code,
            device = deviceName,
            clientKey = clientKey,
            bleTicket = bleTicket,
            deviceId = deviceId
        ).toByteArray(Charsets.UTF_8)
        val raw = requestJson(
            method = "POST",
            host = host,
            port = port,
            path = "/api/pair",
            token = null,
            body = body,
            contentType = "application/json; charset=utf-8"
        )
        SyncProtocol.parsePairResponse(raw)
    }

    suspend fun status(host: String, port: Int, token: String): RemoteStatus =
        withContext(Dispatchers.IO) {
            if (token.isBlank()) throw SyncAuthException(null)
            val raw = requestJson(
                method = "GET",
                host = host,
                port = port,
                path = "/api/status",
                token = token
            )
            SyncProtocol.parseStatusResponse(raw)
        }

    /**
     * 上传一张照片。
     *
     * @param fileName 原始展示名；这里会再次清洗，并按 MIME 补全扩展名。
     * @throws SyncFileException 文件无法读取 / 无法确定大小 / 超过 512 MB。
     * @throws SyncAuthException 电脑返回 401。
     */
    suspend fun upload(
        host: String,
        port: Int,
        token: String,
        fileName: String,
        uri: Uri,
        relativePath: String? = null
    ): UploadReceipt = withContext(Dispatchers.IO) {
        validateTarget(host, port)
        if (token.isBlank()) throw SyncAuthException(null)

        val safeName = SyncProtocol.sanitizeUploadFilename(fileName, mimeType(uri))
        val length = resolveSize(uri)
        if (length <= 0L) throw SyncFileException("文件为空或无法读取大小")
        if (length > SyncProtocol.MAX_UPLOAD_BYTES) {
            throw SyncFileException("文件超过 512 MB，无法上传")
        }
        uploadStream(
            host = host,
            port = port,
            token = token,
            safeName = safeName,
            length = length,
            relativePath = relativePath
        ) {
            try {
                contentResolver.openInputStream(uri)
            } catch (e: SecurityException) {
                throw SyncFileException("没有读取该文件的权限", e)
            } catch (e: Exception) {
                throw SyncFileException("无法读取文件：${e.message ?: "未知错误"}", e)
            } ?: throw SyncFileException("无法读取文件")
        }
    }

    /**
     * 上传临时文件（SLAM 数据集附件）。[relativePath] 是相对同步目录的文件夹，
     * 例如 `LumaCamera_20261203_120000_000/imu0`。
     */
    suspend fun uploadFile(
        host: String,
        port: Int,
        token: String,
        fileName: String,
        file: java.io.File,
        relativePath: String? = null
    ): UploadReceipt = withContext(Dispatchers.IO) {
        validateTarget(host, port)
        if (token.isBlank()) throw SyncAuthException(null)
        if (!file.isFile) throw SyncFileException("文件不存在：$fileName")
        val safeName = SyncProtocol.sanitizeUploadFilename(fileName, null)
        val length = file.length()
        if (length <= 0L) throw SyncFileException("文件为空：$fileName")
        if (length > SyncProtocol.MAX_UPLOAD_BYTES) {
            throw SyncFileException("文件超过 512 MB：$fileName")
        }
        uploadStream(
            host = host,
            port = port,
            token = token,
            safeName = safeName,
            length = length,
            relativePath = relativePath
        ) { java.io.FileInputStream(file) }
    }

    private fun uploadStream(
        host: String,
        port: Int,
        token: String,
        safeName: String,
        length: Long,
        relativePath: String?,
        open: () -> InputStream
    ): UploadReceipt {
        val connection = openConnection("POST", host, port, "/api/upload", token)
        return try {
            connection.setRequestProperty(
                "X-Luma-Filename",
                SyncProtocol.percentEncode(safeName)
            )
            relativePath?.trim()?.takeIf { it.isNotEmpty() }?.let {
                connection.setRequestProperty(
                    "X-Luma-Relative-Path",
                    SyncProtocol.percentEncode(it)
                )
            }
            connection.setRequestProperty("Content-Type", "application/octet-stream")
            connection.setFixedLengthStreamingMode(length)
            connection.doOutput = true

            val input = try {
                open()
            } catch (e: SyncFileException) {
                throw e
            } catch (e: SecurityException) {
                throw SyncFileException("没有读取该文件的权限", e)
            } catch (e: Exception) {
                throw SyncFileException("无法读取文件：${e.message ?: "未知错误"}", e)
            }

            input.use { source ->
                connection.outputStream.use { output ->
                    val buffer = ByteArray(BUFFER_SIZE)
                    var total = 0L
                    while (true) {
                        val read = source.read(buffer)
                        if (read < 0) break
                        output.write(buffer, 0, read)
                        total += read
                    }
                    output.flush()
                    if (total != length) {
                        throw SyncFileException("文件在同步过程中发生变化，请重试")
                    }
                }
            }

            val statusCode = connection.responseCode
            val raw = readBody(connection, statusCode in 200..299)
            checkHttpStatus(statusCode, raw)
            SyncProtocol.parseUploadResponse(raw)
        } catch (e: SyncException) {
            throw e
        } catch (e: SocketTimeoutException) {
            throw SyncNetworkException("上传文件超时：$safeName", e)
        } catch (e: IOException) {
            throw SyncNetworkException("上传文件失败：${e.message ?: "网络错误"}", e)
        } finally {
            connection.disconnect()
        }
    }

    /**
     * 读取 content Uri 的展示文件名并清洗；失败时用 LumaCraft_时间戳 兜底。
     * 该方法只做轻量查询，若在 IO 线程外调用由调用方负责（通常仅用于构造上传名）。
     */
    fun displayName(uri: Uri): String {
        val mime = mimeType(uri)
        val raw = queryDisplayName(uri) ?: uri.lastPathSegment
        return SyncProtocol.sanitizeUploadFilename(raw, mime)
    }

    // ---------------------------------------------------------------------
    // HTTP 内部实现
    // ---------------------------------------------------------------------

    private fun requestJson(
        method: String,
        host: String,
        port: Int,
        path: String,
        token: String?,
        body: ByteArray? = null,
        contentType: String? = null
    ): String {
        validateTarget(host, port)
        val connection = openConnection(method, host, port, path, token)
        try {
            if (!contentType.isNullOrBlank()) {
                connection.setRequestProperty("Content-Type", contentType)
            }
            if (body != null) {
                connection.setFixedLengthStreamingMode(body.size)
                connection.doOutput = true
                connection.outputStream.use { it.write(body) }
            }
            val statusCode = connection.responseCode
            val raw = readBody(connection, statusCode in 200..299)
            checkHttpStatus(statusCode, raw)
            return raw
        } catch (e: SyncException) {
            throw e
        } catch (e: SocketTimeoutException) {
            throw SyncNetworkException("连接电脑超时", e)
        } catch (e: IOException) {
            throw SyncNetworkException("无法连接电脑：${e.message ?: "网络错误"}", e)
        } finally {
            connection.disconnect()
        }
    }

    private fun openConnection(
        method: String,
        host: String,
        port: Int,
        path: String,
        token: String?
    ): HttpURLConnection {
        val url = try {
            URL("http://$host:$port$path")
        } catch (e: MalformedURLException) {
            throw SyncProtocolException("电脑地址无效：$host:$port", e)
        }
        return try {
            (url.openConnection() as HttpURLConnection).apply {
                connectTimeout = SyncProtocol.HTTP_TIMEOUT_MS
                readTimeout = SyncProtocol.HTTP_TIMEOUT_MS
                requestMethod = method
                doInput = true
                useCaches = false
                instanceFollowRedirects = false
                setRequestProperty("Accept", "application/json")
                setRequestProperty("Connection", "close")
                setRequestProperty("User-Agent", "LumaGallery-Sync/1.0")
                if (!token.isNullOrBlank()) {
                    setRequestProperty("X-Luma-Token", token)
                }
            }
        } catch (e: IOException) {
            throw SyncNetworkException("无法连接电脑", e)
        }
    }

    private fun checkHttpStatus(statusCode: Int, raw: String) {
        if (statusCode in 200..299) return
        val errorCode = SyncProtocol.parseErrorCode(raw)
        if (statusCode == HttpURLConnection.HTTP_UNAUTHORIZED) {
            throw SyncAuthException(errorCode)
        }
        throw SyncHttpException(statusCode, errorCode)
    }

    private fun readBody(connection: HttpURLConnection, success: Boolean): String {
        val stream = try {
            if (success) connection.inputStream else connection.errorStream
        } catch (e: IOException) {
            null
        } ?: return ""
        return stream.use { input ->
            val output = ByteArrayOutputStream()
            val buffer = ByteArray(8 * 1024)
            var total = 0
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                total += read
                if (total > MAX_RESPONSE_BYTES) break
                output.write(buffer, 0, read)
            }
            output.toString(Charsets.UTF_8.name())
        }
    }

    private fun validateTarget(host: String, port: Int) {
        if (!SyncProtocol.isValidIpv4(host)) {
            throw SyncProtocolException("电脑 IP 无效：$host")
        }
        if (!SyncProtocol.isValidPort(port)) {
            throw SyncProtocolException("电脑端口无效：$port")
        }
    }

    private fun resolveSize(uri: Uri): Long {
        try {
            contentResolver.query(uri, arrayOf(OpenableColumns.SIZE), null, null, null)
                ?.use { cursor ->
                    if (cursor.moveToFirst()) {
                        val index = cursor.getColumnIndex(OpenableColumns.SIZE)
                        if (index >= 0 && !cursor.isNull(index)) {
                            val size = cursor.getLong(index)
                            if (size > 0L) return size
                        }
                    }
                }
        } catch (e: Exception) {
            Log.w(TAG, "查询照片大小失败：$uri", e)
        }
        try {
            contentResolver.openAssetFileDescriptor(uri, "r")?.use { descriptor ->
                if (descriptor.length > 0L) return descriptor.length
            }
        } catch (e: Exception) {
            Log.w(TAG, "读取照片长度失败：$uri", e)
        }
        throw SyncFileException("无法确定照片大小")
    }

    private fun queryDisplayName(uri: Uri): String? {
        return try {
            contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)
                ?.use { cursor ->
                    if (!cursor.moveToFirst()) return null
                    val index = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (index < 0 || cursor.isNull(index)) null else cursor.getString(index)
                }
        } catch (e: Exception) {
            Log.w(TAG, "读取照片文件名失败：$uri", e)
            null
        }
    }

    private fun mimeType(uri: Uri): String? {
        return try {
            contentResolver.getType(uri)
        } catch (e: Exception) {
            null
        }
    }

    private companion object {
        const val TAG = "SyncClient"
        const val BUFFER_SIZE = 64 * 1024
        const val MAX_RESPONSE_BYTES = 1 * 1024 * 1024
    }
}
