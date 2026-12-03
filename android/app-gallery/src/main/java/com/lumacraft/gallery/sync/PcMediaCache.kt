package com.lumacraft.gallery.sync

/**
 * 电脑相册/处理结果的本地缓存：列表 + 低清缩略图。
 *
 * 目的：
 * - 打开过相册后，断网或电脑处理期间仍能查看已缓存的预览；
 * - 处理期间不再向同一条 P2P 会话插入相册请求，避免打断结果回传；
 * - 缩略图很小，缓存在 cacheDir，系统空间不足时可被自动清理。
 */
object PcMediaCache {

    private const val MAX_ITEMS = 600
    private const val MAX_THUMB_BYTES = 2 * 1024 * 1024

    private fun root(context: android.content.Context): java.io.File =
        java.io.File(context.cacheDir, "pc_media").apply { mkdirs() }

    private fun listFile(context: android.content.Context, kind: String): java.io.File =
        java.io.File(root(context), "$kind.json")

    private fun thumbDir(context: android.content.Context): java.io.File =
        java.io.File(root(context), "thumbs").apply { mkdirs() }

    private fun thumbName(kind: String, id: String): String {
        val digest = java.security.MessageDigest.getInstance("SHA-256")
            .digest("$kind:$id".toByteArray(Charsets.UTF_8))
        return digest.joinToString("") { "%02x".format(it) } + ".jpg"
    }

    fun loadItems(context: android.content.Context, kind: String): List<RemoteMediaItem> {
        val file = listFile(context, kind)
        if (!file.isFile || file.length() <= 0L) return emptyList()
        return try {
            val array = org.json.JSONArray(file.readText(Charsets.UTF_8))
            val result = ArrayList<RemoteMediaItem>(array.length())
            for (i in 0 until minOf(array.length(), MAX_ITEMS)) {
                val item = array.optJSONObject(i) ?: continue
                val id = item.optString("id").trim()
                if (id.isEmpty() || id.length > 1024 || id.contains("..")) continue
                val name = item.optString("name").trim().take(180).ifBlank { id }
                val size = item.optLong("size", 0L)
                result.add(
                    RemoteMediaItem(
                        kind = kind,
                        id = id,
                        name = name,
                        size = size,
                        isVideo = item.optBoolean("isVideo", false),
                        modifiedMs = item.optLong("modifiedMs", 0L)
                    )
                )
            }
            result
        } catch (e: Exception) {
            emptyList()
        }
    }

    fun saveItems(context: android.content.Context, kind: String, items: List<RemoteMediaItem>) {
        try {
            val array = org.json.JSONArray()
            for (item in items.take(MAX_ITEMS)) {
                array.put(
                    org.json.JSONObject()
                        .put("id", item.id)
                        .put("name", item.name)
                        .put("size", item.size)
                        .put("isVideo", item.isVideo)
                        .put("modifiedMs", item.modifiedMs)
                )
            }
            listFile(context, kind).writeText(array.toString(), Charsets.UTF_8)
        } catch (e: Exception) {
            // 缓存失败不影响在线浏览。
        }
    }

    fun loadThumb(context: android.content.Context, kind: String, id: String): ByteArray? {
        return try {
            val file = java.io.File(thumbDir(context), thumbName(kind, id))
            if (!file.isFile || file.length() <= 0L || file.length() > MAX_THUMB_BYTES) {
                null
            } else {
                file.readBytes()
            }
        } catch (e: Exception) {
            null
        }
    }

    fun saveThumb(context: android.content.Context, kind: String, id: String, bytes: ByteArray) {
        if (bytes.isEmpty() || bytes.size > MAX_THUMB_BYTES) return
        try {
            java.io.File(thumbDir(context), thumbName(kind, id)).writeBytes(bytes)
            trimThumbs(context)
        } catch (e: Exception) {
            // 缓存失败不影响在线浏览。
        }
    }

    /** 缩略图缓存上限 256 个，按最后修改时间淘汰。 */
    private fun trimThumbs(context: android.content.Context) {
        val files = thumbDir(context).listFiles() ?: return
        if (files.size <= 256) return
        files.sortedBy { it.lastModified() }
            .take(files.size - 256)
            .forEach { it.delete() }
    }
}
