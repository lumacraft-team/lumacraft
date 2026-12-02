package com.lumacraft.gallery.data

import com.lumacraft.shared.organize.MediaItem

/**
 * 图片 + 视频流式归并分页器。
 *
 * 两个 MediaStore 集合各自降序返回，用缓冲区按拍摄时间归并，保证：
 * - 单页混合内容严格按时间顺序；
 * - 不会出现 shared 中"各自 OFFSET 后截断"导致的历史媒体丢失；
 * - 插入/删除导致的重复项按 Uri 去重。
 *
 * 非线程安全：只在 ViewModel 的单个协程中使用。
 */
class TimelinePager(
    private val source: GalleryMediaSource,
    private val filter: GalleryMediaSource.Filter,
    private val bucketId: Long? = null,
    private val pageSize: Int = DEFAULT_PAGE_SIZE
) {

    private val imageQueue = ArrayDeque<MediaItem>()
    private val videoQueue = ArrayDeque<MediaItem>()
    private val seenUris = HashSet<String>()

    private var imageOffset = 0
    private var videoOffset = 0
    private var imageDone = false
    private var videoDone = false

    private val wantImages: Boolean = filter.type != GalleryMediaSource.Type.VIDEOS
    private val wantVideos: Boolean = filter.type != GalleryMediaSource.Type.IMAGES

    /** 拉取下一页。返回空列表表示没有更多媒体。 */
    suspend fun loadNext(size: Int = pageSize): List<MediaItem> {
        val target = size.coerceIn(1, MAX_PAGE_SIZE)
        val output = ArrayList<MediaItem>(target)
        var guard = 0
        while (output.size < target) {
            if (guard++ > MAX_LOOP_GUARD) break
            if (wantImages && imageQueue.isEmpty() && !imageDone) fetchImages()
            if (wantVideos && videoQueue.isEmpty() && !videoDone) fetchVideos()

            val image = imageQueue.firstOrNull()
            val video = videoQueue.firstOrNull()
            when {
                image == null && video == null -> break
                image == null -> takeVideo(output)
                video == null -> takeImage(output)
                isNewerOrEqual(image, video) -> takeImage(output)
                else -> takeVideo(output)
            }
        }
        return output
    }

    private suspend fun fetchImages() {
        val page = source.queryImages(imageOffset, pageSize, filter, bucketId)
        if (page.isEmpty()) {
            imageDone = true
            return
        }
        imageOffset += page.size
        if (page.size < pageSize) imageDone = true
        imageQueue.addAll(page)
    }

    private suspend fun fetchVideos() {
        val page = source.queryVideos(videoOffset, pageSize, filter, bucketId)
        if (page.isEmpty()) {
            videoDone = true
            return
        }
        videoOffset += page.size
        if (page.size < pageSize) videoDone = true
        videoQueue.addAll(page)
    }

    private fun takeImage(output: MutableList<MediaItem>) {
        val item = imageQueue.removeFirst()
        if (seenUris.add(item.uri)) output.add(item)
    }

    private fun takeVideo(output: MutableList<MediaItem>) {
        val item = videoQueue.removeFirst()
        if (seenUris.add(item.uri)) output.add(item)
    }

    private fun isNewerOrEqual(image: MediaItem, video: MediaItem): Boolean {
        val imageTime = image.effectiveTimeMs
        val videoTime = video.effectiveTimeMs
        return if (imageTime == videoTime) image.id >= video.id else imageTime > videoTime
    }

    companion object {
        const val DEFAULT_PAGE_SIZE = 120
        private const val MAX_PAGE_SIZE = 500
        private const val MAX_LOOP_GUARD = 10_000
    }
}
