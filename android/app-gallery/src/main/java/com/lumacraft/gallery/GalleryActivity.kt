package com.lumacraft.gallery

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.util.Log
import android.view.View
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.core.view.isVisible
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import androidx.viewpager2.widget.ViewPager2
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.batch.BatchActivity
import com.lumacraft.gallery.data.GalleryMediaSource
import com.lumacraft.gallery.data.GalleryViewModel
import com.lumacraft.gallery.data.MediaObserver
import com.lumacraft.gallery.data.TimelinePager
import com.lumacraft.gallery.databinding.ActivityGalleryBinding
import com.lumacraft.gallery.util.MediaActions
import com.lumacraft.gallery.util.ViewerLauncher
import com.lumacraft.gallery.viewer.PhotoViewerActivity
import com.lumacraft.shared.interop.InteropContract
import com.lumacraft.shared.media.MediaDeleteResult
import com.lumacraft.shared.media.MediaPermissions
import com.lumacraft.shared.organize.MediaItem
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

/**
 * 相册主界面：底部导航（照片/相册/整理）+ 权限引导 + FAB 打开相机。
 *
 * 跨 Fragment 职责集中在这里：
 * - 请求媒体权限并在被拒/部分授权时展示引导或横幅；
 * - 发起系统删除/收藏授权请求（MediaStore.createDeleteRequest 等）；
 * - 处理 ACTION_VIEW / OPEN_LATEST / EDIT_MEDIA 互通 Intent；
 * - 监听 MediaStore 变化并广播刷新。
 */
class GalleryActivity : androidx.appcompat.app.AppCompatActivity() {

    private lateinit var binding: ActivityGalleryBinding
    private val viewModel: GalleryViewModel by viewModels()
    private var observer: MediaObserver? = null
    private var lastPermissionState: MediaPermissions.MediaAccessState? = null
    private var handledLaunchIntent = false

    /** 相册在后台（如编辑器页）期间收到的媒体变更，回到前台后再通知刷新。 */
    private var pendingMediaChange = false

    /** 删除/收藏系统授权请求的回调：用户确认后通知来源页面做局部刷新。 */
    private var pendingDeleteCallback: ((Boolean) -> Unit)? = null
    private var pendingFavoriteCallback: ((Boolean) -> Unit)? = null

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        refreshPermissionUi()
        // 用户可能刚在 Android 14 的"选择照片"界面更新了可见媒体集合，必须重新加载。
        viewModel.notifyMediaChanged()
    }

    private val deleteLauncher = registerForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        val callback = pendingDeleteCallback
        pendingDeleteCallback = null
        val approved = result.resultCode == Activity.RESULT_OK
        if (approved) {
            toast("已提交删除")
            viewModel.notifyMediaChanged()
        }
        callback?.invoke(approved)
    }

    private val favoriteLauncher = registerForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult()
    ) { result ->
        val callback = pendingFavoriteCallback
        pendingFavoriteCallback = null
        val approved = result.resultCode == Activity.RESULT_OK
        if (approved) {
            toast("已更新收藏状态")
            viewModel.notifyMediaChanged()
        }
        callback?.invoke(approved)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityGalleryBinding.inflate(layoutInflater)
        setContentView(binding.root)

        setupPager()
        setupBottomNav()
        setupPermissionButtons()
        setupFab()
        setupObserver()

        if (savedInstanceState == null) {
            refreshPermissionUi()
            handleIncomingIntent(intent, firstLaunch = true)
        } else {
            handledLaunchIntent = true
            refreshPermissionUi()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingIntent(intent, firstLaunch = false)
    }

    override fun onResume() {
        super.onResume()
        refreshPermissionUi()
        if (pendingMediaChange) {
            pendingMediaChange = false
            viewModel.notifyMediaChanged()
        }
    }

    override fun onDestroy() {
        observer?.stop()
        observer = null
        super.onDestroy()
    }

    // ---------------------------------------------------------------------
    // 初始化
    // ---------------------------------------------------------------------

    private fun setupPager() {
        binding.pager.adapter = GalleryPagerAdapter(this)
        binding.pager.offscreenPageLimit = 1
        binding.pager.registerOnPageChangeCallback(object : ViewPager2.OnPageChangeCallback() {
            override fun onPageSelected(position: Int) {
                val itemId = when (position) {
                    0 -> R.id.nav_photos
                    1 -> R.id.nav_albums
                    else -> R.id.nav_organize
                }
                if (binding.bottomNav.selectedItemId != itemId) {
                    binding.bottomNav.selectedItemId = itemId
                }
                updateFabVisibility()
            }
        })
        // 恢复实例状态时 ViewPager2 可能不触发 onPageSelected，主动同步一次底部导航与 FAB。
        binding.pager.post {
            val itemId = when (binding.pager.currentItem) {
                0 -> R.id.nav_photos
                1 -> R.id.nav_albums
                else -> R.id.nav_organize
            }
            if (binding.bottomNav.selectedItemId != itemId) {
                binding.bottomNav.selectedItemId = itemId
            }
            updateFabVisibility()
        }
    }

    private fun setupBottomNav() {
        binding.bottomNav.setOnItemSelectedListener { item ->
            val index = when (item.itemId) {
                R.id.nav_photos -> 0
                R.id.nav_albums -> 1
                R.id.nav_organize -> 2
                else -> return@setOnItemSelectedListener false
            }
            if (binding.pager.currentItem != index) {
                binding.pager.setCurrentItem(index, true)
            }
            updateFabVisibility()
            true
        }
    }

    private fun setupFab() {
        binding.fab.setOnClickListener { openCamera() }
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                viewModel.selection.collect { updateFabVisibility() }
            }
        }
        updateFabVisibility()
    }

    private fun setupPermissionButtons() {
        binding.permissionGrantButton.setOnClickListener { requestMediaPermissions() }
        binding.permissionSettingsButton.setOnClickListener {
            if (!MediaPermissions.openAppSettings(this)) {
                toast(getString(R.string.permission_denied_toast))
            }
        }
        binding.permissionManageButton.setOnClickListener { showPartialAccessDialog() }
    }

    private fun setupObserver() {
        val mediaObserver = MediaObserver(this) {
            refreshPermissionUi()
            if (lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)) {
                viewModel.notifyMediaChanged()
            } else {
                // 编辑器/查看器在前台时触发的媒体变更不能丢失，回到前台统一刷新。
                pendingMediaChange = true
            }
        }
        mediaObserver.start()
        observer = mediaObserver
    }

    // ---------------------------------------------------------------------
    // 权限
    // ---------------------------------------------------------------------

    private fun requestMediaPermissions() {
        val permissions = (
            MediaPermissions.requiredMediaPermissions().toList() +
                MediaPermissions.requiredWritePermissions().toList()
            ).distinct().toTypedArray()
        try {
            permissionLauncher.launch(permissions)
        } catch (e: Exception) {
            Log.w(TAG, "请求权限失败", e)
            toast(getString(R.string.permission_denied_toast))
        }
    }

    private fun refreshPermissionUi() {
        val state = MediaPermissions.state(this)
        val changed = lastPermissionState != null && lastPermissionState != state
        lastPermissionState = state

        binding.permissionOverlay.isVisible = state == MediaPermissions.MediaAccessState.DENIED
        binding.permissionBanner.isVisible = state == MediaPermissions.MediaAccessState.PARTIAL
        binding.permissionManageButton.isVisible =
            state == MediaPermissions.MediaAccessState.PARTIAL

        if (changed && state != MediaPermissions.MediaAccessState.DENIED) {
            viewModel.notifyMediaChanged()
        }
    }

    private fun showPartialAccessDialog() {
        val options = arrayOf("重新选择部分照片", "打开系统应用设置")
        MaterialAlertDialogBuilder(this)
            .setTitle("照片访问权限")
            .setItems(options) { _, which ->
                when (which) {
                    0 -> requestMediaPermissions()
                    else -> MediaPermissions.openAppSettings(this)
                }
            }
            .setNegativeButton(R.string.action_cancel, null)
            .show()
    }

    /** 部分 Android 14 设备只授予 READ_MEDIA_VISUAL_USER_SELECTED，这里给出对应提示。 */
    fun isMediaAccessAvailable(): Boolean = MediaPermissions.hasAnyAccess(this)

    // ---------------------------------------------------------------------
    // 互通 Intent
    // ---------------------------------------------------------------------

    private fun handleIncomingIntent(intent: Intent?, firstLaunch: Boolean) {
        if (intent == null) return
        if (handledLaunchIntent && firstLaunch) return
        handledLaunchIntent = true

        when (intent.action) {
            Intent.ACTION_VIEW -> {
                val uri = intent.data ?: parseExtraUri(intent)
                if (uri != null) openSingleMedia(uri)
            }

            InteropContract.ACTION_OPEN_LATEST -> {
                if (isMediaAccessAvailable()) openLatestMedia()
            }

            InteropContract.ACTION_EDIT_MEDIA -> {
                val uri = intent.data ?: parseExtraUri(intent)
                if (uri != null) openEditor(uri)
            }
        }
    }

    private fun parseExtraUri(intent: Intent): Uri? {
        val raw = intent.getStringExtra(InteropContract.EXTRA_MEDIA_URI) ?: return null
        return try {
            if (raw.isBlank()) null else Uri.parse(raw)
        } catch (e: Exception) {
            null
        }
    }

    private fun openSingleMedia(uri: Uri) {
        ViewerLauncher.openUris(
            context = this,
            uris = listOf(uri.toString()),
            position = 0,
            title = uri.lastPathSegment ?: ""
        )
    }

    private fun openEditor(uri: Uri) {
        try {
            startActivity(
                com.lumacraft.gallery.editor.EditorActivity.buildIntent(this, uri.toString())
            )
        } catch (e: Exception) {
            Log.w(TAG, "打开编辑器失败", e)
            toast("无法打开编辑器：${e.message ?: "未知错误"}")
        }
    }

    private fun openLatestMedia() {
        lifecycleScope.launch {
            try {
                val pager = TimelinePager(viewModel.source, GalleryMediaSource.Filter())
                val items = pager.loadNext(60)
                if (items.isEmpty()) {
                    snackbar("媒体库中还没有照片")
                } else {
                    ViewerLauncher.open(this@GalleryActivity, items, 0)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "打开最新照片失败", e)
                snackbar("打开最新照片失败")
            }
        }
    }

    // ---------------------------------------------------------------------
    // 相机 / 跨页操作
    // ---------------------------------------------------------------------

    private fun openCamera() {
        val intent = try {
            InteropContract.openCameraIntent()
        } catch (e: Exception) {
            null
        }
        if (intent == null) {
            snackbar(getString(R.string.camera_not_installed))
            return
        }
        if (!InteropContract.canResolve(this, intent)) {
            snackbar(getString(R.string.camera_not_installed)).setAction(R.string.action_retry) {
                openCamera()
            }
            return
        }
        try {
            startActivity(intent)
        } catch (e: Exception) {
            Log.w(TAG, "启动相机失败", e)
            snackbar(getString(R.string.camera_not_installed))
        }
    }

    fun openViewer(items: List<MediaItem>, position: Int) {
        ViewerLauncher.open(this, items, position)
    }

    fun openBatchExport(items: List<MediaItem>) {
        val images = items.filter { !it.isVideo }
        if (images.isEmpty()) {
            snackbar(getString(R.string.batch_none_selected))
            return
        }
        try {
            startActivity(BatchActivity.buildIntent(this, images.map { it.uri }))
        } catch (e: Exception) {
            Log.w(TAG, "打开批量导出失败", e)
            snackbar("无法打开批量导出")
        }
    }

    /**
     * 请求删除；Android 11+ 拉起系统确认弹窗，旧版本直接删除。
     * [onDone] 在用户确认/完成后回调 true，可由页面移除对应条目。
     */
    fun requestDelete(items: List<MediaItem>, onDone: ((Boolean) -> Unit)? = null) {
        if (items.isEmpty()) {
            onDone?.invoke(false)
            return
        }
        lifecycleScope.launch {
            try {
                when (val result = viewModel.repository.requestDelete(items)) {
                    is MediaDeleteResult.PendingUserConsent -> {
                        pendingDeleteCallback = onDone
                        try {
                            deleteLauncher.launch(
                                IntentSenderRequest.Builder(result.intentSender).build()
                            )
                        } catch (e: Exception) {
                            pendingDeleteCallback = null
                            Log.w(TAG, "发起删除确认失败", e)
                            snackbar("无法发起删除确认：${e.message ?: "系统限制"}")
                            onDone?.invoke(false)
                        }
                    }

                    is MediaDeleteResult.Deleted -> {
                        toast("已删除 ${result.count} 项")
                        viewModel.notifyMediaChanged()
                        onDone?.invoke(true)
                    }

                    is MediaDeleteResult.Failure -> {
                        snackbar(result.message)
                        onDone?.invoke(false)
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "删除失败", e)
                snackbar("删除失败：${e.message ?: "未知错误"}")
                onDone?.invoke(false)
            }
        }
    }

    /** 设置收藏；Android 11+ 优先走系统授权请求（可修改其他应用媒体）。 */
    fun setFavoriteAction(
        items: List<MediaItem>,
        favorite: Boolean,
        onDone: ((Boolean) -> Unit)? = null
    ) {
        if (items.isEmpty()) {
            onDone?.invoke(false)
            return
        }
        lifecycleScope.launch {
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    val sender = viewModel.repository.createFavoriteRequest(items, favorite)
                    if (sender != null) {
                        pendingFavoriteCallback = onDone
                        try {
                            favoriteLauncher.launch(
                                IntentSenderRequest.Builder(sender).build()
                            )
                            return@launch
                        } catch (e: Exception) {
                            pendingFavoriteCallback = null
                            Log.w(TAG, "发起收藏确认失败，尝试直接更新", e)
                        }
                    }
                }
                val updated = viewModel.repository.setFavorite(items, favorite)
                if (updated) {
                    toast(getString(R.string.viewer_favorite_done))
                    viewModel.notifyMediaChanged()
                    onDone?.invoke(true)
                } else {
                    snackbar(getString(R.string.viewer_favorite_unsupported))
                    onDone?.invoke(false)
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                Log.w(TAG, "更新收藏失败", e)
                snackbar("更新收藏失败：${e.message ?: "未知错误"}")
                onDone?.invoke(false)
            }
        }
    }

    fun setFabVisible(visible: Boolean) {
        binding.fab.isVisible = visible
    }

    fun shareItems(items: List<MediaItem>) {
        if (!MediaActions.share(this, items)) {
            snackbar(getString(R.string.viewer_share_failed))
        }
    }

    fun showMessage(message: String) {
        snackbar(message)
    }

    private fun updateFabVisibility() {
        val selectionActive = viewModel.selection.value.isNotEmpty()
        binding.fab.isVisible = binding.pager.currentItem == 0 && !selectionActive
    }

    private fun snackbar(message: String): Snackbar {
        return Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG)
            .also { it.show() }
    }

    private fun toast(message: String) {
        android.widget.Toast.makeText(this, message, android.widget.Toast.LENGTH_SHORT).show()
    }

    companion object {
        private const val TAG = "GalleryActivity"
    }
}
