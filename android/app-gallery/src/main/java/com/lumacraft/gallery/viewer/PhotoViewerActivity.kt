package com.lumacraft.gallery.viewer

import android.content.ContentUris
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.view.View
import android.widget.Toast
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.lifecycle.lifecycleScope
import androidx.viewpager2.widget.ViewPager2
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ActivityViewerBinding
import com.lumacraft.gallery.editor.EditorActivity
import com.lumacraft.gallery.util.Formatters
import com.lumacraft.gallery.util.MediaActions
import com.lumacraft.gallery.util.ViewerLauncher
import com.lumacraft.shared.media.ExifUtils
import com.lumacraft.shared.media.MediaDeleteResult
import com.lumacraft.shared.media.MediaStoreRepository
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.util.Locale
import kotlin.math.abs

/**
 * 全屏查看器：左右滑动、双指缩放、分享/收藏/删除/编辑/EXIF 信息。
 *
 * 删除/收藏复用 shared MediaStoreRepository 的系统授权请求；用户确认后写回结果。
 * 视频首版显示首帧并交给系统播放器播放（不引入 ExoPlayer，保持 APK 精简）。
 */
class PhotoViewerActivity : AppCompatActivity() {

    private lateinit var binding: ActivityViewerBinding
    private lateinit var adapter: ViewerPagerAdapter
    private val repository: MediaStoreRepository by lazy { MediaStoreRepository(this) }

    private val uris: List<String> by lazy {
        intent.getStringArrayListExtra(ViewerLauncher.EXTRA_URIS)
            ?.filter { it.isNotBlank() }
            ?: emptyList()
    }
    private var currentPosition = 0
    private var chromeVisible = true

    /** 当前窗口内 URI → 收藏状态缓存；仅 API 30+ 有意义。 */
    private val favoriteStates = HashMap<String, Boolean>()
    private var pendingFavorite: Pair<String, Boolean>? = null

    private val deleteLauncher = registerForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        if (result.resultCode == RESULT_OK) {
            toast("已删除")
            setResult(RESULT_OK)
            finish()
        }
    }

    private val favoriteLauncher = registerForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        val pending = pendingFavorite
        pendingFavorite = null
        if (result.resultCode == RESULT_OK && pending != null) {
            favoriteStates[pending.first] = pending.second
            updateFavoriteIcon()
            toast(getString(R.string.viewer_favorite_done))
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (uris.isEmpty()) {
            toast("没有可显示的媒体")
            finish()
            return
        }
        binding = ActivityViewerBinding.inflate(layoutInflater)
        setContentView(binding.root)

        currentPosition = intent.getIntExtra(ViewerLauncher.EXTRA_POSITION, 0)
            .coerceIn(0, uris.lastIndex)

        setupToolbar()
        setupPager()
        updateCaption()
        refreshFavoriteState()
    }

    private fun setupToolbar() {
        binding.toolbar.title = intent.getStringExtra(ViewerLauncher.EXTRA_TITLE)
            ?.takeIf { it.isNotBlank() }
            ?: "查看"
        binding.toolbar.setNavigationOnClickListener { finish() }
        binding.toolbar.inflateMenu(R.menu.menu_viewer)
        binding.toolbar.menu.findItem(R.id.action_favorite)?.isVisible =
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.R
        binding.toolbar.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                R.id.action_favorite -> {
                    toggleFavorite()
                    true
                }
                R.id.action_share -> {
                    shareCurrent()
                    true
                }
                R.id.action_edit -> {
                    openEditor()
                    true
                }
                R.id.action_info -> {
                    showInfo()
                    true
                }
                R.id.action_delete -> {
                    confirmDelete()
                    true
                }
                else -> false
            }
        }
    }

    private fun setupPager() {
        adapter = ViewerPagerAdapter(uris, lifecycleScope, repository).apply {
            onSingleTap = { toggleChrome() }
            onVideoClick = { uri -> playVideo(uri) }
        }
        binding.pager.adapter = adapter
        binding.pager.setCurrentItem(currentPosition, false)
        binding.pager.registerOnPageChangeCallback(object : ViewPager2.OnPageChangeCallback() {
            override fun onPageSelected(position: Int) {
                adapter.resetZoom(previousPosition)
                previousPosition = position
                currentPosition = position.coerceIn(0, uris.lastIndex)
                updateCaption()
                refreshFavoriteState()
            }
        })
        previousPosition = currentPosition
    }

    private var previousPosition = 0

    // ---------------------------------------------------------------------
    // 展示
    // ---------------------------------------------------------------------

    private fun updateCaption() {
        val uri = currentUri() ?: return
        val name = try {
            Uri.parse(uri).lastPathSegment ?: uri
        } catch (e: Exception) {
            uri
        }
        binding.caption.text = "${currentPosition + 1} / ${uris.size} · $name"
        binding.caption.visibility = if (chromeVisible) View.VISIBLE else View.GONE
    }

    private fun refreshFavoriteState() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return
        val uriString = currentUri() ?: return
        lifecycleScope.launch {
            val favorite = withContext(Dispatchers.IO) { queryFavorite(uriString) }
            favoriteStates[uriString] = favorite
            if (currentUri() == uriString) updateFavoriteIcon()
        }
    }

    private fun updateFavoriteIcon() {
        val favorite = currentUri()?.let { favoriteStates[it] } == true
        val iconRes = if (favorite) R.drawable.ic_favorite else R.drawable.ic_favorite_border
        val drawable = androidx.core.content.ContextCompat.getDrawable(this, iconRes)
        binding.toolbar.menu.findItem(R.id.action_favorite)?.setIcon(drawable)
    }

    private fun toggleChrome() {
        chromeVisible = !chromeVisible
        binding.toolbar.visibility = if (chromeVisible) View.VISIBLE else View.GONE
        binding.caption.visibility = if (chromeVisible) View.VISIBLE else View.GONE
    }

    // ---------------------------------------------------------------------
    // 操作
    // ---------------------------------------------------------------------

    private fun shareCurrent() {
        val item = currentItem() ?: return
        if (!MediaActions.share(this, listOf(item))) {
            snackbar(getString(R.string.viewer_share_failed))
        }
    }

    private fun openEditor() {
        val uri = currentUri() ?: return
        val mime = try {
            contentResolver.getType(Uri.parse(uri))
        } catch (e: Exception) {
            null
        }
        if (mime?.startsWith("video/") == true) {
            snackbar(getString(R.string.viewer_edit_video_unsupported))
            return
        }
        try {
            startActivity(EditorActivity.buildIntent(this, uri))
        } catch (e: Exception) {
            snackbar("无法打开编辑器：${e.message ?: "未知错误"}")
        }
    }

    private fun confirmDelete() {
        val item = currentItem() ?: return
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.viewer_delete_title)
            .setMessage(R.string.viewer_delete_message)
            .setPositiveButton(R.string.action_delete) { _, _ -> performDelete(item) }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    private fun performDelete(item: MediaItem) {
        lifecycleScope.launch {
            try {
                when (val result = repository.requestDelete(listOf(item))) {
                    is MediaDeleteResult.PendingUserConsent -> {
                        try {
                            deleteLauncher.launch(
                                IntentSenderRequest.Builder(result.intentSender).build()
                            )
                        } catch (e: Exception) {
                            snackbar("无法发起删除：${e.message ?: "系统限制"}")
                        }
                    }

                    is MediaDeleteResult.Deleted -> {
                        toast("已删除 ${result.count} 项")
                        setResult(RESULT_OK)
                        finish()
                    }

                    is MediaDeleteResult.Failure -> snackbar(result.message)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar("删除失败：${e.message ?: "未知错误"}")
            }
        }
    }

    private fun toggleFavorite() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
            snackbar(getString(R.string.viewer_favorite_unsupported))
            return
        }
        val item = currentItem() ?: return
        val target = !(favoriteStates[item.uri] ?: false)
        lifecycleScope.launch {
            try {
                val sender = repository.createFavoriteRequest(listOf(item), target)
                if (sender != null) {
                    pendingFavorite = item.uri to target
                    try {
                        favoriteLauncher.launch(IntentSenderRequest.Builder(sender).build())
                        return@launch
                    } catch (e: Exception) {
                        pendingFavorite = null
                    }
                }
                val updated = repository.setFavorite(listOf(item), target)
                if (updated) {
                    favoriteStates[item.uri] = target
                    updateFavoriteIcon()
                    toast(getString(R.string.viewer_favorite_done))
                } else {
                    snackbar(getString(R.string.viewer_favorite_unsupported))
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar("更新收藏失败：${e.message ?: "未知错误"}")
            }
        }
    }

    private fun showInfo() {
        val uriString = currentUri() ?: return
        lifecycleScope.launch {
            try {
                val message = withContext(Dispatchers.IO) {
                    buildInfoMessage(Uri.parse(uriString))
                }
                MaterialAlertDialogBuilder(this@PhotoViewerActivity)
                    .setTitle(R.string.viewer_exif_title)
                    .setMessage(message)
                    .setPositiveButton(R.string.action_confirm, null)
                    .show()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar("读取信息失败：${e.message ?: "未知错误"}")
            }
        }
    }

    private fun playVideo(uriString: String) {
        // TODO：首版不内嵌视频播放器（避免引入 ExoPlayer 与编解码兼容负担），
        // 交给系统/第三方播放器；后续可接入 Media3 做应用内播放与逐帧 LUT 预览。
        try {
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(Uri.parse(uriString), "video/*")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(intent)
        } catch (e: Exception) {
            snackbar("没有可用的视频播放器")
        }
    }

    // ---------------------------------------------------------------------
    // 辅助
    // ---------------------------------------------------------------------

    private fun currentUri(): String? = uris.getOrNull(currentPosition)

    private fun currentItem(): MediaItem? {
        val uriString = currentUri() ?: return null
        val uri = try {
            Uri.parse(uriString)
        } catch (e: Exception) {
            return null
        }
        val id = try {
            if (uri.scheme == "content") ContentUris.parseId(uri) else 0L
        } catch (e: Exception) {
            0L
        }
        val mime = try {
            contentResolver.getType(uri)
        } catch (e: Exception) {
            null
        }
        return MediaItem(
            id = id,
            uri = uriString,
            mimeType = mime,
            isVideo = mime?.startsWith("video/") == true
        )
    }

    private fun queryFavorite(uriString: String): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return false
        return try {
            val uri = Uri.parse(uriString)
            contentResolver.query(
                uri,
                arrayOf(MediaStore.MediaColumns.IS_FAVORITE),
                null,
                null,
                null
            )?.use { cursor ->
                cursor.moveToFirst() && !cursor.isNull(0) && cursor.getInt(0) == 1
            } ?: false
        } catch (e: Exception) {
            false
        }
    }

    /** 组装 EXIF / 文件信息文本；任何字段缺失显示"–"，不抛异常。 */
    private suspend fun buildInfoMessage(uri: Uri): String {
        val lines = ArrayList<String>(16)
        var displayName: String? = null
        var sizeBytes = 0L
        try {
            contentResolver.query(
                uri,
                arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                null,
                null,
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    displayName = cursor.getString(0)
                    if (!cursor.isNull(1)) sizeBytes = cursor.getLong(1)
                }
            }
        } catch (e: Exception) {
            // 忽略；继续用 EXIF。
        }
        val mime = try {
            contentResolver.getType(uri)
        } catch (e: Exception) {
            null
        }
        lines.add("文件：${displayName ?: uri.lastPathSegment ?: "未知"}")
        lines.add("类型：${mime ?: "未知"}")
        lines.add("大小：${Formatters.bytes(sizeBytes)}")

        val exif = try {
            ExifUtils.readFromUri(this, uri)
        } catch (e: Exception) {
            null
        }
        if (exif == null) {
            lines.add(getString(R.string.viewer_exif_empty))
            appendLcMeta(lines, uri)
            return lines.joinToString("\n")
        }
        if (exif.width != null && exif.height != null) {
            lines.add("尺寸：${exif.width} × ${exif.height}")
        }
        exif.dateTakenMs?.let { lines.add("拍摄时间：${Formatters.dateTime(it)}") }
        val camera = listOfNotNull(exif.make, exif.model).joinToString(" ").trim()
        if (camera.isNotEmpty()) lines.add("相机：$camera")
        lines.add("ISO：${Formatters.iso(exif.iso)}")
        lines.add("快门：${Formatters.shutter(exif.exposureTimeSeconds)}")
        lines.add("光圈：${Formatters.aperture(exif.fNumber)}")
        lines.add("焦距：${Formatters.focalLength(exif.focalLengthMm)}")
        lines.add("GPS：${Formatters.gps(exif.latitude, exif.longitude)}")
        lines.add("方向：${exif.orientation}")
        appendLcMeta(lines, uri)
        return lines.joinToString("\n")
    }

    /** 相机写入 EXIF UserComment 的 LC_META JSON（架构 §8.3）；损坏时静默忽略。 */
    private fun appendLcMeta(lines: MutableList<String>, uri: Uri) {
        val meta = readLcMeta(uri)
        if (meta.isEmpty()) return
        lines.add("")
        lines.add("LC_META 拍摄信息：")
        lines.addAll(meta)
    }

    private fun readLcMeta(uri: Uri): List<String> {
        val raw = try {
            contentResolver.openInputStream(uri)?.use { stream ->
                android.media.ExifInterface(stream).getAttribute(
                    android.media.ExifInterface.TAG_USER_COMMENT
                )
            }
        } catch (e: Exception) {
            null
        } ?: return emptyList()

        val marker = raw.indexOf("LC_META:")
        if (marker < 0) return emptyList()
        val start = raw.indexOf('{', marker)
        val end = raw.lastIndexOf('}')
        if (start < 0 || end <= start) return emptyList()
        val jsonText = raw.substring(start, end + 1)
        if (jsonText.length > MAX_META_CHARS) return emptyList()

        return try {
            val json = JSONObject(jsonText)
            val lines = ArrayList<String>(12)
            json.optString("device", "").trim().takeIf { it.isNotEmpty() }
                ?.let { lines.add("设备：$it") }
            json.optString("lens", "").trim().takeIf { it.isNotEmpty() }
                ?.let { lines.add("镜头：$it") }
            val iso = json.optInt("iso", -1)
            if (iso > 0) lines.add("ISO：$iso")
            val shutterNs = json.optLong("shutterNs", -1L)
            if (shutterNs > 0L) {
                lines.add("快门：${Formatters.shutter(shutterNs / 1_000_000_000.0)}")
            }
            val aperture = json.optDouble("aperture", Double.NaN)
            if (aperture.isFinite() && aperture > 0.0) {
                lines.add("光圈：f/${String.format(Locale.US, "%.1f", aperture)}")
            }
            val focal = json.optDouble("focalLengthMm", Double.NaN)
            if (focal.isFinite() && focal > 0.0) {
                lines.add("焦距：${String.format(Locale.US, "%.1f mm", focal)}")
            }
            val zoom = json.optDouble("zoomRatio", Double.NaN)
            if (zoom.isFinite() && zoom > 0.0 && abs(zoom - 1.0) > 0.001) {
                lines.add("变焦：${String.format(Locale.US, "%.2fx", zoom)}")
            }
            val kelvin = json.optInt("whiteBalanceKelvin", -1)
            if (kelvin > 0) lines.add("白平衡：${kelvin}K")
            val ev = json.optDouble("exposureCompensation", 0.0)
            if (ev.isFinite() && abs(ev) > 0.001) {
                lines.add("曝光补偿：${String.format(Locale.US, "%+.1f EV", ev)}")
            }
            if (json.has("flash")) {
                lines.add("闪光灯：${if (json.optBoolean("flash", false)) "开启" else "关闭"}")
            }
            val focus = json.optDouble("focusDistance", Double.NaN)
            if (focus.isFinite() && focus > 0.0) {
                lines.add("对焦距离：${String.format(Locale.US, "%.2f m", focus)}")
            }
            json.optString("lut", "").trim().takeIf { it.isNotEmpty() }
                ?.let { lines.add("LUT：$it") }
            if (json.has("flatProfile")) {
                lines.add("平化 Profile：${if (json.optBoolean("flatProfile", false)) "是" else "否"}")
            }
            val capturedAt = json.optLong("capturedAt", 0L)
            if (capturedAt > 0L) {
                lines.add("记录时间：${Formatters.dateTime(capturedAt)}")
            }
            lines
        } catch (e: Exception) {
            emptyList()
        }
    }

    companion object {
        private const val MAX_META_CHARS = 16 * 1024
    }

    private fun snackbar(message: String) {
        Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG).show()
    }

    private fun toast(message: String) {
        Toast.makeText(this, message, Toast.LENGTH_SHORT).show()
    }
}
