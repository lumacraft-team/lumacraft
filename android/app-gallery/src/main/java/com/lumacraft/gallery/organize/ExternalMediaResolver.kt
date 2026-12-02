package com.lumacraft.gallery.organize

import android.content.ContentResolver
import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import com.lumacraft.shared.organize.ExternalMedia
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/**
 * 外部照片（系统文件选择器加入）的元数据读取。
 * URI 的持久读权限由 PersonDetailActivity 通过 takePersistableUriPermission 保存。
 */
object ExternalMediaResolver {

    suspend fun load(context: Context, uris: List<String>): List<MediaItem> =
        withContext(Dispatchers.IO) {
            val resolver = context.contentResolver
            val result = ArrayList<MediaItem>(uris.size)
            for (raw in uris) {
                try {
                    val uri = Uri.parse(raw)
                    if (uri.scheme.isNullOrBlank()) continue
                    val name = queryDisplayName(resolver, uri)
                    val mime = try {
                        resolver.getType(uri)
                    } catch (e: Exception) {
                        null
                    }
                    result.add(
                        MediaItem(
                            id = ExternalMedia.stableId(raw),
                            uri = raw,
                            displayName = name,
                            mimeType = mime,
                            isVideo = mime?.startsWith("video/") == true
                        )
                    )
                } catch (e: Exception) {
                    // 权限失效/文件被移走的 URI 暂时跳过，但人物库中的归属记录不会被删除。
                }
            }
            result
        }

    private fun queryDisplayName(resolver: ContentResolver, uri: Uri): String? {
        return try {
            resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)
                ?.use { cursor ->
                    val index = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                    if (index >= 0 && cursor.moveToFirst() && !cursor.isNull(index)) {
                        cursor.getString(index)
                    } else {
                        null
                    }
                }
        } catch (e: Exception) {
            null
        }
    }
}
