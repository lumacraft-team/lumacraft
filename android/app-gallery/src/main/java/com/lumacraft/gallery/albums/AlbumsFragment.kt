package com.lumacraft.gallery.albums

import android.os.Build
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.core.view.isVisible
import androidx.fragment.app.Fragment
import androidx.fragment.app.activityViewModels
import androidx.fragment.app.viewModels
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.data.GalleryViewModel
import com.lumacraft.gallery.databinding.FragmentAlbumsBinding
import com.lumacraft.gallery.sync.SyncActivity
import com.lumacraft.gallery.util.GridColumns
import com.lumacraft.shared.organize.SmartAlbum
import kotlinx.coroutines.launch

/**
 * 相册页：分类入口（收藏/视频/回收站）、智能相册、系统 bucket。
 * 点击卡片进入 [AlbumDetailActivity]。
 */
class AlbumsFragment : Fragment() {

    private var binding: FragmentAlbumsBinding? = null
    private val viewModel: AlbumsViewModel by viewModels()
    private val galleryViewModel: GalleryViewModel by activityViewModels()
    private lateinit var adapter: AlbumsAdapter
    private var lastShownError: String? = null
    private var smartAlbums: List<SmartAlbum> = emptyList()

    override fun onCreateView(
        inflater: LayoutInflater,
        container: ViewGroup?,
        savedInstanceState: Bundle?
    ): View {
        val binding = FragmentAlbumsBinding.inflate(inflater, container, false)
        this.binding = binding
        return binding.root
    }

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        val binding = binding ?: return
        setupRecycler(binding)
        binding.swipeRefresh.setColorSchemeColors(
            requireContext().getColor(com.lumacraft.gallery.R.color.accent_teal),
            requireContext().getColor(com.lumacraft.gallery.R.color.accent_purple)
        )
        binding.swipeRefresh.setOnRefreshListener { viewModel.load() }
        binding.btnAlbumWheel.setOnClickListener { showAlbumWheel() }
        binding.btnPhoneSync.setOnClickListener { openPhoneSync() }
        observeState()
        observeRefreshEvents()
        observeOrganizerCacheEvents()
    }

    private fun showAlbumWheel() {
        if (smartAlbums.isEmpty()) return
        AlbumWheelDialog(requireContext(), smartAlbums) { album ->
            try {
                startActivity(
                    AlbumDetailActivity.intentForIds(
                        requireContext(),
                        album.mediaIds,
                        album.title
                    )
                )
            } catch (e: Exception) {
                binding?.root?.let {
                    Snackbar.make(it, "无法打开相册", Snackbar.LENGTH_LONG).show()
                }
            }
        }.show()
    }

    private fun openPhoneSync() {
        try {
            startActivity(android.content.Intent(requireContext(), SyncActivity::class.java))
        } catch (e: Exception) {
            binding?.root?.let {
                Snackbar.make(it, "无法打开手机同步", Snackbar.LENGTH_LONG).show()
            }
        }
    }

    override fun onDestroyView() {
        binding?.recycler?.adapter = null
        binding = null
        super.onDestroyView()
    }

    private fun setupRecycler(binding: FragmentAlbumsBinding) {
        adapter = AlbumsAdapter { entry -> openEntry(entry) }
        val columns = GridColumns.albums(requireContext())
        val layoutManager = GridLayoutManager(requireContext(), columns)
        layoutManager.spanSizeLookup = object : GridLayoutManager.SpanSizeLookup() {
            override fun getSpanSize(position: Int): Int = when (adapter.getItemViewType(position)) {
                AlbumsAdapter.VIEW_TYPE_CARD -> 1
                else -> columns
            }
        }
        binding.recycler.layoutManager = layoutManager
        binding.recycler.adapter = adapter
    }

    private fun observeState() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                viewModel.state.collect { state ->
                    val binding = binding ?: return@collect
                    smartAlbums = state.smartAlbums.map { it.album }
                    binding.btnAlbumWheel.isVisible = smartAlbums.isNotEmpty()
                    adapter.submitList(buildRows(state))
                    binding.loadingProgress.isVisible = state.loading && state.isEmpty
                    binding.swipeRefresh.isRefreshing = state.loading && !state.isEmpty
                    binding.emptyView.isVisible = state.isEmpty && !state.loading
                    val error = state.error
                    if (error != null && error != lastShownError) {
                        lastShownError = error
                        Snackbar.make(binding.root, error, Snackbar.LENGTH_LONG)
                            .setAction("重试") { viewModel.load() }
                            .show()
                    } else if (error == null) {
                        lastShownError = null
                    }
                }
            }
        }
    }

    private fun observeRefreshEvents() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                galleryViewModel.refreshEvents.collect {
                    viewModel.load()
                }
            }
        }
    }

    private fun observeOrganizerCacheEvents() {
        viewLifecycleOwner.lifecycleScope.launch {
            viewLifecycleOwner.repeatOnLifecycle(Lifecycle.State.STARTED) {
                galleryViewModel.organizerCacheEvents.collect {
                    // 整理页扫描/删除后智能相册会变化，重新读取缓存。
                    viewModel.onOrganizerCacheChanged()
                }
            }
        }
    }

    private fun buildRows(state: AlbumsUiState): List<AlbumGridRow> {
        val rows = ArrayList<AlbumGridRow>()
        rows.add(AlbumGridRow.Header("分类"))
        rows.add(AlbumGridRow.Card(AlbumEntry.SpecialEntry(SpecialKind.FAVORITES)))
        rows.add(AlbumGridRow.Card(AlbumEntry.SpecialEntry(SpecialKind.VIDEOS)))
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            rows.add(AlbumGridRow.Card(AlbumEntry.SpecialEntry(SpecialKind.TRASH)))
        }

        rows.add(AlbumGridRow.Header("智能相册"))
        if (state.smartAlbums.isEmpty()) {
            rows.add(
                AlbumGridRow.Hint(
                    if (state.hasOrganizerCache) {
                        "暂未发现智能相册，可前往「整理」重新扫描"
                    } else {
                        getString(com.lumacraft.gallery.R.string.smart_empty)
                    }
                )
            )
        } else {
            for (card in state.smartAlbums) {
                rows.add(AlbumGridRow.Card(AlbumEntry.SmartEntry(card)))
            }
        }

        rows.add(AlbumGridRow.Header("系统相册"))
        if (state.buckets.isEmpty()) {
            rows.add(AlbumGridRow.Hint(getString(com.lumacraft.gallery.R.string.system_albums_empty)))
        } else {
            for (bucket in state.buckets) {
                rows.add(
                    AlbumGridRow.Card(
                        AlbumEntry.BucketEntry(
                            bucketId = bucket.id,
                            name = bucket.name,
                            count = bucket.count,
                            coverUri = bucket.coverUri
                        )
                    )
                )
            }
        }
        return rows
    }

    private fun openEntry(entry: AlbumEntry) {
        val context = context ?: return
        val intent = when (entry) {
            is AlbumEntry.BucketEntry ->
                AlbumDetailActivity.intentForBucket(context, entry.bucketId, entry.name)
            is AlbumEntry.SmartEntry ->
                AlbumDetailActivity.intentForIds(context, entry.album.mediaIds, entry.title)
            is AlbumEntry.SpecialEntry -> when (entry.specialKind) {
                SpecialKind.FAVORITES -> AlbumDetailActivity.intentForFavorites(context)
                SpecialKind.VIDEOS -> AlbumDetailActivity.intentForVideos(context)
                SpecialKind.TRASH -> AlbumDetailActivity.intentForTrash(context)
            }
        }
        try {
            startActivity(intent)
        } catch (e: Exception) {
            Snackbar.make(binding?.root ?: return, "无法打开相册", Snackbar.LENGTH_LONG).show()
        }
    }

    companion object {
        private const val GRID_SPAN = 3
    }
}
