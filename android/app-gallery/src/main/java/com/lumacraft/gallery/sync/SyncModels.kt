package com.lumacraft.gallery.sync

/**
 * 手机 ↔ 电脑配对同步模块的数据模型与异常类型。
 *
 * 协议见 docs/phone-pc-sync.md：
 * - UDP 47822 发现电脑；
 * - TCP 47821 提供 /api/ping、/api/pair、/api/upload、/api/status。
 */

/** 一台可连接的电脑端点。 */
data class SyncEndpoint(
    val name: String,
    val ip: String,
    val port: Int = SyncProtocol.HTTP_PORT,
    /** BLE 广播携带的一次性配对票据（16 位十六进制）；null 表示经 UDP/手动发现。 */
    val ticket: String? = null
) {
    /** 用于日志/界面的 ip:port。 */
    val address: String get() = "$ip:$port"

    /** 电脑名缺失时用 IP 兜底，避免界面出现空白标题。 */
    val displayName: String get() = name.ifBlank { ip }

    val viaBluetooth: Boolean get() = !ticket.isNullOrBlank()
}

/** 中继配置（由配对响应或用户手动填写）。 */
data class RelayInfo(
    val host: String,
    val port: Int = SyncProtocol.RELAY_PORT,
    val room: String
) {
    val isValid: Boolean
        get() = SyncProtocol.isValidRelayHost(host) &&
            SyncProtocol.isValidPort(port) &&
            SyncProtocol.isValidRelayRoom(room)

    val address: String get() = "$host:$port"
}

/** GET /api/ping 的响应。 */
data class PingInfo(
    val service: String,
    val version: Int,
    val name: String
)

/** POST /api/pair 成功后的长期凭证（v2 增加 P2P 密钥、端口与中继）。 */
data class PairCredentials(
    val token: String,
    val serverName: String,
    val p2pKey: String? = null,
    val p2pPort: Int = SyncProtocol.P2P_PORT,
    /** 直连候选：局域网 IPv4 → 公网 IPv6（就近原则）。 */
    val p2pHosts: List<String> = emptyList(),
    val relay: RelayInfo? = null
)

/** 电脑端可用工作流。 */
data class WorkflowInfo(
    val id: String,
    val name: String,
    val description: String
) {
    val displayName: String get() = name.ifBlank { id }
}

/** 电脑“处理结果”文件夹里的可重新下载项。 */
data class PcResultInfo(
    val id: String,
    val fileName: String,
    val size: Long,
    val sha256: String,
    val workflowId: String,
    val createdAtMs: Long
) {
    val displayName: String get() = fileName.ifBlank { id }
}

/** 电脑相册里的一张图片/视频。 */
data class PcAlbumItem(
    val id: String,
    val name: String,
    val size: Long,
    val modifiedMs: Long,
    val isVideo: Boolean
) {
    val displayName: String get() = name.ifBlank { id }
}

/** P2P 单文件处理阶段。 */
enum class P2pStage(val label: String) {
    CONNECTING("连接电脑"),
    UPLOADING("上传原图"),
    PROCESSING("电脑处理中"),
    DOWNLOADING("接收结果"),
    SAVING("保存到相册"),
    DONE("完成")
}

/** 处理进度（IO 线程回调，UI 需切回主线程）。 */
data class P2pProgress(
    val currentFile: Int,
    val totalFiles: Int,
    val fileName: String,
    val fileFraction: Float,
    val stage: P2pStage
)

/** 单张照片处理失败。 */
data class P2pFailure(
    val fileName: String,
    val reason: String
)

/** 批量处理最终结果。 */
sealed class P2pRunResult {
    data class Completed(
        val total: Int,
        val saved: Int,
        val failures: List<P2pFailure>
    ) : P2pRunResult()

    object Cancelled : P2pRunResult()

    object NotPaired : P2pRunResult()

    data class ConnectionFailed(val message: String) : P2pRunResult()

    object Busy : P2pRunResult()
}

/** 已保存的电脑处理结果。 */
data class ProcessedPhoto(
    val savedUri: String,
    val savedName: String,
    val bytes: Long
)

/** POST /api/upload 成功回执。 */
data class UploadReceipt(
    val saved: String,
    val bytes: Long
)

/** GET /api/status 的响应。 */
data class RemoteStatus(
    val paired: Boolean,
    val received: Int,
    val folder: String
)

/** 连接/重连结果。 */
sealed class SyncConnectionResult {
    /** 已连通；[status] 为 null 表示 ping 成功但状态查询暂时失败。 */
    data class Connected(
        val endpoint: SyncEndpoint,
        val status: RemoteStatus?
    ) : SyncConnectionResult()

    /** 尚未配对。 */
    object NotPaired : SyncConnectionResult()

    /** 电脑返回 401：token 已失效（电脑重置/解除配对）。 */
    data class TokenInvalid(val endpoint: SyncEndpoint?) : SyncConnectionResult()

    /** 网络失败/电脑离线。 */
    data class Failed(
        val message: String,
        val savedEndpoint: SyncEndpoint? = null
    ) : SyncConnectionResult()
}

/** 手动同步进度（在 IO 线程回调，UI 需切回主线程）。 */
data class SyncProgress(
    val current: Int,
    val total: Int,
    val fileName: String
)

/** 单张照片上传失败。 */
data class SyncFailure(
    val fileName: String,
    val reason: String
)

/** 手动同步的最终结果。 */
sealed class SyncRunResult {
    data class Completed(
        val total: Int,
        val succeeded: Int,
        val failures: List<SyncFailure>
    ) : SyncRunResult()

    /** 同步途中 token 失效；[succeeded]/[failures] 为失效前已完成的部分。 */
    data class TokenInvalid(
        val succeeded: Int,
        val failures: List<SyncFailure>
    ) : SyncRunResult()

    object NotPaired : SyncRunResult()

    data class ConnectionFailed(val message: String) : SyncRunResult()

    /** 另一个同步任务正在运行（并发上限 1）。 */
    object Busy : SyncRunResult()
}

/** 同步模块统一异常基类，UI 可以直接展示 message。 */
open class SyncException(message: String, cause: Throwable? = null) : Exception(message, cause)

/** 网络不可达、超时、连接被拒绝。 */
class SyncNetworkException(
    message: String = "无法连接电脑，请检查 Wi-Fi 与电脑端防火墙设置",
    cause: Throwable? = null
) : SyncException(message, cause)

/** HTTP 401：token 无效或配对码错误。 */
class SyncAuthException(val errorCode: String? = null) :
    SyncException(
        when (errorCode) {
            "invalid_code" -> "配对码错误或已过期"
            "too_many_attempts" -> "尝试次数过多，请稍后再试"
            null, "" -> "认证失败"
            else -> "认证失败：$errorCode"
        }
    )

/** 其他 HTTP 错误（400 文件名非法、413 文件过大、5xx 等）。 */
class SyncHttpException(
    val statusCode: Int,
    val errorCode: String? = null
) : SyncException(
    buildString {
        append("HTTP ").append(statusCode)
        if (!errorCode.isNullOrBlank()) append("：").append(errorCode)
    }
)

/** 响应不是合法 JSON，或字段不符合协议。 */
class SyncProtocolException(message: String, cause: Throwable? = null) :
    SyncException(message, cause)

/** 本地文件无法读取/大小无法确定/读取过程中发生变化。 */
class SyncFileException(message: String, cause: Throwable? = null) :
    SyncException(message, cause)

/** P2P 连接失败（TCP 不可达、中继无响应、握手超时）。 */
class P2pConnectionException(message: String, cause: Throwable? = null) :
    SyncException(message, cause)

/** P2P 握手/帧格式/加密校验失败。 */
class P2pProtocolException(message: String, cause: Throwable? = null) :
    SyncException(message, cause)

/** 电脑返回 ERROR / JOB_ERROR。 */
class P2pRemoteException(
    val code: String?,
    message: String
) : SyncException(message)
