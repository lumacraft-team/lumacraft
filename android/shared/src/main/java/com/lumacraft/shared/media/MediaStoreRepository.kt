package com.lumacraft.shared.media

import android.content.ContentResolver
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.IntentSender
import android.database.Cursor
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.provider.MediaStore
import android.util.Log
import android.util.Size
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File
import java.io.IOException
import java.util.Locale

/** 系统相册（bucket）摘要。 */
data class AlbumBucket(
    val id: Long,
    val name: String,
    val count: Int,
    val coverUri: String?
)

/** 图片扫描水位：最大 DATE_ADDED / DATE_MODIFIED（毫秒）与最大 _ID，用于增量扫描。 */
data class ImageWatermark(
    val addedAfterMs: Long = 0L,
    val modifiedAfterMs: Long = 0L,
    val maxMediaId: Long = 0L
) {
    val hasValue: Boolean
        get() = addedAfterMs > 0L || modifiedAfterMs > 0L || maxMediaId > 0L
}

/** 删除请求结果：Android 11+ 需要用户确认，返回 IntentSender 由 Activity 发起。 */
sealed class MediaDeleteResult {
    data class PendingUserConsent(val intentSender: IntentSender) : MediaDeleteResult()
    data class Deleted(val count: Int) : MediaDeleteResult()
    data class Failure(val message: String, val cause: Throwable? = null) : MediaDeleteResult()
}

/**
 * MediaStore 封装。
 *
 * 设计要点：
 * - 所有查询/写入在 Dispatchers.IO 执行，UI 线程不碰 Cursor；
 * - 单页最多 [MAX_PAGE_SIZE] 条，配合 LIMIT/OFFSET 分页，避免一次性加载整个相册；
 * - 字段按 API 版本动态投影（RELATIVE_PATH/IS_FAVORITE 仅新系统存在），
 *   读取结果逐字段容错，个别 OEM 缺列时返回默认值而不是崩溃；
 * - 图片保存采用 IS_PENDING（API 29+），失败回滚插入的占位行；
 * - 删除/收藏在 Android 11+ 通过系统请求弹窗完成，不直接改其他应用的媒体。
 */
class MediaStoreRepository(private val context: Context) {

    private val resolver = context.contentResolver

    // ---------------------------------------------------------------------
    // 查询
    // ---------------------------------------------------------------------

    suspend fun queryImagesPage(offset: Int = 0, limit: Int = DEFAULT_PAGE_SIZE): List<MediaItem> =
        withContext(Dispatchers.IO) {
            queryPageInternal(
                collection = MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                isVideo = false,
                offset = offset,
                limit = limit,
                selection = null,
                selectionArgs = null
            )
        }

    suspend fun queryVideosPage(offset: Int = 0, limit: Int = DEFAULT_PAGE_SIZE): List<MediaItem> =
        withContext(Dispatchers.IO) {
            queryPageInternal(
                collection = MediaStore.Video.Media.EXTERNAL_CONTENT_URI,
                isVideo = true,
                offset = offset,
                limit = limit,
                selection = null,
                selectionArgs = null
            )
        }

    /**
     * 增量扫描：只查询水位之后新增或修改的图片。
     *
     * 条件为 `DATE_ADDED > 水位 OR DATE_MODIFIED > 水位 OR _ID > 水位ID`：
     * - DATE_ADDED 覆盖正常新增；
     * - DATE_MODIFIED 覆盖照片被重新编辑/转码/元数据变化；
     * - _ID 覆盖同一秒内入库、或媒体库重新扫描后时间列被重置的图片；
     * - 按 DATE_ADDED / _ID 升序返回，调用方用解析出的最大时间/ID推进水位。
     */
    suspend fun queryImagesSince(
        addedAfterMs: Long,
        modifiedAfterMs: Long,
        afterMediaId: Long,
        offset: Int = 0,
        limit: Int = DEFAULT_PAGE_SIZE
    ): List<MediaItem> = withContext(Dispatchers.IO) {
        val afterAddedSeconds = if (addedAfterMs > 0L) addedAfterMs / 1000L else 0L
        val afterModifiedSeconds = if (modifiedAfterMs > 0L) modifiedAfterMs / 1000L else 0L
        val selection = "(${MediaStore.MediaColumns.DATE_ADDED} > ? OR " +
            "${MediaStore.MediaColumns.DATE_MODIFIED} > ? OR " +
            "${MediaStore.MediaColumns._ID} > ?)"
        val args = arrayOf(
            afterAddedSeconds.toString(),
            afterModifiedSeconds.toString(),
            afterMediaId.coerceAtLeast(0L).toString()
        )
        queryPageInternal(
            collection = MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            isVideo = false,
            offset = offset,
            limit = limit,
            selection = selection,
            selectionArgs = args,
            sortOrder = "${MediaStore.MediaColumns.DATE_ADDED} ASC, " +
                "${MediaStore.MediaColumns._ID} ASC"
        )
    }

    /**
     * 按 id 批量校验图片是否仍然存在（用于增量扫描移除已删除的媒体成员）。
     * 分块查询，失败的分块按“无法确认”跳过，不会把异常当成删除。
     */
    suspend fun queryExistingImageIds(ids: Collection<Long>): Set<Long> =
        withContext(Dispatchers.IO) {
            val unique = ids.asSequence().filter { it > 0L }.distinct().toList()
            if (unique.isEmpty()) return@withContext emptySet()
            val existing = HashSet<Long>(unique.size)
            for (chunk in unique.chunked(ID_QUERY_CHUNK)) {
                val placeholders = chunk.joinToString(",") { "?" }
                val selection = "${MediaStore.MediaColumns._ID} IN ($placeholders)"
                val args = chunk.map { it.toString() }.toTypedArray()
                try {
                    resolver.query(
                        MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                        arrayOf(MediaStore.MediaColumns._ID),
                        selection,
                        args,
                        null
                    )?.use { cursor ->
                        val idIndex = cursor.getColumnIndex(MediaStore.MediaColumns._ID)
                        if (idIndex < 0) return@use
                        while (cursor.moveToNext()) {
                            val id = try {
                                if (cursor.isNull(idIndex)) -1L else cursor.getLong(idIndex)
                            } catch (e: Exception) {
                                -1L
                            }
                            if (id > 0L) existing.add(id)
                        }
                    }
                } catch (e: Exception) {
                    Log.w(TAG, "校验图片 id 失败（按未确认处理）", e)
                }
            }
            existing
        }

    /**
     * 查询当前图片库水位（最大 DATE_ADDED / DATE_MODIFIED 与最大 _ID）。
     * 完整扫描前后调用，保证即使扫描数量被上限截断，增量水位仍然正确。
     */
    suspend fun queryImageWatermark(): ImageWatermark = withContext(Dispatchers.IO) {
        val maxAddedSeconds = queryLatestLong(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            MediaStore.MediaColumns.DATE_ADDED
        )
        val maxModifiedSeconds = queryLatestLong(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            MediaStore.MediaColumns.DATE_MODIFIED
        )
        val maxId = queryLatestLong(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
            MediaStore.MediaColumns._ID
        )
        ImageWatermark(
            addedAfterMs = secondsToMillis(maxAddedSeconds),
            modifiedAfterMs = secondsToMillis(maxModifiedSeconds),
            maxMediaId = maxId.coerceAtLeast(0L)
        )
    }

    /** 按某列倒序取第一条的 long 值；失败返回 0。 */
    private fun queryLatestLong(collection: Uri, column: String): Long {
        val queryArgs = Bundle().apply {
            putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, "$column DESC")
            putInt(ContentResolver.QUERY_ARG_LIMIT, 1)
        }
        return try {
            resolver.query(collection, arrayOf(column), queryArgs, null)?.use { cursor ->
                if (cursor.moveToFirst() && !cursor.isNull(0)) cursor.getLong(0) else 0L
            } ?: 0L
        } catch (e: Exception) {
            Log.w(TAG, "查询媒体水位失败：$column", e)
            0L
        }
    }

    /** 图片 + 视频合并后的时间线分页（各自取一页后按时间归并）。 */
    suspend fun queryTimelinePage(offset: Int = 0, limit: Int = DEFAULT_PAGE_SIZE): List<MediaItem> =
        withContext(Dispatchers.IO) {
            val safeLimit = limit.coerceIn(1, MAX_PAGE_SIZE)
            val safeOffset = offset.coerceAtLeast(0)
            val images = queryPageInternal(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI, false, safeOffset, safeLimit, null, null
            )
            val videos = queryPageInternal(
                MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, safeOffset, safeLimit, null, null
            )
            mergePages(images, videos, safeLimit)
        }

    /** 按系统相册（bucket）查询图片 + 视频。 */
    suspend fun queryByBucket(
        bucketId: Long,
        offset: Int = 0,
        limit: Int = DEFAULT_PAGE_SIZE
    ): List<MediaItem> = withContext(Dispatchers.IO) {
        val safeLimit = limit.coerceIn(1, MAX_PAGE_SIZE)
        val safeOffset = offset.coerceAtLeast(0)
        val selection = "${MediaStore.Images.ImageColumns.BUCKET_ID} = ?"
        val args = arrayOf(bucketId.toString())
        val images = queryPageInternal(
            MediaStore.Images.Media.EXTERNAL_CONTENT_URI, false, safeOffset, safeLimit, selection, args
        )
        val videos = queryPageInternal(
            MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, safeOffset, safeLimit, selection, args
        )
        mergePages(images, videos, safeLimit)
    }

    /** 收藏媒体（Android 11+ 才有 IS_FAVORITE 列，低版本返回空列表）。 */
    suspend fun queryFavoritesPage(offset: Int = 0, limit: Int = DEFAULT_PAGE_SIZE): List<MediaItem> =
        withContext(Dispatchers.IO) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return@withContext emptyList()
            val safeLimit = limit.coerceIn(1, MAX_PAGE_SIZE)
            val safeOffset = offset.coerceAtLeast(0)
            val selection = "${MediaStore.MediaColumns.IS_FAVORITE} = 1"
            val images = queryPageInternal(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI, false, safeOffset, safeLimit, selection, null
            )
            val videos = queryPageInternal(
                MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, safeOffset, safeLimit, selection, null
            )
            mergePages(images, videos, safeLimit)
        }

    /**
     * 汇总系统相册。MediaStore 不提供可靠的 GROUP BY，这里扫描 bucket 列并按 bucket 聚合；
     * 超过 [maxRowsPerMediaType] 行会截断（超大媒体库的计数为近似值）。
     *
     * TODO：部分 OEM 的 MediaProvider 可能拒绝无排序的批量查询，异常时返回已聚合部分。
     */
    suspend fun listBuckets(
        includeVideos: Boolean = true,
        maxRowsPerMediaType: Int = 50_000
    ): List<AlbumBucket> = withContext(Dispatchers.IO) {
        val rowLimit = maxRowsPerMediaType.coerceIn(1, 200_000)
        val aggregate = LinkedHashMap<Long, BucketAccumulator>()
        scanBuckets(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, rowLimit, aggregate)
        if (includeVideos) {
            scanBuckets(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, rowLimit, aggregate)
        }
        aggregate.values
            .sortedWith(compareByDescending<BucketAccumulator> { it.count }.thenBy { it.name })
            .map { accumulator ->
                AlbumBucket(
                    id = accumulator.bucketId,
                    name = accumulator.name,
                    count = accumulator.count,
                    coverUri = if (accumulator.coverId > 0L) {
                        ContentUris.withAppendedId(accumulator.collection, accumulator.coverId).toString()
                    } else {
                        null
                    }
                )
            }
    }

    /**
     * 回收站查询（Android 11+）。
     *
     * TODO：`QUERY_ARG_MATCH_TRASHED` 在部分 OEM 上行为不一致；异常时返回空列表，
     * 相册侧应把"回收站"入口在没有数据时显示为空状态而不是报错。
     */
    suspend fun queryTrashPage(offset: Int = 0, limit: Int = DEFAULT_PAGE_SIZE): List<MediaItem> =
        withContext(Dispatchers.IO) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return@withContext emptyList()
            val safeLimit = limit.coerceIn(1, MAX_PAGE_SIZE)
            val safeOffset = offset.coerceAtLeast(0)
            val projection = arrayOf(
                MediaStore.MediaColumns._ID,
                MediaStore.MediaColumns.DISPLAY_NAME,
                MediaStore.MediaColumns.MIME_TYPE,
                MediaStore.MediaColumns.DATE_ADDED,
                MediaStore.MediaColumns.DATE_MODIFIED,
                MediaStore.MediaColumns.WIDTH,
                MediaStore.MediaColumns.HEIGHT,
                MediaStore.MediaColumns.SIZE,
                MediaStore.MediaColumns.RELATIVE_PATH,
                MediaStore.Files.FileColumns.MEDIA_TYPE
            )
            val queryArgs = Bundle().apply {
                putInt(MediaStore.QUERY_ARG_MATCH_TRASHED, MediaStore.MATCH_ONLY)
                putString(
                    android.content.ContentResolver.QUERY_ARG_SQL_SORT_ORDER,
                    "${MediaStore.MediaColumns.DATE_MODIFIED} DESC"
                )
                putInt(android.content.ContentResolver.QUERY_ARG_LIMIT, safeLimit)
                putInt(android.content.ContentResolver.QUERY_ARG_OFFSET, safeOffset)
            }
            try {
                val collection = MediaStore.Files.getContentUri(MediaStore.VOLUME_EXTERNAL)
                resolver.query(collection, projection, queryArgs, null)?.use { cursor ->
                    val result = ArrayList<MediaItem>(minOf(safeLimit, cursor.count))
                    while (cursor.moveToNext()) {
                        val id = cursorLong(cursor, MediaStore.MediaColumns._ID)
                        if (id <= 0L) continue
                        val mediaType = cursorInt(cursor, MediaStore.Files.FileColumns.MEDIA_TYPE)
                        // Files 表的 Uri 不能直接用于恢复/删除，尽量转换为对应图片/视频 Uri。
                        val fileUri = ContentUris.withAppendedId(collection, id)
                        val mediaUri = try {
                            MediaStore.getMediaUri(context, fileUri) ?: fileUri
                        } catch (e: Exception) {
                            fileUri
                        }
                        result.add(
                            MediaItem(
                                id = id,
                                uri = mediaUri.toString(),
                                displayName = cursorString(cursor, MediaStore.MediaColumns.DISPLAY_NAME),
                                mimeType = cursorString(cursor, MediaStore.MediaColumns.MIME_TYPE),
                                dateAddedMs = secondsToMillis(
                                    cursorLong(cursor, MediaStore.MediaColumns.DATE_ADDED)
                                ),
                                width = cursorInt(cursor, MediaStore.MediaColumns.WIDTH),
                                height = cursorInt(cursor, MediaStore.MediaColumns.HEIGHT),
                                sizeBytes = cursorLong(cursor, MediaStore.MediaColumns.SIZE),
                                relativePath = cursorString(cursor, MediaStore.MediaColumns.RELATIVE_PATH),
                                isVideo = mediaType == MediaStore.Files.FileColumns.MEDIA_TYPE_VIDEO
                            )
                        )
                    }
                    result
                } ?: emptyList()
            } catch (e: Exception) {
                Log.w(TAG, "回收站查询失败（可能不被该设备支持）", e)
                emptyList()
            }
        }

    // ---------------------------------------------------------------------
    // 缩略图 / 采样解码
    // ---------------------------------------------------------------------

    /**
     * 加载缩略图。API 29+ 使用 ContentResolver.loadThumbnail（系统缩略图缓存），
     * API 26-28 回退到旧的 Thumbnails.getThumbnail。失败/内存不足返回 null，不崩溃。
     */
    suspend fun loadThumbnail(
        uri: Uri,
        width: Int = 256,
        height: Int = 256
    ): Bitmap? = withContext(Dispatchers.IO) {
        val targetWidth = width.coerceIn(1, 2048)
        val targetHeight = height.coerceIn(1, 2048)
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                resolver.loadThumbnail(uri, Size(targetWidth, targetHeight), null)
            } else {
                val id = ContentUris.parseId(uri)
                val isVideo = (try {
                    resolver.getType(uri)?.startsWith("video/") == true
                } catch (e: Exception) {
                    false
                }) || uri.toString().startsWith(MediaStore.Video.Media.EXTERNAL_CONTENT_URI.toString())
                if (isVideo) {
                    @Suppress("DEPRECATION")
                    MediaStore.Video.Thumbnails.getThumbnail(
                        resolver,
                        id,
                        MediaStore.Video.Thumbnails.MINI_KIND,
                        null
                    )
                } else {
                    @Suppress("DEPRECATION")
                    MediaStore.Images.Thumbnails.getThumbnail(
                        resolver,
                        id,
                        MediaStore.Images.Thumbnails.MINI_KIND,
                        null
                    )
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "加载缩略图失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "加载缩略图内存不足", oom)
            null
        }
    }

    /**
     * 按最长边采样解码原图，避免直接解码 48MP 照片导致 OOM。
     * 返回的 Bitmap 由调用方负责 recycle。
     */
    suspend fun loadSampledBitmap(
        uri: Uri,
        maxDimension: Int = 2048
    ): Bitmap? = withContext(Dispatchers.IO) {
        val limit = maxDimension.coerceIn(64, 8192)
        try {
            val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
            // Android 14+ 对部分 MediaStore URI 的 openInputStream 返回不可 seek 的管道，
            // BitmapFactory 会直接失败；优先用可 seek 的文件描述符解码，失败再退回流。
            decodeFileDescriptor(uri, bounds)
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) {
                resolver.openInputStream(uri)?.use { stream ->
                    BitmapFactory.decodeStream(stream, null, bounds)
                }
            }
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return@withContext null

            var sampleSize = 1
            while (bounds.outWidth / sampleSize > limit || bounds.outHeight / sampleSize > limit) {
                sampleSize *= 2
                if (sampleSize > 1024) break
            }
            val options = BitmapFactory.Options().apply {
                inSampleSize = sampleSize
                inPreferredConfig = Bitmap.Config.ARGB_8888
            }
            decodeFileDescriptor(uri, options) ?: resolver.openInputStream(uri)?.use { stream ->
                BitmapFactory.decodeStream(stream, null, options)
            }
        } catch (e: Exception) {
            Log.w(TAG, "采样解码失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "采样解码内存不足", oom)
            null
        }
    }

    /** 通过文件描述符解码；对不可 seek 的 content 流更可靠，失败返回 null。 */
    private fun decodeFileDescriptor(
        uri: Uri,
        options: BitmapFactory.Options
    ): Bitmap? {
        return try {
            resolver.openFileDescriptor(uri, "r")?.use { descriptor ->
                BitmapFactory.decodeFileDescriptor(descriptor.fileDescriptor, null, options)
            }
        } catch (e: Exception) {
            Log.w(TAG, "文件描述符解码失败：$uri", e)
            null
        }
    }

    // ---------------------------------------------------------------------
    // 保存
    // ---------------------------------------------------------------------

    /**
     * 保存图片副本到 MediaStore（默认 Pictures/LumaCraft）。
     *
     * - API 29+：IS_PENDING=1 插入 → 写入 → 清除 pending，失败时删除占位行；
     * - API 26-28：写入 DATA 路径（需要 WRITE_EXTERNAL_STORAGE，由 App 声明）。
     *
     * @return 新图片的 content Uri；失败返回 null（已记录日志）。
     */
    suspend fun saveBitmap(
        bitmap: Bitmap,
        displayName: String,
        relativePath: String = DEFAULT_SAVE_RELATIVE_PATH,
        mimeType: String = "image/jpeg",
        quality: Int = 95
    ): Uri? = withContext(Dispatchers.IO) {
        try {
            saveBitmapInternal(bitmap, displayName, relativePath, mimeType, quality)
        } catch (e: Exception) {
            Log.w(TAG, "保存图片失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "保存图片内存不足", oom)
            null
        }
    }

    // ---------------------------------------------------------------------
    // 收藏 / 删除 / 回收站
    // ---------------------------------------------------------------------

    /** Android 11+ 直接更新收藏标志；其他应用的媒体可能抛 SecurityException，返回 false。 */
    suspend fun setFavorite(items: List<MediaItem>, favorite: Boolean): Boolean =
        withContext(Dispatchers.IO) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R || items.isEmpty()) {
                return@withContext false
            }
            try {
                val values = ContentValues().apply {
                    put(MediaStore.MediaColumns.IS_FAVORITE, if (favorite) 1 else 0)
                }
                var updated = 0
                for (item in items) {
                    val uri = Uri.parse(item.uri)
                    updated += resolver.update(uri, values, null, null)
                }
                updated > 0
            } catch (e: Exception) {
                Log.w(TAG, "更新收藏失败（可改用系统授权请求）", e)
                false
            }
        }

    /**
     * 构造系统收藏授权请求（Android 11+）。返回 IntentSender 后由 Activity 用
     * ActivityResultContracts.StartIntentSenderForResult 发起；返回 null 表示系统不支持或参数无效。
     */
    fun createFavoriteRequest(items: List<MediaItem>, favorite: Boolean): IntentSender? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R || items.isEmpty()) return null
        val uris = items.mapNotNull { safeUri(it.uri) }.filter { it.scheme == "content" }
        if (uris.isEmpty()) return null
        return try {
            MediaStore.createFavoriteRequest(resolver, uris, favorite).intentSender
        } catch (e: Exception) {
            Log.w(TAG, "创建收藏请求失败", e)
            null
        }
    }

    /**
     * 请求删除媒体。
     * - Android 11+：返回 IntentSender，等待用户在系统弹窗确认；
     * - Android 10 及以下：直接删除（需要 WRITE_EXTERNAL_STORAGE），失败返回 Failure。
     *
     * TODO：Android 10 的 RecoverableSecurityException 授权流程未实现，失败时提示用户授予存储权限。
     */
    suspend fun requestDelete(items: List<MediaItem>): MediaDeleteResult = withContext(Dispatchers.IO) {
        val uris = items.mapNotNull { safeUri(it.uri) }.filter { it.scheme == "content" }
        if (uris.isEmpty()) return@withContext MediaDeleteResult.Failure("没有有效的媒体 URI")
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val pending = MediaStore.createDeleteRequest(resolver, uris)
                MediaDeleteResult.PendingUserConsent(pending.intentSender)
            } else {
                var deleted = 0
                var denied = 0
                for (uri in uris) {
                    try {
                        deleted += resolver.delete(uri, null, null)
                    } catch (e: SecurityException) {
                        denied++
                        Log.w(TAG, "删除被系统拒绝：$uri", e)
                    }
                }
                if (deleted == 0 && denied > 0) {
                    MediaDeleteResult.Failure("系统拒绝删除，请授予存储写入权限")
                } else {
                    MediaDeleteResult.Deleted(deleted)
                }
            }
        } catch (e: Exception) {
            MediaDeleteResult.Failure("创建删除请求失败：${e.message}", e)
        }
    }

    /**
     * 移入/移出回收站（Android 11+）。trash=true 移入回收站，false 恢复。
     * 低版本没有系统回收站，返回 Failure 由 UI 隐藏入口。
     */
    suspend fun requestTrash(items: List<MediaItem>, trash: Boolean = true): MediaDeleteResult =
        withContext(Dispatchers.IO) {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
                return@withContext MediaDeleteResult.Failure("系统回收站需要 Android 11 及以上版本")
            }
            val uris = items.mapNotNull { safeUri(it.uri) }.filter { it.scheme == "content" }
            if (uris.isEmpty()) return@withContext MediaDeleteResult.Failure("没有有效的媒体 URI")
            try {
                val pending = MediaStore.createTrashRequest(resolver, uris, trash)
                MediaDeleteResult.PendingUserConsent(pending.intentSender)
            } catch (e: Exception) {
                MediaDeleteResult.Failure("创建回收站请求失败：${e.message}", e)
            }
        }

    // ---------------------------------------------------------------------
    // 内部实现
    // ---------------------------------------------------------------------

    private fun saveBitmapInternal(
        bitmap: Bitmap,
        displayName: String,
        relativePath: String,
        mimeType: String,
        quality: Int
    ): Uri? {
        if (bitmap.isRecycled) throw IllegalArgumentException("Bitmap 已回收")
        if (bitmap.width <= 0 || bitmap.height <= 0) throw IllegalArgumentException("Bitmap 尺寸非法")

        val format = when (mimeType.lowercase(Locale.US)) {
            "image/png" -> Bitmap.CompressFormat.PNG
            "image/webp" -> Bitmap.CompressFormat.WEBP
            else -> Bitmap.CompressFormat.JPEG
        }
        val safeMime = when (format) {
            Bitmap.CompressFormat.PNG -> "image/png"
            Bitmap.CompressFormat.WEBP -> "image/webp"
            else -> "image/jpeg"
        }
        val extension = when (format) {
            Bitmap.CompressFormat.PNG -> "png"
            Bitmap.CompressFormat.WEBP -> "webp"
            else -> "jpg"
        }
        val safeName = sanitizeDisplayName(displayName, extension)
        val safeDirectory = sanitizeRelativeDirectory(relativePath)
        val safeQuality = quality.coerceIn(1, 100)

        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, safeName)
            put(MediaStore.MediaColumns.MIME_TYPE, safeMime)
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            values.put(MediaStore.MediaColumns.RELATIVE_PATH, safeDirectory)
            values.put(MediaStore.MediaColumns.IS_PENDING, 1)
            val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values)
                ?: return null
            try {
                writeBitmap(uri, bitmap, format, safeQuality)
                val completed = ContentValues().apply {
                    put(MediaStore.MediaColumns.IS_PENDING, 0)
                }
                resolver.update(uri, completed, null, null)
                return uri
            } catch (t: Throwable) {
                // 失败时清掉半成品，避免相册里出现 0 字节图片。
                resolver.delete(uri, null, null)
                throw t
            }
        }

        @Suppress("DEPRECATION")
        val picturesRoot = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES)
        val subPath = safeDirectory.removePrefix("Pictures/").trim('/')
        val targetDirectory = if (subPath.isEmpty()) picturesRoot else File(picturesRoot, subPath)
        if (!targetDirectory.exists() && !targetDirectory.mkdirs()) {
            throw IOException("无法创建目录：${targetDirectory.absolutePath}")
        }
        val targetFile = File(targetDirectory, safeName)
        values.put(MediaStore.MediaColumns.DATA, targetFile.absolutePath)
        val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values)
            ?: return null
        try {
            writeBitmap(uri, bitmap, format, safeQuality)
            return uri
        } catch (t: Throwable) {
            resolver.delete(uri, null, null)
            throw t
        }
    }

    private fun writeBitmap(
        uri: Uri,
        bitmap: Bitmap,
        format: Bitmap.CompressFormat,
        quality: Int
    ) {
        val output = resolver.openOutputStream(uri) ?: throw IOException("无法打开图片输出流")
        output.use { stream ->
            if (!bitmap.compress(format, quality, stream)) {
                throw IOException("图片编码失败")
            }
            stream.flush()
        }
    }

    private fun queryPageInternal(
        collection: Uri,
        isVideo: Boolean,
        offset: Int,
        limit: Int,
        selection: String?,
        selectionArgs: Array<String>?,
        sortOrder: String? = null
    ): List<MediaItem> {
        val safeOffset = offset.coerceAtLeast(0)
        val safeLimit = limit.coerceIn(1, MAX_PAGE_SIZE)
        val dateTakenColumn = if (isVideo) {
            MediaStore.Video.VideoColumns.DATE_TAKEN
        } else {
            MediaStore.Images.ImageColumns.DATE_TAKEN
        }
        val resolvedSortOrder = sortOrder
            ?: "$dateTakenColumn DESC, ${MediaStore.MediaColumns._ID} DESC"
        // Android 14+ 的 MediaProvider 会拒绝 sortOrder 中的 LIMIT/OFFSET（Invalid token LIMIT），
        // 统一用 Bundle 查询参数分页；minSdk 26 起该接口可用。
        val queryArgs = Bundle().apply {
            if (selection != null) {
                putString(ContentResolver.QUERY_ARG_SQL_SELECTION, selection)
                if (!selectionArgs.isNullOrEmpty()) {
                    putStringArray(ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS, selectionArgs)
                }
            }
            putString(ContentResolver.QUERY_ARG_SQL_SORT_ORDER, resolvedSortOrder)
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
                var rowCount = 0
                while (rowCount < safeLimit && cursor.moveToNext()) {
                    rowCount++
                    val id = cursorLong(cursor, MediaStore.MediaColumns._ID)
                    if (id <= 0L) continue
                    result.add(cursorToMediaItem(cursor, collection, isVideo, id))
                }
                result
            } ?: emptyList()
        } catch (e: Exception) {
            Log.w(TAG, "查询媒体失败（collection=$collection）", e)
            emptyList()
        }
    }

    private fun buildProjection(isVideo: Boolean): Array<String> {
        val columns = ArrayList<String>(16)
        columns.add(MediaStore.MediaColumns._ID)
        columns.add(MediaStore.MediaColumns.DISPLAY_NAME)
        columns.add(MediaStore.MediaColumns.MIME_TYPE)
        columns.add(MediaStore.MediaColumns.DATE_ADDED)
        columns.add(MediaStore.MediaColumns.DATE_MODIFIED)
        columns.add(MediaStore.MediaColumns.WIDTH)
        columns.add(MediaStore.MediaColumns.HEIGHT)
        columns.add(MediaStore.MediaColumns.SIZE)
        if (isVideo) {
            columns.add(MediaStore.Video.VideoColumns.DATE_TAKEN)
            columns.add(MediaStore.Video.VideoColumns.BUCKET_ID)
            columns.add(MediaStore.Video.VideoColumns.BUCKET_DISPLAY_NAME)
        } else {
            columns.add(MediaStore.Images.ImageColumns.DATE_TAKEN)
            columns.add(MediaStore.Images.ImageColumns.BUCKET_ID)
            columns.add(MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME)
            columns.add(MediaStore.Images.ImageColumns.LATITUDE)
            columns.add(MediaStore.Images.ImageColumns.LONGITUDE)
            columns.add(MediaStore.Images.ImageColumns.ORIENTATION)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            columns.add(MediaStore.MediaColumns.RELATIVE_PATH)
        } else {
            @Suppress("DEPRECATION")
            columns.add(MediaStore.MediaColumns.DATA)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            columns.add(MediaStore.MediaColumns.IS_FAVORITE)
        }
        return columns.toTypedArray()
    }

    private fun cursorToMediaItem(
        cursor: Cursor,
        collection: Uri,
        isVideo: Boolean,
        id: Long
    ): MediaItem {
        val dateTaken = if (isVideo) {
            cursorLong(cursor, MediaStore.Video.VideoColumns.DATE_TAKEN)
        } else {
            cursorLong(cursor, MediaStore.Images.ImageColumns.DATE_TAKEN)
        }
        val dateAdded = secondsToMillis(cursorLong(cursor, MediaStore.MediaColumns.DATE_ADDED))
        val dateModified = secondsToMillis(
            cursorLong(cursor, MediaStore.MediaColumns.DATE_MODIFIED)
        )

        val latitude: Double?
        val longitude: Double?
        if (isVideo) {
            latitude = null
            longitude = null
        } else {
            val rawLat = cursorDouble(cursor, MediaStore.Images.ImageColumns.LATITUDE)
            val rawLon = cursorDouble(cursor, MediaStore.Images.ImageColumns.LONGITUDE)
            val valid = rawLat != null && rawLon != null &&
                rawLat.isFinite() && rawLon.isFinite() &&
                rawLat in -90.0..90.0 && rawLon in -180.0..180.0 &&
                // MediaStore 在无 GPS 时可能写 0/0，按未知处理，避免聚类到几内亚湾。
                !(rawLat == 0.0 && rawLon == 0.0)
            latitude = if (valid) rawLat else null
            longitude = if (valid) rawLon else null
        }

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

        val orientation = if (isVideo) 0 else {
            cursorInt(cursor, MediaStore.Images.ImageColumns.ORIENTATION)
        }

        return MediaItem(
            id = id,
            uri = ContentUris.withAppendedId(collection, id).toString(),
            displayName = cursorString(cursor, MediaStore.MediaColumns.DISPLAY_NAME),
            mimeType = cursorString(cursor, MediaStore.MediaColumns.MIME_TYPE),
            dateTakenMs = dateTaken,
            dateAddedMs = dateAdded,
            dateModifiedMs = dateModified,
            width = cursorInt(cursor, MediaStore.MediaColumns.WIDTH),
            height = cursorInt(cursor, MediaStore.MediaColumns.HEIGHT),
            sizeBytes = cursorLong(cursor, MediaStore.MediaColumns.SIZE),
            bucketId = if (isVideo) {
                cursorLong(cursor, MediaStore.Video.VideoColumns.BUCKET_ID)
            } else {
                cursorLong(cursor, MediaStore.Images.ImageColumns.BUCKET_ID)
            },
            bucketName = if (isVideo) {
                cursorString(cursor, MediaStore.Video.VideoColumns.BUCKET_DISPLAY_NAME)
            } else {
                cursorString(cursor, MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME)
            },
            relativePath = relativePath,
            isVideo = isVideo,
            isFavorite = favorite,
            latitude = latitude,
            longitude = longitude,
            orientation = orientation
        )
    }

    private fun scanBuckets(
        collection: Uri,
        rowLimit: Int,
        into: LinkedHashMap<Long, BucketAccumulator>
    ) {
        val projection = arrayOf(
            MediaStore.MediaColumns._ID,
            MediaStore.Images.ImageColumns.BUCKET_ID,
            MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME
        )
        val sortOrder = "${MediaStore.MediaColumns._ID} DESC"
        try {
            resolver.query(collection, projection, null, null, sortOrder)?.use { cursor ->
                var rows = 0
                while (rows < rowLimit && cursor.moveToNext()) {
                    rows++
                    val bucketId = cursorLong(cursor, MediaStore.Images.ImageColumns.BUCKET_ID)
                    if (bucketId == 0L) continue
                    val id = cursorLong(cursor, MediaStore.MediaColumns._ID)
                    val existing = into[bucketId]
                    if (existing == null) {
                        val name = cursorString(cursor, MediaStore.Images.ImageColumns.BUCKET_DISPLAY_NAME)
                            ?: "未命名"
                        into[bucketId] = BucketAccumulator(bucketId, name, collection).apply {
                            count = 1
                            coverId = id
                        }
                    } else {
                        existing.count++
                        if (existing.coverId <= 0L) existing.coverId = id
                    }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "扫描相册桶失败（collection=$collection）", e)
        }
    }

    private class BucketAccumulator(
        val bucketId: Long,
        val name: String,
        val collection: Uri
    ) {
        var count: Int = 0
        var coverId: Long = 0L
    }

    private fun mergePages(images: List<MediaItem>, videos: List<MediaItem>, limit: Int): List<MediaItem> {
        val merged = ArrayList<MediaItem>(images.size + videos.size)
        merged.addAll(images)
        merged.addAll(videos)
        merged.sortWith(compareByDescending<MediaItem> { it.effectiveTimeMs }.thenByDescending { it.id })
        return if (merged.size > limit) merged.subList(0, limit).toList() else merged
    }

    private fun sanitizeDisplayName(raw: String, extension: String): String {
        val base = raw.substringBeforeLast('.', raw)
            .replace(Regex("[\\\\/:*?\"<>|\\s]+"), "_")
            .trim('_', '.', ' ')
            .take(80)
        val safeBase = if (base.isBlank()) "LumaCraft_${System.currentTimeMillis()}" else base
        return "$safeBase.$extension"
    }

    /** 规范化相对目录：去除 ..、反斜杠，确保以 / 结尾；默认 Pictures/LumaCraft/。 */
    private fun sanitizeRelativeDirectory(raw: String): String {
        val normalized = raw.replace('\\', '/').trim('/')
        val segments = normalized.split('/')
            .filter { it.isNotEmpty() && it != "." && it != ".." }
        val safePath = segments.joinToString("/")
        return if (safePath.isEmpty()) "$DEFAULT_SAVE_RELATIVE_PATH/" else "$safePath/"
    }

    private fun secondsToMillis(seconds: Long): Long {
        if (seconds <= 0L) return 0L
        if (seconds > Long.MAX_VALUE / 1000L) return 0L
        return seconds * 1000L
    }

    private fun safeUri(value: String): Uri? {
        return try {
            if (value.isBlank()) null else Uri.parse(value)
        } catch (e: Exception) {
            null
        }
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

    private fun cursorDouble(cursor: Cursor, column: String): Double? {
        val index = cursor.getColumnIndex(column)
        if (index < 0 || cursor.isNull(index)) return null
        return try {
            cursor.getDouble(index)
        } catch (e: Exception) {
            null
        }
    }

    companion object {
        private const val TAG = "MediaStoreRepository"

        const val DEFAULT_PAGE_SIZE = 200
        const val MAX_PAGE_SIZE = 2000
        const val DEFAULT_SAVE_RELATIVE_PATH = "Pictures/LumaCraft"

        /** 按 id 校验时每块数量，避免 SQLite 变量上限。 */
        private const val ID_QUERY_CHUNK = 400
    }
}
