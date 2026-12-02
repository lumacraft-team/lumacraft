package com.lumacraft.gallery.data

import android.content.ContentResolver
import android.content.ContentUris
import android.content.Context
import android.database.Cursor
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.MediaStore
import android.util.Log
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/**
 * 相册专用 MediaStore 查询层。
 *
 * 为什么在 App 内实现：shared 的 MediaStoreRepository 没有搜索/相册过滤能力，
 * 且其图片+视频合并分页（各自 OFFSET 后归并截断）会漏掉部分媒体。
 * 这里对图片/视频分别查询、由 [TimelinePager] 用缓冲区归并，保证分页不丢项。
 *
 * 所有查询在 IO 线程执行；任何 Cursor/权限/OEM 异常都返回空列表并记录日志，
 * 不向 UI 抛异常。
 */
class GalleryMediaSource(private val context: Context) {

    private val resolver: ContentResolver = context.contentResolver

    enum class Type { ALL, IMAGES, VIDEOS, FAVORITES }

    data class Filter(val type: Type = Type.ALL, val query: String = "")

    // ---------------------------------------------------------------------
    // 分页查询
    // ---------------------------------------------------------------------

    suspend fun queryImages(
        offset: Int,
        limit: Int,
        filter: Filter,
        bucketId: Long? = null
    ): List<MediaItem> = withContext(Dispatchers.IO) {
        if (filter.type == Type.VIDEOS) return@withContext emptyList()
        queryPage(
            collection = MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            isVideo = false,
            offset = offset,
            limit = limit,
            filter = filter,
            bucketId = bucketId
        )
    }

    suspend fun queryVideos(
        offset: Int,
        limit: Int,
        filter: Filter,
        bucketId: Long? = null
    ): List<MediaItem> = withContext(Dispatchers.IO) {
        if (filter.type == Type.IMAGES) return@withContext emptyList()
        queryPage(
            collection = MediaStore.Video.Media.EXTERNAL_CONTENT_URI,
            isVideo = true,
            offset = offset,
            limit = limit,
            filter = filter,
            bucketId = bucketId
        )
    }

    /**
     * 按 id 批量查询（智能相册/整理结果只保存 id，不保存 Uri）。
     * 图片与视频分别查询后合并；重复 id、无效 id 自动跳过。
     */
    suspend fun queryByIds(ids: Collection<Long>): Map<Long, MediaItem> = withContext(Dispatchers.IO) {
        val unique = ids.asSequence().filter { it > 0L }.distinct().toList()
        if (unique.isEmpty()) return@withContext emptyMap()
        val result = HashMap<Long, MediaItem>(unique.size)
        for (chunk in unique.chunked(MAX_ID_CHUNK)) {
            queryByIdChunk(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, false, chunk, result)
            queryByIdChunk(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, chunk, result)
        }
        result
    }

    // ---------------------------------------------------------------------
    // 内部实现
    // ---------------------------------------------------------------------

    private fun queryPage(
        collection: Uri,
        isVideo: Boolean,
        offset: Int,
        limit: Int,
        filter: Filter,
        bucketId: Long?
    ): List<MediaItem> {
        if (limit <= 0) return emptyList()
        val safeLimit = limit.coerceIn(1, MAX_PAGE_SIZE)
        val safeOffset = offset.coerceAtLeast(0)
        val selectionParts = ArrayList<String>(3)
        val selectionArgs = ArrayList<String>(2)

        if (filter.type == Type.FAVORITES) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                selectionParts.add("${MediaStore.MediaColumns.IS_FAVORITE} = 1")
            } else {
                // Android 11 之前没有系统收藏列，返回空结果由 UI 提示。
                selectionParts.add("0 = 1")
            }
        }
        if (bucketId != null && bucketId != 0L) {
            selectionParts.add("${MediaStore.Images.ImageColumns.BUCKET_ID} = ?")
            selectionArgs.add(bucketId.toString())
        }
        val keyword = filter.query.trim().take(MAX_QUERY_CHARS)
        if (keyword.isNotEmpty()) {
            val pattern = "%${escapeLike(keyword)}%"
            selectionParts.add(
                "(${MediaStore.MediaColumns.DISPLAY_NAME} LIKE ? ESCAPE '\\' " +
                    "OR ${MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME} LIKE ? ESCAPE '\\')"
            )
            selectionArgs.add(pattern)
            selectionArgs.add(pattern)
        }

        val selection = if (selectionParts.isEmpty()) null else selectionParts.joinToString(" AND ")
        val sortOrder = "$COLUMN_DATE_TAKEN DESC, ${MediaStore.MediaColumns._ID} DESC"
        // Android 14+ 的 MediaProvider 会拒绝 sortOrder 中的 LIMIT/OFFSET（Invalid token LIMIT），
        // 统一用 Bundle 查询参数分页；minSdk 26 起该接口可用。
        val queryArgs = Bundle().apply {
            if (selection != null) {
                putString(ContentResolver.QUERY_ARG_SQL_SELECTION, selection)
                if (selectionArgs.isNotEmpty()) {
                    putStringArray(
                        ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS,
                        selectionArgs.toTypedArray()
                    )
                }
            }
            putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, sortOrder)
            putInt(ContentResolver.QUERY_ARG_LIMIT, safeLimit)
            putInt(ContentResolver.QUERY_ARG_OFFSET, safeOffset)
        }

        return try {
            resolver.query(
                collection,
                buildProjection(isVideo),
                queryArgs,
                null
            )?.use { cursor ->
                val result = ArrayList<MediaItem>(minOf(safeLimit, cursor.count))
                var rows = 0
                while (rows < safeLimit && cursor.moveToNext()) {
                    rows++
                    val id = cursorLong(cursor, MediaStore.MediaColumns._ID)
                    if (id <= 0L) continue
                    result.add(readItem(cursor, collection, isVideo, id))
                }
                result
            } ?: emptyList()
        } catch (e: Exception) {
            Log.w(TAG, "查询媒体失败：collection=$collection", e)
            emptyList()
        }
    }

    private fun queryByIdChunk(
        collection: Uri,
        isVideo: Boolean,
        ids: List<Long>,
        into: MutableMap<Long, MediaItem>
    ) {
        if (ids.isEmpty()) return
        val placeholders = ids.joinToString(",") { "?" }
        val selection = "${MediaStore.MediaColumns._ID} IN ($placeholders)"
        val args = ids.map { it.toString() }.toTypedArray()
        try {
            resolver.query(collection, buildProjection(isVideo), selection, args, null)?.use { cursor ->
                val idIndex = cursor.getColumnIndex(MediaStore.MediaColumns._ID)
                if (idIndex < 0) return
                while (cursor.moveToNext()) {
                    if (cursor.isNull(idIndex)) continue
                    val id = try {
                        cursor.getLong(idIndex)
                    } catch (e: Exception) {
                        -1L
                    }
                    if (id <= 0L) continue
                    if (into.containsKey(id)) continue
                    into[id] = readItem(cursor, collection, isVideo, id)
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "按 id 查询媒体失败：collection=$collection", e)
        }
    }

    private fun buildProjection(isVideo: Boolean): Array<String> {
        val columns = ArrayList<String>(12)
        columns.add(MediaStore.MediaColumns._ID)
        columns.add(MediaStore.MediaColumns.DISPLAY_NAME)
        columns.add(MediaStore.MediaColumns.MIME_TYPE)
        columns.add(MediaStore.MediaColumns.DATE_ADDED)
        columns.add(COLUMN_DATE_TAKEN)
        columns.add(MediaStore.MediaColumns.WIDTH)
        columns.add(MediaStore.MediaColumns.HEIGHT)
        columns.add(MediaStore.MediaColumns.SIZE)
        columns.add(MediaStore.Images.ImageColumns.BUCKET_ID)
        columns.add(MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            columns.add(MediaStore.MediaColumns.RELATIVE_PATH)
        } else {
            @Suppress("DEPRECATION")
            columns.add(MediaStore.MediaColumns.DATA)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            columns.add(MediaStore.MediaColumns.IS_FAVORITE)
        }
        if (!isVideo) {
            columns.add(MediaStore.Images.ImageColumns.ORIENTATION)
        }
        return columns.toTypedArray()
    }

    private fun readItem(cursor: Cursor, collection: Uri, isVideo: Boolean, id: Long): MediaItem {
        val dateAddedSeconds = cursorLong(cursor, MediaStore.MediaColumns.DATE_ADDED)
        val dateTaken = cursorLong(cursor, COLUMN_DATE_TAKEN)
        val relativePath = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            cursorString(cursor, MediaStore.MediaColumns.RELATIVE_PATH)
        } else {
            @Suppress("DEPRECATION")
            cursorString(cursor, MediaStore.MediaColumns.DATA)
        }
        val favorite = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            cursorLong(cursor, MediaStore.MediaColumns.IS_FAVORITE) == 1L
        } else {
            false
        }
        return MediaItem(
            id = id,
            uri = ContentUris.withAppendedId(collection, id).toString(),
            displayName = cursorString(cursor, MediaStore.MediaColumns.DISPLAY_NAME),
            mimeType = cursorString(cursor, MediaStore.MediaColumns.MIME_TYPE),
            dateTakenMs = if (dateTaken > 0L) dateTaken else 0L,
            dateAddedMs = if (dateAddedSeconds > 0L) dateAddedSeconds * 1000L else 0L,
            width = cursorInt(cursor, MediaStore.MediaColumns.WIDTH),
            height = cursorInt(cursor, MediaStore.MediaColumns.HEIGHT),
            sizeBytes = cursorLong(cursor, MediaStore.MediaColumns.SIZE),
            bucketId = cursorLong(cursor, MediaStore.Images.ImageColumns.BUCKET_ID),
            bucketName = cursorString(cursor, MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME),
            relativePath = relativePath,
            isVideo = isVideo,
            isFavorite = favorite,
            orientation = if (isVideo) 0 else cursorInt(cursor, MediaStore.Images.ImageColumns.ORIENTATION)
        )
    }

    /** LIKE 通配符转义，避免用户输入 %/_ 时返回全库。 */
    private fun escapeLike(raw: String): String {
        val builder = StringBuilder(raw.length + 8)
        for (ch in raw) {
            when (ch) {
                '\\' -> builder.append("\\\\")
                '%' -> builder.append("\\%")
                '_' -> builder.append("\\_")
                else -> builder.append(ch)
            }
        }
        return builder.toString()
    }

    private fun cursorLong(cursor: Cursor, column: String): Long {
        val index = cursor.getColumnIndex(column)
        if (index < 0 || cursor.isNull(index)) return 0L
        return try {
            cursor.getLong(index)
        } catch (e: Exception) {
            0L
        }
    }

    private fun cursorInt(cursor: Cursor, column: String): Int {
        val index = cursor.getColumnIndex(column)
        if (index < 0 || cursor.isNull(index)) return 0
        return try {
            cursor.getInt(index)
        } catch (e: Exception) {
            0
        }
    }

    private fun cursorString(cursor: Cursor, column: String): String? {
        val index = cursor.getColumnIndex(column)
        if (index < 0 || cursor.isNull(index)) return null
        return try {
            cursor.getString(index)
        } catch (e: Exception) {
            null
        }
    }

    companion object {
        private const val TAG = "GalleryMediaSource"
        private const val MAX_PAGE_SIZE = 1000
        private const val MAX_ID_CHUNK = 400
        private const val MAX_QUERY_CHARS = 64

        /** Images/Video 表通用的拍摄时间列名（"datetaken"），API 26 起存在。 */
        private const val COLUMN_DATE_TAKEN = MediaStore.Images.ImageColumns.DATE_TAKEN
    }
}
