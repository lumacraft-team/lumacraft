package com.lumacraft.gallery.util

import android.content.Context
import android.content.Intent
import android.util.Log
import com.lumacraft.gallery.viewer.PhotoViewerActivity
import com.lumacraft.shared.organize.MediaItem

/**
 * 打开查看器的统一入口。
 *
 * 相册详情可能加载数千张图，直接通过 Intent 传递全部 Uri 会触发
 * Binder TransactionTooLargeException；这里只传递当前位置附近的窗口（最多 400 项），
 * 左右滑动在当前窗口内有效，超出窗口后返回详情页继续浏览。
 */
object ViewerLauncher {

    const val EXTRA_URIS = "com.lumacraft.gallery.extra.VIEWER_URIS"
    const val EXTRA_POSITION = "com.lumacraft.gallery.extra.VIEWER_POSITION"
    const val EXTRA_TITLE = "com.lumacraft.gallery.extra.VIEWER_TITLE"

    private const val MAX_WINDOW = 400

    fun open(context: Context, items: List<MediaItem>, position: Int) {
        if (items.isEmpty()) return
        val safePosition = position.coerceIn(0, items.lastIndex)
        val uris = items.map { it.uri }
        openUris(
            context = context,
            uris = uris,
            position = safePosition,
            title = items.getOrNull(safePosition)?.displayName ?: ""
        )
    }

    /**
     * 构造查看器 Intent（带窗口裁剪）；返回 null 表示没有有效 Uri。
     * 需要拿到删除结果刷新列表的页面可用 ActivityResult 启动它。
     */
    fun createIntent(context: Context, uris: List<String>, position: Int, title: String): Intent? {
        val safeUris = uris.filter { it.isNotBlank() }
        if (safeUris.isEmpty()) return null
        val safePosition = position.coerceIn(0, safeUris.lastIndex)
        val start: Int
        val window: List<String>
        if (safeUris.size <= MAX_WINDOW) {
            start = 0
            window = safeUris
        } else {
            start = (safePosition - MAX_WINDOW / 2).coerceIn(0, safeUris.size - MAX_WINDOW)
            window = safeUris.subList(start, start + MAX_WINDOW)
        }
        return Intent(context, PhotoViewerActivity::class.java).apply {
            putStringArrayListExtra(EXTRA_URIS, ArrayList(window))
            putExtra(EXTRA_POSITION, safePosition - start)
            putExtra(EXTRA_TITLE, title)
        }
    }

    fun openUris(context: Context, uris: List<String>, position: Int, title: String) {
        val intent = createIntent(context, uris, position, title) ?: return
        try {
            context.startActivity(intent)
        } catch (e: Exception) {
            Log.w(TAG, "打开查看器失败", e)
        }
    }

    private const val TAG = "ViewerLauncher"
}
