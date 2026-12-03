package com.lumacraft.gallery.sync

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/**
 * 极简 MQTT 3.1.1 客户端（QoS0、clean session、无用户名），只用于 P2P v3 信令。
 * 不引入第三方依赖；信令载荷本身已由 P2PSignalCrypto 加密。
 */
class Mqtt311Client : MqttPublisher {

    private var socket: Socket? = null
    private var input: InputStream? = null
    private var output: OutputStream? = null
    private val sendLock = Any()
    private val packetId = AtomicInteger(0)

    @Volatile
    private var closed = false

    /** 连接可用性：读线程/keepalive 发现断开后会置为 false。 */
    override val isHealthy: Boolean
        get() = !closed && socket != null

    @Volatile
    private var readThread: Thread? = null

    @Volatile
    private var keepAliveThread: Thread? = null

    fun connect(
        host: String,
        port: Int,
        clientId: String,
        timeoutMs: Int = 6000,
        useTls: Boolean = false
    ) {
        close()
        val raw = Socket()
        raw.tcpNoDelay = true
        val newSocket: Socket
        try {
            raw.connect(InetSocketAddress(host, port), timeoutMs)
            raw.soTimeout = timeoutMs
            newSocket = if (useTls) {
                val factory = SSLSocketFactory.getDefault() as SSLSocketFactory
                val ssl = factory.createSocket(raw, host, port, true) as SSLSocket
                ssl.soTimeout = timeoutMs
                val params = ssl.sslParameters
                params.endpointIdentificationAlgorithm = "HTTPS"
                ssl.sslParameters = params
                ssl.startHandshake()
                ssl
            } else {
                raw
            }
        } catch (e: Exception) {
            try {
                raw.close()
            } catch (ignored: Exception) {
                // 忽略。
            }
            throw e
        }
        socket = newSocket
        input = newSocket.getInputStream()
        output = newSocket.getOutputStream()
        closed = false
        send(buildConnect(clientId))
        val connack = readPacket()
        // readPacket 返回 [固定头][sessionPresent][returnCode]，共 3 字节。
        if (connack.size < 3 || ((connack[0].toInt() and 0xFF) ushr 4) != 2 ||
            (connack[2].toInt() and 0xFF) != 0
        ) {
            close()
            throw IOException("MQTT CONNACK 失败")
        }
        startKeepAlive()
    }

    /**
     * CONNECT 里声明了 60 秒 keepalive；MQTT 3.1.1 要求客户端在空闲时主动发 PINGREQ。
     * 电脑处理 AI 工作流可能几分钟没有数据，不发 PING 会被 broker 断线，
     * 结果回传就会“传输失败”。
     */
    private fun startKeepAlive() {
        if (keepAliveThread != null) return
        val thread = Thread({
            while (!closed) {
                try {
                    Thread.sleep(30_000)
                } catch (e: InterruptedException) {
                    break
                }
                if (closed) break
                try {
                    send(byteArrayOf(0xC0.toByte(), 0x00))
                } catch (e: Exception) {
                    break
                }
            }
        }, "LumaCraft-MQTT-Ping")
        thread.isDaemon = true
        keepAliveThread = thread
        thread.start()
    }

    fun subscribe(topics: List<String>, timeoutMs: Int = 6000) {
        if (topics.isEmpty()) return
        val id = packetId.incrementAndGet() and 0xFFFF
        val body = ByteArrayOutputStream()
        DataOutputStream(body).use { data ->
            data.writeShort(id)
            for (topic in topics) {
                writeUtf8(data, topic)
                data.writeByte(0)
            }
        }
        send(buildPacket(0x82, body.toByteArray()))

        // broker 可能在 SUBACK 前先发 PUBLISH（保留消息）或 PINGRESP；
        // 不能把“下一个报文”直接当成 SUBACK，否则会误报“未收到订阅确认”。
        val deadline = System.currentTimeMillis() + timeoutMs
        var suback: ByteArray? = null
        while (true) {
            val remaining = deadline - System.currentTimeMillis()
            if (remaining <= 0) break
            val packet = try {
                readPacketWithTimeout(remaining.toInt().coerceAtLeast(1))
            } catch (e: SocketTimeoutException) {
                break
            }
            when ((packet[0].toInt() and 0xFF) ushr 4) {
                9 -> {
                    suback = packet
                    break
                }
                14 -> throw IOException("MQTT broker 已断开连接")
                else -> {
                    // 忽略 PUBLISH/PINGRESP 等非订阅确认报文，继续等待。
                }
            }
        }
        // [固定头][packetId 2 字节][每个主题 1 字节 returnCode]
        val ack = suback
        if (ack == null || ack.size < 3 + topics.size) {
            throw IOException("MQTT SUBACK 失败（未在 ${timeoutMs}ms 内收到订阅确认）")
        }
        val returnedId = ((ack[1].toInt() and 0xFF) shl 8) or (ack[2].toInt() and 0xFF)
        if (returnedId != id) {
            throw IOException("MQTT SUBACK packetId 不匹配（$returnedId != $id）")
        }
        for (i in topics.indices) {
            val returnCode = ack[3 + i].toInt() and 0xFF
            if (returnCode >= 0x80) {
                throw IOException(
                    "MQTT SUBACK 拒绝：broker 不允许订阅该主题（code=$returnCode）"
                )
            }
        }
    }

    override fun publish(topic: String, payload: ByteArray) {
        val body = ByteArrayOutputStream()
        DataOutputStream(body).use { data ->
            writeUtf8(data, topic)
            data.write(payload)
        }
        send(buildPacket(0x30, body.toByteArray()))
    }

    fun startReadLoop(onPublish: (String, ByteArray) -> Unit) {
        if (readThread != null) return
        // 读线程需要长阻塞；交给 close() 关闭 socket 唤醒。
        socket?.soTimeout = 0
        val thread = Thread({
            try {
                while (!closed) {
                    val packet = readPacket()
                    if (((packet[0].toInt() and 0xFF) ushr 4) != 3) continue
                    val qos = (packet[0].toInt() ushr 1) and 0x03
                    var offset = 1
                    if (packet.size < offset + 2) continue
                    val topicLength = ((packet[offset].toInt() and 0xFF) shl 8) or
                        (packet[offset + 1].toInt() and 0xFF)
                    offset += 2
                    if (topicLength <= 0 ||
                        packet.size < offset + topicLength + if (qos > 0) 2 else 0
                    ) {
                        continue
                    }
                    val topic = String(packet, offset, topicLength, Charsets.UTF_8)
                    offset += topicLength
                    if (qos > 0) offset += 2
                    val payload = packet.copyOfRange(offset, packet.size)
                    try {
                        onPublish(topic, payload)
                    } catch (e: Exception) {
                        // 单条信令失败不影响连接。
                    }
                }
            } catch (e: Exception) {
                // 连接断开：上层打洞超时后回退 TCP/中继。
            } finally {
                if (!closed) close()
            }
        }, "LumaCraft-MQTT")
        thread.isDaemon = true
        readThread = thread
        thread.start()
    }

    private fun send(packet: ByteArray) {
        val stream = output ?: throw IOException("MQTT 未连接")
        synchronized(sendLock) {
            stream.write(packet)
            stream.flush()
        }
    }

    private fun readPacketWithTimeout(timeoutMs: Int): ByteArray {
        socket?.soTimeout = timeoutMs
        return readPacket()
    }

    private fun readPacket(): ByteArray {
        val stream = input ?: throw IOException("MQTT 未连接")
        val first = stream.read()
        if (first < 0) throw EOFException("MQTT 连接已关闭")
        var remaining = 0
        var multiplier = 1
        var bytes = 0
        while (true) {
            val value = stream.read()
            if (value < 0) throw EOFException("MQTT 剩余长度不完整")
            remaining += (value and 0x7F) * multiplier
            multiplier *= 128
            if (++bytes > 4) throw IOException("MQTT 剩余长度非法")
            if ((value and 0x80) == 0) break
        }
        val packet = ByteArray(1 + remaining)
        packet[0] = first.toByte()
        var read = 0
        while (read < remaining) {
            val count = stream.read(packet, 1 + read, remaining - read)
            if (count <= 0) throw EOFException("MQTT 报文提前结束")
            read += count
        }
        return packet
    }

    private fun buildConnect(clientId: String): ByteArray {
        val body = ByteArrayOutputStream()
        DataOutputStream(body).use { data ->
            writeUtf8(data, "MQTT")
            data.writeByte(4)
            data.writeByte(0x02)
            data.writeShort(60)
            writeUtf8(data, clientId)
        }
        return buildPacket(0x10, body.toByteArray())
    }

    private fun buildPacket(first: Int, body: ByteArray): ByteArray {
        val output = ByteArrayOutputStream()
        output.write(first)
        var remaining = body.size
        do {
            var digit = remaining % 128
            remaining /= 128
            if (remaining > 0) digit = digit or 0x80
            output.write(digit)
        } while (remaining > 0)
        output.write(body)
        return output.toByteArray()
    }

    private fun writeUtf8(target: DataOutputStream, value: String) {
        val bytes = value.toByteArray(Charsets.UTF_8)
        target.writeShort(bytes.size)
        target.write(bytes)
    }

    override fun close() {
        closed = true
        val ping = keepAliveThread
        keepAliveThread = null
        ping?.interrupt()
        try {
            socket?.close()
        } catch (e: Exception) {
            // 忽略。
        }
        socket = null
        input = null
        output = null
        val thread = readThread
        readThread = null
        if (thread != null && thread !== Thread.currentThread()) {
            try {
                thread.join(300)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
            }
        }
    }
}
