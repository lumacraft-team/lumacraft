package com.lumacraft.gallery.data

import android.content.ContentResolver
import android.content.Context
import android.database.ContentObserver
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.util.Log

/**
 * MediaStore 变更观察者（相机拍照、编辑保存、系统删除都会触发）。
 *
 * 系统在一次写入时可能连续发出多次 onChange，这里做 700ms 去抖，
 * 避免相册反复全量刷新。观察者注册失败（部分 OEM 限制）只记录日志，
 * 用户仍可下拉刷新。
 */
class MediaObserver(
    context: Context,
    private val onChange: () -> Unit
) : ContentObserver(Handler(Looper.getMainLooper())) {

    private val resolver: ContentResolver = context.contentResolver
    private val mainHandler = Handler(Looper.getMainLooper())
    private var registered = false
    private var pending = false

    private val dispatchRunnable = Runnable {
        pending = false
        try {
            onChange()
        } catch (e: Exception) {
            Log.w(TAG, "媒体变更回调异常", e)
        }
    }

    fun start() {
        if (registered) return
        try {
            resolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, this)
            resolver.registerContentObserver(MediaStore.Video.Media.EXTERNAL_CONTENT_URI, true, this)
            registered = true
        } catch (e: Exception) {
            Log.w(TAG, "注册媒体观察者失败", e)
        }
    }

    fun stop() {
        if (registered) {
            try {
                resolver.unregisterContentObserver(this)
            } catch (e: Exception) {
                Log.w(TAG, "注销媒体观察者失败", e)
            }
            registered = false
        }
        mainHandler.removeCallbacks(dispatchRunnable)
        pending = false
    }

    override fun onChange(selfChange: Boolean, uri: Uri?) {
        schedule()
    }

    override fun onChange(selfChange: Boolean, uri: Uri?, flags: Int) {
        schedule()
    }

    private fun schedule() {
        if (pending) return
        pending = true
        mainHandler.removeCallbacks(dispatchRunnable)
        mainHandler.postDelayed(dispatchRunnable, DEBOUNCE_MS)
    }

    companion object {
        private const val TAG = "MediaObserver"
        private const val DEBOUNCE_MS = 700L
    }
}
