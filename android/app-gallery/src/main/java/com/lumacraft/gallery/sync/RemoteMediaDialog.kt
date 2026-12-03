package com.lumacraft.gallery.sync

import android.app.Activity
import android.app.Dialog
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.util.LruCache
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.widget.ImageView
import android.widget.TextView
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.DialogPcMediaBinding
import com.lumacraft.gallery.databinding.ItemPcMediaBinding
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/** 电脑相册 / 处理结果网格里的一项。kind=folder 表示“处理结果”文件夹入口。 */
data class RemoteMediaItem(
    val kind: String,
    val id: String,
    val name: String,
    val size: Long,
    val isVideo: Boolean = false,
    val modifiedMs: Long = 0L
)

/**
 * 电脑相册浏览器：低清缩略图网格，点图片下载原图；
 * 第一格是「处理结果」文件夹，点进去列出电脑保存的处理结果，同样点击下载。
 */
class RemoteMediaDialog(
    private val activity: Activity,
    private val scope: CoroutineScope,
    private val source: Source,
    private val cacheOnly: Boolean = false
) {

    interface Source {
        suspend fun items(kind: String): List<RemoteMediaItem>
        suspend fun thumb(kind: String, id: String): ByteArray
        fun onDownload(item: RemoteMediaItem)
    }

    private val binding = DialogPcMediaBinding.inflate(LayoutInflater.from(activity))
    private val dialog = Dialog(activity)
    private val thumbCache = LruCache<String, Bitmap>(96)
    private val thumbMutex = Mutex()
    private val thumbJob = SupervisorJob()
    private val thumbScope = CoroutineScope(Dispatchers.IO + thumbJob)
    private val adapter = Adapter()
    private var currentKind = "album"
    private var loadJob: Job? = null

    init {
        dialog.setContentView(binding.root)
        dialog.window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            addFlags(WindowManager.LayoutParams.FLAG_DIM_BEHIND)
            setDimAmount(0.55f)
        }
        binding.pcMediaGrid.layoutManager = GridLayoutManager(activity, columns())
        binding.pcMediaGrid.adapter = adapter
        binding.pcMediaClose.setOnClickListener { dialog.dismiss() }
        binding.pcMediaBack.setOnClickListener { loadItems("album") }
        dialog.setOnDismissListener {
            // 不取消已经在途的缩略图请求：取消会触发共享 P2P 客户端关闭，
            // 表现为“看完相册就断联”。请求很小，让它们在后台自然结束即可。
            thumbCache.evictAll()
        }
    }

    fun show() {
        dialog.show()
        dialog.window?.setLayout(
            (activity.resources.displayMetrics.widthPixels * 0.92f).toInt(),
            WindowManager.LayoutParams.WRAP_CONTENT
        )
        loadItems("album")
    }

    private fun columns(): Int {
        val metrics = activity.resources.displayMetrics
        return if (metrics.widthPixels > metrics.heightPixels) 5 else 3
    }

    private fun loadItems(kind: String) {
        currentKind = kind
        loadJob?.cancel()
        binding.pcMediaTitle.text = activity.getString(
            if (kind == "album") R.string.sync_p2p_album else R.string.pc_media_results_folder
        )
        binding.pcMediaBack.visibility = if (kind == "album") View.GONE else View.VISIBLE
        binding.pcMediaStatus.text = activity.getString(
            if (cacheOnly) R.string.pc_media_cache_only else R.string.pc_media_loading
        )
        adapter.submit(emptyList())
        loadJob = scope.launch {
            val items = try {
                source.items(kind)
            } catch (e: Exception) {
                if (e is kotlinx.coroutines.CancellationException) throw e
                binding.pcMediaStatus.text = e.message
                    ?: activity.getString(R.string.sync_p2p_status_failed, "网络错误")
                return@launch
            }
            val merged = ArrayList<RemoteMediaItem>(items.size + 1)
            if (kind == "album") {
                merged.add(
                    RemoteMediaItem(
                        kind = "folder",
                        id = "",
                        name = activity.getString(R.string.pc_media_results_folder),
                        size = 0L
                    )
                )
            }
            merged.addAll(items)
            adapter.submit(merged)
            binding.pcMediaStatus.text = if (merged.isEmpty()) {
                activity.getString(R.string.pc_media_empty)
            } else if (cacheOnly) {
                activity.getString(R.string.pc_media_cache_only)
            } else {
                activity.getString(R.string.pc_media_tap_download)
            }
        }
    }

    private inner class Adapter : RecyclerView.Adapter<Adapter.Holder>() {
        private var items: List<RemoteMediaItem> = emptyList()

        fun submit(value: List<RemoteMediaItem>) {
            items = value
            notifyDataSetChanged()
        }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
            val itemBinding = ItemPcMediaBinding.inflate(
                LayoutInflater.from(parent.context), parent, false
            )
            return Holder(itemBinding)
        }

        override fun getItemCount(): Int = items.size

        override fun onBindViewHolder(holder: Holder, position: Int) {
            val item = items[position]
            holder.name.text = item.name
            holder.badge.text = when {
                item.kind == "folder" -> "📁"
                item.isVideo -> "▶"
                else -> ""
            }
            holder.thumb.setImageDrawable(null)
            holder.thumb.setBackgroundColor(
                if (item.kind == "folder") holder.itemView.context.getColor(R.color.surface_high)
                else holder.itemView.context.getColor(R.color.surface_variant)
            )
            if (item.kind == "folder" || item.isVideo) {
                return
            }
            loadThumb(item, holder)
        }

        inner class Holder(val binding: ItemPcMediaBinding) :
            RecyclerView.ViewHolder(binding.root) {
            val thumb: ImageView = binding.pcMediaThumb
            val name: TextView = binding.pcMediaName
            val badge: TextView = binding.pcMediaBadge

            init {
                binding.root.setOnClickListener {
                    val position = bindingAdapterPosition
                    if (position == RecyclerView.NO_POSITION) return@setOnClickListener
                    val item = items[position]
                    if (item.kind == "folder") {
                        loadItems("result")
                    } else {
                        source.onDownload(item)
                        dialog.dismiss()
                    }
                }
            }
        }
    }

    private fun loadThumb(item: RemoteMediaItem, holder: Adapter.Holder) {
        val key = "${item.kind}:${item.id}"
        val cached = thumbCache.get(key)
        if (cached != null) {
            holder.thumb.setImageBitmap(cached)
            return
        }
        holder.thumb.tag = key
        thumbScope.launch {
            val bytes = try {
                thumbMutex.withLock { source.thumb(item.kind, item.id) }
            } catch (e: Exception) {
                null
            }
            val bitmap = bytes?.let {
                BitmapFactory.decodeByteArray(it, 0, it.size)
            } ?: return@launch
            thumbCache.put(key, bitmap)
            withContext(Dispatchers.Main) {
                if (holder.thumb.tag == key) {
                    holder.thumb.setImageBitmap(bitmap)
                }
            }
        }
    }
}
