package com.lumacraft.gallery.photos

import android.view.LayoutInflater
import android.view.ViewGroup
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import coil.load
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemTimelineHeaderBinding
import com.lumacraft.gallery.databinding.ItemTimelineMediaBinding
import com.lumacraft.shared.organize.MediaItem

/**
 * 照片时间线适配器：日期头（整行）+ 媒体单元格（3 列网格）。
 *
 * 选中状态变化通过 payload 局部刷新，避免每次点选都把上千个缩略图重新绑定。
 */
class TimelineAdapter(
    private val onClick: (TimelineRow.Media) -> Unit,
    private val onLongClick: (TimelineRow.Media) -> Unit
) : ListAdapter<TimelineRow, RecyclerView.ViewHolder>(DIFF) {

    private var selectedUris: Set<String> = emptySet()

    fun setSelection(uris: Set<String>) {
        if (selectedUris == uris) return
        selectedUris = uris
        if (itemCount > 0) {
            notifyItemRangeChanged(0, itemCount, PAYLOAD_SELECTION)
        }
    }

    override fun getItemViewType(position: Int): Int = when (getItem(position)) {
        is TimelineRow.Header -> TYPE_HEADER
        is TimelineRow.Media -> TYPE_MEDIA
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): RecyclerView.ViewHolder {
        val inflater = LayoutInflater.from(parent.context)
        return when (viewType) {
            TYPE_HEADER -> HeaderHolder(ItemTimelineHeaderBinding.inflate(inflater, parent, false))
            else -> MediaHolder(ItemTimelineMediaBinding.inflate(inflater, parent, false))
        }
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) {
        when (val row = getItem(position)) {
            is TimelineRow.Header -> (holder as HeaderHolder).bind(row)
            is TimelineRow.Media -> (holder as MediaHolder).bind(row, selectedUris.contains(row.item.uri))
        }
    }

    override fun onBindViewHolder(
        holder: RecyclerView.ViewHolder,
        position: Int,
        payloads: MutableList<Any>
    ) {
        if (payloads.contains(PAYLOAD_SELECTION) && holder is MediaHolder) {
            val row = getItem(position) as? TimelineRow.Media ?: return
            holder.bindSelection(selectedUris.contains(row.item.uri))
            return
        }
        super.onBindViewHolder(holder, position, payloads)
    }

    private inner class HeaderHolder(
        private val binding: ItemTimelineHeaderBinding
    ) : RecyclerView.ViewHolder(binding.root) {
        fun bind(row: TimelineRow.Header) {
            binding.dateTitle.text = row.title
            binding.dateCount.text = binding.root.context.getString(
                R.string.album_item_count,
                row.count
            )
        }
    }

    private inner class MediaHolder(
        private val binding: ItemTimelineMediaBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(row: TimelineRow.Media, selected: Boolean) {
            val item = row.item
            binding.root.contentDescription = item.displayName
                ?: if (item.isVideo) "视频" else "照片"
            binding.thumb.load(item.uri) {
                crossfade(true)
                placeholder(R.color.surface_variant)
                error(R.color.surface_variant)
                size(THUMB_SIZE_PX)
            }
            binding.videoBadge.visibility =
                if (item.isVideo) android.view.View.VISIBLE else android.view.View.GONE
            binding.favoriteBadge.visibility =
                if (item.isFavorite) android.view.View.VISIBLE else android.view.View.GONE
            bindSelection(selected)

            binding.root.setOnClickListener {
                if (bindingAdapterPosition != RecyclerView.NO_POSITION) onClick(row)
            }
            binding.root.setOnLongClickListener {
                onLongClick(row)
                true
            }
        }

        fun bindSelection(selected: Boolean) {
            val visible = if (selected) android.view.View.VISIBLE else android.view.View.GONE
            binding.selectionScrim.visibility = visible
            binding.selectionCheck.visibility = visible
        }
    }

    companion object {
        private const val TYPE_HEADER = 0
        private const val TYPE_MEDIA = 1
        private const val PAYLOAD_SELECTION = "payload_selection"
        private const val THUMB_SIZE_PX = 320

        private val DIFF = object : DiffUtil.ItemCallback<TimelineRow>() {
            override fun areItemsTheSame(oldItem: TimelineRow, newItem: TimelineRow): Boolean =
                oldItem.key == newItem.key

            override fun areContentsTheSame(oldItem: TimelineRow, newItem: TimelineRow): Boolean =
                when {
                    oldItem is TimelineRow.Header && newItem is TimelineRow.Header ->
                        oldItem.count == newItem.count && oldItem.title == newItem.title
                    oldItem is TimelineRow.Media && newItem is TimelineRow.Media ->
                        oldItem.item == newItem.item
                    else -> false
                }
        }

        /** 供网格 SpanSizeLookup 使用，避免 Fragment 与 Adapter 常量不一致。 */
        const val VIEW_TYPE_HEADER = TYPE_HEADER
    }
}
