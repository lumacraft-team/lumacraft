package com.lumacraft.gallery.viewer

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageDecoder
import android.net.Uri
import android.os.Build
import android.util.SparseArray
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Toast
import androidx.recyclerview.widget.RecyclerView
import coil.load
import coil.request.ImageRequest
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ItemViewerPageBinding
import com.lumacraft.shared.media.ExifUtils
import com.lumacraft.shared.media.MediaStoreRepository
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch

/**
 * 查看器分页适配器：图片/视频共用一页，视频显示首帧与播放按钮。
 *
 * Coil 按视图尺寸采样解码（额外限制 2048px），避免打开 48MP 原图 OOM。
 * 视频播放首版交给系统播放器（无 ExoPlayer 依赖），点击播放按钮触发回调。
 */
class ViewerPagerAdapter(
    private val uris: List<String>,
    private val scope: CoroutineScope,
    private val repository: MediaStoreRepository
) : RecyclerView.Adapter<ViewerPagerAdapter.Holder>() {

    var onSingleTap: (() -> Unit)? = null
    var onVideoClick: ((String) -> Unit)? = null

    private val holders = SparseArray<Holder>()

    override fun getItemCount(): Int = uris.size

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): Holder {
        val binding = ItemViewerPageBinding.inflate(LayoutInflater.from(parent.context), parent, false)
        return Holder(binding)
    }

    override fun onBindViewHolder(holder: Holder, position: Int) {
        holders.put(position, holder)
        holder.bind(uris[position], position)
    }

    override fun onViewRecycled(holder: Holder) {
        val position = holders.indexOfValue(holder)
        if (position >= 0) holders.removeAt(position)
        holder.unbind()
        super.onViewRecycled(holder)
    }

    /** 翻页后重置上一页的缩放，避免返回时停留在放大状态。 */
    fun resetZoom(position: Int) {
        holders.get(position)?.binding?.zoomImage?.resetTransform()
    }

    fun resetAllZoom() {
        for (i in 0 until holders.size()) {
            holders.valueAt(i).binding.zoomImage.resetTransform()
        }
    }

    inner class Holder(
        val binding: ItemViewerPageBinding
    ) : RecyclerView.ViewHolder(binding.root) {

        private var boundUri: String? = null
        private var loadJob: Job? = null

        fun bind(uri: String, position: Int) {
            val context = binding.root.context
            android.util.Log.d("ViewerPagerAdapter", "bind #$position $uri")
            boundUri = uri
            loadJob?.cancel()
            binding.zoomImage.setImageDrawable(null)
            binding.zoomImage.resetTransform()
            binding.zoomImage.onSingleTap = { onSingleTap?.invoke() }

            val isVideo = try {
                context.contentResolver.getType(Uri.parse(uri))?.startsWith("video/") == true
            } catch (e: Exception) {
                false
            }

            binding.playIcon.visibility = if (isVideo) View.VISIBLE else View.GONE
            binding.imageProgress.visibility = View.VISIBLE
            binding.playIcon.setOnClickListener {
                onVideoClick?.invoke(uri)
            }
            binding.root.setOnClickListener { onSingleTap?.invoke() }
            binding.root.contentDescription =
                context.getString(R.string.image_position, position + 1, uris.size)

            if (isVideo) {
                // 视频首帧仍交给 Coil 的 VideoFrameDecoder；图片走下面的采样解码，
                // 避免 Coil 的异步 target 在部分机型/分辨率下长期不回调导致查看器黑屏。
                val request = ImageRequest.Builder(context)
                    .data(uri)
                    .crossfade(150)
                    .size(VIEW_MAX_PX)
                    .listener(object : ImageRequest.Listener {
                        override fun onSuccess(
                            request: ImageRequest,
                            result: coil.request.SuccessResult
                        ) {
                            if (boundUri == uri) binding.imageProgress.visibility = View.GONE
                        }

                        override fun onError(
                            request: ImageRequest,
                            result: coil.request.ErrorResult
                        ) {
                            if (boundUri == uri) binding.imageProgress.visibility = View.GONE
                        }

                        override fun onCancel(request: ImageRequest) {
                            if (boundUri == uri) binding.imageProgress.visibility = View.GONE
                        }
                    })
                    .build()
                binding.zoomImage.load(request)
                return
            }

            val imageUri = Uri.parse(uri)
            loadJob = scope.launch {
                android.util.Log.d("ViewerPagerAdapter", "load start $uri")
                val bitmap = repository.loadSampledBitmap(imageUri, VIEW_MAX_PX)
                    ?: decodeWithPlatform(context, imageUri)
                android.util.Log.d(
                    "ViewerPagerAdapter",
                    "load result ${bitmap?.width}x${bitmap?.height} for $uri"
                )
                if (boundUri != uri) {
                    bitmap?.recycle()
                    return@launch
                }
                if (bitmap == null) {
                    binding.imageProgress.visibility = View.GONE
                    Toast.makeText(context, R.string.viewer_load_failed, Toast.LENGTH_SHORT).show()
                    return@launch
                }
                // 采样解码不读 EXIF 方向，这里补上，保证竖拍照片不横躺。
                val meta = ExifUtils.readFromUri(context, imageUri)
                val oriented = if (meta != null) {
                    ExifUtils.applyOrientation(bitmap, meta.orientation)
                } else {
                    bitmap
                }
                if (boundUri != uri || oriented == null) {
                    if (oriented !== bitmap) bitmap.recycle()
                    binding.imageProgress.visibility = View.GONE
                    if (oriented == null) {
                        Toast.makeText(
                            context,
                            R.string.viewer_load_failed,
                            Toast.LENGTH_SHORT
                        ).show()
                    }
                    return@launch
                }
                if (oriented !== bitmap) bitmap.recycle()
                android.util.Log.d(
                    "ViewerPagerAdapter",
                    "display ${oriented.width}x${oriented.height} for $uri"
                )
                binding.zoomImage.setImageBitmap(oriented)
                binding.imageProgress.visibility = View.GONE
            }
        }

        fun unbind() {
            boundUri = null
            loadJob?.cancel()
            loadJob = null
            binding.zoomImage.setImageDrawable(null)
        }
    }

    /**
     * 平台解码兜底：部分 OEM 的 content provider 在 BitmapFactory/Coil 路径返回 null，
     * 此时尝试 ImageDecoder（API 28+）或流式 BitmapFactory，避免查看器只剩黑屏和 Toast。
     */
    private fun decodeWithPlatform(context: Context, uri: Uri): Bitmap? {
        return try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                val source = ImageDecoder.createSource(context.contentResolver, uri)
                ImageDecoder.decodeBitmap(source) { decoder, info, _ ->
                    decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
                    val width = info.size.width
                    val height = info.size.height
                    val longest = maxOf(width, height)
                    if (longest > VIEW_MAX_PX) {
                        val scale = VIEW_MAX_PX.toFloat() / longest
                        decoder.setTargetSize(
                            (width * scale).toInt().coerceAtLeast(1),
                            (height * scale).toInt().coerceAtLeast(1)
                        )
                    }
                }
            } else {
                context.contentResolver.openInputStream(uri)?.use { stream ->
                    BitmapFactory.decodeStream(stream)
                }
            }
        } catch (t: Throwable) {
            null
        }
    }

    companion object {
        private const val VIEW_MAX_PX = 2048
    }
}
