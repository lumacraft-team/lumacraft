package com.lumacraft.gallery.albums

import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import coil.load
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemAlbumCardBinding
import com.lumacraft.gallery.databinding.ItemHintBinding
import com.lumacraft.gallery.databinding.ItemSectionHeaderBinding
import com.lumacraft.shared.organize.SmartAlbumKind

/** 相册页的三种行：区块标题、相册卡片、提示文字。 */
sealed class AlbumGridRow {
    abstract val key: String

    data class Header(val title: String) : AlbumGridRow() {
        override val key: String get() = "header:$title"
    }

    data class Card(val entry: AlbumEntry) : AlbumGridRow() {
        override val key: String get() = "card:${entry.key}"
    }

    data class Hint(val text: String) : AlbumGridRow() {
        override val key: String get() = "hint:$text"
    }
}

/** 相册条目：系统 bucket / 智能相册 / 分类入口。 */
sealed class AlbumEntry {
    abstract val key: String
    abstract val title: String

    data class BucketEntry(val bucketId: Long, val name: String, val count: Int, val coverUri: String?) :
        AlbumEntry() {
        override val key: String get() = "bucket:$bucketId"
        override val title: String get() = name
    }

    data class SmartEntry(val card: SmartAlbumCard) : AlbumEntry() {
        val album get() = card.album
        override val key: String get() = "smart:${album.id}"
        override val title: String get() = album.title
        val count: Int get() = album.mediaIds.size
        val coverUri: String? get() = card.coverUri
        val kind: SmartAlbumKind get() = album.kind
    }

    data class SpecialEntry(val specialKind: SpecialKind) : AlbumEntry() {
        override val key: String get() = "special:${specialKind.name}"
        override val title: String get() = when (specialKind) {
            SpecialKind.FAVORITES -> "收藏"
            SpecialKind.VIDEOS -> "视频"
            SpecialKind.TRASH -> "回收站"
        }
    }
}

enum class SpecialKind { FAVORITES, VIDEOS, TRASH }

class AlbumsAdapter(
    private val onEntryClick: (AlbumEntry) -> Unit
) : ListAdapter<AlbumGridRow, RecyclerView.ViewHolder>(DIFF) {

    override fun getItemViewType(position: Int): Int = when (getItem(position)) {
        is AlbumGridRow.Header -> TYPE_HEADER
        is AlbumGridRow.Card -> TYPE_CARD
        is AlbumGridRow.Hint -> TYPE_HINT
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): RecyclerView.ViewHolder {
        val inflater = LayoutInflater.from(parent.context)
        return when (viewType) {
            TYPE_HEADER -> HeaderHolder(ItemSectionHeaderBinding.inflate(inflater, parent, false))
            TYPE_CARD -> CardHolder(ItemAlbumCardBinding.inflate(inflater, parent, false))
            else -> HintHolder(ItemHintBinding.inflate(inflater, parent, false))
        }
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) {
        when (val row = getItem(position)) {
            is AlbumGridRow.Header -> (holder as HeaderHolder).bind(row)
            is AlbumGridRow.Card -> (holder as CardHolder).bind(row.entry)
            is AlbumGridRow.Hint -> (holder as HintHolder).bind(row)
        }
    }

    private class HeaderHolder(
        private val binding: ItemSectionHeaderBinding
    ) : RecyclerView.ViewHolder(binding.root) {
        fun bind(row: AlbumGridRow.Header) {
            binding.sectionTitle.text = row.title
            binding.sectionAction.visibility = View.GONE
        }
    }

    private class HintHolder(
        private val binding: ItemHintBinding
    ) : RecyclerView.ViewHolder(binding.root) {
        fun bind(row: AlbumGridRow.Hint) {
            // 根布局本身就是提示文本；不依赖"根视图 id 也生成字段"的绑定细节。
            binding.root.text = row.text
        }
    }

    private inner class CardHolder(
        private val binding: ItemAlbumCardBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(entry: AlbumEntry) {
            binding.title.text = entry.title
            binding.countBadge.visibility = View.VISIBLE

            val coverUri = when (entry) {
                is AlbumEntry.BucketEntry -> entry.coverUri
                is AlbumEntry.SmartEntry -> entry.coverUri
                else -> null
            }
            val count = when (entry) {
                is AlbumEntry.BucketEntry -> entry.count
                is AlbumEntry.SmartEntry -> entry.count
                else -> 0
            }
            if (count > 0) {
                binding.countBadge.text = count.toString()
                binding.countBadge.visibility = View.VISIBLE
            } else {
                binding.countBadge.visibility = View.GONE
            }

            if (coverUri != null) {
                binding.cover.visibility = View.VISIBLE
                binding.icon.visibility = View.GONE
                binding.cover.load(coverUri) {
                    crossfade(true)
                    placeholder(R.color.surface_variant)
                    error(R.color.surface_variant)
                    size(320)
                }
            } else {
                binding.cover.visibility = View.GONE
                binding.icon.visibility = View.VISIBLE
                binding.icon.setImageResource(iconFor(entry))
            }

            binding.subtitle.text = when (entry) {
                is AlbumEntry.SmartEntry -> smartSubtitle(entry.kind)
                is AlbumEntry.BucketEntry -> ""
                is AlbumEntry.SpecialEntry -> when (entry.specialKind) {
                    SpecialKind.FAVORITES -> "系统收藏"
                    SpecialKind.VIDEOS -> "全部视频"
                    SpecialKind.TRASH -> "Android 11+"
                }
            }

            binding.root.setOnClickListener { onEntryClick(entry) }
        }

        private fun iconFor(entry: AlbumEntry): Int = when (entry) {
            is AlbumEntry.BucketEntry -> R.drawable.ic_folder
            is AlbumEntry.SpecialEntry -> when (entry.specialKind) {
                SpecialKind.FAVORITES -> R.drawable.ic_favorite
                SpecialKind.VIDEOS -> R.drawable.ic_video
                SpecialKind.TRASH -> R.drawable.ic_trash
            }
            is AlbumEntry.SmartEntry -> when (entry.kind) {
                SmartAlbumKind.SCREENSHOTS -> R.drawable.ic_photo
                SmartAlbumKind.DOCUMENTS -> R.drawable.ic_recipe
                SmartAlbumKind.VIDEOS -> R.drawable.ic_video
                SmartAlbumKind.FAVORITES -> R.drawable.ic_favorite
                SmartAlbumKind.DUPLICATES -> R.drawable.ic_albums
                SmartAlbumKind.BLURRY -> R.drawable.ic_tune
                SmartAlbumKind.PEOPLE -> R.drawable.ic_favorite
                SmartAlbumKind.NATURE, SmartAlbumKind.NIGHT -> R.drawable.ic_place
                SmartAlbumKind.FOOD -> R.drawable.ic_recipe
                SmartAlbumKind.EVENT, SmartAlbumKind.TRAVEL -> R.drawable.ic_place
                SmartAlbumKind.CUSTOM -> R.drawable.ic_folder
            }
        }

        private fun smartSubtitle(kind: SmartAlbumKind): String = when (kind) {
            SmartAlbumKind.SCREENSHOTS -> "智能分类"
            SmartAlbumKind.DOCUMENTS -> "智能分类"
            SmartAlbumKind.VIDEOS -> "智能分类"
            SmartAlbumKind.FAVORITES -> "智能分类"
            SmartAlbumKind.DUPLICATES -> "整理建议"
            SmartAlbumKind.BLURRY -> "整理建议"
            SmartAlbumKind.PEOPLE -> "持久人物小类 · 实验性"
            SmartAlbumKind.NATURE -> "场景启发式"
            SmartAlbumKind.NIGHT -> "场景启发式"
            SmartAlbumKind.FOOD -> "场景启发式"
            SmartAlbumKind.EVENT -> "事件"
            SmartAlbumKind.TRAVEL -> "旅行"
            SmartAlbumKind.CUSTOM -> "自定义"
        }
    }

    companion object {
        private const val TYPE_HEADER = 0
        private const val TYPE_CARD = 1
        private const val TYPE_HINT = 2

        const val VIEW_TYPE_HEADER = TYPE_HEADER
        const val VIEW_TYPE_CARD = TYPE_CARD
        const val VIEW_TYPE_HINT = TYPE_HINT

        private val DIFF = object : DiffUtil.ItemCallback<AlbumGridRow>() {
            override fun areItemsTheSame(oldItem: AlbumGridRow, newItem: AlbumGridRow): Boolean =
                oldItem.key == newItem.key

            override fun areContentsTheSame(oldItem: AlbumGridRow, newItem: AlbumGridRow): Boolean =
                when {
                    oldItem is AlbumGridRow.Card && newItem is AlbumGridRow.Card ->
                        oldItem.entry.title == newItem.entry.title &&
                            oldItem.entry == newItem.entry
                    oldItem is AlbumGridRow.Header && newItem is AlbumGridRow.Header ->
                        oldItem.title == newItem.title
                    oldItem is AlbumGridRow.Hint && newItem is AlbumGridRow.Hint ->
                        oldItem.text == newItem.text
                    else -> false
                }
        }
    }
}
