package com.lumacraft.gallery.sync

import android.net.Uri
import android.os.Bundle
import android.text.format.DateUtils
import android.widget.ArrayAdapter
import android.widget.Toast
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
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
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.util.Locale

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

    private val bleDiscovery = BleDiscovery()

    // 连接与任务放在进程级持有者中：切页/重建/退后台不丢连接。
    private var p2pClient: SecureP2pClient?
        get() = P2pSessionHolder.client
        set(value) {
            P2pSessionHolder.client = value
            if (value != null) P2pKeepAliveService.start(this)
        }

    private var p2pConnecting: Boolean
        get() = P2pSessionHolder.connecting
        set(value) {
            P2pSessionHolder.connecting = value
        }

    private var p2pProcessing: Boolean
        get() = P2pSessionHolder.processing
        set(value) {
            P2pSessionHolder.processing = value
        }

    private var p2pJob: Job?
        get() = P2pSessionHolder.job
        set(value) {
            P2pSessionHolder.job = value
        }

    private var workflows: List<WorkflowInfo>
        get() = P2pSessionHolder.workflows
        set(value) {
            P2pSessionHolder.workflows = value
        }

    private var selectedWorkflow: WorkflowInfo?
        get() = P2pSessionHolder.selectedWorkflow
        set(value) {
            P2pSessionHolder.selectedWorkflow = value
        }

    private val pickPhotosLauncher = registerForActivityResult(
        ActivityResultContracts.PickMultipleVisualMedia(MAX_SYNC_PHOTOS)
    ) { uris ->
        onPhotosPicked(uris)
    }

    /** 任意文件：视频、点云/深度图、标注、SLAM 数据集附件等。 */
    private val pickFilesLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        onFilesPicked(uris)
    }

    private val pickProcessPhotosLauncher = registerForActivityResult(
        ActivityResultContracts.PickMultipleVisualMedia(SyncProtocol.P2P_MAX_BATCH_PHOTOS)
    ) { uris ->
        onProcessPhotosPicked(uris)
    }

    /** 蓝牙权限请求完成后继续扫描（无论是否授予，都回退 UDP）。 */
    private val blePermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        val supported = BleDiscovery.isSupported(this)
        val granted = BleDiscovery.hasScanPermission(this)
        if (supported && !granted) {
            snackbar(getString(R.string.sync_p2p_bluetooth_denied))
        }
        startScan(allowBluetooth = granted)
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
        renderRelayInputs()
        updateActions()
        if (manager.isPaired()) {
            autoConnect()
            refreshP2p(loadWorkflows = true)
        }
    }

    override fun onResume() {
        super.onResume()
        // 自动同步期间 token 失效会关闭开关，回到页面时同步 UI 状态。
        syncSwitchFromStore()
        updateActions()
        renderP2pSessionState()
        if (P2pSessionHolder.hasSession() || p2pProcessing) {
            P2pKeepAliveService.start(this)
        }
        if (manager.isPaired() && p2pClient == null && !p2pConnecting && !p2pProcessing) {
            refreshP2p(loadWorkflows = workflows.isEmpty())
        }
    }

    override fun onDestroy() {
        // 不关闭连接、不取消任务：由 P2pSessionHolder + 前台服务在后台保活。
        if (P2pSessionHolder.hasSession() || p2pProcessing) {
            P2pKeepAliveService.start(this)
        }
        super.onDestroy()
    }

    /** 从进程级持有者恢复连接状态、处理进度与结果，切页回来不会显示“未连接”。 */
    private fun renderP2pSessionState() {
        val client = p2pClient
        if (client?.connected == true) {
            binding.p2pStatusText.text = getString(
                R.string.sync_p2p_status_connected,
                client.peerName.ifBlank { "PC" }
            )
        } else if (p2pProcessing) {
            binding.p2pStatusText.text = getString(R.string.sync_p2p_status_connecting)
        }
        P2pSessionHolder.progressPercent.takeIf { it >= 0 }?.let {
            binding.p2pProgress.isVisible = true
            binding.p2pProgress.progress = it
        }
        P2pSessionHolder.progressText?.takeIf { it.isNotBlank() }?.let {
            binding.p2pProgressText.isVisible = true
            binding.p2pProgressText.text = it
        }
        P2pSessionHolder.resultText?.takeIf { it.isNotBlank() }?.let {
            binding.p2pResultText.isVisible = true
            binding.p2pResultText.text = it
        }
        binding.p2pCancelButton.isVisible = p2pProcessing
        val list = workflows
        if (list.isNotEmpty()) populateWorkflows(list)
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
        binding.p2pWorkflowDropdown.setOnItemClickListener { _, _, position, _ ->
            selectedWorkflow = workflows.getOrNull(position)
        }
        binding.relayRoomInput.doAfterTextChanged { editable ->
            val current = editable?.toString().orEmpty()
            val hex = current.filter { Character.digit(it, 16) >= 0 }
                .take(RELAY_ROOM_LENGTH)
                .lowercase(Locale.US)
            if (hex != current) {
                binding.relayRoomInput.setText(hex)
                binding.relayRoomInput.setSelection(hex.length)
            }
        }
    }

    private fun setupButtons() {
        binding.scanButton.setOnClickListener { scanComputers() }
        binding.reconnectButton.setOnClickListener { reconnect() }
        binding.manualConnectButton.setOnClickListener { connectManualIp() }
        binding.pairButton.setOnClickListener { pairWithCode() }
        binding.pickPhotosButton.setOnClickListener { launchPhotoPicker() }
        binding.pickFilesButton.setOnClickListener { launchFilePicker() }
        binding.unpairButton.setOnClickListener { confirmUnpair() }

        binding.p2pRefreshButton.setOnClickListener {
            if (!manager.isPaired()) {
                snackbar(getString(R.string.sync_p2p_need_pair))
            } else {
                refreshP2p(loadWorkflows = true, announce = true)
            }
        }
        binding.p2pPickButton.setOnClickListener { launchProcessPicker() }
        binding.p2pBatchButton.setOnClickListener { startBatchProcessing() }
        binding.p2pAlbumButton.setOnClickListener { showPcAlbum() }
        binding.p2pCancelButton.setOnClickListener { cancelP2pProcessing() }
        binding.saveRelayButton.setOnClickListener { saveRelaySettings() }

        binding.modeToggle.addOnButtonCheckedListener { _, checkedId, isChecked ->
            if (isChecked) {
                applyMode(checkedId == R.id.modeRemoteButton)
            }
        }
        if (intent.getBooleanExtra(EXTRA_REMOTE_ONLY, false)) {
            binding.modeToggle.check(R.id.modeRemoteButton)
        } else {
            applyMode(false)
        }
    }

    /** 手机同步 / 远程处理两个独立模式：远程模式只保留 P2P 处理与连接状态。 */
    private fun applyMode(remote: Boolean) {
        binding.syncSectionTitle.isVisible = !remote
        binding.autoSyncSwitch.isVisible = !remote
        binding.autoSyncHint.isVisible = !remote
        binding.pickPhotosButton.isVisible = !remote
        binding.pickFilesButton.isVisible = !remote
        // 远程模式下配对码属于 HTTP 同步入口，P2P 复用已保存的配对密钥，不再重复显示。
        binding.pairSectionTitle.isVisible = !remote
        binding.pairCodeLayout.isVisible = !remote
        binding.pairActions.isVisible = !remote
        // 两个模式彻底分开：手机同步不再显示电脑处理卡，远程处理不再显示 HTTP 连接/发现区。
        binding.p2pCard.isVisible = remote
        binding.syncConnectionCard.isVisible = !remote
        binding.syncDiscoveryTitle.isVisible = !remote
        binding.syncDiscoveryActions.isVisible = !remote
        binding.scanProgress.isVisible = !remote && binding.scanProgress.isVisible
        binding.deviceList.isVisible = !remote
        binding.deviceEmpty.isVisible = !remote
        binding.manualConnectButton.isVisible = !remote
        binding.manualIpRow.isVisible = !remote
        if (remote) {
            binding.syncProgress.isVisible = false
            binding.syncProgressText.isVisible = false
            binding.toolbar.title = getString(R.string.sync_remote_title)
        } else {
            binding.toolbar.title = getString(R.string.sync_title)
        }
    }

    private fun renderRelayInputs() {
        binding.relayHostInput.setText(store.relayHost.orEmpty())
        binding.relayPortInput.setText(store.relayPort.toString())
        binding.relayRoomInput.setText(store.relayRoom.orEmpty())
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
        clearP2pState()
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
                // 电脑端已重置配对：P2P 会话与旧 p2pKey 一并失效。
                clearP2pState()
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
        val ticketReady = selectedEndpoint?.let {
            SyncProtocol.isValidBleTicket(it.ticket)
        } == true
        binding.scanButton.isEnabled = !scanning && !syncing && !p2pProcessing
        binding.reconnectButton.isEnabled = paired && !connecting && !syncing && !p2pProcessing
        binding.manualConnectButton.isEnabled =
            !connecting && !scanning && !syncing && !p2pProcessing
        binding.pairButton.isEnabled = selectedEndpoint != null &&
            (SyncProtocol.isValidPairingCode(code) || ticketReady) &&
            !pairing && !syncing && !p2pProcessing
        binding.pickPhotosButton.isEnabled = paired && !syncing && !p2pProcessing
        binding.pickFilesButton.isEnabled = paired && !syncing && !p2pProcessing
        binding.autoSyncSwitch.isEnabled = paired && !p2pProcessing
        binding.unpairButton.isVisible = paired
        binding.scanProgress.isVisible = scanning
        binding.connectionProgress.isVisible = connecting
        binding.pairProgress.isVisible = pairing
        binding.p2pRefreshButton.isEnabled = paired && !p2pConnecting && !p2pProcessing
        // 处理中仍可打开电脑相册：只读缓存（列表 + 缩略图），不向会话插入请求。
        binding.p2pAlbumButton.isEnabled = paired && !p2pConnecting
        binding.p2pAlbumButton.text = getString(
            if (p2pProcessing) R.string.sync_p2p_album_cache else R.string.sync_p2p_album
        )
        binding.p2pPickButton.isEnabled = paired && !p2pProcessing && !syncing &&
            !p2pConnecting
        binding.p2pBatchButton.isEnabled = paired && !p2pProcessing && !syncing &&
            !p2pConnecting
        binding.p2pCancelButton.isVisible = p2pProcessing
        binding.p2pConnectProgress.isVisible = p2pConnecting
        binding.p2pWorkflowDropdown.isEnabled = !p2pProcessing
        binding.relayHostInput.isEnabled = !p2pProcessing
        binding.relayPortInput.isEnabled = !p2pProcessing
        binding.relayRoomInput.isEnabled = !p2pProcessing
        binding.saveRelayButton.isEnabled = !p2pProcessing
        binding.pairCodeLayout.helperText = if (ticketReady) {
            getString(R.string.sync_p2p_bluetooth_pair_hint)
        } else {
            null
        }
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
        if (scanning || syncing || p2pProcessing) return
        // 蓝牙只用于发现/配对：有权限时与 UDP 并行扫描，否则静默回退 UDP。
        if (BleDiscovery.isSupported(this) && !BleDiscovery.hasScanPermission(this)) {
            try {
                blePermissionLauncher.launch(BleDiscovery.requiredPermissions())
            } catch (e: Exception) {
                snackbar(getString(R.string.sync_p2p_bluetooth_denied))
                startScan(allowBluetooth = false)
            }
            return
        }
        startScan(allowBluetooth = BleDiscovery.hasScanPermission(this))
    }

    private fun startScan(allowBluetooth: Boolean) {
        if (scanning || syncing || p2pProcessing) return
        scanning = true
        updateActions()
        lifecycleScope.launch {
            var lastError: String? = null
            try {
                val udpDeferred = async {
                    try {
                        manager.discoverComputers()
                    } catch (e: CancellationException) {
                        throw e
                    } catch (e: Exception) {
                        lastError = e.message
                        emptyList()
                    }
                }
                val bleDeferred = async {
                    if (!allowBluetooth) {
                        emptyList()
                    } else {
                        try {
                            bleDiscovery.discover(this@SyncActivity)
                        } catch (e: CancellationException) {
                            throw e
                        } catch (e: Exception) {
                            emptyList()
                        }
                    }
                }
                val udp = udpDeferred.await()
                val bluetooth = bleDeferred.await()

                val merged = LinkedHashMap<String, SyncEndpoint>()
                for (endpoint in udp) merged[endpoint.ip] = endpoint
                for (endpoint in bluetooth) {
                    val existing = merged[endpoint.ip]
                    merged[endpoint.ip] = if (existing != null) {
                        existing.copy(ticket = endpoint.ticket)
                    } else {
                        endpoint
                    }
                }
                endpoints = SyncProtocol.dedupeByIp(merged.values)
                val current = selectedEndpoint
                selectedEndpoint = current?.let { old ->
                    endpoints.firstOrNull { it.ip == old.ip && it.port == old.port }
                }
                if (selectedEndpoint == null && endpoints.size == 1) {
                    selectedEndpoint = endpoints.first()
                }
                deviceAdapter.submit(endpoints, selectedEndpoint?.ip)
                binding.deviceEmpty.isVisible = endpoints.isEmpty()
                if (endpoints.isEmpty()) {
                    snackbar(
                        lastError ?: getString(R.string.sync_scan_empty)
                    )
                } else {
                    snackbar(getString(R.string.sync_scan_found, endpoints.size))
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
                is SyncConnectionResult.Connected -> {
                    snackbar(getString(R.string.sync_reconnected, result.endpoint.displayName))
                    refreshP2p(loadWorkflows = workflows.isEmpty())
                }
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
        val ticket = endpoint.ticket?.takeIf { SyncProtocol.isValidBleTicket(it) }
        if (ticket == null && !SyncProtocol.isValidPairingCode(code)) {
            snackbar(getString(R.string.sync_pair_invalid_code))
            return
        }
        if (pairing || syncing || p2pProcessing) return
        // 重新配对可能更换电脑/密钥，旧 P2P 会话立即作废。
        p2pClient?.close()
        p2pClient = null
        pairing = true
        updateActions()
        lifecycleScope.launch {
            try {
                val result = manager.pair(endpoint, code)
                binding.pairCodeInput.setText("")
                renderConnection(result)
                renderRelayInputs()
                refreshP2p(loadWorkflows = true)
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
                PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageAndVideo)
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

    /** 通过系统文件选择器传输视频、点云/深度图、标注文件等任意格式。 */
    private fun launchFilePicker() {
        if (!manager.isPaired()) {
            snackbar(getString(R.string.sync_need_pair_first))
            return
        }
        if (syncing) {
            snackbar(getString(R.string.sync_busy))
            return
        }
        try {
            pickFilesLauncher.launch(arrayOf("*/*"))
        } catch (e: Exception) {
            snackbar(getString(R.string.sync_generic_error, e.message ?: "无法打开文件选择器"))
        }
    }

    private fun onFilesPicked(uris: List<Uri>) {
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
    // 电脑处理（P2P v2）
    // ---------------------------------------------------------------------

    private fun clearP2pState() {
        p2pClient?.close()
        p2pClient = null
        P2pKeepAliveService.stop(this)
        workflows = emptyList()
        selectedWorkflow = null
        binding.p2pWorkflowDropdown.setAdapter(null)
        binding.p2pWorkflowDropdown.setText("", false)
        binding.p2pWorkflowLayout.error = null
        binding.p2pStatusText.text = getString(R.string.sync_p2p_status_disconnected)
        binding.p2pConnectProgress.isVisible = false
        binding.p2pProgress.isVisible = false
        binding.p2pProgressText.isVisible = false
        binding.p2pResultText.text = ""
        binding.p2pResultText.isVisible = false
    }

    /** 连接 P2P 并（可选）拉取工作流；已有连接直接复用。 */
    private fun refreshP2p(loadWorkflows: Boolean, announce: Boolean = false) {
        if (!manager.isPaired()) {
            binding.p2pStatusText.text = getString(R.string.sync_p2p_status_disconnected)
            return
        }
        if (p2pConnecting || p2pProcessing) return
        val existing = p2pClient
        if (existing != null && existing.connected) {
            binding.p2pStatusText.text = getString(
                R.string.sync_p2p_status_connected,
                existing.peerName.ifBlank { "PC" }
            )
            if (loadWorkflows) loadWorkflows(existing, announce)
            return
        }
        if (manager.p2pKey().isNullOrBlank()) {
            binding.p2pStatusText.text = getString(R.string.sync_p2p_status_no_key)
            return
        }
        p2pConnecting = true
        binding.p2pStatusText.text = getString(R.string.sync_p2p_status_connecting)
        updateActions()
        P2pSessionHolder.scope.launch {
            var client: SecureP2pClient? = null
            try {
                client = obtainP2pClient()
                binding.p2pStatusText.text = getString(
                    R.string.sync_p2p_status_connected,
                    client.peerName.ifBlank { "PC" }
                )
                if (loadWorkflows) {
                    val list = client.listWorkflows()
                    populateWorkflows(list)
                    if (announce) {
                        snackbar(getString(R.string.sync_p2p_workflow_refreshed, list.size))
                    }
                }
            } catch (e: CancellationException) {
                client?.close()
                if (p2pClient === client) p2pClient = null
                throw e
            } catch (e: SyncException) {
                client?.close()
                if (p2pClient === client) p2pClient = null
                binding.p2pStatusText.text = getString(
                    R.string.sync_p2p_status_failed,
                    e.message ?: "网络错误"
                )
            } catch (e: Exception) {
                client?.close()
                if (p2pClient === client) p2pClient = null
                binding.p2pStatusText.text = getString(
                    R.string.sync_p2p_status_failed,
                    e.message ?: "未知错误"
                )
            } finally {
                p2pConnecting = false
                updateActions()
            }
        }
    }

    private fun loadWorkflows(client: SecureP2pClient, announce: Boolean) {
        if (p2pConnecting || p2pProcessing) return
        p2pConnecting = true
        updateActions()
        lifecycleScope.launch {
            try {
                val list = client.listWorkflows()
                populateWorkflows(list)
                if (announce) {
                    snackbar(getString(R.string.sync_p2p_workflow_refreshed, list.size))
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                client.close()
                if (p2pClient === client) p2pClient = null
                binding.p2pStatusText.text = getString(
                    R.string.sync_p2p_status_failed,
                    e.message ?: "网络错误"
                )
            } finally {
                p2pConnecting = false
                updateActions()
            }
        }
    }

    private suspend fun obtainP2pClient(): SecureP2pClient {
        val existing = p2pClient
        if (existing != null && existing.connected) return existing
        existing?.close()
        p2pClient = null
        val key = manager.p2pKey()
            ?: throw P2pConnectionException(getString(R.string.sync_p2p_status_no_key))
        val relay = manager.relayInfo()
        // p2pHosts 可能来自旧配对（例如电脑网卡切换后只剩不可达地址）；
        // 把当前 HTTP 同步实际使用的电脑 IP 也加入直连/打洞候选，避免旧记录卡死。
        val hosts = LinkedHashSet<String>()
        hosts.addAll(manager.p2pHosts())
        store.savedEndpoint()?.ip?.takeIf { SyncProtocol.isValidIpHost(it) }?.let { hosts.add(it) }
        selectedEndpoint?.ip?.takeIf { SyncProtocol.isValidIpHost(it) }?.let { hosts.add(it) }
        var candidateHosts = hosts.toList()

        // 局域网优先：电脑候选地址与手机某个 IPv4 接口同子网时，
        // 只尝试局域网 TCP；连不上才进入 MQTT/UDP 打洞/中继。
        var lanHosts = LanDirectPolicy.sameLanHosts(candidateHosts)

        // 旧配对记录的 p2pHosts 可能只保存了电脑换网前的地址。
        // 手机确实有局域网接口时，先做一次短超时发现，把电脑当前 IP 补进候选，
        // 否则同一 Wi-Fi 下仍会错误地走 P2P 中继。
        if (lanHosts.isEmpty() && LanDirectPolicy.localSubnets().isNotEmpty()) {
            binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_discover_lan)
            val discovered = try {
                withTimeout(2_000L) { manager.discoverComputers() }
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (e: Exception) {
                emptyList()
            }
            for (endpoint in discovered) {
                val ip = endpoint.ip.trim()
                if (ip.isNotEmpty() && SyncProtocol.isValidIpHost(ip)) {
                    // 只补给当前可发现的电脑地址；配对密钥仍按原 deviceId 校验。
                    hosts.add(ip)
                }
            }
            if (discovered.isNotEmpty()) {
                candidateHosts = hosts.toList()
                lanHosts = LanDirectPolicy.sameLanHosts(candidateHosts)
            }
        }
        if (lanHosts.isNotEmpty()) {
            binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_lan)
            val lanClient = SecureP2pClient(this, key, manager.deviceName())
            try {
                withTimeout(LAN_DIRECT_TIMEOUT_MS) {
                    lanClient.connectDirectCandidates(lanHosts, manager.p2pPort())
                }
                p2pClient = lanClient
                return lanClient
            } catch (cancel: CancellationException) {
                lanClient.close()
                throw cancel
            } catch (e: Exception) {
                // 局域网直连失败（防火墙/AP 隔离/网段切换）：关闭后走远程路径。
                lanClient.close()
            }
        }

        // 非局域网地址（公网 IPv6 等）：参考 Iroh 的并行建链，公共 MQTT 中继
        // 立刻开始连接，直连只给 2.5 秒窗口。局域网已在上面独占尝试过，这里跳过。
        val remoteHosts = candidateHosts.filterNot { host ->
            lanHosts.any { it.equals(host, ignoreCase = true) }
        }
        // UDP 只依赖 deviceId + p2pKey；即使没有登记 p2pHosts 也应先尝试打洞。
        val deviceId = store.deviceId.trim().lowercase(java.util.Locale.US)
        if (candidateHosts.isEmpty() && relay == null && deviceId.length != 32) {
            throw P2pConnectionException(getString(R.string.sync_p2p_need_pair))
        }

        val directClient = SecureP2pClient(this, key, manager.deviceName())
        val tunnelClient = SecureP2pClient(this, key, manager.deviceName())
        val tunnelScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        var directError: Exception? = null
        var keepDirect = false
        var keepTunnel = false
        try {
            val tunnel = if (deviceId.length == 32) {
                tunnelScope.async {
                    runCatching { tunnelClient.connectMqttTunnel(deviceId) }
                }
            } else {
                null
            }

            if (remoteHosts.isNotEmpty()) {
                binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_parallel)
                try {
                    withTimeout(2_500L) {
                        directClient.connectDirectCandidates(remoteHosts, manager.p2pPort())
                    }
                    tunnel?.cancel()
                    tunnelClient.close()
                    keepDirect = true
                    p2pClient = directClient
                    return directClient
                } catch (timeout: TimeoutCancellationException) {
                    directError = timeout
                } catch (cancel: CancellationException) {
                    throw cancel
                } catch (e: Exception) {
                    directError = e
                }
                directClient.close()
            }

            if (tunnel != null) {
                binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_mqtt)
                val result = tunnel.await()
                if (result.isSuccess) {
                    keepTunnel = true
                    p2pClient = tunnelClient
                    return tunnelClient
                }
                directError = (result.exceptionOrNull() as? Exception) ?: directError
                tunnelClient.close()
            }

            // 中继未建立或旧配对没有 deviceId：保留原有 UDP → 自建中继 → 重新发现 → MQTT 兜底。
            val fallback = SecureP2pClient(this, key, manager.deviceName())
            try {
                var lastError: Exception? = directError
                if (deviceId.length == 32) {
                    binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_udp)
                    try {
                        fallback.connectUdp(deviceId, manager.p2pPort(), candidateHosts)
                        p2pClient = fallback
                        return fallback
                    } catch (cancel: CancellationException) {
                        throw cancel
                    } catch (e: Exception) {
                        // UDP 打洞失败不阻塞中继/重新发现。
                        lastError = e
                    }
                }

                if (relay != null) {
                    binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_relay)
                    try {
                        fallback.connectRelay(relay)
                        p2pClient = fallback
                        return fallback
                    } catch (cancel: CancellationException) {
                        throw cancel
                    } catch (e: Exception) {
                        lastError = e
                    }
                } else {
                    // 没有自建中继：DHCP 变化时重新发现同一台电脑，更新地址后重试一次。
                    binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_discover)
                    try {
                        val discovered = try {
                            manager.discoverComputers()
                        } catch (cancel: CancellationException) {
                            throw cancel
                        } catch (other: Exception) {
                            emptyList()
                        }
                        val savedName = store.computerName
                        val candidate = discovered.firstOrNull {
                            !savedName.isNullOrBlank() && it.name.equals(savedName, ignoreCase = true)
                        } ?: discovered.firstOrNull()
                        if (candidate != null) {
                            store.updateEndpoint(candidate.ip, candidate.port, candidate.name)
                            fallback.connectDirect(candidate.ip, manager.p2pPort())
                            p2pClient = fallback
                            return fallback
                        }
                    } catch (cancel: CancellationException) {
                        throw cancel
                    } catch (e: Exception) {
                        lastError = e
                    }
                }

                // 最后兜底：公共 MQTT 小文件中继再试一次（首次可能在电脑侧尚未就绪）。
                if (deviceId.length == 32) {
                    binding.p2pStatusText.text = getString(R.string.sync_p2p_stage_mqtt)
                    try {
                        fallback.connectMqttTunnel(deviceId)
                        p2pClient = fallback
                        return fallback
                    } catch (cancel: CancellationException) {
                        throw cancel
                    } catch (e: Exception) {
                        lastError = e
                    }
                }

                throw (lastError ?: P2pConnectionException(
                    getString(R.string.sync_p2p_need_pair)))
            } catch (e: CancellationException) {
                fallback.close()
                throw e
            } catch (e: Exception) {
                fallback.close()
                throw e
            }
        } finally {
            tunnelScope.cancel()
            if (!keepDirect) directClient.close()
            if (!keepTunnel) tunnelClient.close()
        }
    }

    private fun populateWorkflows(list: List<WorkflowInfo>) {
        workflows = list
        val adapter = ArrayAdapter(
            this,
            android.R.layout.simple_list_item_1,
            list.map { it.displayName }
        )
        binding.p2pWorkflowDropdown.setAdapter(adapter)
        if (list.isEmpty()) {
            selectedWorkflow = null
            binding.p2pWorkflowDropdown.setText("", false)
            binding.p2pWorkflowLayout.error = getString(R.string.sync_p2p_workflow_empty)
        } else {
            binding.p2pWorkflowLayout.error = null
            val keep = selectedWorkflow?.let { selected ->
                list.firstOrNull { it.id == selected.id }
            } ?: list.first()
            selectedWorkflow = keep
            binding.p2pWorkflowDropdown.setText(keep.displayName, false)
        }
        updateActions()
    }

    private fun launchProcessPicker() {
        if (!manager.isPaired()) {
            snackbar(getString(R.string.sync_p2p_need_pair))
            return
        }
        if (p2pProcessing || p2pConnecting || syncing) {
            snackbar(getString(R.string.sync_p2p_busy))
            return
        }
        if (selectedWorkflow == null) {
            snackbar(getString(R.string.sync_p2p_need_workflow))
            refreshP2p(loadWorkflows = true)
            return
        }
        try {
            pickProcessPhotosLauncher.launch(
                PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)
            )
        } catch (e: Exception) {
            snackbar(getString(R.string.sync_generic_error, e.message ?: "无法打开照片选择器"))
        }
    }

    private fun onProcessPhotosPicked(uris: List<Uri>) {
        if (uris.isEmpty()) return
        val workflow = selectedWorkflow
        if (workflow == null) {
            snackbar(getString(R.string.sync_p2p_need_workflow))
            return
        }
        val unique = uris.distinct()
        if (unique.size > SyncProtocol.P2P_MAX_BATCH_PHOTOS) {
            snackbar(getString(R.string.sync_pick_limit))
        }
        val items = unique.take(SyncProtocol.P2P_MAX_BATCH_PHOTOS).map { P2pItem(uri = it) }
        startP2pProcessing(items, workflow)
    }

    private fun startBatchProcessing() {
        if (!manager.isPaired()) {
            snackbar(getString(R.string.sync_p2p_need_pair))
            return
        }
        if (p2pProcessing || p2pConnecting || syncing) {
            snackbar(getString(R.string.sync_p2p_busy))
            return
        }
        if (selectedWorkflow == null) {
            snackbar(getString(R.string.sync_p2p_need_workflow))
            refreshP2p(loadWorkflows = true)
            return
        }
        val workflow = selectedWorkflow ?: return
        lifecycleScope.launch {
            val candidates = try {
                manager.queryProcessCandidates(SyncProtocol.P2P_MAX_BATCH_PHOTOS)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar(getString(R.string.sync_generic_error, e.message ?: "查询失败"))
                return@launch
            }
            if (candidates.isEmpty()) {
                snackbar(getString(R.string.sync_p2p_batch_none))
                return@launch
            }
            val message = buildString {
                append(
                    getString(
                        R.string.sync_p2p_batch_count,
                        candidates.size,
                        workflow.displayName
                    )
                )
                if (candidates.size >= SyncProtocol.P2P_MAX_BATCH_PHOTOS) {
                    append('\n')
                    append(
                        getString(
                            R.string.sync_p2p_batch_limit,
                            SyncProtocol.P2P_MAX_BATCH_PHOTOS
                        )
                    )
                }
            }
            MaterialAlertDialogBuilder(this@SyncActivity)
                .setTitle(R.string.sync_p2p_batch_title)
                .setMessage(message)
                .setPositiveButton(R.string.sync_p2p_batch_confirm) { _, _ ->
                    val items = candidates.take(SyncProtocol.P2P_MAX_BATCH_PHOTOS).map {
                        P2pItem(uri = it.uri, candidate = it, displayName = it.displayName)
                    }
                    startP2pProcessing(items, workflow)
                }
                .setNegativeButton(R.string.action_cancel, null)
                .show()
        }
    }

    /** 列出电脑“处理结果”文件夹；上次回传失败的图可以在这里重新下载。 */

    private fun downloadPcResult(item: PcResultInfo) {
        if (p2pProcessing) {
            snackbar(getString(R.string.sync_p2p_busy))
            return
        }
        p2pProcessing = true
        updateActions()
        binding.p2pStatusText.text =
            getString(R.string.sync_p2p_results_downloading, item.displayName)
        P2pKeepAliveService.start(this)
        P2pSessionHolder.scope.launch {
            try {
                val client = obtainP2pClient()
                val photo = withContext(Dispatchers.IO) { client.downloadPcResult(item.id) }
                snackbar(getString(R.string.sync_p2p_results_saved, photo.savedName))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar(e.message ?: getString(R.string.sync_p2p_status_failed, "下载失败"))
            } finally {
                p2pProcessing = false
                updateActions()
            }
        }
    }

    /** 浏览电脑 Pictures 下的图片/视频并下载到手机相册。 */
    /**
     * 电脑相册浏览器：低清缩略图网格；第一格「处理结果」进入电脑保存的处理结果，
     * 点击任意图片/结果下载原文件。
     */
    private fun showPcAlbum() {
        val cacheOnly = p2pProcessing || p2pConnecting
        val browser = RemoteMediaDialog(
            this,
            lifecycleScope,
            object : RemoteMediaDialog.Source {
                override suspend fun items(kind: String): List<RemoteMediaItem> {
                    if (cacheOnly) return PcMediaCache.loadItems(this@SyncActivity, kind)
                    return try {
                        val client = obtainP2pClient()
                        val items = withContext(Dispatchers.IO) {
                            if (kind == "album") {
                                client.listPcAlbum().map {
                                    RemoteMediaItem(
                                        kind = "album",
                                        id = it.id,
                                        name = it.displayName,
                                        size = it.size,
                                        isVideo = it.isVideo,
                                        modifiedMs = it.modifiedMs
                                    )
                                }
                            } else {
                                client.listPcResults().map {
                                    RemoteMediaItem(
                                        kind = "result",
                                        id = it.id,
                                        name = it.displayName,
                                        size = it.size
                                    )
                                }
                            }
                        }
                        PcMediaCache.saveItems(this@SyncActivity, kind, items)
                        items
                    } catch (e: Exception) {
                        if (e is CancellationException) throw e
                        val cached = PcMediaCache.loadItems(this@SyncActivity, kind)
                        if (cached.isNotEmpty()) cached else throw e
                    }
                }

                override suspend fun thumb(kind: String, id: String): ByteArray {
                    if (cacheOnly) {
                        return PcMediaCache.loadThumb(this@SyncActivity, kind, id)
                            ?: throw P2pProtocolException("该缩略图尚未缓存")
                    }
                    return try {
                        val client = obtainP2pClient()
                        val bytes = withContext(Dispatchers.IO) { client.loadPcThumb(kind, id) }
                        PcMediaCache.saveThumb(this@SyncActivity, kind, id, bytes)
                        bytes
                    } catch (e: Exception) {
                        if (e is CancellationException) throw e
                        PcMediaCache.loadThumb(this@SyncActivity, kind, id) ?: throw e
                    }
                }

                override fun onDownload(item: RemoteMediaItem) {
                    if (p2pProcessing || p2pConnecting) {
                        snackbar(getString(R.string.sync_p2p_busy))
                        return
                    }
                    if (item.kind == "album") {
                        downloadPcAlbum(
                            PcAlbumItem(
                                id = item.id,
                                name = item.name,
                                size = item.size,
                                modifiedMs = item.modifiedMs,
                                isVideo = item.isVideo
                            )
                        )
                    } else {
                        downloadPcResult(
                            PcResultInfo(
                                id = item.id,
                                fileName = item.name,
                                size = item.size,
                                sha256 = "",
                                workflowId = "",
                                createdAtMs = 0L
                            )
                        )
                    }
                }
            },
            cacheOnly = cacheOnly
        )
        browser.show()
    }

    private fun downloadPcAlbum(item: PcAlbumItem) {
        if (p2pProcessing) {
            snackbar(getString(R.string.sync_p2p_busy))
            return
        }
        p2pProcessing = true
        updateActions()
        binding.p2pStatusText.text =
            getString(R.string.sync_p2p_album_downloading, item.displayName)
        P2pKeepAliveService.start(this)
        P2pSessionHolder.scope.launch {
            try {
                val client = obtainP2pClient()
                val photo = withContext(Dispatchers.IO) { client.downloadPcAlbum(item.id) }
                snackbar(getString(R.string.sync_p2p_results_saved, photo.savedName))
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                snackbar(e.message ?: getString(R.string.sync_p2p_status_failed, "下载失败"))
            } finally {
                p2pProcessing = false
                updateActions()
            }
        }
    }

    private var mqttTransportHintShown = false

    private fun maybeWarnMqttTransport(client: SecureP2pClient) {
        if (mqttTransportHintShown || !client.usesMqttTunnel) return
        mqttTransportHintShown = true
        snackbar(getString(R.string.sync_p2p_mqtt_transport_hint))
    }

    private fun startP2pProcessing(items: List<P2pItem>, workflow: WorkflowInfo) {
        if (items.isEmpty()) return
        if (p2pProcessing || p2pConnecting || syncing) {
            snackbar(getString(R.string.sync_p2p_busy))
            return
        }
        if (!manager.isPaired()) {
            snackbar(getString(R.string.sync_p2p_need_pair))
            return
        }
        p2pProcessing = true
        binding.p2pResultText.isVisible = false
        binding.p2pProgress.max = 100
        binding.p2pProgress.progress = 0
        binding.p2pProgress.isVisible = true
        binding.p2pProgressText.isVisible = true
        binding.p2pProgressText.text = getString(R.string.sync_progress_preparing)
        updateActions()

        P2pKeepAliveService.start(this)
        p2pJob = P2pSessionHolder.scope.launch {
            var saved = 0
            var connectionFailure: String? = null
            var cancelled = false
            val failures = ArrayList<P2pFailure>()
            try {
                for ((index, item) in items.withIndex()) {
                    val name = item.displayName ?: try {
                        manager.displayNameFor(item.uri)
                    } catch (e: Exception) {
                        item.uri.lastPathSegment ?: "photo"
                    }
                    renderP2pProgress(
                        current = index + 1,
                        total = items.size,
                        fileName = name,
                        stage = P2pStage.CONNECTING,
                        fraction = 0f
                    )
                    var client = try {
                        obtainP2pClient()
                    } catch (e: CancellationException) {
                        throw e
                    } catch (e: SyncException) {
                        connectionFailure = e.message ?: "无法连接电脑"
                        binding.p2pStatusText.text = getString(
                            R.string.sync_p2p_status_failed,
                            connectionFailure
                        )
                        break
                    }
                    maybeWarnMqttTransport(client)
                    binding.p2pStatusText.text = getString(
                        R.string.sync_p2p_status_connected,
                        client.peerName.ifBlank { "PC" }
                    )
                    try {
                    var retryDeadline = 0L
                    var processed = false
                    while (!processed) {
                        try {
                            client.processPhoto(
                                uri = item.uri,
                                fileName = name,
                                workflowId = workflow.id
                            ) { stage, fraction ->
                                runOnUiThread {
                                    if (!isFinishing && !isDestroyed && p2pProcessing) {
                                        renderP2pProgress(
                                            current = index + 1,
                                            total = items.size,
                                            fileName = name,
                                            stage = stage,
                                            fraction = fraction
                                        )
                                    }
                                }
                            }
                            processed = true
                        } catch (e: CancellationException) {
                            throw e
                        } catch (e: P2pRemoteException) {
                            throw e
                        } catch (e: Exception) {
                            // 网络中断：60 秒内每 3 秒重连一次，按 transferId 从 .part 续传。
                            val now = System.currentTimeMillis()
                            if (retryDeadline == 0L) retryDeadline = now + 60_000L
                            if (now >= retryDeadline) throw e
                            binding.p2pStatusText.text =
                                getString(R.string.sync_p2p_stage_reconnect)
                            delay(3_000L)
                            client.close()
                            if (p2pClient === client) p2pClient = null
                            client = obtainP2pClient()
                        }
                    }
                    saved++
                    manager.recordProcessedJob(client.lastJob)
                    item.candidate?.let {
                        manager.markPhotoProcessed(client.lastJob, it)
                    }
                    } catch (e: CancellationException) {
                        throw e
                    } catch (e: P2pRemoteException) {
                        failures.add(P2pFailure(name, e.message ?: "电脑处理失败"))
                        val fatal = e.code == "auth_failed" || e.code == "bad_frame" ||
                            e.code == "bad_key"
                        if (fatal) {
                            client.close()
                            if (p2pClient === client) p2pClient = null
                        }
                    } catch (e: SyncException) {
                        failures.add(P2pFailure(name, e.message ?: "处理失败"))
                        if (!client.connected) {
                            client.close()
                            if (p2pClient === client) p2pClient = null
                        }
                    } catch (e: Exception) {
                        failures.add(P2pFailure(name, e.message ?: "处理失败"))
                    }
                }
            } catch (e: CancellationException) {
                cancelled = true
                throw e
            } catch (e: SyncException) {
                connectionFailure = e.message ?: "无法连接电脑"
            } catch (e: Exception) {
                connectionFailure = e.message ?: "未知错误"
            } finally {
                p2pProcessing = false
                p2pJob = null
                P2pSessionHolder.progressPercent = -1
                P2pSessionHolder.progressText = null
                if (cancelled) {
                    // 取消时 socket 已关闭，旧会话不可复用。
                    p2pClient?.close()
                    p2pClient = null
                }
                if (!isFinishing && !isDestroyed) {
                    binding.p2pProgress.isVisible = false
                    binding.p2pProgressText.isVisible = false
                    if (cancelled) {
                        binding.p2pStatusText.text =
                            getString(R.string.sync_p2p_status_disconnected)
                        val message = if (saved > 0) {
                            getString(R.string.sync_p2p_cancelled_saved, saved)
                        } else {
                            getString(R.string.sync_p2p_cancelled)
                        }
                        binding.p2pResultText.text = message
                        binding.p2pResultText.isVisible = true
                        snackbar(getString(R.string.sync_p2p_cancelled))
                    } else {
                        finishP2pRun(saved, failures, connectionFailure)
                    }
                    updateActions()
                }
            }
        }
    }

    private fun renderP2pProgress(
        current: Int,
        total: Int,
        fileName: String,
        stage: P2pStage,
        fraction: Float
    ) {
        if (!p2pProcessing) return
        binding.p2pProgress.isVisible = true
        binding.p2pProgressText.isVisible = true
        val percent = (fraction.coerceIn(0f, 1f) * 100f).toInt()
        binding.p2pProgress.setProgressCompat(percent, true)
        val text = getString(
            R.string.sync_p2p_progress,
            current,
            total,
            fileName,
            stageLabel(stage),
            percent
        )
        binding.p2pProgressText.text = text
        P2pSessionHolder.progressPercent = percent
        P2pSessionHolder.progressText = text
    }

    private fun stageLabel(stage: P2pStage): String = getString(
        when (stage) {
            P2pStage.CONNECTING -> R.string.sync_p2p_stage_connecting
            P2pStage.UPLOADING -> R.string.sync_p2p_stage_uploading
            P2pStage.PROCESSING -> R.string.sync_p2p_stage_processing
            P2pStage.DOWNLOADING -> R.string.sync_p2p_stage_downloading
            P2pStage.SAVING -> R.string.sync_p2p_stage_saving
            P2pStage.DONE -> R.string.sync_p2p_stage_done
        }
    )

    private fun finishP2pRun(
        saved: Int,
        failures: List<P2pFailure>,
        connectionFailure: String?
    ) {
        val message = when {
            connectionFailure != null && saved == 0 && failures.isEmpty() ->
                getString(R.string.sync_p2p_result_failed, connectionFailure)
            failures.isEmpty() && saved > 0 ->
                getString(R.string.sync_p2p_result_saved, saved)
            else -> buildString {
                append(getString(R.string.sync_p2p_result_partial, saved, failures.size))
                if (connectionFailure != null) {
                    append('\n')
                    append(getString(R.string.sync_p2p_result_failed, connectionFailure))
                }
            }
        }
        binding.p2pResultText.text = message
        binding.p2pResultText.isVisible = true
        P2pSessionHolder.resultText = message
        val snackbar = Snackbar.make(binding.root, message, Snackbar.LENGTH_LONG)
        if (failures.isNotEmpty()) {
            snackbar.setAction(R.string.sync_p2p_failures_detail) {
                showP2pFailures(failures)
            }
        }
        snackbar.show()
    }

    private fun showP2pFailures(failures: List<P2pFailure>) {
        val text = failures.take(MAX_FAILURE_LINES).joinToString("\n") { failure ->
            "${failure.fileName}：${failure.reason}"
        } + if (failures.size > MAX_FAILURE_LINES) {
            "\n…共 ${failures.size} 张失败"
        } else {
            ""
        }
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.sync_p2p_failures_detail)
            .setMessage(text)
            .setPositiveButton(R.string.action_confirm, null)
            .show()
    }

    private fun cancelP2pProcessing() {
        if (!p2pProcessing) return
        p2pJob?.cancel()
    }

    /** 保存/清除远程中继配置；变更后关闭旧连接并重新连接。 */
    private fun saveRelaySettings() {
        binding.relayHostLayout.error = null
        binding.relayPortLayout.error = null
        binding.relayRoomLayout.error = null
        val host = binding.relayHostInput.text?.toString()?.trim().orEmpty()
        val room = binding.relayRoomInput.text?.toString()?.trim()
            ?.lowercase(Locale.US).orEmpty()
        val port = binding.relayPortInput.text?.toString()?.trim()?.toIntOrNull()
            ?: SyncProtocol.RELAY_PORT

        if (host.isEmpty() && room.isEmpty()) {
            manager.saveRelaySettings(null, port, null)
            snackbar(getString(R.string.sync_p2p_relay_cleared))
            resetP2pAfterRelayChange()
            return
        }
        if (!SyncProtocol.isValidRelayHost(host)) {
            binding.relayHostLayout.error = getString(R.string.sync_p2p_relay_invalid)
            return
        }
        if (!SyncProtocol.isValidPort(port)) {
            binding.relayPortLayout.error = getString(R.string.sync_p2p_relay_invalid)
            return
        }
        if (!SyncProtocol.isValidRelayRoom(room)) {
            binding.relayRoomLayout.error = getString(R.string.sync_p2p_relay_invalid)
            return
        }
        manager.saveRelaySettings(host, port, room)
        snackbar(getString(R.string.sync_p2p_relay_saved))
        resetP2pAfterRelayChange()
    }

    private fun resetP2pAfterRelayChange() {
        p2pClient?.close()
        p2pClient = null
        if (manager.isPaired() && !p2pProcessing) {
            refreshP2p(loadWorkflows = true)
        }
    }

    private data class P2pItem(
        val uri: Uri,
        val candidate: PhotoSyncManager.ProcessCandidate? = null,
        val displayName: String? = null
    )

    // ---------------------------------------------------------------------
    // 解除配对
    // ---------------------------------------------------------------------

    private fun confirmUnpair() {
        MaterialAlertDialogBuilder(this)
            .setTitle(R.string.sync_unpair_title)
            .setMessage(R.string.sync_unpair_message)
            .setPositiveButton(R.string.sync_unpair_confirm) { _, _ ->
                p2pJob?.cancel()
                p2pJob = null
                p2pProcessing = false
                p2pClient?.close()
                p2pClient = null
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
        const val RELAY_ROOM_LENGTH = 8
        const val EXTRA_REMOTE_ONLY = "com.lumacraft.gallery.extra.REMOTE_ONLY"

        /** 同一局域网直连优先窗口；跨网络不会等这么久，会直接进入远程路径。 */
        const val LAN_DIRECT_TIMEOUT_MS = 3_500L
    }
}
