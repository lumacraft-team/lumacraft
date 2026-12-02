package com.lumacraft.gallery.editor

import android.graphics.Bitmap
import android.view.LayoutInflater
import android.view.ViewGroup
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemLutPreviewBinding

data class LutDisplayItem(
    val entry: EditorLutItem,
    val thumbnail: Bitmap?,
    val selected: Boolean
)

class LutPreviewAdapter(
    private val onClick: (EditorLutItem) -> Unit,
    private val onLongClick: ((EditorLutItem) -> Unit)? = null
) : ListAdapter<LutDisplayItem, LutPreviewAdapter.Holder>(DIFF) {

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
        val binding = ItemLutPreviewBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return Holder(binding)
    }

    override fun onBindViewHolder(holder: Holder, position: Int) {
        holder.bind(getItem(position))
    }

    inner class Holder(
        private val binding: ItemLutPreviewBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(display: LutDisplayItem) {
            val entry = display.entry
            binding.lutName.text = entry.name
            val thumbnail = display.thumbnail
            if (thumbnail != null && !thumbnail.isRecycled) {
                binding.lutThumb.setImageBitmap(thumbnail)
            } else {
                binding.lutThumb.setImageResource(
                    if (entry.isUser) R.drawable.ic_recipe else R.drawable.ic_photo
                )
            }
            binding.lutCard.strokeColor = if (display.selected) {
                binding.root.context.getColor(R.color.accent_teal)
            } else {
                binding.root.context.getColor(R.color.outline)
            }
            val density = binding.root.resources.displayMetrics.density
            binding.lutCard.strokeWidth = if (display.selected) {
                (2 * density).toInt()
            } else {
                (1 * density).toInt()
            }
            binding.lutName.setTextColor(
                if (display.selected) {
                    binding.root.context.getColor(R.color.accent_teal)
                } else {
                    binding.root.context.getColor(R.color.text_secondary)
                }
            )
            binding.root.setOnClickListener { onClick(entry) }
            binding.root.setOnLongClickListener {
                val handler = onLongClick ?: return@setOnLongClickListener false
                handler(entry)
                true
            }
        }
    }

    companion object {
        private val DIFF = object : DiffUtil.ItemCallback<LutDisplayItem>() {
            override fun areItemsTheSame(oldItem: LutDisplayItem, newItem: LutDisplayItem): Boolean =
                oldItem.entry.id == newItem.entry.id

            override fun areContentsTheSame(oldItem: LutDisplayItem, newItem: LutDisplayItem): Boolean =
                oldItem.entry.name == newItem.entry.name &&
                    oldItem.selected == newItem.selected &&
                    oldItem.thumbnail === newItem.thumbnail
        }
    }
}
