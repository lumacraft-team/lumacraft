package com.lumacraft.gallery.sync

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.security.SecureRandom

/**
 * 极简 STUN（RFC 5389）绑定客户端，使用调用方已绑定的 DatagramSocket，
 * 保证 STUN 映射端口与实际打洞端口一致。
 *
 * 国内可用的公共服务器依次尝试；全部失败返回 null，由调用方只用 LAN 候选。
 */
object StunClient {

    val DEFAULT_SERVERS: List<Pair<String, Int>> = listOf(
        "stun.miwifi.com" to 3478,
        "stun.qq.com" to 3478,
        "stun.chat.bilibili.com" to 3478,
        "stun.l.google.com" to 19302,
        "stun.cloudflare.com" to 3478,
        "stun.nextcloud.com" to 443
    )

    private const val MAGIC_COOKIE = 0x2112A442L

    fun discover(
        socket: DatagramSocket,
        servers: List<Pair<String, Int>> = DEFAULT_SERVERS,
        totalTimeoutMs: Int = 2500
    ): InetSocketAddress? {
        val deadline = System.currentTimeMillis() + totalTimeoutMs.coerceAtLeast(200)
        val random = SecureRandom()
        for ((host, port) in servers) {
            if (System.currentTimeMillis() >= deadline) break
            val address = try {
                InetAddress.getAllByName(host).firstOrNull { it is Inet4Address }
            } catch (e: Exception) {
                null
            } ?: continue

            val transactionId = ByteArray(12).also { random.nextBytes(it) }
            val request = buildBindingRequest(transactionId)
            try {
                socket.send(DatagramPacket(request, request.size, address, port))
            } catch (e: Exception) {
                continue
            }

            val serverDeadline = minOf(deadline, System.currentTimeMillis() + 800)
            val buffer = ByteArray(2048)
            while (System.currentTimeMillis() < serverDeadline) {
                val remaining = (serverDeadline - System.currentTimeMillis())
                    .coerceAtLeast(50L).toInt()
                try {
                    socket.soTimeout = remaining
                    val packet = DatagramPacket(buffer, buffer.size)
                    socket.receive(packet)
                    val mapped = parseBindingResponse(
                        packet.data,
                        packet.length,
                        transactionId
                    )
                    if (mapped != null) return mapped
                } catch (timeout: SocketTimeoutException) {
                    break
                } catch (e: Exception) {
                    break
                }
            }
        }
        return null
    }

    private fun buildBindingRequest(transactionId: ByteArray): ByteArray {
        val packet = ByteArray(20)
        writeU16(packet, 0, 0x0001)
        writeU16(packet, 2, 0)
        writeU32(packet, 4, MAGIC_COOKIE)
        transactionId.copyInto(packet, 8)
        return packet
    }

    /**
     * 解析绑定响应。内部可见以便 JVM 单测伪造 STUN 响应。
     */
    internal fun parseBindingResponse(
        data: ByteArray,
        length: Int,
        transactionId: ByteArray
    ): InetSocketAddress? {
        if (length < 20 || readU16(data, 0) != 0x0101) return null
        if (readU32(data, 4) != MAGIC_COOKIE) return null
        for (index in 0 until 12) {
            if (data[8 + index] != transactionId[index]) return null
        }
        val messageLength = readU16(data, 2)
        val end = minOf(length, 20 + messageLength)
        var offset = 20
        while (offset + 4 <= end) {
            val type = readU16(data, offset)
            val attributeLength = readU16(data, offset + 2)
            val valueOffset = offset + 4
            if (valueOffset + attributeLength > end) break
            if (type == 0x0020 || type == 0x0001) {
                val mapped = parseMappedAddress(
                    data,
                    valueOffset,
                    attributeLength,
                    type == 0x0020,
                    transactionId
                )
                if (mapped != null) return mapped
            }
            offset = valueOffset + ((attributeLength + 3) and -4)
        }
        return null
    }

    private fun parseMappedAddress(
        data: ByteArray,
        offset: Int,
        length: Int,
        xor: Boolean,
        transactionId: ByteArray
    ): InetSocketAddress? {
        if (length < 8) return null
        val family = data[offset + 1].toInt() and 0xFF
        var port = readU16(data, offset + 2)
        if (xor) port = port xor 0x2112

        if (family == 0x01 && length >= 8) {
            val bytes = ByteArray(4) { index -> data[offset + 4 + index] }
            if (xor) {
                bytes[0] = (bytes[0].toInt() xor 0x21).toByte()
                bytes[1] = (bytes[1].toInt() xor 0x12).toByte()
                bytes[2] = (bytes[2].toInt() xor 0xA4).toByte()
                bytes[3] = (bytes[3].toInt() xor 0x42).toByte()
            }
            if (port !in 1..65535) return null
            return InetSocketAddress(InetAddress.getByAddress(bytes), port)
        }

        if (family == 0x02 && length >= 20) {
            val bytes = ByteArray(16) { index -> data[offset + 4 + index] }
            if (xor) {
                val mask = byteArrayOf(
                    0x21, 0x12, 0xA4.toByte(), 0x42,
                    transactionId[0], transactionId[1], transactionId[2], transactionId[3],
                    transactionId[4], transactionId[5], transactionId[6], transactionId[7],
                    transactionId[8], transactionId[9], transactionId[10], transactionId[11]
                )
                for (index in 0 until 16) {
                    bytes[index] = (bytes[index].toInt() xor mask[index].toInt()).toByte()
                }
            }
            if (port !in 1..65535) return null
            val address = InetAddress.getByAddress(bytes)
            if (address !is Inet6Address) return null
            return InetSocketAddress(address, port)
        }

        return null
    }

    private fun readU16(data: ByteArray, offset: Int): Int {
        return ((data[offset].toInt() and 0xFF) shl 8) or
            (data[offset + 1].toInt() and 0xFF)
    }

    private fun readU32(data: ByteArray, offset: Int): Long {
        var value = 0L
        for (index in 0 until 4) {
            value = (value shl 8) or (data[offset + index].toLong() and 0xFF)
        }
        return value
    }

    private fun writeU16(data: ByteArray, offset: Int, value: Int) {
        data[offset] = ((value ushr 8) and 0xFF).toByte()
        data[offset + 1] = (value and 0xFF).toByte()
    }

    private fun writeU32(data: ByteArray, offset: Int, value: Long) {
        for (index in 0 until 4) {
            data[offset + index] = ((value ushr ((3 - index) * 8)) and 0xFF).toByte()
        }
    }
}
