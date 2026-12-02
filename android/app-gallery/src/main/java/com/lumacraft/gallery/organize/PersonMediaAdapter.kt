package com.lumacraft.gallery.organize

import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.core.view.isVisible
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import coil.load
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemPersonMediaBinding
import com.lumacraft.shared.organize.MediaItem

/**
 * 人物详情网格：长按进入多选，选中项显示遮罩与勾选角标。
 */
class PersonMediaAdapter(
    private val onClick: (MediaItem) -> Unit,
    private val onLongClick: (MediaItem) -> Unit
) : ListAdapter<MediaItem, PersonMediaAdapter.Holder>(DIFF) {

    private var selecting = false
    private var selectedIds: Set<Long> = emptySet()

    fun setSelection(selecting: Boolean, selectedIds: Set<Long>) {
        val changed = this.selecting != selecting || this.selectedIds != selectedIds
        this.selecting = selecting
        this.selectedIds = selectedIds
        if (changed) notifyItemRangeChanged(0, itemCount)
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
        val binding = ItemPersonMediaBinding.inflate(
            LayoutInflater.from(parent.context),
            parent,
            false
        )
        return Holder(binding)
    }

    override fun onBindViewHolder(holder: Holder, position: Int) {
        holder.bind(getItem(position), selecting, selectedIds)
    }

    inner class Holder(
        private val binding: ItemPersonMediaBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(item: MediaItem, selecting: Boolean, selectedIds: Set<Long>) {
            binding.thumb.load(item.uri) {
                crossfade(true)
                placeholder(R.color.surface_variant)
                error(R.color.surface_variant)
                size(THUMB_SIZE_PX)
            }
            val selected = selecting && item.id in selectedIds
            binding.selectionOverlay.isVisible = selected
            binding.selectionCheck.isVisible = selected
            binding.root.contentDescription = item.displayName
            binding.root.setOnClickListener { onClick(item) }
            binding.root.setOnLongClickListener {
                onLongClick(item)
                true
            }
        }
    }

    companion object {
        private const val THUMB_SIZE_PX = 320

        private val DIFF = object : DiffUtil.ItemCallback<MediaItem>() {
            override fun areItemsTheSame(oldItem: MediaItem, newItem: MediaItem): Boolean =
                oldItem.id == newItem.id

            override fun areContentsTheSame(oldItem: MediaItem, newItem: MediaItem): Boolean =
                oldItem == newItem
        }
    }
}
