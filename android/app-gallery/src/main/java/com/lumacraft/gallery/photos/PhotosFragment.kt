package com.lumacraft.gallery.photos

import android.os.Bundle
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.core.view.isVisible
import androidx.core.widget.doAfterTextChanged
import androidx.fragment.app.Fragment
import androidx.fragment.app.activityViewModels
import androidx.fragment.app.viewModels
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.GalleryActivity
import com.lumacraft.gallery.R
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.gallery.data.GalleryViewModel
import com.lumacraft.gallery.databinding.FragmentPhotosBinding
import com.lumacraft.gallery.util.GridColumns
import kotlinx.coroutines.launch

/**
 * 照片时间线页：搜索/筛选、日期分组网格、长按多选、下拉刷新、滚动分页。
 */
class PhotosFragment : Fragment() {

    private var binding: FragmentPhotosBinding? = null
    private val viewModel: PhotosViewModel by viewModels()
    private val galleryViewModel: GalleryViewModel by activityViewModels()
    private lateinit var adapter: TimelineAdapter
    private var layoutManager: GridLayoutManager? = null
    private var currentState = PhotosUiState()
    private var suppressChipCallback = false
    private var lastShownError: String? = null
    private var pendingAnchorKey: String? = null

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?
    ): View {
        val binding = FragmentPhotosBinding.inflate(inflater, container, false)
        this.binding = binding
        return binding.root
    }

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        val binding = binding ?: return
        setupRecycler(binding)
        setupSearch(binding)
        setupFilterChips(binding)
        setupSelectionBar(binding)
        setupSwipeRefresh(binding)
        // 首次创建时主动加载；旋转/切页重建时 ViewModel 已有数据则不重复请求。
        if (viewModel.state.value.rows.isEmpty() && !viewModel.state.value.loading) {
            viewModel.refresh()
        }
        observeState()
        observeSelection()
        observeRefreshEvents()
        binding.recycler.post { updateStickyHeader() }
    }

    override fun onDestroyView() {
        binding?.recycler?.adapter = null
        binding = null
        super.onDestroyView()
    }

    // ---------------------------------------------------------------------
    // 初始化
    // ---------------------------------------------------------------------

    private fun setupRecycler(binding: FragmentPhotosBinding) {
        adapter = TimelineAdapter(
            onClick = { row -> handleMediaClick(row) },
            onLongClick = { row -> enterSelection(row) }
        )
        val columns = GridColumns.photos(requireContext())
        val manager = GridLayoutManager(requireContext(), columns)
        manager.spanSizeLookup = object : GridLayoutManager.SpanSizeLookup() {
            override fun getSpanSize(position: Int): Int =
                if (adapter.getItemViewType(position) == TimelineAdapter.VIEW_TYPE_HEADER) {
                    columns
                } else {
                    1
                }
        }
        layoutManager = manager
        binding.recycler.layoutManager = manager
        binding.recycler.adapter = adapter
        binding.recycler.setHasFixedSize(false)
        binding.recycler.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
                updateStickyHeader()
                if (dy <= 0) return
                val lastVisible = manager.findLastVisibleItemPosition()
                if (lastVisible >= adapter.itemCount - PREFETCH_DISTANCE) {
                    viewModel.loadMore()
                }
            }
        })
    }

    private fun setupSearch(binding: FragmentPhotosBinding) {
        binding.searchInput.setText(viewModel.state.value.query)
        binding.searchInput.doAfterTextChanged { text ->
            val value = text?.toString() ?: ""
            if (value != viewModel.state.value.query) {
                // 筛选条件变化后旧的选中项可能不再可见，先清空多选。
                galleryViewModel.clearSelection()
            }
            viewModel.setQuery(value)
        }
    }

    private fun setupFilterChips(binding: FragmentPhotosBinding) {
        binding.filterChips.setOnCheckedStateChangeListener { _, checkedIds ->
            if (suppressChipCallback) return@setOnCheckedStateChangeListener
            val type = when (checkedIds.firstOrNull()) {
                R.id.chipImages -> GalleryMediaSource.Type.IMAGES
                R.id.chipVideos -> GalleryMediaSource.Type.VIDEOS
                R.id.chipFavorites -> GalleryMediaSource.Type.FAVORITES
                else -> GalleryMediaSource.Type.ALL
            }
            if (type != viewModel.state.value.type) {
                galleryViewModel.clearSelection()
            }
            viewModel.setType(type)
        }
    }

    private fun setupSelectionBar(binding: FragmentPhotosBinding) {
        binding.selectionClose.setOnClickListener { galleryViewModel.clearSelection() }
        binding.selectionShare.setOnClickListener {
            val items = galleryViewModel.selectedItems()
            if (items.isNotEmpty()) (activity as? GalleryActivity)?.shareItems(items)
        }
        binding.selectionFavorite.setOnClickListener {
            val items = galleryViewModel.selectedItems()
            if (items.isEmpty()) return@setOnClickListener
            (activity as? GalleryActivity)?.setFavoriteAction(items, true) { success ->
                if (success) {
                    galleryViewModel.clearSelection()
                    viewModel.refresh()
                }
            }
        }
        binding.selectionBatch.setOnClickListener {
            val items = galleryViewModel.selectedItems()
            if (items.isEmpty()) return@setOnClickListener
            (activity as? GalleryActivity)?.openBatchExport(items)
        }
        binding.selectionDelete.setOnClickListener {
            val items = galleryViewModel.selectedItems()
            if (items.isEmpty()) return@setOnClickListener
            confirmDelete(items)
        }
    }

    private fun setupSwipeRefresh(binding: FragmentPhotosBinding) {
        binding.swipeRefresh.setColorSchemeColors(
            requireContext().getColor(R.color.accent_teal),
            requireContext().getColor(R.color.accent_purple)
        )
        binding.swipeRefresh.setOnRefreshListener {
            galleryViewModel.clearSelection()
            viewModel.pullRefresh()
        }
    }

    private fun observeState() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch {
                    viewModel.state.collect { state ->
                        currentState = state
                        render(state)
                    }
                }
            }
        }
    }

    private fun observeSelection() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                galleryViewModel.selection.collect { selection ->
                    adapter.setSelection(selection.keys)
                    renderSelectionBar(selection.size)
                }
            }
        }
    }

    private fun observeRefreshEvents() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                galleryViewModel.refreshEvents.collect {
                    // 记录当前首个可见行，刷新后尽量回到原位置。
                    pendingAnchorKey = firstVisibleRowKey()
                    galleryViewModel.clearSelection()
                    viewModel.onMediaChanged()
                }
            }
        }
    }

    // ---------------------------------------------------------------------
    // 渲染
    // ---------------------------------------------------------------------

    private fun render(state: PhotosUiState) {
        val binding = binding ?: return
        val anchor = pendingAnchorKey
        if (anchor != null && !state.loading) {
            pendingAnchorKey = null
            adapter.submitList(state.rows) {
                scrollToAnchor(anchor)
                updateStickyHeader()
            }
        } else {
            adapter.submitList(state.rows) { updateStickyHeader() }
        }

        val showEmpty = state.rows.isEmpty() && !state.loading
        binding.emptyView.isVisible = showEmpty
        binding.loadingProgress.isVisible = state.loading && state.rows.isEmpty()
        binding.swipeRefresh.isRefreshing = state.refreshing

        if (showEmpty) {
            val error = state.error
            when {
                error != null -> {
                    binding.emptyTitle.text = "加载失败"
                    binding.emptyDesc.text = error
                }
                state.query.isNotBlank() -> {
                    binding.emptyTitle.text = "没有匹配的照片"
                    binding.emptyDesc.text = "换个关键词或筛选条件试试"
                }
                state.type == GalleryMediaSource.Type.FAVORITES -> {
                    binding.emptyTitle.text = "还没有收藏"
                    binding.emptyDesc.text = "在查看器里点击爱心即可收藏"
                }
                state.type == GalleryMediaSource.Type.VIDEOS -> {
                    binding.emptyTitle.text = "还没有视频"
                    binding.emptyDesc.text = "用相机录制的视频会出现在这里"
                }
                else -> {
                    binding.emptyTitle.setText(R.string.empty_photos_title)
                    binding.emptyDesc.setText(R.string.empty_photos_desc)
                }
            }
        }

        // 已有内容时，翻页失败用非阻塞 Snackbar 提示，避免遮住网格。
        val error = state.error
        if (error != null && state.rows.isNotEmpty() && error != lastShownError) {
            lastShownError = error
            Snackbar.make(binding.root, "加载失败：$error", Snackbar.LENGTH_LONG)
                .setAction(R.string.action_retry) { viewModel.refresh() }
                .show()
        } else if (error == null) {
            lastShownError = null
        }

        syncChips(state.type)
    }

    private fun syncChips(type: GalleryMediaSource.Type) {
        val binding = binding ?: return
        val target = when (type) {
            GalleryMediaSource.Type.IMAGES -> R.id.chipImages
            GalleryMediaSource.Type.VIDEOS -> R.id.chipVideos
            GalleryMediaSource.Type.FAVORITES -> R.id.chipFavorites
            else -> R.id.chipAll
        }
        if (binding.filterChips.checkedChipId != target) {
            suppressChipCallback = true
            binding.filterChips.check(target)
            suppressChipCallback = false
        }
    }

    private fun renderSelectionBar(count: Int) {
        val binding = binding ?: return
        binding.selectionBar.isVisible = count > 0
        binding.selectionCount.text = "已选 $count 项"
    }

    /**
     * 顶部吸顶日期标题：滚动后显示当前日期分组，完全回到顶部时隐藏。
     * 覆盖层不拦截触摸；列表滚动到任意位置仍可正常点按。
     */
    private fun updateStickyHeader() {
        val binding = binding ?: return
        val manager = layoutManager ?: return
        val first = manager.findFirstVisibleItemPosition()
        if (first == RecyclerView.NO_POSITION ||
            binding.recycler.computeVerticalScrollOffset() <= 0
        ) {
            binding.stickyHeader.isVisible = false
            return
        }
        var header: TimelineRow.Header? = null
        var index = first
        while (index >= 0) {
            val row = adapter.currentList.getOrNull(index)
            if (row is TimelineRow.Header) {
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

    private fun firstVisibleRowKey(): String? {
        if (binding == null) return null
        val index = layoutManager?.findFirstVisibleItemPosition() ?: return null
        return adapter.currentList.getOrNull(index)?.key
    }

    private fun scrollToAnchor(key: String) {
        if (binding == null) return
        val index = adapter.currentList.indexOfFirst { it.key == key }
        if (index >= 0) {
            layoutManager?.scrollToPositionWithOffset(index, 0)
        }
    }

    // ---------------------------------------------------------------------
    // 交互
    // ---------------------------------------------------------------------

    private fun handleMediaClick(row: TimelineRow.Media) {
        if (galleryViewModel.selection.value.isNotEmpty()) {
            galleryViewModel.toggleSelection(row.item)
            return
        }
        val mediaRows = currentState.rows.filterIsInstance<TimelineRow.Media>()
        val index = mediaRows.indexOfFirst { it.item.uri == row.item.uri }
            .coerceAtLeast(0)
        (activity as? GalleryActivity)?.openViewer(mediaRows.map { it.item }, index)
    }

    private fun enterSelection(row: TimelineRow.Media) {
        binding?.root?.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
        galleryViewModel.toggleSelection(row.item)
    }

    private fun confirmDelete(items: List<com.lumacraft.shared.organize.MediaItem>) {
        MaterialAlertDialogBuilder(requireContext())
            .setTitle("删除所选 ${items.size} 项？")
            .setMessage("系统会弹出确认对话框；删除后媒体可能无法恢复。")
            .setPositiveButton(R.string.action_delete) { _, _ ->
                (activity as? GalleryActivity)?.requestDelete(items) { success ->
                    if (success) {
                        galleryViewModel.clearSelection()
                        viewModel.refresh()
                    }
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    companion object {
        private const val GRID_SPAN = 3
        private const val PREFETCH_DISTANCE = 24
    }
}
