package com.lumacraft.gallery.sync

import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException
import java.security.SecureRandom
import java.util.Locale
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

/**
 * 手机侧 P2P v3 编排：STUN → 公共 MQTT 信令 → UDP 打洞 → LCU2 可靠流。
 *
 * 成功返回的 [ReliableUdpStream] 已接管 DatagramSocket；MQTT 连接会关闭。
 * 失败抛 IOException，由 SecureP2pClient/SyncActivity 回退 TCP 或中继。
 */
class UdpP2pConnector(
    private val p2pKeyHex: String,
    private val deviceId: String
) {

    companion object {
        val MQTT_HOSTS = listOf("broker-cn.emqx.io", "broker.codenow.cn", "broker.emqx.io", "broker.hivemq.com", "test.mosquitto.org")
        const val MQTT_PORT = 1883
        const val CANDIDATE_WAIT_MS = 8_000
        const val PUNCH_TIMEOUT_MS = 12_000
        const val CONNECT_TIMEOUT_MS = 5_000
        private const val PUNCH_INTERVAL_MS = 250L
        private const val PUBLISH_INTERVAL_MS = 5_000L
    }

    private data class Candidate(val endpoint: InetSocketAddress, val kind: String)

    private val random = SecureRandom()
    private val session = ByteArray(16).also { random.nextBytes(it) }
    private val sessionHex = session.joinToString("") { "%02x".format(it) }
    private val pcCandidates = AtomicReference<List<Candidate>>(emptyList())
    private val candidateLatch = CountDownLatch(1)

    private var mqtt: Mqtt311Client? = null
    private var socket: DatagramSocket? = null
    private var topic: String = ""
    private var signalKey: ByteArray = ByteArray(0)
    private var localCandidates: List<Candidate> = emptyList()
    private var lastPublishMs = 0L

    /**
     * @param pcUdpPort 电脑 UDP 监听端口（默认与 TCP P2P 相同）
     * @param pcLanHosts 配对响应中的电脑地址（LAN IPv4 / 公网 IPv6；这里只用 IPv4）
     */
    fun connect(pcUdpPort: Int, pcLanHosts: List<String>): ReliableUdpStream {
        if (!SyncProtocol.isValidHex64(p2pKeyHex)) {
            throw IOException("P2P 密钥无效，请重新配对电脑")
        }
        if (deviceId.length != 32 || SyncProtocol.hexToBytes(deviceId) == null) {
            throw IOException("设备标识无效，请重新配对电脑")
        }
        val normalizedDevice = deviceId.lowercase(Locale.US)
        topic = "lumacraft/p2p/v3/$normalizedDevice"
        signalKey = P2PSignalCrypto.deriveSignalKey(p2pKeyHex)

        try {
            val udp = DatagramSocket(0, InetAddress.getByName("0.0.0.0"))
            socket = udp
            udp.soTimeout = 800

            val mapped = StunClient.discover(udp)
            localCandidates = buildCandidates(
                socketPort = udp.localPort,
                mapped = mapped,
                pcPort = pcUdpPort,
                pcHosts = pcLanHosts
            )
            if (localCandidates.isEmpty()) {
                throw IOException("没有可用的 UDP 候选地址")
            }

            val client = Mqtt311Client()
            mqtt = client
            val clientId = "lumacraft-phone-${randomSuffix()}"
            var brokerConnected = false
            var lastBrokerError: Exception? = null
            for (broker in MQTT_HOSTS) {
                try {
                    client.connect(broker, MQTT_PORT, clientId, 6000)
                    brokerConnected = true
                    break
                } catch (e: Exception) {
                    lastBrokerError = e
                }
            }
            if (!brokerConnected) {
                throw IOException(
                    "公共 MQTT 信令不可用：${lastBrokerError?.message ?: "无法连接 broker"}",
                    lastBrokerError
                )
            }
            client.subscribe(listOf(topic), 6000)
            client.startReadLoop { incomingTopic, payload -> onSignal(incomingTopic, payload) }
            publishCandidates(force = true)

            if (!candidateLatch.await(CANDIDATE_WAIT_MS.toLong(), TimeUnit.MILLISECONDS)) {
                throw IOException("等待电脑 UDP 候选超时")
            }

            val stream = punchAndConnect(udp)
            mqtt?.close()
            mqtt = null
            socket = null // 所有权移交 ReliableUdpStream
            return stream
        } catch (e: Exception) {
            cleanup()
            throw if (e is IOException) e else IOException(e.message ?: "UDP 打洞失败", e)
        }
    }

    private fun randomSuffix(): String {
        val bytes = ByteArray(4).also { random.nextBytes(it) }
        return bytes.joinToString("") { "%02x".format(it) }
    }

    private fun buildCandidates(
        socketPort: Int,
        mapped: InetSocketAddress?,
        pcPort: Int,
        pcHosts: List<String>
    ): List<Candidate> {
        val result = LinkedHashMap<String, Candidate>()
        if (mapped != null && mapped.port in 1..65535) {
            result["${mapped.address.hostAddress}:${mapped.port}"] =
                Candidate(mapped, "stun")
        }
        try {
            for (network in NetworkInterface.getNetworkInterfaces()) {
                if (!network.isUp || network.isLoopback) continue
                for (address in network.inetAddresses) {
                    if (address !is Inet4Address || address.isLoopbackAddress) continue
                    val host = address.hostAddress ?: continue
                    if (!isUsableLanHost(host)) continue
                    result["$host:$socketPort"] =
                        Candidate(InetSocketAddress(address, socketPort), "lan")
                }
            }
        } catch (e: Exception) {
            // 枚举失败时保留 STUN 候选。
        }
        if (pcPort !in 1..65535) {
            return result.values.toList()
        }
        for (host in pcHosts) {
            val trimmed = host.trim().removePrefix("[").removeSuffix("]")
            val address = try {
                InetAddress.getByName(trimmed)
            } catch (e: Exception) {
                null
            } ?: continue
            if (address !is Inet4Address) continue
            result["${address.hostAddress}:$pcPort"] =
                Candidate(InetSocketAddress(address, pcPort), "lan")
        }
        return result.values.toList()
    }

    /** 排除回环/链路本地/组播以及 Clash/Meta TUN 的 198.18.0.0/15 fake-IP。 */
    private fun isUsableLanHost(host: String): Boolean {
        val parts = host.split('.')
        if (parts.size != 4) return false
        val first = parts[0].toIntOrNull() ?: return false
        val second = parts[1].toIntOrNull() ?: return false
        if (first == 0 || first >= 224) return false
        if (first == 169 && second == 254) return false
        if (first == 198 && (second == 18 || second == 19)) return false
        return true
    }

    private fun publishCandidates(force: Boolean = false) {
        val client = mqtt ?: return
        val now = System.currentTimeMillis()
        if (!force && now - lastPublishMs < PUBLISH_INTERVAL_MS) return
        lastPublishMs = now
        try {
            val candidates = JSONArray()
            for (candidate in localCandidates) {
                candidates.put(
                    JSONObject()
                        .put("ip", candidate.endpoint.address.hostAddress)
                        .put("port", candidate.endpoint.port)
                        .put("kind", candidate.kind)
                )
            }
            val json = JSONObject()
                .put("v", 3)
                .put("role", "phone")
                .put("deviceId", deviceId.lowercase(Locale.US))
                .put("session", sessionHex)
                .put("ts", System.currentTimeMillis())
                .put("candidates", candidates)
            val body = P2PSignalCrypto.encrypt(signalKey, topic, json.toString())
            client.publish(topic, body.toByteArray(Charsets.UTF_8))
        } catch (e: Exception) {
            // 单次发布失败由下一次循环补发。
        }
    }

    private fun onSignal(incomingTopic: String, payload: ByteArray) {
        if (incomingTopic != topic) return
        val body = String(payload, Charsets.UTF_8).trim()
        val jsonText = P2PSignalCrypto.decrypt(signalKey, topic, body) ?: return
        val json = try {
            JSONObject(jsonText)
        } catch (e: Exception) {
            return
        }
        if (json.optInt("v", 0) != 3) return
        if (!json.optString("role").equals("pc", ignoreCase = true)) return
        if (!json.optString("deviceId").equals(deviceId, ignoreCase = true)) return
        val ts = json.optLong("ts", 0L)
        if (ts <= 0L || Math.abs(System.currentTimeMillis() - ts) > 120_000L) return

        val array = json.optJSONArray("candidates") ?: return
        val parsed = ArrayList<Candidate>()
        for (index in 0 until array.length()) {
            val item = array.optJSONObject(index) ?: continue
            val host = item.optString("ip").trim()
            val port = item.optInt("port", 0)
            if (host.isEmpty() || port !in 1..65535) continue
            val address = try {
                InetAddress.getByName(host)
            } catch (e: Exception) {
                null
            } ?: continue
            if (address !is Inet4Address) continue
            val endpoint = InetSocketAddress(address, port)
            if (parsed.none { it.endpoint == endpoint }) {
                parsed.add(Candidate(endpoint, item.optString("kind", "stun")))
            }
        }
        if (parsed.isEmpty()) return
        pcCandidates.set(parsed)
        candidateLatch.countDown()
    }

    private fun punchAndConnect(udp: DatagramSocket): ReliableUdpStream {
        val candidates = pcCandidates.get()
        if (candidates.isEmpty()) {
            throw IOException("没有可用的电脑 UDP 候选")
        }
        val reachable = LinkedHashSet<InetSocketAddress>()
        val deadline = System.currentTimeMillis() + PUNCH_TIMEOUT_MS
        val buffer = ByteArray(2048)
        var lastPublish = 0L

        while (System.currentTimeMillis() < deadline) {
            val now = System.currentTimeMillis()
            if (now - lastPublish >= PUBLISH_INTERVAL_MS) {
                publishCandidates(force = true)
                lastPublish = now
            }
            for (candidate in candidates) {
                try {
                    val probe = P2PUdpProtocol.encode(
                        P2PUdpProtocol.TYPE_PROBE, 0, 0, 0, session
                    )
                    udp.send(DatagramPacket(probe, probe.size, candidate.endpoint))
                } catch (e: Exception) {
                    // 候选不可达：继续。
                }
            }

            udp.soTimeout = PUNCH_INTERVAL_MS.toInt()
            val receiveDeadline = System.currentTimeMillis() + PUNCH_INTERVAL_MS
            while (System.currentTimeMillis() < receiveDeadline) {
                try {
                    val packet = DatagramPacket(buffer, buffer.size)
                    udp.receive(packet)
                    val datagram = P2PUdpProtocol.parse(packet.data, packet.length) ?: continue
                    val from = packet.socketAddress as? InetSocketAddress ?: continue
                    if ((datagram.type == P2PUdpProtocol.TYPE_PROBE ||
                            datagram.type == P2PUdpProtocol.TYPE_PROBE_ACK) &&
                        datagram.payload.contentEquals(session)
                    ) {
                        reachable.add(from)
                        if (datagram.type == P2PUdpProtocol.TYPE_PROBE) {
                            try {
                                val ack = P2PUdpProtocol.encode(
                                    P2PUdpProtocol.TYPE_PROBE_ACK, 0, 0, 0, session
                                )
                                udp.send(DatagramPacket(ack, ack.size, from))
                            } catch (e: Exception) {
                                // 忽略。
                            }
                        }
                    }
                } catch (timeout: SocketTimeoutException) {
                    break
                } catch (e: Exception) {
                    break
                }
            }

            if (reachable.isNotEmpty()) {
                for (endpoint in reachable) {
                    val cid = random.nextInt(0xFFFF) + 1
                    val stream = ReliableUdpStream(udp, endpoint, cid, isClient = true)
                    try {
                        stream.connect(CONNECT_TIMEOUT_MS)
                        return stream
                    } catch (e: Exception) {
                        stream.close()
                        // 继续尝试其他可达候选；socket 被 close 后无法复用，直接失败。
                        throw IOException("UDP 打洞成功但 LCU2 连接失败：${e.message}", e)
                    }
                }
            }
        }
        throw IOException("punch_timeout：12 秒内未打通 UDP 通道")
    }

    private fun cleanup() {
        try {
            mqtt?.close()
        } catch (e: Exception) {
            // 忽略。
        }
        mqtt = null
        try {
            socket?.close()
        } catch (e: Exception) {
            // 忽略。
        }
        socket = null
    }
}
