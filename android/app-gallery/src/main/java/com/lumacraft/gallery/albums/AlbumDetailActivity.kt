package com.lumacraft.gallery.albums

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.Bundle
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.gallery.data.TimelinePager
import com.lumacraft.gallery.databinding.ActivityAlbumDetailBinding
import com.lumacraft.gallery.util.GridColumns
import com.lumacraft.gallery.util.ViewerLauncher
import com.lumacraft.shared.media.MediaStoreRepository
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * 相册详情：系统 bucket / 收藏 / 视频 / 回收站 / 智能相册（id 列表）。
 *
 * 统一用 4 列网格 + 分页加载；id 模式一次性解析（智能相册 id 最多 5000 个，
 * 已在 shared AutoOrganizer 中限制），其余模式滚动分页。
 */
class AlbumDetailActivity : AppCompatActivity() {

    private lateinit var binding: ActivityAlbumDetailBinding
    private lateinit var adapter: AlbumMediaAdapter
    private val source: GalleryMediaSource by lazy { GalleryMediaSource(this) }
    private val repository: MediaStoreRepository by lazy { MediaStoreRepository(this) }

    private var mode: Mode = Mode.IDS
    private var bucketId: Long = 0L
    private var ids: LongArray = LongArray(0)

    private val items = ArrayList<MediaItem>()
    private val seenUris = HashSet<String>()
    private var pager: TimelinePager? = null
    private var trashOffset = 0
    private var hasMore = true
    private var loading = false
    private var loadJob: Job? = null
    private lateinit var layoutManager: GridLayoutManager

    /** 查看器返回 RESULT_OK 表示发生了删除，重新加载当前相册。 */
    private val viewerLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == Activity.RESULT_OK) {
            loadFirstPage()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityAlbumDetailBinding.inflate(layoutInflater)
        setContentView(binding.root)

        mode = try {
            Mode.valueOf(intent.getStringExtra(EXTRA_MODE) ?: Mode.IDS.name)
        } catch (e: Exception) {
            Mode.IDS
        }
        bucketId = intent.getLongExtra(EXTRA_BUCKET_ID, 0L)
        ids = intent.getLongArrayExtra(EXTRA_IDS) ?: LongArray(0)
        binding.toolbar.title = intent.getStringExtra(EXTRA_TITLE) ?: "相册"
        binding.toolbar.setNavigationOnClickListener { finish() }

        setupRecycler()
        loadFirstPage()
    }

    private fun setupRecycler() {
        adapter = AlbumMediaAdapter { item ->
            val index = items.indexOfFirst { it.uri == item.uri }.coerceAtLeast(0)
            val intent = ViewerLauncher.createIntent(
                this,
                items.map { it.uri },
                index,
                item.displayName ?: ""
            )
            if (intent != null) {
                try {
                    viewerLauncher.launch(intent)
                } catch (e: Exception) {
                    Snackbar.make(binding.root, "无法打开查看器", Snackbar.LENGTH_LONG).show()
                }
            }
        }
        layoutManager = GridLayoutManager(this, GridColumns.albumDetail(this))
        binding.recycler.layoutManager = layoutManager
        binding.recycler.adapter = adapter
        binding.recycler.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
                if (dy <= 0) return
                val last = layoutManager.findLastVisibleItemPosition()
                if (last >= adapter.itemCount - PREFETCH_DISTANCE) {
                    loadMore()
                }
            }
        })
    }

    private fun loadFirstPage() {
        loadJob?.cancel()
        items.clear()
        seenUris.clear()
        trashOffset = 0
        hasMore = true
        loading = false
        renderLoading(true)
        if (mode == Mode.IDS) {
            loadIds()
        } else {
            pager = when (mode) {
                Mode.BUCKET -> TimelinePager(
                    source,
                    GalleryMediaSource.Filter(),
                    bucketId = bucketId
                )
                Mode.FAVORITES -> TimelinePager(
                    source,
                    GalleryMediaSource.Filter(GalleryMediaSource.Type.FAVORITES)
                )
                Mode.VIDEOS -> TimelinePager(
                    source,
                    GalleryMediaSource.Filter(GalleryMediaSource.Type.VIDEOS)
                )
                else -> null
            }
            loadNextPage()
        }
    }

    private fun loadIds() {
        loading = true
        loadJob = lifecycleScope.launch {
            try {
                val map = withContext(Dispatchers.IO) { source.queryByIds(ids.toList()) }
                val ordered = ArrayList<MediaItem>(map.size)
                for (id in ids) {
                    val item = map[id] ?: continue
                    if (seenUris.add(item.uri)) ordered.add(item)
                }
                items.addAll(ordered)
                hasMore = false
                loading = false
                submit()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                loading = false
                submit()
                showError(e.message ?: "加载失败")
            }
        }
    }

    private fun loadNextPage() {
        if (loading || !hasMore) return
        loading = true
        loadJob = lifecycleScope.launch {
            try {
                val page = if (mode == Mode.TRASH) {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                        repository.queryTrashPage(trashOffset, PAGE_SIZE)
                    } else {
                        emptyList()
                    }
                } else {
                    pager?.loadNext(PAGE_SIZE) ?: emptyList()
                }
                val newItems = page.filter { seenUris.add(it.uri) }
                items.addAll(newItems)
                if (mode == Mode.TRASH) trashOffset += page.size
                hasMore = page.size >= PAGE_SIZE
                loading = false
                submit()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                loading = false
                submit()
                showError(e.message ?: "加载失败")
            }
        }
    }

    private fun loadMore() {
        if (loading || !hasMore || mode == Mode.IDS) return
        loadNextPage()
    }

    private fun submit() {
        adapter.submitList(items.toList())
        renderLoading(false)
    }

    private fun renderLoading(isLoading: Boolean) {
        binding.loadingProgress.visibility =
            if (isLoading) android.view.View.VISIBLE else android.view.View.GONE
        val empty = items.isEmpty() && !isLoading
        binding.emptyView.visibility = if (empty) android.view.View.VISIBLE else android.view.View.GONE
    }

    private fun showError(message: String) {
        Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG)
            .setAction("重试") { loadFirstPage() }
            .show()
    }

    companion object {
        private const val GRID_SPAN = 4
        private const val PAGE_SIZE = 120
        private const val PREFETCH_DISTANCE = 24
        private const val EXTRA_MODE = "com.lumacraft.gallery.extra.ALBUM_MODE"
        private const val EXTRA_TITLE = "com.lumacraft.gallery.extra.ALBUM_TITLE"
        private const val EXTRA_BUCKET_ID = "com.lumacraft.gallery.extra.ALBUM_BUCKET_ID"
        private const val EXTRA_IDS = "com.lumacraft.gallery.extra.ALBUM_IDS"

        private enum class Mode { BUCKET, FAVORITES, VIDEOS, TRASH, IDS }

        fun intentForBucket(context: Context, bucketId: Long, title: String): Intent =
            baseIntent(context, Mode.BUCKET, title).apply {
                putExtra(EXTRA_BUCKET_ID, bucketId)
            }

        fun intentForIds(context: Context, ids: List<Long>, title: String): Intent =
            baseIntent(context, Mode.IDS, title).apply {
                putExtra(EXTRA_IDS, ids.toLongArray())
            }

        fun intentForFavorites(context: Context): Intent =
            baseIntent(context, Mode.FAVORITES, "收藏")

        fun intentForVideos(context: Context): Intent =
            baseIntent(context, Mode.VIDEOS, "视频")

        fun intentForTrash(context: Context): Intent =
            baseIntent(context, Mode.TRASH, "回收站")

        private fun baseIntent(context: Context, mode: Mode, title: String): Intent =
            Intent(context, AlbumDetailActivity::class.java).apply {
                putExtra(EXTRA_MODE, mode.name)
                putExtra(EXTRA_TITLE, title)
            }
    }
}
