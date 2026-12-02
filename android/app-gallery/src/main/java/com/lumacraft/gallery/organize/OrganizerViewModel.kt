package com.lumacraft.gallery.organize

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.shared.organize.AutoOrganizer
import com.lumacraft.shared.organize.DuplicateGroup
import com.lumacraft.shared.organize.EventCluster
import com.lumacraft.shared.organize.ExternalMedia
import com.lumacraft.shared.organize.FacePerson
import com.lumacraft.shared.organize.MediaItem
import com.lumacraft.shared.organize.OrganizeResult
import com.lumacraft.shared.organize.OrganizerProgress
import com.lumacraft.shared.organize.OrganizerScanMode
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

data class OrganizerUiState(
    val result: OrganizeResult? = null,
    /** 整理结果中涉及的媒体快照；用于缩略图、删除 Uri 与保留最佳。 */
    val itemMap: Map<Long, MediaItem> = emptyMap(),
    /** 持久人物小类（稳定 personId + 可重命名）。 */
    val people: List<FacePerson> = emptyList(),
    /** 是否已完成过一次完整深度扫描；完成后深度按钮自动变为「深度续扫」。 */
    val deepScanBaseline: Boolean = false,
    val loading: Boolean = true,
    val scanning: Boolean = false,
    val progress: OrganizerProgress? = null,
    /** 扫描回退/媒体库状态异常时的说明，UI 用 Snackbar 提示，避免静默丢结果。 */
    val scanNotice: String? = null,
    val selectedCleanupIds: Set<Long> = emptySet(),
    val error: String? = null,
    val cancelled: Boolean = false
)

/**
 * 整理页 ViewModel：缓存加载、扫描（可取消）、清理多选、删除后局部维护缓存。
 *
 * AutoOrganizer 的进度回调在 IO 线程执行，StateFlow.update 本身线程安全；
 * 扫描协程取消通过 job.cancel()（AutoOrganizer 内部逐张检查 ensureActive）。
 */
class OrganizerViewModel(application: Application) : AndroidViewModel(application) {

    private val organizer = AutoOrganizer(application)
    private val source = GalleryMediaSource(application)

    private val _state = MutableStateFlow(OrganizerUiState())
    val state: StateFlow<OrganizerUiState> = _state.asStateFlow()

    private var scanJob: Job? = null
    private var loadJob: Job? = null
    private var lastLocalMutationAt = 0L

    init {
        loadCached()
    }

    /** 读取上次整理缓存与持久人物，并按需解析媒体 Uri；没有缓存时仍展示人物库。 */
    fun loadCached() {
        loadJob?.cancel()
        loadJob = viewModelScope.launch {
            _state.update {
                it.copy(loading = true, error = null, cancelled = false, scanNotice = null)
            }
            try {
                val (cached, people, baseline) = withContext(Dispatchers.IO) {
                    Triple(
                        organizer.loadCached(),
                        organizer.loadPeople(),
                        organizer.hasDeepScanBaseline()
                    )
                }
                val map = mapItems(cached, people)
                _state.update {
                    it.copy(
                        loading = false,
                        result = cached,
                        people = people,
                        deepScanBaseline = baseline,
                        itemMap = map,
                        selectedCleanupIds = it.selectedCleanupIds.intersect(map.keys)
                    )
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                _state.update { it.copy(loading = false, error = e.message ?: "读取整理缓存失败") }
            }
        }
    }

    fun scan(mode: OrganizerScanMode = OrganizerScanMode.DEEP) {
        if (_state.value.scanning) return
        loadJob?.cancel()
        scanJob?.cancel()
        _state.update {
            it.copy(
                scanning = true,
                cancelled = false,
                error = null,
                loading = false,
                scanNotice = null,
                progress = OrganizerProgress(
                    OrganizerProgress.Phase.QUERYING, 0, -1, "正在扫描媒体库"
                )
            )
        }
        scanJob = viewModelScope.launch {
            try {
                val result = organizer.organize(
                    forceRefresh = true,
                    mode = mode
                ) { progress ->
                    val fallbackNotice = if (
                        progress.message.contains("回退") ||
                        progress.message.contains("未写入")
                    ) {
                        progress.message
                    } else {
                        null
                    }
                    _state.update {
                        it.copy(
                            progress = progress,
                            scanNotice = fallbackNotice ?: it.scanNotice
                        )
                    }
                }
                val people = withContext(Dispatchers.IO) { organizer.loadPeople() }
                val baseline = withContext(Dispatchers.IO) { organizer.hasDeepScanBaseline() }
                val map = mapItems(result, people)
                _state.update {
                    it.copy(
                        scanning = false,
                        progress = null,
                        result = result,
                        people = people,
                        deepScanBaseline = baseline,
                        itemMap = map,
                        selectedCleanupIds = emptySet()
                    )
                }
            } catch (e: CancellationException) {
                _state.update {
                    it.copy(
                        scanning = false,
                        progress = null,
                        cancelled = true
                    )
                }
                throw e
            } catch (e: Exception) {
                _state.update {
                    it.copy(
                        scanning = false,
                        progress = null,
                        error = e.message ?: "整理失败"
                    )
                }
            }
        }
    }

    fun cancelScan() {
        scanJob?.cancel()
    }

    fun toggleCleanupSelection(mediaId: Long) {
        if (mediaId <= 0L) return
        _state.update { current ->
            val selection = LinkedHashSet(current.selectedCleanupIds)
            if (!selection.add(mediaId)) selection.remove(mediaId)
            current.copy(selectedCleanupIds = selection)
        }
    }

    fun clearCleanupSelection() {
        _state.update { it.copy(selectedCleanupIds = emptySet()) }
    }

    /**
     * 删除成功后从缓存与内存结果中移除这些媒体，并原子写回缓存。
     * 智能相册/事件为空时删除条目；重复组少于 2 张时删除整组。
     */
    fun removeMediaIds(ids: Set<Long>) {
        if (ids.isEmpty()) return
        lastLocalMutationAt = System.currentTimeMillis()
        val current = _state.value.result ?: return
        val updated = current.copy(
            smartAlbums = current.smartAlbums.mapNotNull { album ->
                trimAlbum(album, ids)
            },
            duplicateGroups = current.duplicateGroups.mapNotNull { group ->
                val remaining = group.mediaIds.filterNot(ids::contains)
                if (remaining.size < 2) {
                    null
                } else {
                    group.copy(
                        mediaIds = remaining,
                        bestMediaId = if (ids.contains(group.bestMediaId)) {
                            remaining.first()
                        } else {
                            group.bestMediaId
                        }
                    )
                }
            },
            cleanup = current.cleanup.filterNot { ids.contains(it.mediaId) },
            events = current.events.mapNotNull { event ->
                val remaining = event.mediaIds.filterNot(ids::contains)
                if (remaining.isEmpty()) null else event.copy(mediaIds = remaining)
            }
        )
        val newMap = HashMap(_state.value.itemMap)
        for (id in ids) newMap.remove(id)
        _state.update {
            it.copy(
                result = updated,
                itemMap = newMap,
                selectedCleanupIds = it.selectedCleanupIds - ids
            )
        }
        viewModelScope.launch {
            try {
                withContext(Dispatchers.IO) { organizer.saveCache(updated) }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                // 缓存写入失败不影响本次界面；下次扫描会重新生成。
            }
        }
    }

    /** 媒体库变化（相机写入/外部删除）时刷新缓存；扫描中不打断。 */
    fun onMediaChanged() {
        if (_state.value.scanning) return
        // 本页刚完成删除并已推进内存状态/缓存时，忽略 ContentObserver 的延迟回读，
        // 避免把旧缓存中的已删除媒体短暂恢复出来。
        if (System.currentTimeMillis() - lastLocalMutationAt < LOCAL_MUTATION_GUARD_MS) return
        loadCached()
    }

    private fun trimAlbum(album: SmartAlbum, removing: Set<Long>): SmartAlbum? {
        val remaining = album.mediaIds.filterNot(removing::contains)
        if (remaining.isEmpty()) return null
        val cover = album.coverMediaId?.takeIf { !removing.contains(it) } ?: remaining.first()
        return album.copy(mediaIds = remaining, coverMediaId = cover)
    }

    private suspend fun mapItems(
        result: OrganizeResult?,
        people: List<FacePerson>
    ): Map<Long, MediaItem> {
        val ids = LinkedHashSet<Long>()
        fun addAll(source: Iterable<Long>) {
            for (id in source) {
                if (ids.size >= MAX_MAPPED_IDS) return
                if (id > 0L) ids.add(id)
            }
        }
        // 人物分区优先映射：先保证每个持久人物都有封面，再补充其余照片。
        for (person in people) {
            val coverId = person.coverMediaId ?: continue
            if (ids.size >= MAX_MAPPED_IDS) break
            ids.add(coverId)
        }
        for (person in people) addAll(person.mediaIds)
        if (result != null) {
            addAll(result.cleanup.map { it.mediaId })
            // 持久人物专辑（person-*）与旧的实验性人脸专辑都映射。
            for (album in result.smartAlbums) {
                if (album.kind != SmartAlbumKind.PEOPLE &&
                    album.id != "people" &&
                    !album.id.startsWith("person-") &&
                    !album.id.startsWith("face-")
                ) {
                    continue
                }
                addAll(album.mediaIds)
            }
            for (group in result.duplicateGroups) addAll(group.mediaIds)
        }
        // 外部照片使用稳定负数 id 映射为 MediaItem，人物卡片/查看器可直接展示。
        val synthetic = HashMap<Long, MediaItem>()
        for (person in people) {
            for (uri in person.externalMediaUris) {
                val id = ExternalMedia.stableId(uri)
                synthetic[id] = MediaItem(id = id, uri = uri)
            }
        }
        if (ids.isEmpty() && synthetic.isEmpty()) return emptyMap()
        val queried = if (ids.isEmpty()) {
            emptyMap()
        } else {
            try {
                source.queryByIds(ids.take(MAX_MAPPED_IDS))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                emptyMap()
            }
        }
        if (synthetic.isEmpty()) return queried
        // 外部 URI 若也属于 MediaStore 且已被查询到，以真实 MediaItem 为准，避免重复。
        val queriedUris = queried.values.mapTo(HashSet(queried.size)) { it.uri }
        synthetic.values.removeAll { it.uri in queriedUris }
        if (synthetic.isEmpty()) return queried
        val mergedMap = HashMap<Long, MediaItem>(queried.size + synthetic.size)
        mergedMap.putAll(queried)
        mergedMap.putAll(synthetic)
        return mergedMap
    }

    // ---------------------------------------------------------------------
    // 持久人物操作：改名、改派、移出、新建
    // ---------------------------------------------------------------------

    fun renamePerson(
        personId: Long,
        newName: String,
        onResult: (Boolean) -> Unit = {}
    ) {
        launchPersonMutation(
            mutation = { organizer.renamePerson(personId, newName) },
            onResult = onResult
        )
    }

    fun movePersonMedia(
        mediaIds: Set<Long>,
        fromPersonId: Long,
        toPersonId: Long,
        onResult: (Boolean) -> Unit = {}
    ) {
        if (mediaIds.isEmpty()) {
            onResult(false)
            return
        }
        launchPersonMutation(
            mutation = { organizer.movePersonMedia(mediaIds, fromPersonId, toPersonId) },
            onResult = onResult
        )
    }

    fun movePersonMediaToNewPerson(
        mediaIds: Set<Long>,
        fromPersonId: Long,
        onResult: (Long?) -> Unit = {}
    ) {
        if (mediaIds.isEmpty()) {
            onResult(null)
            return
        }
        viewModelScope.launch {
            val newId = try {
                withContext(Dispatchers.IO) {
                    organizer.movePersonMediaToNewPerson(mediaIds, fromPersonId)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                null
            }
            if (newId != null) refreshPeopleState()
            onResult(newId)
        }
    }

    fun removePersonMedia(
        mediaIds: Set<Long>,
        fromPersonId: Long,
        onResult: (Boolean) -> Unit = {}
    ) {
        if (mediaIds.isEmpty()) {
            onResult(false)
            return
        }
        launchPersonMutation(
            mutation = { organizer.removePersonMedia(mediaIds, fromPersonId) },
            onResult = onResult
        )
    }

    private fun launchPersonMutation(
        mutation: suspend () -> Boolean,
        onResult: (Boolean) -> Unit
    ) {
        viewModelScope.launch {
            val success = try {
                withContext(Dispatchers.IO) { mutation() }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                false
            }
            if (success) refreshPeopleState()
            onResult(success)
        }
    }

    /** 手动操作后刷新人物库、缓存中的人物相册与缩略图映射。 */
    private suspend fun refreshPeopleState() {
        try {
            val (updated, people) = withContext(Dispatchers.IO) {
                val refreshed = try {
                    organizer.refreshCachedPersonAlbums()
                } catch (e: Exception) {
                    null
                }
                val loaded = try {
                    organizer.loadPeople()
                } catch (e: Exception) {
                    _state.value.people
                }
                refreshed to loaded
            }
            val result = updated ?: _state.value.result
            val map = mapItems(result, people)
            _state.update {
                it.copy(
                    result = result,
                    people = people,
                    itemMap = map,
                    selectedCleanupIds = it.selectedCleanupIds.intersect(map.keys)
                )
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            _state.update { it.copy(error = e.message ?: "人物操作失败") }
        }
    }

    /** 供页面构造重复组预览顺序。 */
    fun orderedItems(group: DuplicateGroup): List<MediaItem> {
        val map = _state.value.itemMap
        return group.mediaIds.mapNotNull { map[it] }
    }

    /** 事件列表（预留给智能相册详情）。 */
    fun events(): List<EventCluster> = _state.value.result?.events ?: emptyList()

    override fun onCleared() {
        scanJob?.cancel()
        loadJob?.cancel()
        super.onCleared()
    }

    companion object {
        private const val MAX_MAPPED_IDS = 8_000
        private const val LOCAL_MUTATION_GUARD_MS = 2_000L
    }
}
