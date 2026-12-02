package com.lumacraft.gallery.sync

import android.net.Uri
import android.os.Bundle
import android.text.format.DateUtils
import android.widget.Toast
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.isVisible
import androidx.core.widget.doAfterTextChanged
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.LinearLayoutManager
import com.google.android.material.dialog.MaterialAlertDialogBuilder
import com.google.android.material.snackbar.Snackbar
import com.lumacraft.gallery.R
import com.lumacraft.gallery.databinding.ActivitySyncBinding
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

/**
 * 手机 ↔ 电脑配对同步页。
 *
 * 流程：
 * 1. 扫描局域网（UDP 47822）或手动输入 IP，选择电脑；
 * 2. 输入电脑端显示的 6 位配对码完成配对，保存 token；
 * 3. 再次进入时自动用保存地址 + token 重连，失败自动重新发现；
 * 4. 选择照片手动同步，或开启自动同步（仅新增照片）；
 * 5. 可解除配对。
 */
class SyncActivity : AppCompatActivity() {

    private lateinit var binding: ActivitySyncBinding
    private val manager: PhotoSyncManager by lazy { PhotoSyncManager.get(this) }
    private val store: SyncStore by lazy { SyncStore(this) }

    private lateinit var deviceAdapter: SyncDeviceAdapter
    private var endpoints: List<SyncEndpoint> = emptyList()
    private var selectedEndpoint: SyncEndpoint? = null

    private var scanning = false
    private var connecting = false
    private var pairing = false
    private var syncing = false
    private var suppressAutoSwitchCallback = false

    private val pickPhotosLauncher = registerForActivityResult(
        ActivityResultContracts.PickMultipleVisualMedia(MAX_SYNC_PHOTOS)
    ) { uris ->
        onPhotosPicked(uris)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivitySyncBinding.inflate(layoutInflater)
        setContentView(binding.root)

        binding.toolbar.setNavigationOnClickListener { finish() }
        setupDeviceList()
        setupInputs()
        setupButtons()

        renderSavedState()
        updateActions()
        if (manager.isPaired()) {
            autoConnect()
        }
    }

    override fun onResume() {
        super.onResume()
        // 自动同步期间 token 失效会关闭开关，回到页面时同步 UI 状态。
        syncSwitchFromStore()
        updateActions()
    }

    // ---------------------------------------------------------------------
    // 初始化
    // ---------------------------------------------------------------------

    private fun setupDeviceList() {
        deviceAdapter = SyncDeviceAdapter { endpoint -> selectEndpoint(endpoint) }
        binding.deviceList.layoutManager = LinearLayoutManager(this)
        binding.deviceList.adapter = deviceAdapter
        binding.deviceList.isNestedScrollingEnabled = false
    }

    private fun setupInputs() {
        binding.pairCodeInput.doAfterTextChanged { editable ->
            val current = editable?.toString().orEmpty()
            val digits = current.filter { it in '0'..'9' }.take(SyncProtocol.PAIR_CODE_LENGTH)
            if (digits != current) {
                binding.pairCodeInput.setText(digits)
                binding.pairCodeInput.setSelection(digits.length)
            }
            updateActions()
        }
        binding.manualIpInput.doAfterTextChanged { updateActions() }
        binding.manualPortInput.doAfterTextChanged { updateActions() }
        binding.autoSyncSwitch.setOnCheckedChangeListener { _, checked ->
            onAutoSyncToggled(checked)
        }
    }

    private fun setupButtons() {
        binding.scanButton.setOnClickListener { scanComputers() }
        binding.reconnectButton.setOnClickListener { reconnect() }
        binding.manualConnectButton.setOnClickListener { connectManualIp() }
        binding.pairButton.setOnClickListener { pairWithCode() }
        binding.pickPhotosButton.setOnClickListener { launchPhotoPicker() }
        binding.unpairButton.setOnClickListener { confirmUnpair() }
    }

    // ---------------------------------------------------------------------
    // 状态渲染
    // ---------------------------------------------------------------------

    private fun renderSavedState() {
        val saved = store.savedEndpoint()
        if (manager.isPaired() && saved != null) {
            selectedEndpoint = saved
            binding.connectionTitle.text = getString(R.string.sync_status_connecting)
            binding.connectionDetail.text = getString(
                R.string.sync_status_saved_detail,
                saved.displayName,
                saved.address
            )
            binding.connectionExtra.isVisible = false
        } else {
            renderUnpaired()
        }
        syncSwitchFromStore()
    }

    private fun renderUnpaired() {
        binding.connectionTitle.text = getString(R.string.sync_status_unpaired)
        binding.connectionDetail.text = getString(R.string.sync_status_unpaired_detail)
        binding.connectionExtra.isVisible = false
        syncSwitchFromStore()
    }

    private fun renderConnection(result: SyncConnectionResult) {
        when (result) {
            is SyncConnectionResult.Connected -> {
                val endpoint = result.endpoint
                binding.connectionTitle.text =
                    getString(R.string.sync_status_connected, endpoint.displayName)
                val status = result.status
                binding.connectionDetail.text = if (status != null) {
                    getString(
                        R.string.sync_status_connected_detail,
                        endpoint.address,
                        status.received,
                        status.folder.ifBlank { "—" }
                    )
                } else {
                    getString(R.string.sync_status_connected_no_status, endpoint.address)
                }
                val lastSync = lastSyncText()
                binding.connectionExtra.text = lastSync
                binding.connectionExtra.isVisible = lastSync.isNotBlank()
            }

            is SyncConnectionResult.TokenInvalid -> {
                result.endpoint?.let { endpoint ->
                    selectedEndpoint = endpoint
                    if (endpoints.none { it.ip == endpoint.ip && it.port == endpoint.port }) {
                        endpoints = endpoints + endpoint
                    }
                    deviceAdapter.submit(endpoints, endpoint.ip)
                    binding.deviceEmpty.isVisible = endpoints.isEmpty()
                }
                binding.connectionTitle.text = getString(R.string.sync_status_token_invalid)
                binding.connectionDetail.text =
                    getString(R.string.sync_status_token_invalid_detail)
                binding.connectionExtra.isVisible = false
            }

            SyncConnectionResult.NotPaired -> renderUnpaired()

            is SyncConnectionResult.Failed -> {
                val saved = result.savedEndpoint ?: store.savedEndpoint()
                binding.connectionTitle.text = getString(R.string.sync_status_failed)
                binding.connectionDetail.text = if (saved != null) {
                    getString(
                        R.string.sync_status_failed_detail,
                        saved.displayName,
                        saved.address,
                        result.message
                    )
                } else {
                    result.message
                }
                binding.connectionExtra.isVisible = false
            }
        }
        syncSwitchFromStore()
        updateActions()
    }

    private fun syncSwitchFromStore() {
        suppressAutoSwitchCallback = true
        binding.autoSyncSwitch.isChecked = manager.isPaired() && store.autoSyncEnabled
        binding.autoSyncSwitch.isEnabled = manager.isPaired()
        suppressAutoSwitchCallback = false
    }

    private fun updateActions() {
        val paired = manager.isPaired()
        val code = binding.pairCodeInput.text?.toString().orEmpty()
        binding.scanButton.isEnabled = !scanning && !syncing
        binding.reconnectButton.isEnabled = paired && !connecting && !syncing
        binding.manualConnectButton.isEnabled = !connecting && !scanning && !syncing
        binding.pairButton.isEnabled = selectedEndpoint != null &&
            SyncProtocol.isValidPairingCode(code) &&
            !pairing && !syncing
        binding.pickPhotosButton.isEnabled = paired && !syncing
        binding.autoSyncSwitch.isEnabled = paired
        binding.unpairButton.isVisible = paired
        binding.scanProgress.isVisible = scanning
        binding.connectionProgress.isVisible = connecting
        binding.pairProgress.isVisible = pairing
    }

    private fun lastSyncText(): String {
        val last = store.lastSyncAtMs
        if (last <= 0L) return ""
        val relative = DateUtils.getRelativeTimeSpanString(
            last,
            System.currentTimeMillis(),
            DateUtils.MINUTE_IN_MILLIS
        )
        return getString(R.string.sync_last_sync, relative)
    }

    // ---------------------------------------------------------------------
    // 发现 / 重连
    // ---------------------------------------------------------------------

    private fun scanComputers() {
        if (scanning || syncing) return
        scanning = true
        updateActions()
        lifecycleScope.launch {
            try {
                val found = manager.discoverComputers()
                endpoints = found
                if (selectedEndpoint != null &&
                    found.none { it.ip == selectedEndpoint?.ip && it.port == selectedEndpoint?.port }
                ) {
                    selectedEndpoint = null
                }
                deviceAdapter.submit(endpoints, selectedEndpoint?.ip)
                binding.deviceEmpty.isVisible = found.isEmpty()
                if (found.isEmpty()) {
                    snackbar(getString(R.string.sync_scan_empty))
                } else {
                    snackbar(getString(R.string.sync_scan_found, found.size))
                    if (selectedEndpoint == null && found.size == 1) {
                        selectEndpoint(found.first())
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: SyncException) {
                snackbar(e.message ?: getString(R.string.sync_generic_error, "扫描失败"))
            } catch (e: Exception) {
                snackbar(getString(R.string.sync_generic_error, e.message ?: "扫描失败"))
            } finally {
                scanning = false
                updateActions()
            }
        }
    }

    private fun selectEndpoint(endpoint: SyncEndpoint) {
        selectedEndpoint = endpoint
        deviceAdapter.submit(endpoints, endpoint.ip)
        binding.deviceEmpty.isVisible = endpoints.isEmpty()
        updateActions()
    }

    private fun autoConnect() {
        if (connecting || syncing) return
        connecting = true
        updateActions()
        lifecycleScope.launch {
            val result = try {
                manager.connect()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                SyncConnectionResult.Failed(
                    e.message ?: "连接失败",
                    store.savedEndpoint()
                )
            }
            connecting = false
            renderConnection(result)
        }
    }

    private fun reconnect() {
        if (connecting || syncing) return
        connecting = true
        updateActions()
        lifecycleScope.launch {
            val result = try {
                manager.connect()
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                SyncConnectionResult.Failed(
                    e.message ?: "连接失败",
                    store.savedEndpoint()
                )
            }
            connecting = false
            renderConnection(result)
            when (result) {
                is SyncConnectionResult.Connected ->
                    snackbar(getString(R.string.sync_reconnected, result.endpoint.displayName))
                is SyncConnectionResult.TokenInvalid ->
                    snackbar(getString(R.string.sync_result_token_invalid))
                SyncConnectionResult.NotPaired ->
                    snackbar(getString(R.string.sync_result_not_paired))
                is SyncConnectionResult.Failed ->
                    snackbar(result.message)
            }
        }
    }

    private fun connectManualIp() {
        binding.manualIpLayout.error = null
        binding.manualPortLayout.error = null
        val ip = binding.manualIpInput.text?.toString()?.trim().orEmpty()
        val port = binding.manualPortInput.text?.toString()?.trim()?.toIntOrNull()
            ?: SyncProtocol.HTTP_PORT
        if (!SyncProtocol.isValidIpv4(ip)) {
            binding.manualIpLayout.error = getString(R.string.sync_manual_invalid_ip)
            return
        }
        if (!SyncProtocol.isValidPort(port)) {
            binding.manualPortLayout.error = getString(R.string.sync_manual_invalid_port)
            return
        }
        if (connecting || scanning || syncing) return
        connecting = true
        updateActions()
        lifecycleScope.launch {
            try {
                val ping = manager.probe(ip, port)
                val endpoint = SyncEndpoint(ping.name, ip, port)
                if (endpoints.none { it.ip == endpoint.ip && it.port == endpoint.port }) {
                    endpoints = endpoints + endpoint
                }
                deviceAdapter.submit(endpoints, endpoint.ip)
                binding.deviceEmpty.isVisible = endpoints.isEmpty()
                selectEndpoint(endpoint)
                snackbar(getString(R.string.sync_manual_found, ping.name))
            } catch (e: CancellationException) {
                throw e
            } catch (e: SyncException) {
                snackbar(getString(R.string.sync_manual_probe_failed, e.message ?: "网络错误"))
            } catch (e: Exception) {
                snackbar(
                    getString(
                        R.string.sync_manual_probe_failed,
                        e.message ?: "未知错误"
                    )
                )
            } finally {
                connecting = false
                updateActions()
            }
        }
    }

    // ---------------------------------------------------------------------
    // 配对
    // ---------------------------------------------------------------------

    private fun pairWithCode() {
        val endpoint = selectedEndpoint
        if (endpoint == null) {
            snackbar(getString(R.string.sync_pair_need_selection))
            return
        }
        val code = binding.pairCodeInput.text?.toString().orEmpty()
        if (!SyncProtocol.isValidPairingCode(code)) {
            snackbar(getString(R.string.sync_pair_invalid_code))
            return
        }
        if (pairing || syncing) return
        pairing = true
        updateActions()
        lifecycleScope.launch {
            try {
                val result = manager.pair(endpoint, code)
                binding.pairCodeInput.setText("")
                renderConnection(result)
                val name = (result as? SyncConnectionResult.Connected)
                    ?.endpoint?.displayName ?: endpoint.displayName
                snackbar(getString(R.string.sync_pair_success, name))
            } catch (e: CancellationException) {
                throw e
            } catch (e: SyncAuthException) {
                val message = when (e.errorCode) {
                    "invalid_code" -> getString(R.string.sync_pair_invalid_code_server)
                    "too_many_attempts" -> getString(R.string.sync_pair_rate_limited)
                    else -> getString(
                        R.string.sync_pair_failed,
                        e.message ?: "认证失败"
                    )
                }
                snackbar(message)
            } catch (e: SyncHttpException) {
                val message = if (e.statusCode == 429) {
                    getString(R.string.sync_pair_rate_limited)
                } else {
                    getString(R.string.sync_pair_failed, e.message ?: "HTTP ${e.statusCode}")
                }
                snackbar(message)
            } catch (e: SyncException) {
                snackbar(getString(R.string.sync_pair_failed, e.message ?: "网络错误"))
            } catch (e: Exception) {
                snackbar(getString(R.string.sync_pair_failed, e.message ?: "未知错误"))
            } finally {
                pairing = false
                updateActions()
            }
        }
    }

    // ---------------------------------------------------------------------
    // 同步
    // ---------------------------------------------------------------------

    private fun onAutoSyncToggled(checked: Boolean) {
        if (suppressAutoSwitchCallback) return
        if (checked && !manager.isPaired()) {
            suppressAutoSwitchCallback = true
            binding.autoSyncSwitch.isChecked = false
            suppressAutoSwitchCallback = false
            snackbar(getString(R.string.sync_need_pair_first))
            return
        }
        manager.setAutoSyncEnabled(checked)
        snackbar(
            getString(
                if (checked) R.string.sync_auto_enabled else R.string.sync_auto_disabled
            )
        )
        updateActions()
    }

    private fun launchPhotoPicker() {
        if (!manager.isPaired()) {
            snackbar(getString(R.string.sync_need_pair_first))
            return
        }
        if (syncing) {
            snackbar(getString(R.string.sync_busy))
            return
        }
        try {
            pickPhotosLauncher.launch(
                PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)
            )
        } catch (e: Exception) {
            snackbar(
                getString(
                    R.string.sync_generic_error,
                    e.message ?: "无法打开照片选择器"
                )
            )
        }
    }

    private fun onPhotosPicked(uris: List<Uri>) {
        if (uris.isEmpty()) return
        val unique = uris.distinct()
        if (unique.size > MAX_SYNC_PHOTOS) {
            snackbar(getString(R.string.sync_pick_limit))
        }
        startManualSync(unique.take(MAX_SYNC_PHOTOS))
    }

    private fun startManualSync(uris: List<Uri>) {
        if (uris.isEmpty()) return
        if (syncing) {
            snackbar(getString(R.string.sync_busy))
            return
        }
        if (!manager.isPaired()) {
            snackbar(getString(R.string.sync_need_pair_first))
            return
        }
        syncing = true
        binding.syncProgress.max = uris.size
        binding.syncProgress.progress = 0
        binding.syncProgress.isVisible = true
        binding.syncProgressText.text = getString(R.string.sync_progress_preparing)
        binding.syncProgressText.isVisible = true
        updateActions()
        lifecycleScope.launch {
            try {
                val result = manager.syncUris(uris) { progress ->
                    runOnUiThread {
                        if (isFinishing || isDestroyed) return@runOnUiThread
                        binding.syncProgress.max = progress.total.coerceAtLeast(1)
                        binding.syncProgress.progress = progress.current
                        binding.syncProgressText.text = getString(
                            R.string.sync_progress_item,
                            progress.current,
                            progress.total,
                            progress.fileName
                        )
                    }
                }
                renderSyncResult(result)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar(
                    getString(
                        R.string.sync_result_connection_failed,
                        e.message ?: "未知错误"
                    )
                )
            } finally {
                syncing = false
                binding.syncProgress.isVisible = false
                binding.syncProgressText.isVisible = false
                updateActions()
            }
        }
    }

    private fun renderSyncResult(result: SyncRunResult) {
        when (result) {
            is SyncRunResult.Completed -> {
                val message = if (result.failures.isEmpty()) {
                    getString(R.string.sync_result_success, result.succeeded)
                } else {
                    getString(
                        R.string.sync_result_partial,
                        result.succeeded,
                        result.failures.size
                    )
                }
                val snackbar = Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG)
                if (result.failures.isNotEmpty()) {
                    snackbar.setAction(R.string.sync_result_failures_detail) {
                        showFailures(result.failures)
                    }
                }
                snackbar.show()
            }

            is SyncRunResult.TokenInvalid -> {
                snackbar(getString(R.string.sync_result_token_invalid))
                renderConnection(SyncConnectionResult.TokenInvalid(store.savedEndpoint()))
            }

            SyncRunResult.NotPaired -> snackbar(getString(R.string.sync_result_not_paired))

            is SyncRunResult.ConnectionFailed ->
                snackbar(getString(R.string.sync_result_connection_failed, result.message))

            SyncRunResult.Busy -> snackbar(getString(R.string.sync_busy))
        }
    }

    private fun showFailures(failures: List<SyncFailure>) {
        val text = failures.take(MAX_FAILURE_LINES).joinToString("\n") { failure ->
            "${failure.fileName}：${failure.reason}"
        } + if (failures.size > MAX_FAILURE_LINES) {
            "\n…共 ${failures.size} 张失败"
        } else {
            ""
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.sync_result_failures_detail)
            .setMessage(text)
            .setPositiveButton(R.string.action_confirm, null)
            .show()
    }

    // ---------------------------------------------------------------------
    // 解除配对
    // ---------------------------------------------------------------------

    private fun confirmUnpair() {
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.sync_unpair_title)
            .setMessage(R.string.sync_unpair_message)
            .setPositiveButton(R.string.sync_unpair_confirm) { _, _ ->
                manager.unpair()
                endpoints = emptyList()
                selectedEndpoint = null
                deviceAdapter.submit(emptyList(), null)
                binding.deviceEmpty.isVisible = true
                renderUnpaired()
                updateActions()
                Toast.makeText(
                    this,
                    getString(R.string.sync_unpaired_toast),
                    Toast.LENGTH_SHORT
                ).show()
            }
            .setNegativeButton(R.string.sync_unpair_keep, null)
            .show()
    }

    private fun snackbar(message: String): Snackbar {
        return Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG)
            .also { it.show() }
    }

    private companion object {
        const val MAX_SYNC_PHOTOS = 50
        const val MAX_FAILURE_LINES = 20
    }
}
