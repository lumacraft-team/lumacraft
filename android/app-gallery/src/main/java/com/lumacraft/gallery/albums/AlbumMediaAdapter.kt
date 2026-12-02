package com.lumacraft.gallery.albums

import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import coil.load
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemMediaCellBinding
import com.lumacraft.shared.organize.MediaItem

/** 相册详情网格适配器（4 列，无日期头）。 */
class AlbumMediaAdapter(
    private val onClick: (MediaItem) -> Unit
) : ListAdapter<MediaItem, AlbumMediaAdapter.Holder>(DIFF) {

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
        val binding = ItemMediaCellBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return Holder(binding)
    }

    override fun onBindViewHolder(holder: Holder, position: Int) {
        holder.bind(getItem(position))
    }

    inner class Holder(
        private val binding: ItemMediaCellBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(item: MediaItem) {
            binding.thumb.load(item.uri) {
                crossfade(true)
                placeholder(R.color.surface_variant)
                error(R.color.surface_variant)
                size(THUMB_SIZE_PX)
            }
            binding.videoBadge.visibility =
                if (item.isVideo) View.VISIBLE else View.GONE
            binding.root.setOnClickListener { onClick(item) }
        }
    }

    companion object {
        private const val THUMB_SIZE_PX = 320

        private val DIFF = object : DiffUtil.ItemCallback<MediaItem>() {
            override fun areItemsTheSame(oldItem: MediaItem, newItem: MediaItem): Boolean =
                oldItem.uri == newItem.uri

            override fun areContentsTheSame(oldItem: MediaItem, newItem: MediaItem): Boolean =
                oldItem == newItem
        }
    }
}
