package com.lumacraft.gallery.sync

import android.content.Context
import android.content.SharedPreferences

/**
 * 配对与同步状态的持久化（SharedPreferences）。
 *
 * 保存内容：
 * - 电脑 IP / 端口 / 名称；
 * - 配对后电脑返回的长期 token；
 * - 自动同步开关；
 * - 上次同步时间、最后同步的媒体 id、自动同步水位（DATE_ADDED 秒）与已同步 id 集合。
 *
 * 只使用应用私有 prefs，不写媒体库、不依赖账号。所有读改写方法加锁，避免
 * ContentObserver 自动同步线程与 UI 线程并发产生半更新状态。
 */
class SyncStore(context: Context) {

    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    val ip: String?
        get() = prefs.getString(KEY_IP, null)?.trim()?.ifBlank { null }

    val port: Int
        get() = prefs.getInt(KEY_PORT, SyncProtocol.HTTP_PORT)

    val token: String?
        get() = prefs.getString(KEY_TOKEN, null)?.trim()?.ifBlank { null }

    val computerName: String?
        get() = prefs.getString(KEY_NAME, null)?.trim()?.ifBlank { null }

    /**
     * P2P v2 长期密钥（64 位十六进制）。
     *
     * 优先使用配对响应保存的 p2pKey；旧配对（v1）没有该字段时按协议兼容公式
     * `SHA256(tokenBytes || "LumaCraft-P2P-Key-v1")` 从 token 派生，无需重新配对。
     */
    val p2pKey: String?
        get() {
            val stored = prefs.getString(KEY_P2P_KEY, null)?.trim()?.lowercase()
            if (stored != null && SyncProtocol.isValidHex64(stored)) return stored
            val tokenValue = token ?: return null
            return SyncProtocol.deriveLegacyP2pKey(tokenValue)
        }

    val hasP2pKey: Boolean get() = !p2pKey.isNullOrBlank()

    /**
     * 直连候选（就近原则）：局域网 IPv4 优先，其次是电脑上报的公网/IPv6 地址。
     * 旧配对没有列表时退回保存的电脑 IP。
     */
    val p2pHosts: List<String>
        get() {
            val result = LinkedHashSet<String>()
            val savedIp = ip
            if (!savedIp.isNullOrBlank() && SyncProtocol.isValidIpHost(savedIp)) {
                result.add(savedIp)
            }
            prefs.getString(KEY_P2P_HOSTS, null).orEmpty()
                .split(',')
                .map { it.trim() }
                .filter { it.isNotEmpty() && SyncProtocol.isValidIpHost(it) }
                .forEach { result.add(it) }
            return result.toList()
        }

    /**
     * 安装级随机设备 ID（32 位十六进制）；只在配对请求里发送，供电脑区分同名手机，
     * 确保每对设备独立保存 token/p2pKey。它不是密钥，不显示在界面。
     */
    @get:Synchronized
    val deviceId: String
        get() {
            val stored = prefs.getString(KEY_DEVICE_ID, null)?.trim()?.lowercase()
            if (stored != null && stored.length == DEVICE_ID_HEX_LENGTH &&
                stored.all { it in '0'..'9' || it in 'a'..'f' }
            ) {
                return stored
            }
            val generated = SyncProtocol.randomHex(DEVICE_ID_HEX_LENGTH / 2)
            prefs.edit().putString(KEY_DEVICE_ID, generated).apply()
            return generated
        }

    /** 电脑 P2P 端口；缺失或非法时回退默认 47823。 */
    val p2pPort: Int
        get() = prefs.getInt(KEY_P2P_PORT, SyncProtocol.P2P_PORT)
            .takeIf { SyncProtocol.isValidPort(it) }
            ?: SyncProtocol.P2P_PORT

    /** 已配置的中继；host/port/room 任一无效时返回 null（走局域网直连）。 */
    val relay: RelayInfo?
        get() {
            val host = prefs.getString(KEY_RELAY_HOST, null)?.trim().orEmpty()
            val room = prefs.getString(KEY_RELAY_ROOM, null)?.trim().orEmpty()
            val relayPort = prefs.getInt(KEY_RELAY_PORT, SyncProtocol.RELAY_PORT)
            val info = RelayInfo(host = host, port = relayPort, room = room)
            return info.takeIf { it.isValid }
        }

    val relayHost: String?
        get() = prefs.getString(KEY_RELAY_HOST, null)?.trim()?.ifBlank { null }

    val relayPort: Int
        get() = prefs.getInt(KEY_RELAY_PORT, SyncProtocol.RELAY_PORT)
            .takeIf { SyncProtocol.isValidPort(it) }
            ?: SyncProtocol.RELAY_PORT

    val relayRoom: String?
        get() = prefs.getString(KEY_RELAY_ROOM, null)?.trim()?.ifBlank { null }

    /** 最近一次电脑处理任务的 jobId / 时间 / 媒体水位（仅展示与去重）。 */
    val lastProcessedJobId: String?
        get() = prefs.getString(KEY_LAST_PROCESSED_JOB_ID, null)?.trim()?.ifBlank { null }

    val lastProcessedAtMs: Long
        get() = prefs.getLong(KEY_LAST_PROCESSED_AT, 0L)

    val lastProcessedDateAddedSeconds: Long
        get() = prefs.getLong(KEY_LAST_PROCESSED_DATE_ADDED, 0L)

    val lastProcessedMediaId: Long
        get() = prefs.getLong(KEY_LAST_PROCESSED_MEDIA_ID, 0L)

    /** 已配对 = 同时具备电脑地址与 token。 */
    val isPaired: Boolean
        get() = !ip.isNullOrBlank() && !token.isNullOrBlank()

    var autoSyncEnabled: Boolean
        get() = prefs.getBoolean(KEY_AUTO_SYNC, false)
        /** 自动同步开关只影响后续调度；关闭时由 PhotoSyncManager 注销观察者。 */
        set(value) {
            prefs.edit().putBoolean(KEY_AUTO_SYNC, value).apply()
        }

    /** 最近一次成功上传的时间（毫秒），仅用于展示与排查。 */
    val lastSyncAtMs: Long
        get() = prefs.getLong(KEY_LAST_SYNC_AT, 0L)

    /**
     * 自动同步水位：已处理照片的最大 DATE_ADDED（秒）。
     * 首次开启自动同步时初始化为当前时间，避免把历史照片全部上传。
     */
    val lastSyncDateAddedSeconds: Long
        get() = prefs.getLong(KEY_LAST_DATE_ADDED, 0L)

    /** 最后一次成功同步的 MediaStore 媒体 id（协议要求持久化）。 */
    val lastSyncedMediaId: Long
        get() = prefs.getLong(KEY_LAST_MEDIA_ID, 0L)

    /** 电脑重置/取消配对后置位；UI 据此提示用户重新配对。 */
    var needsRepair: Boolean
        get() = prefs.getBoolean(KEY_NEEDS_REPAIR, false)
        set(value) {
            prefs.edit().putBoolean(KEY_NEEDS_REPAIR, value).apply()
        }

    fun savedEndpoint(): SyncEndpoint? {
        val savedIp = ip ?: return null
        return SyncEndpoint(
            name = computerName.orEmpty(),
            ip = savedIp,
            port = port
        )
    }

    /**
     * 配对成功：保存电脑地址、token、电脑名与 P2P v2 凭证。
     *
     * [p2pKey] 缺失（旧电脑未返回）时移除旧值，读取时按 token 兼容派生；
     * [relay] 缺失表示直连模式，同时清除旧中继配置。
     */
    @Synchronized
    fun savePairing(
        ip: String,
        port: Int,
        token: String,
        computerName: String,
        p2pKey: String? = null,
        p2pPort: Int = SyncProtocol.P2P_PORT,
        p2pHosts: List<String> = emptyList(),
        relay: RelayInfo? = null
    ) {
        val editor = prefs.edit()
            .putString(KEY_IP, ip.trim())
            .putInt(KEY_PORT, port)
            .putString(KEY_TOKEN, token.trim())
            .putString(KEY_NAME, computerName.trim())
            .putBoolean(KEY_NEEDS_REPAIR, false)
        if (!p2pKey.isNullOrBlank() && SyncProtocol.isValidHex64(p2pKey)) {
            editor.putString(KEY_P2P_KEY, p2pKey.lowercase())
        } else {
            editor.remove(KEY_P2P_KEY)
        }
        editor.putInt(KEY_P2P_PORT, p2pPort.takeIf { SyncProtocol.isValidPort(it) }
            ?: SyncProtocol.P2P_PORT)
        val hosts = p2pHosts.map { it.trim() }
            .filter { it.isNotEmpty() && SyncProtocol.isValidIpHost(it) }
            .distinctBy { it.lowercase() }
        if (hosts.isEmpty()) {
            editor.remove(KEY_P2P_HOSTS)
        } else {
            editor.putString(KEY_P2P_HOSTS, hosts.joinToString(","))
        }
        if (relay != null && relay.isValid) {
            editor.putString(KEY_RELAY_HOST, relay.host)
            editor.putInt(KEY_RELAY_PORT, relay.port)
            editor.putString(KEY_RELAY_ROOM, relay.room.lowercase())
        } else {
            editor.remove(KEY_RELAY_HOST)
            editor.remove(KEY_RELAY_PORT)
            editor.remove(KEY_RELAY_ROOM)
        }
        editor.apply()
    }

    /** 保存/清除用户手动配置的中继。 */
    @Synchronized
    fun saveRelay(host: String?, port: Int, room: String?) {
        val value = RelayInfo(
            host = host?.trim().orEmpty(),
            port = port,
            room = room?.trim().orEmpty()
        )
        val editor = prefs.edit()
        if (value.isValid) {
            editor.putString(KEY_RELAY_HOST, value.host)
            editor.putInt(KEY_RELAY_PORT, value.port)
            editor.putString(KEY_RELAY_ROOM, value.room.lowercase())
        } else {
            editor.remove(KEY_RELAY_HOST)
            editor.remove(KEY_RELAY_PORT)
            editor.remove(KEY_RELAY_ROOM)
        }
        editor.apply()
    }

    @Synchronized
    fun clearRelay() {
        prefs.edit()
            .remove(KEY_RELAY_HOST)
            .remove(KEY_RELAY_PORT)
            .remove(KEY_RELAY_ROOM)
            .apply()
    }

    /** 重连后电脑 IP 可能变化（DHCP），只更新地址/名称，保留 token。 */
    @Synchronized
    fun updateEndpoint(ip: String, port: Int, computerName: String? = null) {
        val editor = prefs.edit()
            .putString(KEY_IP, ip.trim())
            .putInt(KEY_PORT, port)
        if (!computerName.isNullOrBlank()) {
            editor.putString(KEY_NAME, computerName.trim())
        }
        editor.apply()
    }

    /**
     * 清除配对：token、p2pKey、地址、中继、自动同步开关与同步进度一并清空；
     * 安装级 deviceId 保留，避免同一设备被电脑当成新设备。
     */
    @Synchronized
    fun clearPairing() {
        val keys = listOf(
            KEY_IP, KEY_PORT, KEY_TOKEN, KEY_NAME,
            KEY_P2P_KEY, KEY_P2P_PORT, KEY_P2P_HOSTS,
            KEY_RELAY_HOST, KEY_RELAY_PORT, KEY_RELAY_ROOM,
            KEY_LAST_PROCESSED_JOB_ID, KEY_LAST_PROCESSED_AT,
            KEY_LAST_PROCESSED_DATE_ADDED, KEY_LAST_PROCESSED_MEDIA_ID,
            KEY_AUTO_SYNC, KEY_LAST_SYNC_AT, KEY_LAST_DATE_ADDED,
            KEY_LAST_MEDIA_ID, KEY_SYNCED_IDS, KEY_NEEDS_REPAIR
        )
        val editor = prefs.edit()
        for (key in keys) {
            editor.remove(key)
        }
        editor.apply()
    }

    /** 首次开启自动同步时设置水位（秒）；已有水位时保持不变。 */
    @Synchronized
    fun ensureWatermark(seconds: Long) {
        if (seconds <= 0L) return
        if (prefs.getLong(KEY_LAST_DATE_ADDED, 0L) <= 0L) {
            prefs.edit().putLong(KEY_LAST_DATE_ADDED, seconds).apply()
        }
    }

    /**
     * 记录一张照片已成功上传。
     *
     * @param advanceWatermark 自动同步传 true（推进 DATE_ADDED 水位）；手动同步传 false，
     *   避免手动选择较新的照片时把中间尚未自动同步的照片跳过。
     */
    @Synchronized
    fun markSynced(
        mediaId: Long,
        dateAddedSeconds: Long,
        advanceWatermark: Boolean,
        nowMs: Long = System.currentTimeMillis()
    ) {
        val editor = prefs.edit()
        editor.putLong(KEY_LAST_SYNC_AT, nowMs)
        if (mediaId > 0L) {
            val ids = loadSyncedIds().toMutableList()
            ids.remove(mediaId)
            ids.add(mediaId)
            if (ids.size > MAX_SYNCED_IDS) {
                ids.subList(0, ids.size - MAX_SYNCED_IDS).clear()
            }
            editor.putString(KEY_SYNCED_IDS, ids.joinToString(","))
            if (mediaId > prefs.getLong(KEY_LAST_MEDIA_ID, 0L)) {
                editor.putLong(KEY_LAST_MEDIA_ID, mediaId)
            }
        }
        if (advanceWatermark && dateAddedSeconds > 0L &&
            dateAddedSeconds > prefs.getLong(KEY_LAST_DATE_ADDED, 0L)
        ) {
            editor.putLong(KEY_LAST_DATE_ADDED, dateAddedSeconds)
        }
        editor.apply()
    }

    /**
     * 记录一次电脑处理任务（仅用于展示与“新照片”批次去重，不影响自动同步水位）。
     */
    @Synchronized
    fun markProcessed(
        jobId: String?,
        mediaId: Long,
        dateAddedSeconds: Long,
        nowMs: Long = System.currentTimeMillis()
    ) {
        val editor = prefs.edit().putLong(KEY_LAST_PROCESSED_AT, nowMs)
        if (!jobId.isNullOrBlank()) {
            editor.putString(KEY_LAST_PROCESSED_JOB_ID, jobId)
        }
        if (mediaId > 0L && mediaId > prefs.getLong(KEY_LAST_PROCESSED_MEDIA_ID, 0L)) {
            editor.putLong(KEY_LAST_PROCESSED_MEDIA_ID, mediaId)
        }
        if (dateAddedSeconds > 0L &&
            dateAddedSeconds > prefs.getLong(KEY_LAST_PROCESSED_DATE_ADDED, 0L)
        ) {
            editor.putLong(KEY_LAST_PROCESSED_DATE_ADDED, dateAddedSeconds)
        }
        editor.apply()
    }

    /** 自动同步处理完一批照片后强制推进水位（即使个别失败也不再反复重试）。 */
    @Synchronized
    fun advanceWatermark(seconds: Long) {
        if (seconds <= 0L) return
        if (seconds > prefs.getLong(KEY_LAST_DATE_ADDED, 0L)) {
            prefs.edit().putLong(KEY_LAST_DATE_ADDED, seconds).apply()
        }
    }

    fun isSynced(mediaId: Long): Boolean {
        if (mediaId <= 0L) return false
        return loadSyncedIds().contains(mediaId)
    }

    /** 一次性读取已同步 id 快照，供自动同步批量过滤，避免逐条解析字符串。 */
    fun syncedIds(): Set<Long> = loadSyncedIds().toHashSet()

    private fun loadSyncedIds(): MutableSet<Long> {
        val raw = prefs.getString(KEY_SYNCED_IDS, null)
        if (raw.isNullOrBlank()) return LinkedHashSet()
        val result = LinkedHashSet<Long>()
        for (part in raw.split(',')) {
            val id = part.trim().toLongOrNull() ?: continue
            if (id > 0L) result.add(id)
        }
        return result
    }

    private companion object {
        const val PREFS_NAME = "lumacraft_phone_sync"

        const val KEY_DEVICE_ID = "device_id"
        const val DEVICE_ID_HEX_LENGTH = 32
        const val KEY_IP = "pc_ip"
        const val KEY_PORT = "pc_port"
        const val KEY_TOKEN = "pair_token"
        const val KEY_NAME = "pc_name"
        const val KEY_P2P_KEY = "p2p_key"
        const val KEY_P2P_PORT = "p2p_port"
        const val KEY_P2P_HOSTS = "p2p_hosts"
        const val KEY_RELAY_HOST = "relay_host"
        const val KEY_RELAY_PORT = "relay_port"
        const val KEY_RELAY_ROOM = "relay_room"
        const val KEY_LAST_PROCESSED_JOB_ID = "last_processed_job_id"
        const val KEY_LAST_PROCESSED_AT = "last_processed_at"
        const val KEY_LAST_PROCESSED_DATE_ADDED = "last_processed_date_added"
        const val KEY_LAST_PROCESSED_MEDIA_ID = "last_processed_media_id"
        const val KEY_AUTO_SYNC = "auto_sync"
        const val KEY_LAST_SYNC_AT = "last_sync_at"
        const val KEY_LAST_DATE_ADDED = "last_sync_date_added"
        const val KEY_LAST_MEDIA_ID = "last_sync_media_id"
        const val KEY_SYNCED_IDS = "synced_media_ids"
        const val KEY_NEEDS_REPAIR = "needs_repair"

        /** 保留最近 4000 个已同步 id；auto 水位另有约束，旧 id 不会重复上传。 */
        const val MAX_SYNCED_IDS = 4_000
    }
}
