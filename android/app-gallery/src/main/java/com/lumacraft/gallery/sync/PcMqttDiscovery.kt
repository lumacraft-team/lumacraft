package com.lumacraft.gallery.sync

import android.util.Log
import org.json.JSONObject
import java.net.Inet4Address
import java.net.InetAddress
import java.util.Locale
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

/**
 * 跨网段发现电脑的 HTTP/P2P 地址。
 *
 * 同一局域网用 UDP 广播发现；手机流量/校园网等跨网段场景广播不可达，
 * 这里复用已配对的 MQTT 信令：手机发布加密 discover，电脑回复 endpoints，
 * 手机据此自动更新 HTTP 地址，不再要求用户手动输入电脑 IP。
 *
 * 信令内容与 UDP 打洞共用 P2PSignalCrypto；MQTT 只看到密文。
 */
data class DiscoveredPc(
    val name: String,
    val httpPort: Int,
    val p2pPort: Int,
    val hosts: List<String>
)

object PcMqttDiscovery {

    private const val TAG = "PcMqttDiscovery"
    private const val TIMEOUT_MS = 7000L

    fun discover(deviceId: String, p2pKeyHex: String, timeoutMs: Long = TIMEOUT_MS): DiscoveredPc? {
        val normalizedDevice = deviceId.trim().lowercase(Locale.US)
        if (normalizedDevice.length != 32 || SyncProtocol.hexToBytes(normalizedDevice) == null) {
            return null
        }
        if (!SyncProtocol.isValidHex64(p2pKeyHex.trim())) {
            return null
        }

        val topic = "lumacraft/p2p/v3/$normalizedDevice"
        val signalKey = P2PSignalCrypto.deriveSignalKey(p2pKeyHex.trim())
        val latch = CountDownLatch(1)
        val discovered = AtomicReference<DiscoveredPc?>(null)
        var mqtt: Mqtt311Client? = null

        try {
            val (client, endpoint) = try {
                MqttBrokerRacer.connect("lumacraft-find", listOf(topic)) { message ->
                    Log.i(TAG, message)
                }
            } catch (e: Exception) {
                Log.i(TAG, "发现通道连接失败：${e.message}")
                return null
            }
            mqtt = client
            Log.i(TAG, "发现通道已连接（$endpoint）")
            client.startReadLoop { incomingTopic, payload ->
                if (incomingTopic != topic || discovered.get() != null) {
                    return@startReadLoop
                }
                val body = String(payload, Charsets.UTF_8).trim()
                val jsonText = P2PSignalCrypto.decrypt(signalKey, topic, body) ?: return@startReadLoop
                val json = try {
                    JSONObject(jsonText)
                } catch (e: Exception) {
                    return@startReadLoop
                }
                if (json.optInt("v", 0) != 3) return@startReadLoop
                if (!json.optString("type").equals("endpoints", ignoreCase = true)) {
                    return@startReadLoop
                }
                if (!json.optString("role").equals("pc", ignoreCase = true)) {
                    return@startReadLoop
                }
                if (!json.optString("deviceId").equals(normalizedDevice, ignoreCase = true)) {
                    return@startReadLoop
                }
                val ts = json.optLong("ts", 0L)
                if (ts <= 0L || Math.abs(System.currentTimeMillis() - ts) > 120_000L) {
                    return@startReadLoop
                }
                val httpPort = json.optInt("httpPort", 0)
                if (httpPort !in 1..65535) {
                    return@startReadLoop
                }
                val array = json.optJSONArray("candidates") ?: return@startReadLoop
                val hosts = LinkedHashSet<String>()
                for (index in 0 until array.length()) {
                    val item = array.optJSONObject(index) ?: continue
                    val host = item.optString("ip").trim()
                    val address = try {
                        InetAddress.getByName(host)
                    } catch (e: Exception) {
                        null
                    } ?: continue
                    if (address is Inet4Address && !address.isLoopbackAddress) {
                        hosts.add(address.hostAddress ?: continue)
                    }
                }
                if (hosts.isEmpty()) {
                    return@startReadLoop
                }
                discovered.set(DiscoveredPc(
                    name = json.optString("serverName").trim(),
                    httpPort = httpPort,
                    p2pPort = json.optInt("p2pPort", 0),
                    hosts = hosts.toList()
                ))
                latch.countDown()
            }

            val request = JSONObject()
                .put("v", 3)
                .put("type", "discover")
                .put("role", "phone")
                .put("deviceId", normalizedDevice)
                .put("ts", System.currentTimeMillis())
            val encrypted = P2PSignalCrypto.encrypt(signalKey, topic, request.toString())
            client.publish(topic, encrypted.toByteArray(Charsets.UTF_8))
            latch.await(timeoutMs, TimeUnit.MILLISECONDS)
            return discovered.get()
        } catch (e: Exception) {
            Log.i(TAG, "MQTT 跨网段发现失败：${e.message}")
            return null
        } finally {
            try {
                mqtt?.close()
            } catch (e: Exception) {
                // 忽略。
            }
        }
    }

}
