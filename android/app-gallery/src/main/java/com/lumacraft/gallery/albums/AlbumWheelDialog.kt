package com.lumacraft.gallery.albums

import android.app.Dialog
import android.content.ContentUris
import android.content.Context
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.os.Bundle
import android.provider.MediaStore
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.view.Window
import android.view.WindowManager
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.PagerSnapHelper
import androidx.recyclerview.widget.RecyclerView
import coil.load
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.DialogAlbumWheelBinding
import com.lumacraft.gallery.databinding.ItemAlbumWheelBinding
import com.lumacraft.shared.organize.SmartAlbum
import kotlin.math.abs

/**
 * 轮盘式相册选择器：横向卡片随滚动产生 3D 旋转/缩放，点按打开对应智能相册。
 *
 * 纯 View 实现，不引入额外动画库；靠 PagerSnapHelper 逐页吸附。
 */
class AlbumWheelDialog(
    context: Context,
    private val albums: List<SmartAlbum>,
    private val onSelect: (SmartAlbum) -> Unit
) : Dialog(context) {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestWindowFeature(Window.FEATURE_NO_TITLE)
        val binding = DialogAlbumWheelBinding.inflate(LayoutInflater.from(context))
        setContentView(binding.root)
        window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            setLayout(
                WindowManager.LayoutParams.MATCH_PARENT,
                WindowManager.LayoutParams.MATCH_PARENT
            )
            addFlags(WindowManager.LayoutParams.FLAG_DIM_BEHIND)
            setDimAmount(0.55f)
        }

        val recycler = binding.wheelRecycler
        recycler.layoutManager = LinearLayoutManager(context, RecyclerView.HORIZONTAL, false)
        recycler.adapter = AlbumWheelAdapter(albums) { album ->
            dismiss()
            onSelect(album)
        }
        PagerSnapHelper().attachToRecyclerView(recycler)
        val side = ((context.resources.displayMetrics.widthPixels - dp(CARD_WIDTH_DP)) / 2)
            .coerceAtLeast(0)
        recycler.setPadding(side, 0, side, 0)
        recycler.clipToPadding = false
        recycler.clipChildren = false
        recycler.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrolled(rv: RecyclerView, dx: Int, dy: Int) {
                updateWheelTransforms(rv)
            }
        })
        recycler.post { updateWheelTransforms(recycler) }
        binding.root.setOnClickListener { dismiss() }
    }

    private fun updateWheelTransforms(recycler: RecyclerView) {
        if (recycler.width <= 0) return
        val center = recycler.width / 2f
        for (index in 0 until recycler.childCount) {
            val child = recycler.getChildAt(index)
            val childCenter = (child.left + child.right) / 2f
            val distance = ((childCenter - center) / recycler.width).coerceIn(-1f, 1f)
            child.cameraDistance = 12000f
            child.rotationY = distance * -38f
            val scale = 0.82f + (1f - abs(distance)) * 0.18f
            child.scaleX = scale
            child.scaleY = scale
            child.alpha = 0.45f + (1f - abs(distance)) * 0.55f
            child.translationX = -distance * 24f
        }
    }

    private fun dp(value: Int): Int =
        (value * context.resources.displayMetrics.density).toInt()

    private class AlbumWheelAdapter(
        private val albums: List<SmartAlbum>,
        private val onClick: (SmartAlbum) -> Unit
    ) : RecyclerView.Adapter<AlbumWheelAdapter.Holder>() {

        class Holder(val binding: ItemAlbumWheelBinding) :
            RecyclerView.ViewHolder(binding.root)

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
            return Holder(
                ItemAlbumWheelBinding.inflate(LayoutInflater.from(parent.context), parent, false)
            )
        }

        override fun getItemCount(): Int = albums.size

        override fun onBindViewHolder(holder: Holder, position: Int) {
            val album = albums[position]
            holder.binding.wheelAlbumTitle.text = album.title
            holder.binding.wheelAlbumCount.text = holder.binding.root.context.getString(
                R.string.album_wheel_count,
                album.mediaIds.size
            )
            val coverId = album.coverMediaId ?: album.mediaIds.firstOrNull()
            if (coverId != null) {
                val uri = ContentUris.withAppendedId(
                    MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                    coverId
                )
                holder.binding.wheelCover.load(uri) {
                    crossfade(true)
                    placeholder(R.color.surface_high)
                    error(R.color.surface_high)
                    size(480)
                }
            } else {
                holder.binding.wheelCover.setImageResource(R.drawable.ic_albums)
            }
            holder.binding.root.setOnClickListener { onClick(album) }
        }
    }

    private companion object {
        const val CARD_WIDTH_DP = 230
    }
}
