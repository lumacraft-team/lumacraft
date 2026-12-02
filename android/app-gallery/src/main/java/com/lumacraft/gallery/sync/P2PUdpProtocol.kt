package com.lumacraft.gallery.sync

/**
 * LCU2：P2P v3 的可靠 UDP 包格式（与 Windows/LumaCraft.Core/PhoneSync/P2PUdp.cs 对齐）。
 *
 * 20 字节头，大端：
 * 0..3 "LCU2"；4 type；5 flags=0；6..7 connectionId；
 * 8..11 seq；12..15 ack；16..17 保留=0；18..19 payload 长度（≤1180）。
 */
object P2PUdpProtocol {

    const val HEADER_BYTES = 20
    const val MAX_PAYLOAD = 1180
    val MAGIC = byteArrayOf('L'.code.toByte(), 'C'.code.toByte(), 'U'.code.toByte(), '2'.code.toByte())

    const val TYPE_SYN = 1
    const val TYPE_SYN_ACK = 2
    const val TYPE_DATA = 3
    const val TYPE_ACK = 4
    const val TYPE_FIN = 5
    const val TYPE_RST = 6
    const val TYPE_PROBE = 7
    const val TYPE_PROBE_ACK = 8

    const val MAX_WINDOW_SEGMENTS = 128
    const val MAX_OUT_OF_ORDER_SEGMENTS = 1024

    data class Datagram(
        val type: Int,
        val connectionId: Int,
        val seq: Long,
        val ack: Long,
        val payload: ByteArray
    )

    fun encode(
        type: Int,
        connectionId: Int,
        seq: Long,
        ack: Long,
        payload: ByteArray = ByteArray(0)
    ): ByteArray {
        require(payload.size <= MAX_PAYLOAD) { "LCU2 payload 超过上限" }
        val packet = ByteArray(HEADER_BYTES + payload.size)
        MAGIC.copyInto(packet, 0)
        packet[4] = type.toByte()
        packet[5] = 0
        writeU16(packet, 6, connectionId and 0xFFFF)
        writeU32(packet, 8, seq)
        writeU32(packet, 12, ack)
        writeU16(packet, 16, 0)
        writeU16(packet, 18, payload.size)
        payload.copyInto(packet, HEADER_BYTES)
        return packet
    }

    fun parse(data: ByteArray, length: Int = data.size): Datagram? {
        if (length < HEADER_BYTES || length > data.size) return null
        if (data[0] != MAGIC[0] || data[1] != MAGIC[1] ||
            data[2] != MAGIC[2] || data[3] != MAGIC[3]
        ) {
            return null
        }
        if (data[5].toInt() != 0) return null
        val type = data[4].toInt() and 0xFF
        if (type !in TYPE_SYN..TYPE_PROBE_ACK) return null
        val payloadLength = readU16(data, 18)
        if (payloadLength != length - HEADER_BYTES || payloadLength > MAX_PAYLOAD) return null
        val payload = ByteArray(payloadLength)
        data.copyInto(payload, 0, HEADER_BYTES, HEADER_BYTES + payloadLength)
        return Datagram(
            type = type,
            connectionId = readU16(data, 6),
            seq = readU32(data, 8),
            ack = readU32(data, 12),
            payload = payload
        )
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
