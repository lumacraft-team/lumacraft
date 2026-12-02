package com.lumacraft.camera.ui

import android.graphics.drawable.GradientDrawable
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.TextView
import androidx.core.content.ContextCompat
import androidx.recyclerview.widget.RecyclerView
import com.lumacraft.camera.R
import com.lumacraft.camera.lut.CameraLutPreset

/**
 * 相机 LUT 横向条适配器。
 *
 * 缩略图使用预设的 3 个采样色渐变，不需要为每个条目生成完整 33³ LUT；
 * 选中项以青色描边，长按切换收藏（收藏状态由 Activity 持久化）。
 */
class LutStripAdapter(
    private val favoritesProvider: () -> Set<String>,
    private val onClick: (CameraLutPreset) -> Unit,
    private val onLongClick: (CameraLutPreset) -> Unit
) : RecyclerView.Adapter<LutStripAdapter.Holder>() {

    private val items = ArrayList<CameraLutPreset>()
    private var selectedId: String? = null

    fun submit(presets: List<CameraLutPreset>, selected: String?) {
        items.clear()
        items.addAll(presets)
        selectedId = selected
        notifyDataSetChanged()
    }

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
        val view = LayoutInflater.from(parent.context)
            .inflate(R.layout.item_lut, parent, false)
        return Holder(view)
    }

    override fun getItemCount(): Int = items.size

    override fun onBindViewHolder(holder: Holder, position: Int) {
        val preset = items[position]
        holder.bind(preset, preset.id == selectedId)
    }

    inner class Holder(itemView: View) : RecyclerView.ViewHolder(itemView) {
        private val swatch: View = itemView.findViewById(R.id.lut_swatch)
        private val name: TextView = itemView.findViewById(R.id.lut_name)
        private val favorite: ImageView = itemView.findViewById(R.id.lut_favorite)

        fun bind(preset: CameraLutPreset, selected: Boolean) {
            name.text = preset.displayName
            val context = itemView.context
            name.setTextColor(
                ContextCompat.getColor(
                    context,
                    if (selected) R.color.lc_cyan else R.color.lc_text_secondary
                )
            )
            favorite.visibility = if (favoritesProvider().contains(preset.id)) {
                View.VISIBLE
            } else {
                View.GONE
            }
            favorite.contentDescription = context.getString(
                if (favorite.visibility == View.VISIBLE) R.string.cd_favorite_on else R.string.cd_favorite_off
            )

            val gradient = GradientDrawable(
                GradientDrawable.Orientation.TL_BR,
                preset.swatchColors.copyOf()
            ).apply {
                cornerRadius = dp(12f)
            }
            if (selected) {
                gradient.setStroke(dp(2f).toInt(), ContextCompat.getColor(context, R.color.lc_cyan))
            } else {
                gradient.setStroke(
                    dp(1f).toInt(),
                    ContextCompat.getColor(context, R.color.lc_white_20)
                )
            }
            swatch.background = gradient
            itemView.isSelected = selected
            itemView.contentDescription = preset.displayName
            itemView.setOnClickListener { onClick(preset) }
            itemView.setOnLongClickListener {
                onLongClick(preset)
                true
            }
        }

        private fun dp(value: Float): Float {
            return value * itemView.resources.displayMetrics.density
        }
    }
}
