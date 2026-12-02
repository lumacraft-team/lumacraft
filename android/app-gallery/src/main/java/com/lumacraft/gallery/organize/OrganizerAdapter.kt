package com.lumacraft.gallery.organize

import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.TextView
import androidx.core.view.isVisible
import androidx.recyclerview.widget.DiffUtil
import androidx.recyclerview.widget.ListAdapter
import androidx.recyclerview.widget.RecyclerView
import coil.load
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemHintBinding
import com.lumacraft.gallery.databinding.ItemOrganizerCleanupBinding
import com.lumacraft.gallery.databinding.ItemOrganizerDuplicateBinding
import com.lumacraft.gallery.databinding.ItemOrganizerPersonBinding
import com.lumacraft.gallery.databinding.ItemSectionHeaderBinding
import com.lumacraft.gallery.util.Formatters
import com.lumacraft.shared.organize.CleanupReason
import com.lumacraft.shared.organize.CleanupSuggestion
import com.lumacraft.shared.organize.DuplicateGroup
import com.lumacraft.shared.organize.MediaItem

/** 整理页行模型。 */
sealed class OrganizerRow {
    abstract val key: String

    data class Header(
        val section: String,
        val title: String,
        val collapsed: Boolean
    ) : OrganizerRow() {
        override val key: String get() = "h:$section"
    }

    data class Duplicate(
        val group: DuplicateGroup,
        val items: List<MediaItem>
    ) : OrganizerRow() {
        override val key: String get() = "dup:${group.mediaIds.joinToString(",")}"
    }

    data class Cleanup(
        val suggestion: CleanupSuggestion,
        val item: MediaItem?,
        val checked: Boolean
    ) : OrganizerRow() {
        override val key: String get() = "clean:${suggestion.mediaId}:${suggestion.reason.name}"
    }

    data class Hint(val text: String) : OrganizerRow() {
        override val key: String get() = "hint:$text"
    }

    data class Person(
        val personId: Long,
        val name: String,
        val mediaIds: List<Long>,
        val photoCount: Int,
        val items: List<MediaItem>
    ) : OrganizerRow() {
        override val key: String get() = "person:$personId"
    }
}

/**
 * 整理结果列表：重复组卡片、持久人物卡片、清理建议行、区块标题与提示。
 *
 * 重复组缩略图使用代码创建（组内数量不固定），点击可进入查看器；
 * 人物卡片展示稳定名称与封面，点按进入人物详情，重命名按钮直接弹出对话框。
 */
class OrganizerAdapter(
    private val onToggleCleanup: (Long) -> Unit,
    private val onKeepBest: (OrganizerRow.Duplicate) -> Unit,
    private val onOpenGroup: (OrganizerRow.Duplicate, Int) -> Unit,
    private val onOpenMedia: (MediaItem) -> Unit,
    private val onOpenPerson: (OrganizerRow.Person) -> Unit,
    private val onOpenPersonPhoto: (OrganizerRow.Person, Int) -> Unit,
    private val onRenamePerson: (OrganizerRow.Person) -> Unit,
    private val onToggleSection: (String) -> Unit
) : ListAdapter<OrganizerRow, RecyclerView.ViewHolder>(DIFF) {

    override fun getItemViewType(position: Int): Int = when (getItem(position)) {
        is OrganizerRow.Header -> TYPE_HEADER
        is OrganizerRow.Duplicate -> TYPE_DUPLICATE
        is OrganizerRow.Person -> TYPE_PERSON
        is OrganizerRow.Cleanup -> TYPE_CLEANUP
        is OrganizerRow.Hint -> TYPE_HINT
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): RecyclerView.ViewHolder {
        val inflater = LayoutInflater.from(parent.context)
        return when (viewType) {
            TYPE_HEADER -> HeaderHolder(ItemSectionHeaderBinding.inflate(inflater, parent, false))
            TYPE_DUPLICATE ->
                DuplicateHolder(ItemOrganizerDuplicateBinding.inflate(inflater, parent, false))
            TYPE_PERSON ->
                PersonHolder(ItemOrganizerPersonBinding.inflate(inflater, parent, false))
            TYPE_CLEANUP ->
                CleanupHolder(ItemOrganizerCleanupBinding.inflate(inflater, parent, false))
            else -> HintHolder(ItemHintBinding.inflate(inflater, parent, false))
        }
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) {
        when (val row = getItem(position)) {
            is OrganizerRow.Header -> (holder as HeaderHolder).bind(row)
            is OrganizerRow.Duplicate -> (holder as DuplicateHolder).bind(row)
            is OrganizerRow.Person -> (holder as PersonHolder).bind(row)
            is OrganizerRow.Cleanup -> (holder as CleanupHolder).bind(row)
            is OrganizerRow.Hint -> (holder as HintHolder).bind(row)
        }
    }

    private inner class HeaderHolder(
        private val binding: ItemSectionHeaderBinding
    ) : RecyclerView.ViewHolder(binding.root) {
        fun bind(row: OrganizerRow.Header) {
            binding.sectionTitle.text = row.title
            binding.sectionAction.visibility = View.VISIBLE
            binding.sectionAction.text =
                binding.root.context.getString(
                    if (row.collapsed) R.string.organize_section_expand
                    else R.string.organize_section_collapse
                )
            binding.sectionAction.setOnClickListener { onToggleSection(row.section) }
            binding.root.setOnClickListener { onToggleSection(row.section) }
        }
    }

    private class HintHolder(
        private val binding: ItemHintBinding
    ) : RecyclerView.ViewHolder(binding.root) {
        fun bind(row: OrganizerRow.Hint) {
            binding.root.text = row.text
        }
    }

    private inner class DuplicateHolder(
        private val binding: ItemOrganizerDuplicateBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(row: OrganizerRow.Duplicate) {
            val group = row.group
            binding.groupTitle.text = binding.root.context.getString(
                R.string.organize_group_title,
                group.mediaIds.size
            )
            binding.groupSubtitle.text =
                "最大感知差异 ${group.maxDistance} · 建议保留清晰度与分辨率最优的一张"
            binding.keepBestButton.isVisible = row.items.size >= 2
            binding.keepBestButton.setOnClickListener { onKeepBest(row) }

            binding.thumbsContainer.removeAllViews()
            val density = binding.root.resources.displayMetrics.density
            val sizePx = (THUMB_DP * density).toInt()
            val marginPx = (4 * density).toInt()
            for (item in row.items) {
                val frame = FrameLayout(binding.root.context).apply {
                    layoutParams = ViewGroup.MarginLayoutParams(sizePx, sizePx).apply {
                        marginEnd = marginPx
                    }
                }
                val image = ImageView(binding.root.context).apply {
                    layoutParams = FrameLayout.LayoutParams(
                        FrameLayout.LayoutParams.MATCH_PARENT,
                        FrameLayout.LayoutParams.MATCH_PARENT
                    )
                    scaleType = ImageView.ScaleType.CENTER_CROP
                    contentDescription = item.displayName
                    load(item.uri) {
                        crossfade(true)
                        placeholder(R.color.surface_variant)
                        error(R.color.surface_variant)
                        size(THUMB_LOAD_PX)
                    }
                    setOnClickListener {
                        val index = row.items.indexOfFirst { it.uri == item.uri }
                        onOpenGroup(row, index.coerceAtLeast(0))
                    }
                }
                frame.addView(image)
                if (item.id == group.bestMediaId) {
                    val badge = TextView(binding.root.context).apply {
                        text = binding.root.context.getString(R.string.organize_best_badge)
                        setTextColor(binding.root.context.getColor(R.color.text_primary))
                        textSize = 9f
                        setBackgroundResource(R.drawable.bg_badge_best)
                        setPadding(
                            (5 * density).toInt(),
                            (1 * density).toInt(),
                            (5 * density).toInt(),
                            (1 * density).toInt()
                        )
                        layoutParams = FrameLayout.LayoutParams(
                            FrameLayout.LayoutParams.WRAP_CONTENT,
                            FrameLayout.LayoutParams.WRAP_CONTENT
                        ).apply {
                            gravity = android.view.Gravity.START or android.view.Gravity.TOP
                            marginStart = (4 * density).toInt()
                            topMargin = (4 * density).toInt()
                        }
                    }
                    frame.addView(badge)
                }
                binding.thumbsContainer.addView(frame)
            }
            if (row.items.isEmpty()) {
                binding.groupSubtitle.text = "缩略图不可用，可能已被移动或删除"
            }
        }
    }

    private inner class PersonHolder(
        private val binding: ItemOrganizerPersonBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(row: OrganizerRow.Person) {
            val context = binding.root.context
            binding.personName.text = row.name
            binding.personSubtitle.text = context.getString(
                R.string.organize_person_photo_count,
                row.photoCount
            )
            val cover = row.items.firstOrNull()
            if (cover != null) {
                binding.personCover.load(cover.uri) {
                    crossfade(true)
                    placeholder(R.color.surface_variant)
                    error(R.color.surface_variant)
                    size(THUMB_LOAD_PX)
                }
                binding.personCover.setOnClickListener {
                    onOpenPersonPhoto(row, 0)
                }
            } else {
                binding.personCover.setImageResource(R.drawable.ic_photo)
                binding.personCover.setOnClickListener { onOpenPerson(row) }
            }
            binding.personName.setOnClickListener { onOpenPerson(row) }
            binding.personSubtitle.setOnClickListener { onOpenPerson(row) }
            binding.root.setOnClickListener { onOpenPerson(row) }
            binding.renamePersonButton.setOnClickListener { onRenamePerson(row) }
            binding.managePersonButton.setOnClickListener { onOpenPerson(row) }
        }
    }

    private inner class CleanupHolder(
        private val binding: ItemOrganizerCleanupBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        fun bind(row: OrganizerRow.Cleanup) {
            val suggestion = row.suggestion
            binding.checkBox.setOnCheckedChangeListener(null)
            binding.checkBox.isChecked = row.checked
            binding.checkBox.setOnCheckedChangeListener { _, _ ->
                onToggleCleanup(suggestion.mediaId)
            }
            val item = row.item
            if (item != null) {
                binding.thumb.load(item.uri) {
                    crossfade(true)
                    placeholder(R.color.surface_variant)
                    error(R.color.surface_variant)
                    size(THUMB_LOAD_PX)
                }
                binding.itemTitle.text = "${reasonLabel(suggestion.reason)} · " +
                    (item.displayName ?: "媒体 #${suggestion.mediaId}")
                binding.itemDetail.text = listOf(
                    suggestion.detail,
                    Formatters.dateTime(item.effectiveTimeMs),
                    Formatters.bytes(item.sizeBytes)
                ).filter { it.isNotBlank() && it != "—" }.joinToString(" · ")
            } else {
                binding.thumb.setImageResource(R.drawable.ic_photo)
                binding.itemTitle.text = reasonLabel(suggestion.reason)
                binding.itemDetail.text = "媒体不可访问：${suggestion.detail}"
            }
            binding.thumb.setOnClickListener {
                if (item != null) onOpenMedia(item)
            }
            // 点击整行直接查看照片；多选交给左侧复选框，长按也可快速勾选。
            binding.root.setOnClickListener {
                if (item != null) onOpenMedia(item) else onToggleCleanup(suggestion.mediaId)
            }
            binding.root.setOnLongClickListener {
                onToggleCleanup(suggestion.mediaId)
                true
            }
        }

        private fun reasonLabel(reason: CleanupReason): String = when (reason) {
            CleanupReason.BLURRY -> "模糊"
            CleanupReason.DUPLICATE -> "重复"
            CleanupReason.OLD_SCREENSHOT -> "旧截图"
            CleanupReason.LARGE_VIDEO -> "大视频"
        }
    }

    companion object {
        private const val TYPE_HEADER = 0
        private const val TYPE_DUPLICATE = 1
        private const val TYPE_CLEANUP = 2
        private const val TYPE_HINT = 3
        private const val TYPE_PERSON = 4
        private const val THUMB_DP = 72
        private const val THUMB_LOAD_PX = 200

        private val DIFF = object : DiffUtil.ItemCallback<OrganizerRow>() {
            override fun areItemsTheSame(oldItem: OrganizerRow, newItem: OrganizerRow): Boolean =
                oldItem.key == newItem.key

            override fun areContentsTheSame(oldItem: OrganizerRow, newItem: OrganizerRow): Boolean =
                when {
                    oldItem is OrganizerRow.Header && newItem is OrganizerRow.Header ->
                        oldItem.title == newItem.title && oldItem.collapsed == newItem.collapsed
                    oldItem is OrganizerRow.Duplicate && newItem is OrganizerRow.Duplicate ->
                        oldItem.group == newItem.group && oldItem.items == newItem.items
                    oldItem is OrganizerRow.Cleanup && newItem is OrganizerRow.Cleanup ->
                        oldItem.suggestion == newItem.suggestion &&
                            oldItem.item == newItem.item &&
                            oldItem.checked == newItem.checked
                    oldItem is OrganizerRow.Person && newItem is OrganizerRow.Person ->
                        oldItem.name == newItem.name &&
                            oldItem.mediaIds == newItem.mediaIds &&
                            oldItem.photoCount == newItem.photoCount &&
                            oldItem.items == newItem.items
                    oldItem is OrganizerRow.Hint && newItem is OrganizerRow.Hint ->
                        oldItem.text == newItem.text
                    else -> false
                }
        }
    }
}
