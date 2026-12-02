package com.lumacraft.gallery.data

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import com.lumacraft.shared.media.MediaStoreRepository
import com.lumacraft.shared.organize.AutoOrganizer
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

/**
 * Activity 作用域共享 ViewModel：
 * - 持有 shared 的 MediaStoreRepository / AutoOrganizer / 本模块查询层，避免各 Fragment 重复创建；
 * - 维护跨 Tab 的多选状态（照片页选择 → 批量导出/删除）；
 * - 向各页面广播"媒体库已变化"事件（ContentObserver / 删除/保存完成）。
 */
class GalleryViewModel(application: Application) : AndroidViewModel(application) {

    val repository = MediaStoreRepository(application)
    val organizer = AutoOrganizer(application)
    val source = GalleryMediaSource(application)

    private val _selection = MutableStateFlow<Map<String, MediaItem>>(emptyMap())
    val selection: StateFlow<Map<String, MediaItem>> = _selection.asStateFlow()

    private val _refreshEvents = MutableSharedFlow<Unit>(
        replay = 0,
        extraBufferCapacity = 1,
        onBufferOverflow = BufferOverflow.DROP_OLDEST
    )
    val refreshEvents: SharedFlow<Unit> = _refreshEvents.asSharedFlow()

    /**
     * 整理缓存变化（扫描完成 / 删除后重写缓存）。
     * replay=1：相册页稍后创建时也能收到最近一次事件，刷新智能相册封面。
     */
    private val _organizerCacheEvents = MutableSharedFlow<Unit>(
        replay = 1,
        extraBufferCapacity = 1,
        onBufferOverflow = BufferOverflow.DROP_OLDEST
    )
    val organizerCacheEvents: SharedFlow<Unit> = _organizerCacheEvents.asSharedFlow()

    fun toggleSelection(item: MediaItem) {
        _selection.update { current ->
            val map = LinkedHashMap<String, MediaItem>(current.size + 1)
            map.putAll(current)
            if (map.containsKey(item.uri)) map.remove(item.uri) else map[item.uri] = item
            map
        }
    }

    fun selectAll(items: List<MediaItem>) {
        _selection.update { current ->
            val map = LinkedHashMap<String, MediaItem>(current)
            for (item in items) map[item.uri] = item
            map
        }
    }

    fun clearSelection() {
        _selection.value = emptyMap()
    }

    fun selectedItems(): List<MediaItem> = _selection.value.values.toList()

    fun notifyMediaChanged() {
        _refreshEvents.tryEmit(Unit)
    }

    fun notifyOrganizerCacheChanged() {
        _organizerCacheEvents.tryEmit(Unit)
    }
}
