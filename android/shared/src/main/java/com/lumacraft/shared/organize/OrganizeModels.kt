package com.lumacraft.shared.organize

import org.json.JSONArray
import org.json.JSONObject

/**
 * 自动整理相关数据模型。
 *
 * 这些模型全部是纯 Kotlin 数据类（不引用 android.*），因此可以在 JVM 单测中直接构造、
 * 参与聚类/去重算法验证。媒体库 Cursor 到模型的转换放在 media/MediaStoreRepository。
 */

/** 一条媒体记录（图片或视频）的快照。 */
data class MediaItem(
    val id: Long,
    val uri: String = "",
    val displayName: String? = null,
    val mimeType: String? = null,
    /** 拍摄时间（毫秒）；0 表示未知，回退到 [dateAddedMs]。 */
    val dateTakenMs: Long = 0L,
    val dateAddedMs: Long = 0L,
    /** 媒体记录最后修改时间（毫秒）；用于增量扫描发现元数据变化的照片。 */
    val dateModifiedMs: Long = 0L,
    val width: Int = 0,
    val height: Int = 0,
    val sizeBytes: Long = 0L,
    val bucketId: Long = 0L,
    val bucketName: String? = null,
    val relativePath: String? = null,
    val isVideo: Boolean = false,
    val isFavorite: Boolean = false,
    val latitude: Double? = null,
    val longitude: Double? = null,
    val orientation: Int = 0,
    /** null = 未读取；false = 确认没有相机 EXIF，可辅助截图判定。 */
    val hasCameraExif: Boolean? = null
) {
    /** 统一时间轴：优先拍摄时间，缺失时用入库时间。 */
    val effectiveTimeMs: Long get() = if (dateTakenMs > 0L) dateTakenMs else dateAddedMs

    val pixelCount: Long get() = if (width > 0 && height > 0) width.toLong() * height.toLong() else 0L

    /**
     * 路径/名称/相册名中出现截图或游戏抓取标记时视为截图候选（最终判定见 MediaClassifier）。
     * 游戏截图常被放在游戏名目录下，不一定是 Screenshots 目录，因此一并识别。
     */
    val hasScreenshotPath: Boolean
        get() = listOfNotNull(relativePath, displayName, bucketName).any { text ->
            SCREEN_OR_GAME_HINTS.any { hint -> text.contains(hint, ignoreCase = true) }
        }

    val hasValidGps: Boolean
        get() {
            val lat = latitude ?: return false
            val lon = longitude ?: return false
            return lat.isFinite() && lon.isFinite() && lat in -90.0..90.0 && lon in -180.0..180.0
        }

    companion object {
        private val SCREEN_OR_GAME_HINTS = listOf(
            "screenshot", "screen_shot", "screen-", "截屏", "截图", "录屏",
            "game", "游戏", "xbox", "steam", "capture"
        )
    }
}

/**
 * 整理扫描模式：
 * - [QUICK]：首次快速全量扫描（轻量分析，不检测人脸）；
 * - [QUICK_INCREMENTAL]：快速增量，只分析新增/变化照片的轻量信息，不检测人脸；
 * - [INCREMENTAL]：深度增量，只对新增/变化照片检测人脸并合并进持久人物小类；
 * - [DEEP]：完整深度扫描，重新分析全部图片并补充人物匹配；
 *   已有人物成员/名称/手动归属保留，只清理已删除媒体。
 */
enum class OrganizerScanMode {
    QUICK,
    QUICK_INCREMENTAL,
    INCREMENTAL,
    DEEP
}

/** 智能相册种类。 */
enum class SmartAlbumKind {
    SCREENSHOTS,
    DOCUMENTS,
    VIDEOS,
    FAVORITES,
    EVENT,
    TRAVEL,
    DUPLICATES,
    BLURRY,
    PEOPLE,
    NATURE,
    NIGHT,
    FOOD,
    CUSTOM
}

/** 智能相册：一个标题 + 媒体 id 列表，首图用于封面。 */
data class SmartAlbum(
    val id: String,
    val title: String,
    val kind: SmartAlbumKind,
    val mediaIds: List<Long>,
    val coverMediaId: Long? = mediaIds.firstOrNull()
)

/** 重复照片组：组内任意两张通过 dHash 链式相连；bestMediaId 为建议保留项。 */
data class DuplicateGroup(
    val mediaIds: List<Long>,
    val bestMediaId: Long,
    val maxDistance: Int = 0
)

/** 清理建议原因。 */
enum class CleanupReason {
    BLURRY,
    DUPLICATE,
    OLD_SCREENSHOT,
    LARGE_VIDEO
}

/** 清理建议：score 语义随 reason 变化（模糊分数/差异距离/天数/MB），排序由 UI 决定。 */
data class CleanupSuggestion(
    val mediaId: Long,
    val reason: CleanupReason,
    val score: Float,
    val detail: String = ""
)

/** 事件聚类结果：时间段 + 代表坐标（无 GPS 时为 null）。 */
data class EventCluster(
    val id: Int,
    val startTimeMs: Long,
    val endTimeMs: Long,
    val mediaIds: List<Long>,
    val centerLatitude: Double? = null,
    val centerLongitude: Double? = null,
    val isTripCandidate: Boolean = false
)

/**
 * 一次自动整理的完整结果，也是缓存文件的内容。
 *
 * version 用于缓存失效：算法口径变化时递增 [CACHE_VERSION]，旧缓存直接丢弃重扫。
 */
data class OrganizeResult(
    val version: Int = CACHE_VERSION,
    val scannedAt: Long,
    val totalScanned: Int,
    val scanMode: String = OrganizerScanMode.DEEP.name,
    val smartAlbums: List<SmartAlbum> = emptyList(),
    val duplicateGroups: List<DuplicateGroup> = emptyList(),
    val cleanup: List<CleanupSuggestion> = emptyList(),
    val events: List<EventCluster> = emptyList()
) {

    fun toJson(): JSONObject {
        return JSONObject().apply {
            put("version", version)
            put("scannedAt", scannedAt)
            put("totalScanned", totalScanned)
            put("scanMode", scanMode)
            put("smartAlbums", JSONArray().apply {
                for (album in smartAlbums) put(album.toJson())
            })
            put("duplicateGroups", JSONArray().apply {
                for (group in duplicateGroups) put(group.toJson())
            })
            put("cleanup", JSONArray().apply {
                for (suggestion in cleanup) put(suggestion.toJson())
            })
            put("events", JSONArray().apply {
                for (event in events) put(event.toJson())
            })
        }
    }

    fun toJsonString(): String = toJson().toString()

    companion object {
        const val CACHE_VERSION = 6

        /** 单次缓存中每个列表的最大元素数，防止损坏/恶意 JSON 撑爆内存。 */
        const val MAX_LIST_SIZE = 10_000

        /**
         * 从 JSON 恢复缓存。格式不兼容、版本不符或整体结构损坏时返回 null，
         * 由调用方重新扫描；单个元素损坏只跳过该元素，不影响其余缓存。
         */
        fun fromJson(json: JSONObject?): OrganizeResult? {
            if (json == null) return null
            val version = json.optInt("version", -1)
            if (version != CACHE_VERSION) return null
            return try {
                OrganizeResult(
                    version = version,
                    scannedAt = json.optLong("scannedAt", 0L),
                    totalScanned = json.optInt("totalScanned", 0).coerceAtLeast(0),
                    scanMode = json.optString("scanMode", OrganizerScanMode.DEEP.name),
                    smartAlbums = json.optJSONArray("smartAlbums").toSmartAlbums(),
                    duplicateGroups = json.optJSONArray("duplicateGroups").toDuplicateGroups(),
                    cleanup = json.optJSONArray("cleanup").toCleanupSuggestions(),
                    events = json.optJSONArray("events").toEvents()
                )
            } catch (e: Exception) {
                null
            }
        }

        private fun JSONArray?.toSmartAlbums(): List<SmartAlbum> {
            val source = this ?: return emptyList()
            val result = ArrayList<SmartAlbum>()
            val count = minOf(source.length(), MAX_LIST_SIZE)
            for (i in 0 until count) {
                val obj = source.optJSONObject(i) ?: continue
                val album = obj.toSmartAlbum() ?: continue
                result.add(album)
            }
            return result
        }

        private fun JSONArray?.toDuplicateGroups(): List<DuplicateGroup> {
            val source = this ?: return emptyList()
            val result = ArrayList<DuplicateGroup>()
            val count = minOf(source.length(), MAX_LIST_SIZE)
            for (i in 0 until count) {
                val obj = source.optJSONObject(i) ?: continue
                val ids = obj.optJSONArray("mediaIds").toIdList()
                if (ids.size < 2) continue
                val best = obj.optLong("bestMediaId", ids.first())
                result.add(
                    DuplicateGroup(
                        mediaIds = ids,
                        bestMediaId = if (best in ids) best else ids.first(),
                        maxDistance = obj.optInt("maxDistance", 0).coerceAtLeast(0)
                    )
                )
            }
            return result
        }

        private fun JSONArray?.toCleanupSuggestions(): List<CleanupSuggestion> {
            val source = this ?: return emptyList()
            val result = ArrayList<CleanupSuggestion>()
            val count = minOf(source.length(), MAX_LIST_SIZE)
            for (i in 0 until count) {
                val obj = source.optJSONObject(i) ?: continue
                val mediaId = obj.optLong("mediaId", -1L)
                if (mediaId <= 0L) continue
                val reason = runCatching {
                    CleanupReason.valueOf(obj.optString("reason", ""))
                }.getOrNull() ?: continue
                val score = obj.optDouble("score", 0.0)
                val safeScore = if (score.isFinite()) score.toFloat() else 0f
                result.add(
                    CleanupSuggestion(
                        mediaId = mediaId,
                        reason = reason,
                        score = safeScore,
                        detail = obj.optString("detail", "")
                    )
                )
            }
            return result
        }

        private fun JSONArray?.toEvents(): List<EventCluster> {
            val source = this ?: return emptyList()
            val result = ArrayList<EventCluster>()
            val count = minOf(source.length(), MAX_LIST_SIZE)
            for (i in 0 until count) {
                val obj = source.optJSONObject(i) ?: continue
                val ids = obj.optJSONArray("mediaIds").toIdList()
                if (ids.isEmpty()) continue
                val start = obj.optLong("startTimeMs", 0L)
                val end = obj.optLong("endTimeMs", start)
                val lat = obj.optDouble("centerLatitude", Double.NaN)
                val lon = obj.optDouble("centerLongitude", Double.NaN)
                result.add(
                    EventCluster(
                        id = obj.optInt("id", i),
                        startTimeMs = start,
                        endTimeMs = maxOf(start, end),
                        mediaIds = ids,
                        centerLatitude = if (lat.isFinite() && lat in -90.0..90.0) lat else null,
                        centerLongitude = if (lon.isFinite() && lon in -180.0..180.0) lon else null,
                        isTripCandidate = obj.optBoolean("isTripCandidate", false)
                    )
                )
            }
            return result
        }

        private fun JSONArray?.toIdList(): List<Long> {
            val source = this ?: return emptyList()
            val result = ArrayList<Long>(minOf(source.length(), MAX_LIST_SIZE))
            val count = minOf(source.length(), MAX_LIST_SIZE)
            for (i in 0 until count) {
                val id = source.optLong(i, -1L)
                if (id > 0L) result.add(id)
            }
            return result
        }

        private fun JSONObject.toSmartAlbum(): SmartAlbum? {
            val id = optString("id", "")
            val title = optString("title", "")
            if (id.isBlank() || title.isBlank()) return null
            val kind = runCatching {
                SmartAlbumKind.valueOf(optString("kind", ""))
            }.getOrNull() ?: return null
            val ids = optJSONArray("mediaIds").toIdList()
            if (ids.isEmpty()) return null
            val cover = optLong("coverMediaId", -1L)
            return SmartAlbum(
                id = id,
                title = title,
                kind = kind,
                mediaIds = ids,
                coverMediaId = if (cover in ids) cover else ids.first()
            )
        }
    }

    private fun SmartAlbum.toJson(): JSONObject {
        val json = JSONObject()
        json.put("id", id)
        json.put("title", title)
        json.put("kind", kind.name)
        json.put("mediaIds", mediaIds.toJsonLongArray())
        // 空媒体的 SmartAlbum 不应出现在正常结果中；这里容错而不是抛异常。
        val cover = coverMediaId ?: mediaIds.firstOrNull()
        if (cover != null) json.put("coverMediaId", cover)
        return json
    }

    private fun DuplicateGroup.toJson(): JSONObject = JSONObject().apply {
        put("mediaIds", mediaIds.toJsonLongArray())
        put("bestMediaId", bestMediaId)
        put("maxDistance", maxDistance)
    }

    private fun CleanupSuggestion.toJson(): JSONObject = JSONObject().apply {
        put("mediaId", mediaId)
        put("reason", reason.name)
        put("score", score.toDouble())
        put("detail", detail)
    }

    private fun EventCluster.toJson(): JSONObject = JSONObject().apply {
        put("id", id)
        put("startTimeMs", startTimeMs)
        put("endTimeMs", endTimeMs)
        put("mediaIds", mediaIds.toJsonLongArray())
        put("isTripCandidate", isTripCandidate)
        if (centerLatitude != null && centerLongitude != null) {
            put("centerLatitude", centerLatitude)
            put("centerLongitude", centerLongitude)
        }
    }

    private fun List<Long>.toJsonLongArray(): JSONArray {
        val array = JSONArray()
        for (id in this) array.put(id)
        return array
    }
}
