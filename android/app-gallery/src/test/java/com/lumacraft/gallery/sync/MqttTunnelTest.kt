package com.lumacraft.gallery.sync

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.security.SecureRandom

/**
 * LCT1 公共 MQTT 小文件中继：帧编解码、篡改拒绝、双向可靠流与丢包重传。
 * 不依赖 Android 环境或真实 broker。
 */
class MqttTunnelTest {

    private val keyHex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"
    private val deviceId = "00112233445566778899aabbccddeeff"

    @Test
    fun frameRoundTripsAndRejectsTampering() {
        val key = MqttTunnelProtocol.deriveKey(keyHex)
        val topic = MqttTunnelProtocol.upTopic(deviceId)
        val payload = ByteArray(1024).also { SecureRandom().nextBytes(it) }

        val frame = MqttTunnelProtocol.encodeFrame(
            key, topic, MqttTunnelProtocol.TYPE_DATA, 7, 42, 99, payload
        )
        val decoded = MqttTunnelProtocol.decodeFrame(key, topic, frame)
        assertEquals(MqttTunnelProtocol.TYPE_DATA, decoded?.type)
        assertEquals(7, decoded?.session)
        assertEquals(42, decoded?.seq)
        assertEquals(99, decoded?.ack)
        assertArrayEquals(payload, decoded?.payload)

        val otherKey = MqttTunnelProtocol.deriveKey("ff".repeat(32))
        assertNull(MqttTunnelProtocol.decodeFrame(otherKey, topic, frame))

        frame[20] = (frame[20].toInt() xor 0x5A).toByte()
        assertNull(MqttTunnelProtocol.decodeFrame(key, topic, frame))
    }

    @Test
    fun topicsAreDirectionalAndLowercase() {
        assertEquals(
            "lumacraft/p2p/v3/00112233445566778899aabbccddeeff/lct1/up",
            MqttTunnelProtocol.upTopic(deviceId.uppercase())
        )
        assertEquals(
            "lumacraft/p2p/v3/00112233445566778899aabbccddeeff/lct1/down",
            MqttTunnelProtocol.downTopic(deviceId)
        )
    }

    @Test(timeout = 15_000)
    fun streamTransfersBothDirections() {
        val key = MqttTunnelProtocol.deriveKey(keyHex)
        val session = 0x12345678
        val phoneLink = MemoryPublisher(key)
        val pcLink = MemoryPublisher(key)
        val phone = MqttTunnelStream(
            phoneLink,
            MqttTunnelProtocol.upTopic(deviceId),
            MqttTunnelProtocol.downTopic(deviceId),
            key,
            session
        )
        val pc = MqttTunnelStream(
            pcLink,
            MqttTunnelProtocol.downTopic(deviceId),
            MqttTunnelProtocol.upTopic(deviceId),
            key,
            session
        )
        phoneLink.peer = pc
        pcLink.peer = phone
        try {
            val upload = ByteArray(24 * 1024).also { SecureRandom().nextBytes(it) }
            phone.outputStream().use { output ->
                output.write(upload)
                val received = readExactly(pc.inputStream(), upload.size)
                assertArrayEquals(upload, received)
            }

            val download = ByteArray(8 * 1024).also { SecureRandom().nextBytes(it) }
            pc.outputStream().write(download)
            assertArrayEquals(download, readExactly(phone.inputStream(), download.size))
        } finally {
            phone.close()
            pc.close()
        }
    }

    @Test(timeout = 25_000)
    fun streamRetransmitsDroppedDataFrames() {
        val key = MqttTunnelProtocol.deriveKey(keyHex)
        val session = 0x0BADF00D
        val phoneLink = MemoryPublisher(key).apply { dropDataFrames = 2 }
        val pcLink = MemoryPublisher(key)
        val phone = MqttTunnelStream(
            phoneLink,
            MqttTunnelProtocol.upTopic(deviceId),
            MqttTunnelProtocol.downTopic(deviceId),
            key,
            session
        )
        val pc = MqttTunnelStream(
            pcLink,
            MqttTunnelProtocol.downTopic(deviceId),
            MqttTunnelProtocol.upTopic(deviceId),
            key,
            session
        )
        phoneLink.peer = pc
        pcLink.peer = phone
        try {
            val payload = ByteArray(9 * 1024).also { SecureRandom().nextBytes(it) }
            phone.outputStream().write(payload)
            assertArrayEquals(payload, readExactly(pc.inputStream(), payload.size))
            assertTrue(phoneLink.droppedData >= 2)
        } finally {
            phone.close()
            pc.close()
        }
    }

    private fun readExactly(input: java.io.InputStream, size: Int): ByteArray {
        val result = ByteArray(size)
        var offset = 0
        while (offset < size) {
            val count = input.read(result, offset, size - offset)
            if (count < 0) break
            offset += count
        }
        assertEquals(size, offset)
        return result
    }

    @Test
    fun `单条 broker 掉线后数据自动改走健康连接`() {
        var aliveSent = 0
        var deadClosed = false
        val dead = object : MqttPublisher {
            override val isHealthy: Boolean get() = true
            override fun publish(topic: String, payload: ByteArray) {
                throw IOException("模拟 broker 掉线")
            }
            override fun close() {
                deadClosed = true
            }
        }
        val alive = object : MqttPublisher {
            override val isHealthy: Boolean get() = true
            override fun publish(topic: String, payload: ByteArray) {
                aliveSent++
            }
            override fun close() = Unit
        }
        val multi = MultiMqttPublisher(listOf(dead, alive))
        repeat(6) { multi.publish("t", byteArrayOf(1)) }
        // 死连接每次命中都会被剔除并立即改走下一条，6 帧全部应送达。
        assertEquals(6, aliveSent)
        assertTrue(deadClosed)
        assertTrue(multi.isHealthy)
    }

    @Test
    fun `所有连接均不可用时才抛出故障`() {
        val dead = object : MqttPublisher {
            override val isHealthy: Boolean get() = false
            override fun publish(topic: String, payload: ByteArray) {
                throw IOException("不应被调用")
            }
            override fun close() = Unit
        }
        val multi = MultiMqttPublisher(listOf(dead))
        var threw = false
        try {
            multi.publish("t", byteArrayOf(1))
        } catch (e: IOException) {
            threw = true
        }
        assertTrue(threw)
        assertTrue(!multi.isHealthy)
    }

    /** 内存 PUBLISH 链路：解码后直接投递给对端。 */
    private class MemoryPublisher(private val key: ByteArray) : MqttPublisher {
        var peer: MqttTunnelStream? = null
        var dropDataFrames = 0
        var droppedData = 0
        var healthy = true

        override val isHealthy: Boolean
            get() = healthy

        override fun publish(topic: String, payload: ByteArray) {
            val frame = MqttTunnelProtocol.decodeFrame(key, topic, payload) ?: return
            if (frame.type == MqttTunnelProtocol.TYPE_DATA && dropDataFrames > 0) {
                dropDataFrames--
                droppedData++
                return
            }
            peer?.handleFrame(frame)
        }

        override fun close() {
            // 内存链路无需关闭。
        }
    }
}
