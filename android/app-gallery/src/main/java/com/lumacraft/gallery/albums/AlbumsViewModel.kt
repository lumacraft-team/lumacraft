package com.lumacraft.gallery.albums

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.shared.media.AlbumBucket
import com.lumacraft.shared.media.MediaStoreRepository
import com.lumacraft.shared.organize.AutoOrganizer
import com.lumacraft.shared.organize.SmartAlbum
import com.lumacraft.shared.organize.SmartAlbumKind
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/** 智能相册卡片：相册定义 + 封面 Uri（封面媒体可能已被删除时为 null）。 */
data class SmartAlbumCard(
    val album: SmartAlbum,
    val coverUri: String?
)

data class AlbumsUiState(
    val loading: Boolean = true,
    val buckets: List<AlbumBucket> = emptyList(),
    val smartAlbums: List<SmartAlbumCard> = emptyList(),
    val hasOrganizerCache: Boolean = false,
    val error: String? = null
) {
    val isEmpty: Boolean
        get() = buckets.isEmpty() && smartAlbums.isEmpty()
}

/**
 * 相册页数据：系统 bucket + 整理缓存中的智能相册。
 *
 * 智能相册只保存媒体 id，这里统一通过 [GalleryMediaSource.queryByIds]
 * 解析封面 Uri；缓存不存在时展示"去整理页扫描"提示，而不是报错。
 */
class AlbumsViewModel(application: Application) : AndroidViewModel(application) {

    private val repository = MediaStoreRepository(application)
    private val organizer = AutoOrganizer(application)
    private val source = GalleryMediaSource(application)

    private val _state = MutableStateFlow(AlbumsUiState())
    val state: StateFlow<AlbumsUiState> = _state.asStateFlow()

    private var loadJob: Job? = null

    init {
        load()
    }

    fun load() {
        loadJob?.cancel()
        _state.update { it.copy(loading = true, error = null) }
        loadJob = viewModelScope.launch {
            try {
                val buckets = repository.listBuckets(includeVideos = true)
                val cached = withContext(Dispatchers.IO) { organizer.loadCached() }
                val smartAlbums = cached?.smartAlbums ?: emptyList()
                val coverIds = smartAlbums.mapNotNull { album ->
                    album.coverMediaId ?: album.mediaIds.firstOrNull()
                }.distinct()
                val coverMap = source.queryByIds(coverIds)
                val cards = smartAlbums.map { album ->
                    val coverId = album.coverMediaId ?: album.mediaIds.firstOrNull()
                    SmartAlbumCard(album, coverId?.let { coverMap[it]?.uri })
                }
                _state.update {
                    it.copy(
                        loading = false,
                        buckets = buckets,
                        smartAlbums = cards,
                        hasOrganizerCache = cached != null,
                        error = null
                    )
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _state.update {
                    it.copy(loading = false, error = e.message ?: "加载相册失败")
                }
            }
        }
    }

    fun onOrganizerCacheChanged() {
        load()
    }

    override fun onCleared() {
        loadJob?.cancel()
        super.onCleared()
    }

    companion object {
        /** 用于界面图标选择的稳定映射。 */
        fun iconForKind(kind: SmartAlbumKind): String = kind.name
    }
}
