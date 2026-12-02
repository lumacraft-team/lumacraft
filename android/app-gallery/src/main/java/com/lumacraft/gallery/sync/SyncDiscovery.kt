package com.lumacraft.gallery.sync

import android.util.Log
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketException
import java.net.SocketTimeoutException
import java.util.Collections

/**
 * UDP 47822 局域网发现。
 *
 * 手机向 255.255.255.255 与每个网卡的子网广播地址发送 "LUMACRAFT_DISCOVER_V1"，
 * 等待 1.5 秒收集电脑 JSON 回复，并按 IP 去重。
 *
 * 广播本身不需要位置权限（不读取 Wi-Fi SSID），也不需要 GMS。
 */
class SyncDiscovery(
    private val discoveryPort: Int = SyncProtocol.DISCOVERY_PORT,
    private val windowMs: Long = SyncProtocol.DISCOVERY_WINDOW_MS
) {

    suspend fun discover(): List<SyncEndpoint> = withContext(Dispatchers.IO) {
        discoverBlocking()
    }

    /** 阻塞式发现；由 [discover] 放到 IO 线程，UI 不要直接调用。 */
    fun discoverBlocking(): List<SyncEndpoint> {
        val found = LinkedHashMap<String, SyncEndpoint>()
        val request = SyncProtocol.DISCOVERY_REQUEST.toByteArray(Charsets.UTF_8)
        val targets = broadcastTargets()
        val deadline = System.currentTimeMillis() + windowMs.coerceAtLeast(0L)

        try {
            DatagramSocket().use { socket ->
                try {
                    socket.broadcast = true
                } catch (e: SocketException) {
                    Log.w(TAG, "无法开启 UDP 广播", e)
                }
                for (target in targets) {
                    try {
                        val packet = DatagramPacket(
                            request,
                            request.size,
                            target,
                            discoveryPort
                        )
                        socket.send(packet)
                    } catch (e: IOException) {
                        Log.w(TAG, "发送发现包失败：$target", e)
                    }
                }

                val buffer = ByteArray(MAX_PACKET_BYTES)
                while (System.currentTimeMillis() < deadline) {
                    val remaining = deadline - System.currentTimeMillis()
                    if (remaining <= 0L) break
                    socket.soTimeout = remaining.coerceAtMost(RECEIVE_SLICE_MS)
                        .toInt()
                        .coerceAtLeast(1)
                    try {
                        val packet = DatagramPacket(buffer, buffer.size)
                        socket.receive(packet)
                        val raw = String(
                            packet.data,
                            packet.offset,
                            packet.length,
                            Charsets.UTF_8
                        )
                        val endpoint = SyncProtocol.parseDiscoveryReply(
                            raw,
                            packet.address?.hostAddress
                        ) ?: continue
                        // 同一台电脑可能从多个网卡/多次广播回复，按 IP 保留第一条。
                        if (!found.containsKey(endpoint.ip)) {
                            found[endpoint.ip] = endpoint
                        }
                    } catch (e: SocketTimeoutException) {
                        // 继续等到 1.5 秒窗口结束。
                    } catch (e: IOException) {
                        Log.w(TAG, "接收发现回复失败", e)
                        break
                    }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "UDP 发现失败", e)
        }
        return found.values.toList()
    }

    /** 255.255.255.255 + 每个已启用网卡（Wi-Fi/热点/以太网）的子网广播地址。 */
    private fun broadcastTargets(): List<InetAddress> {
        val targets = LinkedHashSet<InetAddress>()
        try {
            targets.add(InetAddress.getByName(LIMITED_BROADCAST))
        } catch (e: Exception) {
            Log.w(TAG, "无法构造受限广播地址", e)
        }
        try {
            val interfaces = NetworkInterface.getNetworkInterfaces()
                ?.let { Collections.list(it) }
                ?: emptyList()
            for (networkInterface in interfaces) {
                try {
                    if (!networkInterface.isUp || networkInterface.isLoopback) continue
                    for (interfaceAddress in networkInterface.interfaceAddresses) {
                        val broadcast = interfaceAddress.broadcast ?: continue
                        targets.add(broadcast)
                    }
                } catch (e: Exception) {
                    Log.w(TAG, "读取网卡广播地址失败：${networkInterface.name}", e)
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "枚举网卡失败", e)
        }
        return targets.toList()
    }

    private companion object {
        const val TAG = "SyncDiscovery"
        const val LIMITED_BROADCAST = "255.255.255.255"
        const val RECEIVE_SLICE_MS = 200L
        const val MAX_PACKET_BYTES = 4 * 1024
    }
}
