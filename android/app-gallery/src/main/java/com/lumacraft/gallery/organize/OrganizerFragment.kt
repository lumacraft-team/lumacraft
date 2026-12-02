package com.lumacraft.gallery.organize

import android.content.Context
import android.content.SharedPreferences
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.EditText
import androidx.activity.result.contract.ActivityResultContracts
import androidx.core.view.isVisible
import androidx.fragment.app.Fragment
import androidx.fragment.app.activityViewModels
import androidx.fragment.app.viewModels
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.GalleryActivity
import com.lumacraft.gallery.R
import com.lumacraft.gallery.data.GalleryViewModel
import com.lumacraft.gallery.databinding.FragmentOrganizeBinding
import com.lumacraft.gallery.util.Formatters
import com.lumacraft.gallery.util.ViewerLauncher
import com.lumacraft.shared.organize.CleanupReason
import com.lumacraft.shared.organize.ExternalMedia
import com.lumacraft.shared.organize.OrganizerScanMode
import kotlinx.coroutines.launch

/**
 * 整理页：扫描/取消、重复组（标记最佳/保留最佳）、模糊废片、旧截图、大视频，
 * 以及跨分类的清理建议多选批量删除。
 */
class OrganizerFragment : Fragment() {

    private var binding: FragmentOrganizeBinding? = null
    private val viewModel: OrganizerViewModel by viewModels()
    private val galleryViewModel: GalleryViewModel by activityViewModels()
    private lateinit var adapter: OrganizerAdapter
    private var currentState = OrganizerUiState()
    private var lastError: String? = null
    private var lastScanNotice: String? = null
    private var lastRowsSignature: Int = 0
    private val collapsedSections = HashSet<String>()
    private var organizerExpanded = true
    private val uiPrefs: SharedPreferences by lazy {
        requireContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    }

    /** 人物详情页可能改名/改派并已刷新缓存，返回后重新读取。 */
    private val personDetailLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) {
        viewModel.loadCached()
        galleryViewModel.notifyOrganizerCacheChanged()
    }

    private fun toggleOrganizerBody() {
        organizerExpanded = !organizerExpanded
        val binding = binding ?: return
        binding.scanStatus.isVisible = organizerExpanded
        binding.scanProgress.isVisible = organizerExpanded && currentState.scanning
        binding.scanControls.isVisible = organizerExpanded
        binding.btnOrganizerToggle.rotation = if (organizerExpanded) 180f else 0f
        binding.btnOrganizerToggle.contentDescription =
            if (organizerExpanded) "隐藏智能整理" else "展开智能整理"
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val saved = savedInstanceState?.getStringArrayList(STATE_COLLAPSED_SECTIONS)
        if (saved != null) {
            collapsedSections.addAll(saved)
        } else {
            // 默认全部收起；只恢复用户主动展开过的分区（SharedPreferences）。
            collapsedSections.addAll(DEFAULT_SECTIONS)
            val expanded = uiPrefs.getStringSet(KEY_EXPANDED_SECTIONS, emptySet())
                ?: emptySet()
            collapsedSections.removeAll(expanded)
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putStringArrayList(STATE_COLLAPSED_SECTIONS, ArrayList(collapsedSections))
    }

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?
    ): View {
        val binding = FragmentOrganizeBinding.inflate(inflater, container, false)
        this.binding = binding
        return binding.root
    }

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        val binding = binding ?: return
        setupRecycler(binding)
        binding.quickScanButton.setOnClickListener { onQuickScan() }
        binding.scanButton.setOnClickListener { onDeepScan() }
        binding.btnOrganizerToggle.setOnClickListener { toggleOrganizerBody() }
        binding.cancelScanButton.setOnClickListener { viewModel.cancelScan() }
        binding.deleteSelectedButton.setOnClickListener { confirmDeleteSelected() }
        observeState()
        observeRefreshEvents()
        binding.recycler.post { updateStickyHeader() }
    }

    override fun onDestroyView() {
        binding?.recycler?.adapter = null
        binding = null
        super.onDestroyView()
    }

    private fun setupRecycler(binding: FragmentOrganizeBinding) {
        adapter = OrganizerAdapter(
            onToggleCleanup = { id -> viewModel.toggleCleanupSelection(id) },
            onKeepBest = { row -> confirmKeepBest(row) },
            onOpenGroup = { row, index ->
                if (row.items.isNotEmpty()) {
                    ViewerLauncher.open(requireContext(), row.items, index)
                }
            },
            onOpenMedia = { item -> ViewerLauncher.open(requireContext(), listOf(item), 0) },
            onOpenPerson = { row -> openPersonDetail(row) },
            onOpenPersonPhoto = { row, index ->
                if (row.items.isNotEmpty()) {
                    ViewerLauncher.open(requireContext(), row.items, index)
                }
            },
            onRenamePerson = { row -> showRenamePersonDialog(row) },
            onToggleSection = { section -> toggleSection(section) }
        )
        binding.recycler.layoutManager = LinearLayoutManager(requireContext())
        binding.recycler.adapter = adapter
        binding.recycler.setHasFixedSize(false)
        binding.recycler.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
                updateStickyHeader()
            }
        })
    }

    private fun observeState() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                var wasScanning = false
                viewModel.state.collect { state ->
                    // 扫描从运行变为结束时，相册页的智能相册需要刷新。
                    if (wasScanning && !state.scanning && state.result != null) {
                        galleryViewModel.notifyOrganizerCacheChanged()
                    }
                    wasScanning = state.scanning
                    currentState = state
                    render(state)
                }
            }
        }
    }

    private fun observeRefreshEvents() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                galleryViewModel.refreshEvents.collect {
                    viewModel.onMediaChanged()
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // 渲染
    // ---------------------------------------------------------------------

    private fun render(state: OrganizerUiState) {
        val binding = binding ?: return
        // 扫描进度每 25 张就更新一次；只有结果/人物/选择/媒体映射变化时才重建列表。
        val rowsSignature = System.identityHashCode(state.result) * 31 +
            System.identityHashCode(state.people) * 13 +
            state.selectedCleanupIds.hashCode() * 17 +
            state.itemMap.size * 7 +
            collapsedSections.hashCode()
        if (rowsSignature != lastRowsSignature) {
            lastRowsSignature = rowsSignature
            adapter.submitList(buildRows(state)) { updateStickyHeader() }
        }
        renderProgress(state)
        renderSelection(state)

        val showEmpty = state.result == null && state.people.isEmpty() &&
            !state.loading && !state.scanning
        binding.emptyView.isVisible = showEmpty
        binding.loadingProgress.isVisible =
            state.loading && state.result == null && state.people.isEmpty()
        binding.recycler.isVisible = !showEmpty

        val error = state.error
        if (error != null && error != lastError) {
            lastError = error
            Snackbar.make(binding.root, error, Snackbar.LENGTH_LONG)
                .setAction(R.string.action_retry) { viewModel.loadCached() }
                .show()
        } else if (error == null) {
            lastError = null
        }

        val notice = state.scanNotice
        if (notice != null && notice != lastScanNotice) {
            lastScanNotice = notice
            Snackbar.make(binding.root, notice, Snackbar.LENGTH_LONG).show()
        } else if (notice == null) {
            lastScanNotice = null
        }
    }

    private fun renderProgress(state: OrganizerUiState) {
        val binding = binding ?: return
        val progress = state.progress
        binding.scanButton.text = getString(
            if (state.deepScanBaseline) {
                R.string.organize_scan_deep_continue
            } else {
                R.string.organize_scan_deep
            }
        )
        if (state.scanning) {
            binding.scanProgress.isVisible = organizerExpanded
            binding.scanButton.isEnabled = false
            binding.quickScanButton.isEnabled = false
            binding.cancelScanButton.isVisible = true
            val total = progress?.total ?: -1
            if (progress != null && total > 0) {
                binding.scanProgress.isIndeterminate = false
                binding.scanProgress.max = total
                binding.scanProgress.setProgressCompat(progress.processed.coerceIn(0, total), true)
                binding.scanStatus.text = "${progress.message}（${progress.processed}/$total）"
            } else {
                binding.scanProgress.isIndeterminate = true
                binding.scanStatus.text = progress?.message ?: getString(R.string.organize_scanning)
            }
        } else {
            binding.scanProgress.isVisible = false
            binding.scanButton.isEnabled = true
            binding.quickScanButton.isEnabled = true
            binding.cancelScanButton.isVisible = false
            binding.scanStatus.text = when {
                state.cancelled -> getString(R.string.organize_cancelled)
                state.deepScanBaseline -> getString(R.string.organize_scan_hint_continue)
                state.result != null -> getString(R.string.organize_done)
                else -> getString(R.string.organize_scan_hint)
            }
        }
        binding.lastScan.text = state.result?.let { result ->
            if (result.scanMode == OrganizerScanMode.INCREMENTAL.name ||
                result.scanMode == OrganizerScanMode.QUICK_INCREMENTAL.name
            ) {
                getString(
                    R.string.organize_last_scan_continued,
                    Formatters.dateTime(result.scannedAt),
                    result.totalScanned
                )
            } else {
                getString(
                    R.string.organize_last_scan,
                    Formatters.dateTime(result.scannedAt),
                    result.totalScanned
                )
            }
        } ?: ""
    }

    private fun renderSelection(state: OrganizerUiState) {
        val binding = binding ?: return
        val count = state.selectedCleanupIds.size
        binding.selectionBar.isVisible = count > 0
        binding.selectionCount.text = getString(R.string.organize_selected_count, count)
    }

    private fun buildRows(state: OrganizerUiState): List<OrganizerRow> {
        val result = state.result
        if (result == null && state.people.isEmpty()) return emptyList()
        val rows = ArrayList<OrganizerRow>()
        if (result != null) {
            val groups = result.duplicateGroups
            addSectionHeader(rows, SECTION_DUPLICATES, "重复照片 · ${groups.size} 组")
            if (!collapsedSections.contains(SECTION_DUPLICATES)) {
                if (groups.isEmpty()) {
                    rows.add(OrganizerRow.Hint("没有发现重复照片"))
                } else {
                    for (group in groups) {
                        val items = group.mediaIds.mapNotNull { state.itemMap[it] }
                        rows.add(OrganizerRow.Duplicate(group, items))
                    }
                }
            }
        }

        addSectionHeader(
            rows,
            SECTION_PEOPLE,
            getString(R.string.organize_people_count, state.people.size)
        )
        if (!collapsedSections.contains(SECTION_PEOPLE)) {
            if (state.people.isEmpty()) {
                val hintRes = when {
                    result == null -> R.string.organize_people_empty_scan
                    result.scanMode == OrganizerScanMode.QUICK.name ||
                        result.scanMode == OrganizerScanMode.QUICK_INCREMENTAL.name ->
                        R.string.organize_people_empty_quick
                    else -> R.string.organize_people_empty
                }
                rows.add(OrganizerRow.Hint(getString(hintRes)))
            } else {
                for (person in state.people.sortedBy { it.id }) {
                    val orderedIds = person.mediaIds + person.externalMediaUris.map {
                        ExternalMedia.stableId(it)
                    }
                    val items = orderedIds.mapNotNull { state.itemMap[it] }
                    rows.add(
                        OrganizerRow.Person(
                            personId = person.id,
                            name = person.name,
                            mediaIds = person.mediaIds,
                            photoCount = person.photoCount,
                            items = items
                        )
                    )
                }
            }
        }

        if (result != null) {
            addCleanupSection(
                rows, state, CleanupReason.BLURRY, SECTION_BLURRY,
                "模糊废片", "疑似对焦失败或运动模糊的照片"
            )
            addCleanupSection(
                rows, state, CleanupReason.OLD_SCREENSHOT, SECTION_OLD_SCREENSHOTS,
                "旧截图", "30 天以上、可能已无用的截图"
            )
            addCleanupSection(
                rows, state, CleanupReason.LARGE_VIDEO, SECTION_LARGE_VIDEOS,
                "大视频", "超过 200MB 的视频，可考虑转存或删除"
            )
        }
        return rows
    }

    private fun addSectionHeader(
        rows: MutableList<OrganizerRow>,
        section: String,
        title: String
    ) {
        rows.add(OrganizerRow.Header(section, title, collapsedSections.contains(section)))
    }

    private fun toggleSection(section: String) {
        if (!collapsedSections.add(section)) collapsedSections.remove(section)
        // 记住“用户主动展开”的分区；未记录的一律按默认收起处理。
        val expanded = DEFAULT_SECTIONS.filterNot(collapsedSections::contains).toSet()
        uiPrefs.edit().putStringSet(KEY_EXPANDED_SECTIONS, expanded).apply()
        lastRowsSignature = 0
        adapter.submitList(buildRows(currentState)) { updateStickyHeader() }
    }

    private fun addCleanupSection(
        rows: MutableList<OrganizerRow>,
        state: OrganizerUiState,
        reason: CleanupReason,
        section: String,
        title: String,
        hint: String
    ) {
        val result = state.result ?: return
        val suggestions = result.cleanup.filter { it.reason == reason }
        addSectionHeader(rows, section, "$title · ${suggestions.size} 项")
        if (collapsedSections.contains(section)) return
        if (suggestions.isEmpty()) {
            rows.add(OrganizerRow.Hint(hint))
            return
        }
        for (suggestion in suggestions) {
            rows.add(
                OrganizerRow.Cleanup(
                    suggestion = suggestion,
                    item = state.itemMap[suggestion.mediaId],
                    checked = state.selectedCleanupIds.contains(suggestion.mediaId)
                )
            )
        }
    }

    // ---------------------------------------------------------------------
    // 操作
    // ---------------------------------------------------------------------

    /**
     * 快速扫描：首次使用轻量全量分析，之后只处理新增/变化照片。
     * 是否有历史结果由当前缓存判断，底层在缺少基线时会自动回退。
     */
    private fun onQuickScan() {
        val mode = if (currentState.result == null && !currentState.deepScanBaseline) {
            OrganizerScanMode.QUICK
        } else {
            OrganizerScanMode.QUICK_INCREMENTAL
        }
        viewModel.scan(mode)
    }

    /** 深度扫描：未建立人脸基线时完整分析，完成后自动变为只处理新增/变化照片的续扫。 */
    private fun onDeepScan() {
        val mode = if (currentState.deepScanBaseline) {
            OrganizerScanMode.INCREMENTAL
        } else {
            OrganizerScanMode.DEEP
        }
        viewModel.scan(mode)
    }

    /**
     * 顶部吸顶标题：滚动后显示当前分区标题，完全回到顶部时隐藏。
     * 覆盖层不拦截触摸，列表本身仍可正常点按。
     */
    private fun updateStickyHeader() {
        val binding = binding ?: return
        val layoutManager = binding.recycler.layoutManager as? LinearLayoutManager
        if (layoutManager == null) {
            binding.stickyHeader.isVisible = false
            return
        }
        val first = layoutManager.findFirstVisibleItemPosition()
        if (first == RecyclerView.NO_POSITION ||
            binding.recycler.computeVerticalScrollOffset() <= 0
        ) {
            binding.stickyHeader.isVisible = false
            return
        }
        var header: OrganizerRow.Header? = null
        var index = first
        while (index >= 0) {
            val row = adapter.currentList.getOrNull(index)
            if (row is OrganizerRow.Header) {
                header = row
                break
            }
            index--
        }
        if (header == null) {
            binding.stickyHeader.isVisible = false
            return
        }
        binding.stickyHeader.text = header.title
        binding.stickyHeader.isVisible = true
    }

    private fun openPersonDetail(row: OrganizerRow.Person) {
        try {
            personDetailLauncher.launch(
                PersonDetailActivity.intent(requireContext(), row.personId)
            )
        } catch (e: Exception) {
            binding?.root?.let {
                Snackbar.make(it, "无法打开人物详情", Snackbar.LENGTH_LONG).show()
            }
        }
    }

    private fun showRenamePersonDialog(row: OrganizerRow.Person) {
        val density = resources.displayMetrics.density
        val input = EditText(requireContext()).apply {
            setText(row.name)
            setSelection(text.length)
            hint = getString(R.string.organize_person_rename_hint)
            setSingleLine()
            setPadding(
                (24 * density).toInt(),
                (8 * density).toInt(),
                (24 * density).toInt(),
                (8 * density).toInt()
            )
        }
        MaterialAlertDialogBuilder(requireContext())
            .setTitle(R.string.organize_person_rename_title)
            .setView(input)
            .setPositiveButton(R.string.action_save) { _, _ ->
                viewModel.renamePerson(row.personId, input.text.toString()) { success ->
                    val root = binding?.root ?: return@renamePerson
                    if (success) {
                        Snackbar.make(
                            root,
                            R.string.organize_person_renamed,
                            Snackbar.LENGTH_SHORT
                        ).show()
                        galleryViewModel.notifyOrganizerCacheChanged()
                    } else {
                        Snackbar.make(
                            root,
                            R.string.organize_person_rename_failed,
                            Snackbar.LENGTH_LONG
                        ).show()
                    }
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun confirmKeepBest(row: OrganizerRow.Duplicate) {
        val nonBestIds = row.group.mediaIds.filter { it != row.group.bestMediaId }
        val items = nonBestIds.mapNotNull { currentState.itemMap[it] }
        if (items.isEmpty()) {
            Snackbar.make(binding?.root ?: return, "没有可删除的同组照片", Snackbar.LENGTH_SHORT).show()
            return
        }
        val missing = nonBestIds.size - items.size
        val message = getString(R.string.organize_keep_best_confirm, nonBestIds.size) +
            if (missing > 0) "\n其中 $missing 张当前不可访问。" else ""
        MaterialAlertDialogBuilder(requireContext())
            .setTitle(R.string.organize_keep_best)
            .setMessage(message)
            .setPositiveButton(R.string.action_delete) { _, _ ->
                (activity as? GalleryActivity)?.requestDelete(items) { success ->
                    if (success) {
                        // 只移除真正成功发起删除（有可用 Uri）的媒体，避免缓存与磁盘不一致。
                        viewModel.removeMediaIds(items.map { it.id }.toSet())
                        galleryViewModel.notifyOrganizerCacheChanged()
                    }
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun confirmDeleteSelected() {
        val ids = currentState.selectedCleanupIds
        if (ids.isEmpty()) return
        val items = currentState.itemMap.values.filter { ids.contains(it.id) }
        if (items.isEmpty()) {
            Snackbar.make(binding?.root ?: return, "所选媒体不可访问", Snackbar.LENGTH_SHORT).show()
            return
        }
        val message = getString(R.string.organize_delete_confirm, items.size)
        MaterialAlertDialogBuilder(requireContext())
            .setTitle(R.string.organize_delete_selected)
            .setMessage(message)
            .setPositiveButton(R.string.action_delete) { _, _ ->
                (activity as? GalleryActivity)?.requestDelete(items) { success ->
                    if (success) {
                        viewModel.removeMediaIds(items.map { it.id }.toSet())
                        viewModel.clearCleanupSelection()
                        galleryViewModel.notifyOrganizerCacheChanged()
                    }
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    companion object {
        private const val TAG = "OrganizerFragment"
        private const val STATE_COLLAPSED_SECTIONS = "organizer_collapsed_sections"
        private const val PREFS_NAME = "organizer_ui"
        private const val KEY_EXPANDED_SECTIONS = "expanded_sections"
        private const val SECTION_DUPLICATES = "duplicates"
        private const val SECTION_PEOPLE = "people"
        private const val SECTION_BLURRY = "blurry"
        private const val SECTION_OLD_SCREENSHOTS = "old_screenshots"
        private const val SECTION_LARGE_VIDEOS = "large_videos"

        /** 首次进入及扫描完成后的默认状态：全部收起。 */
        private val DEFAULT_SECTIONS = listOf(
            SECTION_DUPLICATES,
            SECTION_PEOPLE,
            SECTION_BLURRY,
            SECTION_OLD_SCREENSHOTS,
            SECTION_LARGE_VIDEOS
        )
    }
}
