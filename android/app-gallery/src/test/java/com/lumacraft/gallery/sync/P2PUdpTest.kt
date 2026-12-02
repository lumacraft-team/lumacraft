package com.lumacraft.gallery.sync

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * P2P v3 纯 JVM 测试：LCU2 编解码、STUN 地址解析、信令加密、可靠 UDP 回环传输。
 */
class P2PUdpTest {

    @Test
    fun lcu2PacketRoundTripsAndRejectsBadMagic() {
        val payload = "hello lcu2".toByteArray()
        val packet = P2PUdpProtocol.encode(
            P2PUdpProtocol.TYPE_DATA, 0x1234, 42L, 7L, payload
        )
        val parsed = P2PUdpProtocol.parse(packet)
        assertNotNull(parsed)
        assertEquals(P2PUdpProtocol.TYPE_DATA, parsed!!.type)
        assertEquals(0x1234, parsed.connectionId)
        assertEquals(42L, parsed.seq)
        assertEquals(7L, parsed.ack)
        assertEquals(payload.toList(), parsed.payload.toList())

        packet[0] = 0
        assertTrue(P2PUdpProtocol.parse(packet) == null)
    }

    @Test
    fun stunXorMappedAddressIsParsed() {
        val txid = ByteArray(12) { it.toByte() }
        val ip = byteArrayOf(203.toByte(), 0x00.toByte(), 113.toByte(), 7.toByte())
        val port = 54321
        val xorPort = port xor 0x2112
        val value = byteArrayOf(
            0, 0x01,
            ((xorPort ushr 8) and 0xFF).toByte(),
            (xorPort and 0xFF).toByte(),
            (ip[0].toInt() xor 0x21).toByte(),
            (ip[1].toInt() xor 0x12).toByte(),
            (ip[2].toInt() xor 0xA4).toByte(),
            (ip[3].toInt() xor 0x42).toByte()
        )
        val message = ByteArray(20 + 4 + value.size)
        message[0] = 0x01
        message[1] = 0x01
        message[3] = (4 + value.size).toByte()
        writeU32(message, 4, 0x2112A442L)
        txid.copyInto(message, 8)
        message[20] = 0x00
        message[21] = 0x20
        message[22] = 0
        message[23] = value.size.toByte()
        value.copyInto(message, 24)

        val mapped = StunClient.parseBindingResponse(message, message.size, txid)
        assertNotNull(mapped)
        assertEquals(port, mapped!!.port)
        assertEquals("203.0.113.7", mapped.address.hostAddress)
    }

    @Test
    fun signalCryptoBindsTopicAndRejectsTamper() {
        val key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        val topic = "lumacraft/p2p/v3/0123456789abcdef0123456789abcdef"
        val json = "{\"v\":3,\"role\":\"phone\",\"candidates\":[]}"
        val signalKey = P2PSignalCrypto.deriveSignalKey(key)
        val cipher = P2PSignalCrypto.encrypt(signalKey, topic, json)
        assertEquals(json, P2PSignalCrypto.decrypt(signalKey, topic, cipher))

        assertTrue(
            P2PSignalCrypto.decrypt(
                signalKey,
                "lumacraft/p2p/v3/ffffffffffffffffffffffffffffffff",
                cipher
            ) == null
        )
        val raw = java.util.Base64.getDecoder().decode(cipher)
        raw[raw.size - 1] = (raw[raw.size - 1].toInt() xor 0xFF).toByte()
        assertTrue(
            P2PSignalCrypto.decrypt(
                signalKey, topic, java.util.Base64.getEncoder().encodeToString(raw)
            ) == null
        )
    }

    @Test
    fun reliableUdpStreamTransfers256KibOverLoopback() {
        val serverSocket = DatagramSocket(0, InetAddress.getByName("127.0.0.1"))
        val clientSocket = DatagramSocket(0, InetAddress.getByName("127.0.0.1"))
        serverSocket.soTimeout = 50
        clientSocket.soTimeout = 50
        val clientEndpoint = clientSocket.localSocketAddress as InetSocketAddress
        val serverEndpoint = serverSocket.localSocketAddress as InetSocketAddress
        val random = SecureRandom()
        val payload = ByteArray(256 * 1024).also { random.nextBytes(it) }
        val expected = MessageDigest.getInstance("SHA-256").digest(payload)
        val done = CountDownLatch(1)
        var actual: ByteArray? = null
        var serverStream: ReliableUdpStream? = null

        val serverThread = Thread {
            try {
                val stream = ReliableUdpStream(
                    serverSocket, clientEndpoint, 0, isClient = false
                )
                serverStream = stream
                stream.readTimeoutMs = 10_000
                if (!stream.awaitSyn(5_000)) return@Thread
                val output = ByteArrayOutputStream()
                val buffer = ByteArray(8192)
                while (true) {
                    val count = stream.read(buffer, 0, buffer.size)
                    if (count < 0) break
                    output.write(buffer, 0, count)
                }
                actual = MessageDigest.getInstance("SHA-256").digest(output.toByteArray())
            } catch (e: Exception) {
                // 由断言/超时暴露。
            } finally {
                done.countDown()
            }
        }
        serverThread.isDaemon = true
        serverThread.start()

        val client = ReliableUdpStream(
            clientSocket, serverEndpoint, random.nextInt(0xFFFF) + 1, isClient = true
        )
        client.readTimeoutMs = 10_000
        client.connect(5_000)
        client.write(payload, 0, payload.size)
        client.close()

        assertTrue("UDP 回环传输超时", done.await(15, TimeUnit.SECONDS))
        serverStream?.close()
        assertNotNull(actual)
        assertEquals(expected.toList(), actual!!.toList())
    }

    private fun writeU32(data: ByteArray, offset: Int, value: Long) {
        for (index in 0 until 4) {
            data[offset + index] = ((value ushr ((3 - index) * 8)) and 0xFF).toByte()
        }
    }
}
