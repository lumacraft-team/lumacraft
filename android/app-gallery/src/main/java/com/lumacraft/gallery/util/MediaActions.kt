package com.lumacraft.gallery.util

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.util.Log
import com.lumacraft.shared.organize.MediaItem

/** 分享媒体：单张 ACTION_SEND，多张 ACTION_SEND_MULTIPLE，临时授予读权限。 */
object MediaActions {

    private const val TAG = "MediaActions"

    fun share(context: Context, items: List<MediaItem>): Boolean {
        val uris = items.mapNotNull { item ->
            try {
                if (item.uri.isBlank()) null else Uri.parse(item.uri)
            } catch (e: Exception) {
                null
            }
        }.filter { it.scheme == "content" }
        if (uris.isEmpty()) return false

        val hasVideo = items.any { it.isVideo }
        val hasImage = items.any { !it.isVideo }
        val mime = when {
            hasVideo && !hasImage -> "video/*"
            hasVideo -> "*/*"
            else -> "image/*"
        }

        return try {
            val intent = if (uris.size == 1) {
                Intent(Intent.ACTION_SEND).apply {
                    type = mime
                    putExtra(Intent.EXTRA_STREAM, uris.first())
                }
            } else {
                Intent(Intent.ACTION_SEND_MULTIPLE).apply {
                    type = mime
                    putParcelableArrayListExtra(Intent.EXTRA_STREAM, ArrayList(uris))
                }
            }
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            val chooser = Intent.createChooser(intent, "分享")
            chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            context.startActivity(chooser)
            true
        } catch (e: Exception) {
            Log.w(TAG, "分享失败", e)
            false
        }
    }
}
