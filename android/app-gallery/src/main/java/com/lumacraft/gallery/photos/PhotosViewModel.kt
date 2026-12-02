package com.lumacraft.gallery.photos

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.gallery.data.TimelinePager
import com.lumacraft.gallery.util.Formatters
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/** 时间线行：日期头或一个媒体单元格。 */
sealed class TimelineRow {
    abstract val key: String

    /** 日期头；items 保存该天全部媒体，用于"全选"等操作。 */
    data class Header(
        val dayStart: Long,
        val title: String,
        val count: Int,
        val items: List<MediaItem>
    ) : TimelineRow() {
        override val key: String get() = "day:$dayStart"
    }

    data class Media(val item: MediaItem) : TimelineRow() {
        override val key: String get() = "media:${item.uri}"
    }
}

data class PhotosUiState(
    val rows: List<TimelineRow> = emptyList(),
    val loading: Boolean = false,
    val refreshing: Boolean = false,
    val hasMore: Boolean = true,
    val empty: Boolean = false,
    val error: String? = null,
    val type: GalleryMediaSource.Type = GalleryMediaSource.Type.ALL,
    val query: String = ""
) {
    val filter: GalleryMediaSource.Filter get() = GalleryMediaSource.Filter(type, query)
}

/**
 * 照片时间线 ViewModel。
 *
 * 分页策略：每页 [PAGE_SIZE] 条，滚动接近底部加载下一页；
 * 筛选/搜索变化时取消旧请求（协程取消）并从头加载；
 * 列表始终在内存中排序后重新分组，保证日期头与数量准确。
 */
class PhotosViewModel(application: Application) : AndroidViewModel(application) {

    private val source = GalleryMediaSource(application)

    private val _state = MutableStateFlow(PhotosUiState())
    val state: StateFlow<PhotosUiState> = _state.asStateFlow()

    private var pager: TimelinePager? = null
    private var loadJob: Job? = null
    private var debounceJob: Job? = null
    private val items = ArrayList<MediaItem>()
    private val seenUris = HashSet<String>()

    /** 完整的重新加载（筛选变化、下拉刷新、媒体库变更）。 */
    fun refresh() {
        loadJob?.cancel()
        val filter = _state.value.filter
        pager = TimelinePager(source, filter)
        items.clear()
        seenUris.clear()
        // 注意：不清空 refreshing——下拉刷新时 SwipeRefresh 需要一直转到首页数据返回。
        _state.update {
            it.copy(
                rows = emptyList(),
                loading = true,
                hasMore = true,
                empty = false,
                error = null
            )
        }
        loadJob = viewModelScope.launch {
            loadFirstPage()
        }
    }

    /** 下拉刷新入口：立即回到顶部重新加载。 */
    fun pullRefresh() {
        _state.update { it.copy(refreshing = true) }
        refresh()
    }

    fun loadMore() {
        val current = _state.value
        val activePager = pager ?: return
        if (current.loading || !current.hasMore) return
        _state.update { it.copy(loading = true) }
        loadJob = viewModelScope.launch {
            try {
                val page = activePager.loadNext(PAGE_SIZE)
                if (pager !== activePager) return@launch
                appendPage(page)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _state.update {
                    it.copy(loading = false, error = e.message ?: "加载失败", refreshing = false)
                }
            }
        }
    }

    fun setType(type: GalleryMediaSource.Type) {
        if (_state.value.type == type) return
        debounceJob?.cancel()
        _state.update { it.copy(type = type) }
        refresh()
    }

    fun setQuery(raw: String) {
        val query = raw.take(MAX_QUERY_LENGTH)
        if (_state.value.query == query) return
        _state.update { it.copy(query = query) }
        debounceJob?.cancel()
        // 输入防抖：避免每个字符都触发一次 MediaStore 查询。
        debounceJob = viewModelScope.launch {
            delay(QUERY_DEBOUNCE_MS)
            refresh()
        }
    }

    /** 外部删除/保存后由 Fragment 调用；保持当前筛选条件重新加载。 */
    fun onMediaChanged() {
        refresh()
    }

    private suspend fun loadFirstPage() {
        val activePager = pager ?: return
        try {
            val page = activePager.loadNext(PAGE_SIZE)
            // 筛选已切换时丢弃旧请求结果，避免把旧条件的数据混入新列表。
            if (pager !== activePager) return
            appendPageInternal(page, initial = true)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            _state.update {
                it.copy(
                    loading = false,
                    refreshing = false,
                    error = e.message ?: "加载失败",
                    empty = items.isEmpty()
                )
            }
        }
    }

    private fun appendPage(page: List<MediaItem>) {
        appendPageInternal(page, initial = false)
    }

    private fun appendPageInternal(page: List<MediaItem>, initial: Boolean) {
        var added = 0
        for (item in page) {
            if (seenUris.add(item.uri)) {
                items.add(item)
                added++
            }
        }
        sortItems()
        val hasMore = page.size >= PAGE_SIZE
        _state.update {
            it.copy(
                rows = buildRows(items),
                loading = false,
                refreshing = false,
                hasMore = hasMore,
                empty = items.isEmpty(),
                error = null
            )
        }
        // 极端情况下整页都是重复项（MediaStore 在扫描期间重排），主动再拉一页避免"卡住"。
        if (initial && added == 0 && hasMore) {
            loadJob = viewModelScope.launch { loadFirstPage() }
        }
    }

    private fun sortItems() {
        items.sortWith(
            compareByDescending<MediaItem> { it.effectiveTimeMs }.thenByDescending { it.id }
        )
    }

    private fun buildRows(source: List<MediaItem>): List<TimelineRow> {
        if (source.isEmpty()) return emptyList()
        val rows = ArrayList<TimelineRow>(source.size + 8)
        var index = 0
        while (index < source.size) {
            val day = Formatters.dayStart(source[index].effectiveTimeMs)
            var end = index
            while (end < source.size && Formatters.dayStart(source[end].effectiveTimeMs) == day) {
                end++
            }
            val group = source.subList(index, end)
            rows.add(
                TimelineRow.Header(
                    dayStart = day,
                    title = Formatters.dayTitle(day),
                    count = group.size,
                    items = ArrayList(group)
                )
            )
            for (item in group) rows.add(TimelineRow.Media(item))
            index = end
        }
        return rows
    }

    override fun onCleared() {
        loadJob?.cancel()
        debounceJob?.cancel()
        super.onCleared()
    }

    companion object {
        const val PAGE_SIZE = 120
        private const val QUERY_DEBOUNCE_MS = 280L
        private const val MAX_QUERY_LENGTH = 64
    }
}
