package com.lumacraft.gallery.sync

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothManager
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Log
import androidx.core.content.ContextCompat
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import java.util.Locale
import kotlin.coroutines.resume

/**
 * BLE 辅助配对发现（docs/p2p-v2.md 2.2）。
 *
 * 电脑广播 Manufacturer Data（Company ID `0xFFFF`）：
 * `"L2B1" || IPv4(4) || port u16 BE || ticket(8)`。
 * 手机扫描到后把 ticket 附加到 [SyncEndpoint]，配对时直接发 `bleTicket`，
 * 用户无需输入 6 位码。蓝牙只用于发现/配对，不传照片。
 *
 * 权限：Android 12+ 需要 BLUETOOTH_SCAN + BLUETOOTH_CONNECT；Android 11 及以下
 * 需要 ACCESS_FINE_LOCATION（旧系统 BLE 扫描系统限制）。无权限/蓝牙关闭/不支持
 * 时统一返回空列表，由调用方静默回退 UDP/手动 IP。
 */
class BleDiscovery(private val windowMs: Long = SyncProtocol.BLE_SCAN_WINDOW_MS) {

    /** 扫描附近电脑；任何系统限制都返回空列表，不抛异常。 */
    suspend fun discover(context: Context): List<SyncEndpoint> = withContext(Dispatchers.IO) {
        val appContext = context.applicationContext
        if (!isSupported(appContext) || !hasScanPermission(appContext)) {
            return@withContext emptyList()
        }
        val adapter = adapter(appContext) ?: return@withContext emptyList()
        val enabled = try {
            adapter.isEnabled
        } catch (e: SecurityException) {
            false
        }
        if (!enabled) return@withContext emptyList()
        val scanner = adapter.bluetoothLeScanner ?: return@withContext emptyList()

        val found = LinkedHashMap<String, SyncEndpoint>()
        suspendCancellableCoroutine<List<SyncEndpoint>> { continuation ->
            val handler = Handler(Looper.getMainLooper())

            val callback = object : ScanCallback() {
                override fun onScanResult(callbackType: Int, result: ScanResult?) {
                    result?.let { parseResult(it)?.let { endpoint ->
                        found[endpoint.ip] = endpoint
                    } }
                }

                override fun onBatchScanResults(results: MutableList<ScanResult>?) {
                    results?.forEach { result ->
                        parseResult(result)?.let { endpoint ->
                            found[endpoint.ip] = endpoint
                        }
                    }
                }

                override fun onScanFailed(errorCode: Int) {
                    Log.w(TAG, "BLE 扫描失败：$errorCode")
                    if (continuation.isActive) continuation.resume(found.values.toList())
                }
            }

            try {
                val filters = listOf(
                    ScanFilter.Builder()
                        .setManufacturerData(
                            SyncProtocol.BLE_MANUFACTURER_ID,
                            SyncProtocol.BLE_SERVICE_PREFIX.toByteArray(Charsets.US_ASCII),
                            byteArrayOf(0xFF.toByte(), 0xFF.toByte(), 0xFF.toByte(), 0xFF.toByte())
                        )
                        .build()
                )
                val settings = ScanSettings.Builder()
                    .setScanMode(ScanSettings.SCAN_MODE_LOW_LATENCY)
                    .setReportDelay(0L)
                    .build()
                scanner.startScan(filters, settings, callback)
                handler.postDelayed({
                    try {
                        scanner.stopScan(callback)
                    } catch (e: Exception) {
                        Log.w(TAG, "停止 BLE 扫描失败", e)
                    }
                    if (continuation.isActive) {
                        continuation.resume(found.values.toList())
                    }
                }, windowMs.coerceAtLeast(500L))
            } catch (e: SecurityException) {
                Log.w(TAG, "没有 BLE 扫描权限", e)
                if (continuation.isActive) continuation.resume(emptyList())
            } catch (e: Exception) {
                Log.w(TAG, "启动 BLE 扫描失败", e)
                if (continuation.isActive) continuation.resume(emptyList())
            }

            continuation.invokeOnCancellation {
                handler.removeCallbacksAndMessages(null)
                try {
                    scanner.stopScan(callback)
                } catch (e: Exception) {
                    // 连接已断开，忽略。
                }
            }
        }
    }

    /** 解析单条广播；格式不符/非 L2B1 返回 null。 */
    @SuppressLint("MissingPermission")
    private fun parseResult(result: ScanResult): SyncEndpoint? {
        val data = result.scanRecord
            ?.getManufacturerSpecificData(SyncProtocol.BLE_MANUFACTURER_ID)
            ?: return null
        if (data.size < BLE_PAYLOAD_BYTES) return null
        if (data[0] != 'L'.code.toByte() ||
            data[1] != '2'.code.toByte() ||
            data[2] != 'B'.code.toByte() ||
            data[3] != '1'.code.toByte()
        ) {
            return null
        }
        val ip = "${data[4].toInt() and 0xFF}.${data[5].toInt() and 0xFF}." +
            "${data[6].toInt() and 0xFF}.${data[7].toInt() and 0xFF}"
        if (!SyncProtocol.isValidIpv4(ip)) return null
        val port = ((data[8].toInt() and 0xFF) shl 8) or (data[9].toInt() and 0xFF)
        if (!SyncProtocol.isValidPort(port)) return null
        val ticketBytes = data.copyOfRange(10, 18)
        val ticket = SyncProtocol.bytesToHex(ticketBytes).lowercase(Locale.US)
        if (!SyncProtocol.isValidBleTicket(ticket)) return null
        val name = try {
            result.scanRecord?.deviceName?.trim()?.take(80)
        } catch (e: Exception) {
            null
        }.orEmpty().ifBlank {
            try {
                result.device?.name?.trim()?.take(80).orEmpty()
            } catch (e: SecurityException) {
                ""
            }
        }.ifBlank { "LumaCraft PC（蓝牙）" }
        return SyncEndpoint(name = name, ip = ip, port = port, ticket = ticket)
    }

    companion object {
        private const val TAG = "BleDiscovery"
        private const val BLE_PAYLOAD_BYTES = 18

        fun requiredPermissions(apiLevel: Int = Build.VERSION.SDK_INT): Array<String> = when {
            apiLevel >= Build.VERSION_CODES.S -> arrayOf(
                Manifest.permission.BLUETOOTH_SCAN,
                Manifest.permission.BLUETOOTH_CONNECT
            )
            apiLevel >= Build.VERSION_CODES.M -> arrayOf(
                Manifest.permission.ACCESS_FINE_LOCATION
            )
            else -> emptyArray()
        }

        fun hasScanPermission(context: Context): Boolean {
            val permissions = requiredPermissions()
            return permissions.all { permission ->
                try {
                    ContextCompat.checkSelfPermission(context, permission) ==
                        PackageManager.PERMISSION_GRANTED
                } catch (e: Exception) {
                    false
                }
            }
        }

        fun isSupported(context: Context): Boolean {
            val hasFeature = try {
                context.packageManager.hasSystemFeature(PackageManager.FEATURE_BLUETOOTH_LE)
            } catch (e: Exception) {
                false
            }
            return hasFeature && adapter(context) != null
        }

        @SuppressLint("MissingPermission")
        private fun adapter(context: Context): BluetoothAdapter? {
            return try {
                (context.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)
                    ?.adapter
                    ?: @Suppress("DEPRECATION") BluetoothAdapter.getDefaultAdapter()
            } catch (e: Exception) {
                null
            }
        }
    }
}
