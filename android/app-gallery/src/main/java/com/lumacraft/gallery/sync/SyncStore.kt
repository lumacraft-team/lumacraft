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

    /** 配对成功：保存电脑地址、token 与电脑名，并清除"需要重新配对"标记。 */
    @Synchronized
    fun savePairing(ip: String, port: Int, token: String, computerName: String) {
        prefs.edit()
            .putString(KEY_IP, ip.trim())
            .putInt(KEY_PORT, port)
            .putString(KEY_TOKEN, token.trim())
            .putString(KEY_NAME, computerName.trim())
            .putBoolean(KEY_NEEDS_REPAIR, false)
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

    /** 清除配对：token、地址、自动同步开关、同步进度标记一并清空。 */
    @Synchronized
    fun clearPairing() {
        prefs.edit().clear().apply()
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

        const val KEY_IP = "pc_ip"
        const val KEY_PORT = "pc_port"
        const val KEY_TOKEN = "pair_token"
        const val KEY_NAME = "pc_name"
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
