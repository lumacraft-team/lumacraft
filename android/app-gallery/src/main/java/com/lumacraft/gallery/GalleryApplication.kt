package com.lumacraft.gallery

import android.app.Application
import android.util.Log
import coil.ImageLoader
import coil.ImageLoaderFactory
import coil.decode.VideoFrameDecoder
import com.lumacraft.gallery.sync.PhotoSyncManager

/**
 * 应用入口：配置 Coil 全局 ImageLoader。
 *
 * 默认 ImageLoader 不认识视频文件，这里注册 VideoFrameDecoder，
 * 让时间线与查看器可以直接把视频 URI 渲染为首帧缩略图（无 GMS 依赖）。
 * 磁盘缓存放在应用私有缓存目录（Coil 默认），不写入媒体库。
 */
class GalleryApplication : Application(), ImageLoaderFactory {

    override fun onCreate() {
        super.onCreate()
        // 恢复手机同步的自动上传观察者（仅当用户已开启且保持配对时生效）。
        // 这里失败只记录日志，不能影响相册正常启动。
        try {
            PhotoSyncManager.get(this).onAppStart()
        } catch (e: Exception) {
            Log.w(TAG, "恢复手机同步自动上传失败", e)
        }
    }

    override fun newImageLoader(): ImageLoader {
        return ImageLoader.Builder(this)
            .components { add(VideoFrameDecoder.Factory()) }
            .crossfade(150)
            // 相册媒体经常被编辑/替换，禁用 HTTP 缓存头逻辑没有意义；
            // 本地 content:// 由 Coil 的内存+磁盘缓存管理。
            .respectCacheHeaders(false)
            .build()
    }

    private companion object {
        const val TAG = "GalleryApplication"
    }
}
