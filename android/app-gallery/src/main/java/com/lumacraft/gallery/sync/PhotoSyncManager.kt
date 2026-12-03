package com.lumacraft.gallery.sync

import android.content.ContentResolver
import android.content.ContentUris
import android.content.Context
import android.database.ContentObserver
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.Settings
import android.util.Log
import com.lumacraft.shared.media.MediaPermissions
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.withContext

/**
 * 手机 ↔ 电脑同步编排器。
 *
 * 负责：
 * - 已配对时优先用保存的 IP/端口 + token 重连（/api/ping + /api/status），
 *   失败后再 UDP 发现同一台电脑并更新地址，不要求重新配对；
 * - 手动同步一组 content Uri（逐张上传，进度回调）；
 * - 自动同步：ContentObserver 监听 MediaStore.Images，按 DATE_ADDED 水位 +
 *   已同步 id 过滤，逐张后台上传，单张失败只记录日志、不阻塞 UI；
 * - 全局并发上限 1（[syncMutex]）：手动同步与自动同步不会同时写电脑。
 *
 * 自动同步依赖应用进程存活（未引入 WorkManager 等第三方依赖）；进程被杀后
 * 下次启动会补传水位之后的新照片。
 */
class PhotoSyncManager(
    context: Context,
    private val store: SyncStore = SyncStore(context),
    private val client: SyncClient = SyncClient(context.contentResolver),
    private val discovery: SyncDiscovery = SyncDiscovery(),
    private val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO),
    private val clock: () -> Long = { System.currentTimeMillis() }
) {

    private val appContext = context.applicationContext
    private val resolver = appContext.contentResolver
    private val syncMutex = Mutex()
    private val mainHandler = Handler(Looper.getMainLooper())

    private var observerRegistered = false
    private var autoSyncJob: Job? = null
    private var lastAutoAttemptMs = 0L

    private val autoSyncRunnable = Runnable { runAutoSyncFromMain() }

    private val autoObserver = object : ContentObserver(mainHandler) {
        override fun onChange(selfChange: Boolean, uri: Uri?) {
            scheduleAutoSync()
        }

        override fun onChange(selfChange: Boolean, uri: Uri?, flags: Int) {
            scheduleAutoSync()
        }
    }

    // ---------------------------------------------------------------------
    // 对 UI 暴露的状态
    // ---------------------------------------------------------------------

    fun isPaired(): Boolean = store.isPaired

    fun isAutoSyncEnabled(): Boolean = store.autoSyncEnabled

    fun isRepairRequired(): Boolean = store.needsRepair

    fun savedEndpoint(): SyncEndpoint? = store.savedEndpoint()

    fun lastSyncAtMs(): Long = store.lastSyncAtMs

    /** P2P v2 凭证（旧配对自动按 token 兼容派生）。 */
    fun p2pKey(): String? = store.p2pKey

    fun p2pPort(): Int = store.p2pPort

    /** 就近直连候选：局域网 IPv4 → 电脑上报的 IPv6。 */
    fun p2pHosts(): List<String> = store.p2pHosts

    fun relayInfo(): RelayInfo? = store.relay

    fun saveRelaySettings(host: String?, port: Int, room: String?) {
        store.saveRelay(host, port, room)
    }

    fun lastProcessedAtMs(): Long = store.lastProcessedAtMs

    fun lastProcessedJobId(): String? = store.lastProcessedJobId

    // ---------------------------------------------------------------------
    // 发现 / 连接 / 配对
    // ---------------------------------------------------------------------

    /** 扫描局域网中的电脑；无 Wi-Fi/以太网时直接给出明确提示。 */
    suspend fun discoverComputers(): List<SyncEndpoint> {
        // 双 Wi-Fi/热点等场景下 activeNetwork 可能是移动数据，但仍有可用的
        // 局域网网卡；此时以网卡枚举结果为准，避免错过同网段电脑。
        if (LanDirectPolicy.localSubnets().isEmpty()) {
            ensureLocalNetwork()
        }
        return discovery.discover()
    }

    /** 手动输入 IP 时先 ping 一次，拿到电脑名后再进入配对流程。 */
    suspend fun probe(host: String, port: Int): PingInfo = withContext(Dispatchers.IO) {
        client.ping(host, port)
    }

    /**
     * 重连：优先使用保存的地址，失败后重新发现并更新 IP。
     * 不会重新配对；token 失效时返回 [SyncConnectionResult.TokenInvalid]。
     */
    suspend fun connect(): SyncConnectionResult = withContext(Dispatchers.IO) {
        val token = store.token
        val savedIp = store.ip
        val savedName = store.computerName
        if (token.isNullOrBlank() || savedIp.isNullOrBlank()) {
            return@withContext SyncConnectionResult.NotPaired
        }
        val savedPort = store.port
        val savedEndpoint = SyncEndpoint(savedName.orEmpty(), savedIp, savedPort)

        // 1) 保存的 IP + token 直接探活，避免每次同步都广播。
        val savedPing = try {
            client.ping(savedIp, savedPort)
        } catch (e: SyncException) {
            Log.i(TAG, "保存的电脑地址不可用：${savedEndpoint.address}", e)
            null
        }
        if (savedPing != null) {
            store.updateEndpoint(savedIp, savedPort, savedPing.name)
            return@withContext validateToken(
                SyncEndpoint(savedPing.name, savedIp, savedPort),
                token
            )
        }

        // 2) 地址失效（DHCP 变化/换网络）：重新发现，电脑名相同者优先。
        val discovered = try {
            discovery.discover()
        } catch (e: Exception) {
            Log.w(TAG, "重新发现电脑失败", e)
            emptyList()
        }
        if (discovered.isEmpty()) {
            // 跨网段（手机流量/校园网）广播不可达：用已配对的 MQTT 信令向电脑要当前地址。
            discoverViaMqtt(token, savedEndpoint)?.let { return@withContext it }
            return@withContext SyncConnectionResult.Failed(
                "无法连接电脑，请确认电脑端已启动、手机与电脑在同一 Wi-Fi，并允许防火墙入站；" +
                    "跨网络请确认电脑端已启用 P2P/中继",
                savedEndpoint
            )
        }
        val ordered = buildList {
            if (!savedName.isNullOrBlank()) {
                addAll(discovered.filter { it.name.equals(savedName, ignoreCase = true) })
            }
            addAll(discovered)
        }.distinctBy { it.ip }

        var lastError: String? = null
        var rejectedEndpoint: SyncEndpoint? = null
        for (candidate in ordered) {
            val ping = try {
                client.ping(candidate.ip, candidate.port)
            } catch (e: SyncException) {
                lastError = e.message
                continue
            }
            val endpoint = SyncEndpoint(ping.name, candidate.ip, candidate.port)
            store.updateEndpoint(candidate.ip, candidate.port, ping.name)
            // 同一局域网可能有多台 LumaCraft 电脑；只有电脑名与保存值一致（或唯一候选）
            // 时，401 才能确定是"本机 token 失效"，否则先继续尝试其他候选。
            val definitive = ordered.size == 1 ||
                (!savedName.isNullOrBlank() && ping.name.equals(savedName, ignoreCase = true))
            val result = validateToken(endpoint, token, markRepairOnAuth = definitive)
            when (result) {
                is SyncConnectionResult.Connected -> return@withContext result
                is SyncConnectionResult.TokenInvalid -> {
                    if (definitive) return@withContext result
                    rejectedEndpoint = endpoint
                }
                else -> Unit
            }
        }
        if (rejectedEndpoint != null) {
            // 所有候选都无法通过 token 校验：判定为配对失效，提示用户重新配对。
            markRepairRequired()
            return@withContext SyncConnectionResult.TokenInvalid(rejectedEndpoint)
        }
        discoverViaMqtt(token, savedEndpoint)?.let { return@withContext it }
        SyncConnectionResult.Failed(
            lastError ?: "已发现电脑，但无法完成连接",
            savedEndpoint
        )
    }

    /**
     * 跨网段发现：MQTT 信令返回电脑真实 LAN IPv4 + HTTP/P2P 端口。
     * 只在广播发现失败时调用；失败返回 null，由调用方继续回退。
     */
    private suspend fun discoverViaMqtt(
        token: String,
        savedEndpoint: SyncEndpoint
    ): SyncConnectionResult? {
        val p2pKey = store.p2pKey
        val deviceId = store.deviceId.trim()
        if (p2pKey.isNullOrBlank() || deviceId.length != 32) {
            return null
        }
        val found = try {
            PcMqttDiscovery.discover(deviceId, p2pKey)
        } catch (e: Exception) {
            Log.i(TAG, "MQTT 跨网段发现失败：${e.message}")
            null
        } ?: return null

        for (host in found.hosts) {
            val ping = try {
                client.ping(host, found.httpPort)
            } catch (e: SyncException) {
                Log.i(TAG, "MQTT 发现地址不可用：$host:${found.httpPort}：${e.message}")
                continue
            }
            val endpoint = SyncEndpoint(
                ping.name.ifBlank { found.name.ifBlank { savedEndpoint.name } },
                host,
                found.httpPort
            )
            store.updateEndpoint(host, found.httpPort, endpoint.name)
            val result = validateToken(endpoint, token, markRepairOnAuth = true)
            if (result is SyncConnectionResult.Connected) {
                return result
            }
        }
        return null
    }

    /**
     * 使用 6 位配对码或 BLE 一次性票据绑定电脑并保存 token 与 P2P v2 密钥。
     *
     * 蓝牙票据优先：存在有效 ticket 时不再发送 code（票据替代配对码）。
     *
     * @throws SyncAuthException 配对码错误/过频。
     * @throws SyncNetworkException 电脑不可达。
     */
    suspend fun pair(
        endpoint: SyncEndpoint,
        code: String,
        bleTicket: String? = endpoint.ticket
    ): SyncConnectionResult = withContext(Dispatchers.IO) {
        val ticket = bleTicket?.trim()?.ifBlank { null }
            ?.takeIf { SyncProtocol.isValidBleTicket(it) }
        if (ticket == null && !SyncProtocol.isValidPairingCode(code)) {
            throw SyncProtocolException("请输入 6 位数字配对码或靠近电脑使用蓝牙配对")
        }
        val clientKey = SyncProtocol.newClientKey()
        val credentials = client.pair(
            host = endpoint.ip,
            port = endpoint.port,
            code = if (ticket == null) code else "",
            deviceName = deviceName(),
            clientKey = clientKey,
            bleTicket = ticket,
            deviceId = store.deviceId
        )
        store.savePairing(
            ip = endpoint.ip,
            port = endpoint.port,
            token = credentials.token,
            computerName = credentials.serverName,
            p2pKey = credentials.p2pKey,
            p2pPort = credentials.p2pPort,
            p2pHosts = credentials.p2pHosts,
            relay = credentials.relay
        )
            val saved = SyncEndpoint(credentials.serverName, endpoint.ip, endpoint.port)
            // 配对已成功；状态查询失败不影响绑定结果。
            val status = try {
                client.status(saved.ip, saved.port, credentials.token)
            } catch (e: SyncException) {
                null
            }
            SyncConnectionResult.Connected(saved, status)
        }

    /** ping 成功后必须用 /api/status 验证 token；401 表示电脑端已解除配对。 */
    private suspend fun validateToken(
        endpoint: SyncEndpoint,
        token: String,
        markRepairOnAuth: Boolean = true
    ): SyncConnectionResult {
        return try {
            val status = client.status(endpoint.ip, endpoint.port, token)
            store.needsRepair = false
            SyncConnectionResult.Connected(endpoint, status)
        } catch (e: SyncAuthException) {
            if (markRepairOnAuth) markRepairRequired()
            SyncConnectionResult.TokenInvalid(endpoint)
        } catch (e: SyncException) {
            // ping 成功但状态接口暂时失败（服务繁忙/超时）：仍允许继续上传尝试。
            Log.w(TAG, "电脑状态查询失败：${endpoint.address}", e)
            SyncConnectionResult.Connected(endpoint, null)
        }
    }

    // ---------------------------------------------------------------------
    // 手动同步
    // ---------------------------------------------------------------------

    /**
     * 逐张上传 [uris]。进度回调在 IO 线程触发，Activity 需自行切回主线程。
     * 全局只允许一个同步任务；已有任务时返回 [SyncRunResult.Busy]。
     */
    suspend fun syncUris(
        uris: List<Uri>,
        onProgress: ((SyncProgress) -> Unit)? = null
    ): SyncRunResult = withContext(Dispatchers.IO) {
        if (uris.isEmpty()) {
            return@withContext SyncRunResult.Completed(0, 0, emptyList())
        }
        if (!syncMutex.tryLock()) {
            return@withContext SyncRunResult.Busy
        }
        try {
            performSync(uris, onProgress)
        } finally {
            syncMutex.unlock()
        }
    }

    private suspend fun performSync(
        uris: List<Uri>,
        onProgress: ((SyncProgress) -> Unit)?
    ): SyncRunResult {
        if (!store.isPaired) return SyncRunResult.NotPaired
        val endpoint = when (val connection = connect()) {
            is SyncConnectionResult.Connected -> connection.endpoint
            is SyncConnectionResult.TokenInvalid -> {
                markRepairRequired()
                return SyncRunResult.TokenInvalid(0, emptyList())
            }
            SyncConnectionResult.NotPaired -> return SyncRunResult.NotPaired
            is SyncConnectionResult.Failed -> return SyncRunResult.ConnectionFailed(connection.message)
        }
        val token = store.token ?: return SyncRunResult.NotPaired

        var succeeded = 0
        val failures = ArrayList<SyncFailure>()
        uris.forEachIndexed { index, uri ->
            val fileName = safeDisplayName(uri, index)
            try {
                onProgress?.invoke(SyncProgress(index + 1, uris.size, fileName))
            } catch (e: Exception) {
                Log.w(TAG, "同步进度回调异常", e)
            }
            var dataset: SlamDatasetBuilder.Dataset? = null
            try {
                val mime = try {
                    resolver.getType(uri)
                } catch (e: Exception) {
                    null
                }
                if (mime?.startsWith("video/", ignoreCase = true) == true) {
                    // 视频：尝试把相机陀螺仪/帧时间戳整理成 SLAM 目录后上传；
                    // 没有旁车（旧视频/第三方视频）时仍会上传视频和帧时间戳。
                    dataset = SlamDatasetBuilder.build(
                        context = appContext,
                        uri = uri,
                        displayName = fileName,
                        mimeType = mime
                    )
                    if (dataset != null) {
                        client.upload(
                            endpoint.ip,
                            endpoint.port,
                            token,
                            dataset.videoRelativePath.substringAfterLast('/'),
                            uri,
                            relativePath = dataset.videoRelativePath.substringBeforeLast('/')
                        )
                        for (attachment in dataset.attachments) {
                            client.uploadFile(
                                endpoint.ip,
                                endpoint.port,
                                token,
                                attachment.file.name,
                                attachment.file,
                                relativePath = attachment.relativePath.substringBeforeLast('/')
                            )
                        }
                        Log.i(
                            TAG,
                            "SLAM 数据集已同步：${dataset.folder}，" +
                                "附件 ${dataset.attachments.size} 个"
                        )
                    } else {
                        client.upload(endpoint.ip, endpoint.port, token, fileName, uri)
                    }
                } else {
                    client.upload(endpoint.ip, endpoint.port, token, fileName, uri)
                }
                succeeded++
                // 手动同步不推进自动同步水位，避免跳过中间的新照片。
                markUriSynced(uri, advanceWatermark = false)
            } catch (e: CancellationException) {
                throw e
            } catch (e: SyncAuthException) {
                markRepairRequired()
                return SyncRunResult.TokenInvalid(succeeded, failures)
            } catch (e: SyncException) {
                failures.add(SyncFailure(fileName, e.message ?: "上传失败"))
            } catch (e: Exception) {
                failures.add(SyncFailure(fileName, e.message ?: "上传失败"))
            } finally {
                dataset?.tempDir?.deleteRecursively()
            }
        }
        return SyncRunResult.Completed(uris.size, succeeded, failures)
    }

    /** 供电脑处理流程解析选择器 Uri 的展示文件名（IO 查询，调用方应在后台线程）。 */
    fun displayNameFor(uri: Uri): String = safeDisplayName(uri, 0)

    private fun safeDisplayName(uri: Uri, index: Int): String {
        return try {
            client.displayName(uri)
        } catch (e: Exception) {
            SyncProtocol.sanitizeUploadFilename("LumaCraft_${clock()}_$index", null)
        }
    }

    /** 记录已上传照片的 MediaStore id / DATE_ADDED；非 MediaStore Uri 忽略。 */
    private fun markUriSynced(uri: Uri, advanceWatermark: Boolean) {
        val mediaId = mediaStoreId(uri)
        if (mediaId <= 0L) return
        store.markSynced(
            mediaId = mediaId,
            dateAddedSeconds = queryDateAddedSeconds(uri),
            advanceWatermark = advanceWatermark,
            nowMs = clock()
        )
    }

    /**
     * 从 Uri 解析 MediaStore _ID。
     *
     * 系统照片选择器（Android 13+）返回 content://media/picker/...，其末尾数字
     * 是选择器内部 id，与 MediaStore.Images._ID 不是同一命名空间，直接记录可能
     * 误伤自动同步的去重判断；这类 Uri 不记录 id，仅完成本次上传。
     */
    private fun mediaStoreId(uri: Uri): Long {
        val path = uri.path.orEmpty()
        if (path.contains("/picker/") || path.startsWith("/picker")) return -1L
        return try {
            ContentUris.parseId(uri)
        } catch (e: Exception) {
            -1L
        }
    }

    private fun queryDateAddedSeconds(uri: Uri): Long {
        return try {
            resolver.query(
                uri,
                arrayOf(MediaStore.MediaColumns.DATE_ADDED),
                null,
                null,
                null
            )?.use { cursor ->
                if (!cursor.moveToFirst()) return 0L
                val index = cursor.getColumnIndex(MediaStore.MediaColumns.DATE_ADDED)
                if (index < 0 || cursor.isNull(index)) 0L else cursor.getLong(index)
            } ?: 0L
        } catch (e: Exception) {
            0L
        }
    }

    // ---------------------------------------------------------------------
    // 自动同步
    // ---------------------------------------------------------------------

    /**
     * 应用启动时恢复自动同步：仅当开关开启且已配对。
     * 首次开启会以当前时间为水位，历史照片不会被全量上传。
     */
    fun onAppStart() {
        if (!store.autoSyncEnabled) return
        if (!store.isPaired) {
            store.autoSyncEnabled = false
            return
        }
        store.ensureWatermark(clock() / 1000L)
        ensureAutoObserver()
        scheduleAutoSync(INITIAL_AUTO_DELAY_MS)
    }

    /**
     * 切换自动同步。开启时注册 MediaStore.Images 观察者并立即尝试一次；
     * 关闭时注销观察者、取消排队任务。
     */
    fun setAutoSyncEnabled(enabled: Boolean) {
        if (enabled) {
            if (!store.isPaired) {
                store.autoSyncEnabled = false
                return
            }
            store.autoSyncEnabled = true
            store.ensureWatermark(clock() / 1000L)
            ensureAutoObserver()
            scheduleAutoSync(INITIAL_AUTO_DELAY_MS)
        } else {
            store.autoSyncEnabled = false
            mainHandler.removeCallbacks(autoSyncRunnable)
            autoSyncJob?.cancel()
            autoSyncJob = null
            stopAutoObserver()
        }
    }

    /** 解除配对：停止观察者/任务并清空 token 与同步标记。 */
    fun unpair() {
        mainHandler.removeCallbacks(autoSyncRunnable)
        autoSyncJob?.cancel()
        autoSyncJob = null
        stopAutoObserver()
        store.clearPairing()
        lastAutoAttemptMs = 0L
    }

    private fun scheduleAutoSync(delayMs: Long = AUTO_DEBOUNCE_MS) {
        if (!store.autoSyncEnabled || !store.isPaired) return
        mainHandler.removeCallbacks(autoSyncRunnable)
        mainHandler.postDelayed(autoSyncRunnable, delayMs.coerceAtLeast(0L))
    }

    private fun runAutoSyncFromMain() {
        if (!store.autoSyncEnabled || !store.isPaired) return
        val now = clock()
        if (lastAutoAttemptMs > 0L) {
            val elapsed = now - lastAutoAttemptMs
            if (elapsed < AUTO_MIN_INTERVAL_MS) {
                // 新照片连续写入时只做节流，不丢弃最后一次触发。
                scheduleAutoSync(AUTO_MIN_INTERVAL_MS - elapsed)
                return
            }
        }
        if (autoSyncJob?.isActive == true) return
        lastAutoAttemptMs = now
        autoSyncJob = scope.launch { runAutoSync() }
    }

    private suspend fun runAutoSync() {
        try {
            if (!store.autoSyncEnabled || !store.isPaired) return
            if (!MediaPermissions.hasAnyAccess(appContext)) return
            val candidates = queryNewPhotos(AUTO_BATCH_LIMIT)
            if (candidates.isEmpty()) return
            if (!syncMutex.tryLock()) return
            try {
                if (!store.isPaired) return
                val endpoint = when (val connection = connect()) {
                    is SyncConnectionResult.Connected -> connection.endpoint
                    is SyncConnectionResult.TokenInvalid -> {
                        markRepairRequired()
                        return
                    }
                    SyncConnectionResult.NotPaired -> return
                    is SyncConnectionResult.Failed -> {
                        Log.w(TAG, "自动同步连接失败：${connection.message}")
                        return
                    }
                }
                val token = store.token ?: return
                var maxDateAdded = 0L
                var succeeded = 0
                for (photo in candidates) {
                    if (!store.autoSyncEnabled) return
                    if (photo.dateAddedSeconds > maxDateAdded) {
                        maxDateAdded = photo.dateAddedSeconds
                    }
                    try {
                        client.upload(
                            endpoint.ip,
                            endpoint.port,
                            token,
                            photo.displayName,
                            photo.uri
                        )
                        store.markSynced(
                            mediaId = photo.id,
                            dateAddedSeconds = photo.dateAddedSeconds,
                            advanceWatermark = true,
                            nowMs = clock()
                        )
                        succeeded++
                    } catch (e: CancellationException) {
                        throw e
                    } catch (e: SyncAuthException) {
                        markRepairRequired()
                        return
                    } catch (e: Exception) {
                        // 单张失败不阻塞后续照片，也不弹 UI。
                        Log.w(TAG, "自动同步单张照片失败：${photo.displayName}", e)
                    }
                }
                // 个别失败也推进水位，避免每次有新照片都重试同一批失败项。
                if (maxDateAdded > 0L) store.advanceWatermark(maxDateAdded)
                Log.i(TAG, "自动同步完成：成功 $succeeded/${candidates.size}")
            } finally {
                syncMutex.unlock()
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Log.w(TAG, "自动同步失败", e)
        }
    }

    private fun ensureAutoObserver() {
        if (observerRegistered) return
        try {
            resolver.registerContentObserver(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                true,
                autoObserver
            )
            observerRegistered = true
        } catch (e: Exception) {
            Log.w(TAG, "注册自动同步观察者失败", e)
        }
    }

    private fun stopAutoObserver() {
        if (!observerRegistered) return
        try {
            resolver.unregisterContentObserver(autoObserver)
        } catch (e: Exception) {
            Log.w(TAG, "注销自动同步观察者失败", e)
        } finally {
            observerRegistered = false
        }
    }

    private fun markRepairRequired() {
        store.needsRepair = true
        store.autoSyncEnabled = false
        mainHandler.removeCallbacks(autoSyncRunnable)
        stopAutoObserver()
        Log.w(TAG, "配对 token 已失效，自动同步已暂停")
    }

    /** 查询 DATE_ADDED 水位之后、且 id 尚未同步的图片。 */
    private fun queryNewPhotos(limit: Int): List<PendingPhoto> {
        val watermark = store.lastSyncDateAddedSeconds
        if (watermark <= 0L) return emptyList()
        val alreadySynced = store.syncedIds()
        val projection = arrayOf(
            MediaStore.MediaColumns._ID,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.MIME_TYPE,
            MediaStore.MediaColumns.DATE_ADDED
        )
        val queryArgs = Bundle().apply {
            // 使用 >= 而不是 >：DATE_ADDED 只有秒级精度，避免漏掉与水位同秒的新照片；
            // 已同步 id 集合负责去重。
            putString(
                ContentResolver.QUERY_ARG_SQL_SELECTION,
                "${MediaStore.MediaColumns.DATE_ADDED} >= ?"
            )
            putStringArray(
                ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS,
                arrayOf(watermark.toString())
            )
            putString(
                ContentResolver.QUERY_ARG_SQL_SORT_ORDER,
                "${MediaStore.MediaColumns.DATE_ADDED} ASC, ${MediaStore.MediaColumns._ID} ASC"
            )
            putInt(ContentResolver.QUERY_ARG_LIMIT, SCAN_ROW_LIMIT)
        }
        val result = ArrayList<PendingPhoto>(limit)
        try {
            resolver.query(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                projection,
                queryArgs,
                null
            )?.use { cursor ->
                val idIndex = cursor.getColumnIndex(MediaStore.MediaColumns._ID)
                if (idIndex < 0) return emptyList()
                val nameIndex = cursor.getColumnIndex(MediaStore.MediaColumns.DISPLAY_NAME)
                val mimeIndex = cursor.getColumnIndex(MediaStore.MediaColumns.MIME_TYPE)
                val dateIndex = cursor.getColumnIndex(MediaStore.MediaColumns.DATE_ADDED)
                while (cursor.moveToNext()) {
                    val id = cursor.getLong(idIndex)
                    if (id <= 0L || alreadySynced.contains(id)) continue
                    val dateAdded = if (dateIndex >= 0 && !cursor.isNull(dateIndex)) {
                        cursor.getLong(dateIndex)
                    } else {
                        0L
                    }
                    if (dateAdded <= 0L) continue
                    val rawName = if (nameIndex >= 0 && !cursor.isNull(nameIndex)) {
                        cursor.getString(nameIndex)
                    } else {
                        null
                    }
                    val mime = if (mimeIndex >= 0 && !cursor.isNull(mimeIndex)) {
                        cursor.getString(mimeIndex)
                    } else {
                        null
                    }
                    result.add(
                        PendingPhoto(
                            uri = ContentUris.withAppendedId(
                                MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                                id
                            ),
                            id = id,
                            displayName = SyncProtocol.sanitizeUploadFilename(rawName, mime),
                            dateAddedSeconds = dateAdded
                        )
                    )
                    if (result.size >= limit) break
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "查询待自动同步照片失败", e)
            return emptyList()
        }
        return result
    }

    // ---------------------------------------------------------------------
    // 电脑处理候选照片
    // ---------------------------------------------------------------------

    /**
     * 查询可送到电脑处理的新照片（不标记为已同步、不影响自动同步水位）。
     *
     * 水位取最近一次电脑处理成功的最大 DATE_ADDED；首次使用（无处理水位）回看
     * [FIRST_BATCH_WINDOW_SECONDS] 天内。同一秒内已处理过的较小 _ID 会跳过，
     * 结果相册 `Pictures/LumaCraft` 中由电脑回传的图片不再作为候选，避免循环处理。
     */
    suspend fun queryProcessCandidates(
        limit: Int = SyncProtocol.P2P_MAX_BATCH_PHOTOS
    ): List<ProcessCandidate> = withContext(Dispatchers.IO) {
        queryProcessCandidatesBlocking(limit)
    }

    /** 记录最近一次电脑处理任务（手动选片没有媒体 id 时也会持久化 jobId/时间）。 */
    fun recordProcessedJob(jobId: String?) {
        store.markProcessed(
            jobId = jobId,
            mediaId = 0L,
            dateAddedSeconds = 0L,
            nowMs = clock()
        )
    }

    /** 记录一张照片已完成电脑处理；供 UI 在处理循环中调用。 */
    fun markPhotoProcessed(jobId: String?, candidate: ProcessCandidate) {
        store.markProcessed(
            jobId = jobId,
            mediaId = candidate.id,
            dateAddedSeconds = candidate.dateAddedSeconds,
            nowMs = clock()
        )
    }

    private fun queryProcessCandidatesBlocking(limit: Int): List<ProcessCandidate> {
        if (!MediaPermissions.hasAnyAccess(appContext)) return emptyList()
        val safeLimit = limit.coerceIn(1, SyncProtocol.P2P_MAX_BATCH_PHOTOS)
        val processedWatermark = store.lastProcessedDateAddedSeconds
        val processedId = store.lastProcessedMediaId
        val baseWatermark = if (processedWatermark > 0L) {
            processedWatermark
        } else {
            (clock() / 1000L - FIRST_BATCH_WINDOW_SECONDS).coerceAtLeast(0L)
        }

        val projection = mutableListOf(
            MediaStore.MediaColumns._ID,
            MediaStore.MediaColumns.DISPLAY_NAME,
            MediaStore.MediaColumns.MIME_TYPE,
            MediaStore.MediaColumns.DATE_ADDED
        )
        val hasRelativePath = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q
        if (hasRelativePath) projection.add(MediaStore.MediaColumns.RELATIVE_PATH)

        val queryArgs = Bundle().apply {
            putString(
                ContentResolver.QUERY_ARG_SQL_SELECTION,
                "${MediaStore.MediaColumns.DATE_ADDED} >= ?"
            )
            putStringArray(
                ContentResolver.QUERY_ARG_SQL_SELECTION_ARGS,
                arrayOf(baseWatermark.toString())
            )
            putString(
                ContentResolver.QUERY_ARG_SQL_SORT_ORDER,
                "${MediaStore.MediaColumns.DATE_ADDED} ASC, ${MediaStore.MediaColumns._ID} ASC"
            )
            putInt(ContentResolver.QUERY_ARG_LIMIT, SCAN_ROW_LIMIT)
        }

        val result = ArrayList<ProcessCandidate>(safeLimit)
        try {
            resolver.query(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                projection.toTypedArray(),
                queryArgs,
                null
            )?.use { cursor ->
                val idIndex = cursor.getColumnIndex(MediaStore.MediaColumns._ID)
                if (idIndex < 0) return emptyList()
                val nameIndex = cursor.getColumnIndex(MediaStore.MediaColumns.DISPLAY_NAME)
                val mimeIndex = cursor.getColumnIndex(MediaStore.MediaColumns.MIME_TYPE)
                val dateIndex = cursor.getColumnIndex(MediaStore.MediaColumns.DATE_ADDED)
                val pathIndex = if (hasRelativePath) {
                    cursor.getColumnIndex(MediaStore.MediaColumns.RELATIVE_PATH)
                } else {
                    -1
                }
                while (cursor.moveToNext()) {
                    val id = cursor.getLong(idIndex)
                    if (id <= 0L) continue
                    val dateAdded = if (dateIndex >= 0 && !cursor.isNull(dateIndex)) {
                        cursor.getLong(dateIndex)
                    } else {
                        0L
                    }
                    if (dateAdded <= 0L) continue
                    if (processedWatermark > 0L &&
                        dateAdded == processedWatermark &&
                        id <= processedId
                    ) {
                        continue
                    }
                    if (pathIndex >= 0 && !cursor.isNull(pathIndex)) {
                        val path = cursor.getString(pathIndex).orEmpty()
                        if (path.contains("LumaCraft", ignoreCase = true)) continue
                    }
                    val rawName = if (nameIndex >= 0 && !cursor.isNull(nameIndex)) {
                        cursor.getString(nameIndex)
                    } else {
                        null
                    }
                    val mime = if (mimeIndex >= 0 && !cursor.isNull(mimeIndex)) {
                        cursor.getString(mimeIndex)
                    } else {
                        null
                    }
                    result.add(
                        ProcessCandidate(
                            uri = ContentUris.withAppendedId(
                                MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                                id
                            ),
                            id = id,
                            displayName = SyncProtocol.sanitizeUploadFilename(rawName, mime),
                            mimeType = mime,
                            dateAddedSeconds = dateAdded
                        )
                    )
                    if (result.size >= safeLimit) break
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "查询待电脑处理照片失败", e)
            return emptyList()
        }
        return result
    }

    private fun ensureLocalNetwork() {
        val manager = appContext.getSystemService(Context.CONNECTIVITY_SERVICE)
            as? ConnectivityManager ?: return
        val network = manager.activeNetwork
            ?: throw SyncNetworkException("请先连接与电脑相同的 Wi-Fi")
        val capabilities = manager.getNetworkCapabilities(network)
            ?: throw SyncNetworkException("请先连接与电脑相同的 Wi-Fi")
        val localCapable = capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ||
            capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        if (!localCapable) {
            throw SyncNetworkException("请先连接与电脑相同的 Wi-Fi")
        }
    }

    /** 供 P2P 客户端 HELLO 使用的设备名。 */
    fun deviceName(): String {
        // 优先使用系统设置里的设备名（用户可在设置中修改），没有时回退到厂商 + 型号。
        val systemName = runCatching {
            Settings.Global.getString(resolver, "device_name")
        }.getOrNull()?.trim().orEmpty()
        val bluetoothName = runCatching {
            Settings.Secure.getString(resolver, "bluetooth_name")
        }.getOrNull()?.trim().orEmpty()
        val manufacturer = Build.MANUFACTURER?.trim().orEmpty()
        val model = Build.MODEL?.trim().orEmpty()
        val fallback = when {
            manufacturer.isEmpty() -> model
            model.isEmpty() -> manufacturer
            model.startsWith(manufacturer, ignoreCase = true) -> model
            else -> "$manufacturer $model"
        }
        return systemName.ifBlank { bluetoothName.ifBlank { fallback } }
            .take(80)
            .ifBlank { "LumaGallery Android" }
    }

    private data class PendingPhoto(
        val uri: Uri,
        val id: Long,
        val displayName: String,
        val dateAddedSeconds: Long
    )

    /** 可送到电脑处理的照片（不动自动同步状态）。 */
    data class ProcessCandidate(
        val uri: Uri,
        val id: Long,
        val displayName: String,
        val mimeType: String?,
        val dateAddedSeconds: Long
    )

    companion object {
        private const val TAG = "PhotoSyncManager"

        /** ContentObserver 连续回调去抖。 */
        private const val AUTO_DEBOUNCE_MS = 3_000L

        /** 两次自动同步之间的最小间隔，避免频繁唤醒网络。 */
        private const val AUTO_MIN_INTERVAL_MS = 30_000L

        private const val INITIAL_AUTO_DELAY_MS = 1_500L

        /** 每次自动同步最多处理的照片数。 */
        private const val AUTO_BATCH_LIMIT = 10

        /** 一次查询最多扫描的媒体行数（已同步 id 在内存中过滤）。 */
        private const val SCAN_ROW_LIMIT = 500

        /** 首次“自动批量处理新照片”回看窗口：7 天。 */
        private const val FIRST_BATCH_WINDOW_SECONDS = 7L * 24L * 3600L

        @Volatile
        private var instance: PhotoSyncManager? = null

        /** 应用级单例；也保留了公开构造器用于替换依赖/测试。 */
        fun get(context: Context): PhotoSyncManager {
            return instance ?: synchronized(this) {
                instance ?: PhotoSyncManager(context.applicationContext).also { instance = it }
            }
        }
    }
}
