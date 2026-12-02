package com.lumacraft.gallery.sync

import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.util.TreeMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * 单连接 LCU2 可靠 UDP 字节流（客户端/测试用服务端）。
 *
 * 只使用一个 DatagramSocket；调用方必须先完成 STUN/打洞，再创建本对象。
 * 读端用监视器 + 队列；写端滑动窗口 128 段，RTO 300ms 指数退避到 2s，最多 10 次。
 */
class ReliableUdpStream(
    private val socket: DatagramSocket,
    private val remote: InetSocketAddress,
    initialConnectionId: Int,
    private val isClient: Boolean
) {

    private class Segment(val data: ByteArray, var lastSentMs: Long, var retries: Int)

    private val state = Object()
    private val sendLock = Object()
    private val readQueue = ArrayDeque<ByteArray>()
    private val unacked = TreeMap<Long, Segment>()
    private val outOfOrder = TreeMap<Long, ByteArray>()
    private val synLatch = CountDownLatch(1)
    private val random = java.security.SecureRandom()

    @Volatile
    private var connectionId: Int = initialConnectionId and 0xFFFF

    @Volatile
    private var closed = false

    @Volatile
    private var established = false

    @Volatile
    var readTimeoutMs: Int = 0

    private var currentRead: ByteArray? = null
    private var currentReadOffset = 0
    private var sendNextSeq = 0L
    private var recvNext = 0L
    private var finSeq: Long? = null
    private var remoteFin = false
    private var fault: IOException? = null
    private var lastReceiveMs = System.currentTimeMillis()
    private var lastSendMs = System.currentTimeMillis()
    private val receiverThread: Thread

    val inputStream: InputStream = object : InputStream() {
        override fun read(): Int {
            val one = ByteArray(1)
            val count = read(one, 0, 1)
            return if (count <= 0) -1 else one[0].toInt() and 0xFF
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            return this@ReliableUdpStream.read(b, off, len)
        }

        override fun close() {
            this@ReliableUdpStream.close()
        }
    }

    val outputStream: OutputStream = object : OutputStream() {
        override fun write(b: Int) {
            write(byteArrayOf(b.toByte()), 0, 1)
        }

        override fun write(b: ByteArray, off: Int, len: Int) {
            this@ReliableUdpStream.write(b, off, len)
        }

        override fun flush() {
            // LCU2 每次 write 立即发送。
        }

        override fun close() {
            this@ReliableUdpStream.close()
        }
    }

    init {
        receiverThread = Thread({ receiveLoop() }, "LumaCraft-UDP-${remote.port}")
        receiverThread.isDaemon = true
        receiverThread.start()
    }

    fun isOpen(): Boolean = !closed

    /** 客户端：发送 SYN 直到收到 SYNACK 或超时。 */
    fun connect(timeoutMs: Int = 5000) {
        val deadline = System.currentTimeMillis() + timeoutMs.coerceAtLeast(500)
        while (!established && System.currentTimeMillis() < deadline) {
            synchronized(state) { fault?.let { throw it } }
            try {
                sendPacket(P2PUdpProtocol.encode(P2PUdpProtocol.TYPE_SYN, connectionId, 0, 0))
                if (synLatch.await(300, TimeUnit.MILLISECONDS)) return
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
                throw IOException("UDP 连接被中断")
            }
        }
        if (!established) {
            throw IOException("syn_timeout：打洞后连接电脑超时")
        }
    }

    /** 测试/服务端：等待 SYN 并回 SYNACK。 */
    fun awaitSyn(timeoutMs: Int): Boolean {
        return try {
            synLatch.await(timeoutMs.toLong().coerceAtLeast(100), TimeUnit.MILLISECONDS)
        } catch (e: InterruptedException) {
            Thread.currentThread().interrupt()
            false
        }
    }

    private fun receiveLoop() {
        try {
            socket.soTimeout = 50
        } catch (e: Exception) {
            // 用户已设置其他超时：忽略。
        }
        val buffer = ByteArray(65535)
        while (!closed) {
            val datagram = try {
                val packet = DatagramPacket(buffer, buffer.size)
                socket.receive(packet)
                val from = packet.socketAddress as? InetSocketAddress
                if (from == null || from.port != remote.port ||
                    from.address != remote.address
                ) {
                    // 只接受已打洞的对端地址，丢弃第三方注入的 DATA/RST。
                    null
                } else {
                    P2PUdpProtocol.parse(packet.data, packet.length)
                }
            } catch (timeout: SocketTimeoutException) {
                null
            } catch (e: Exception) {
                if (!closed) {
                    fault(IOException("UDP 接收失败：${e.message ?: "网络错误"}", e))
                }
                break
            }
            if (datagram != null) {
                handleDatagram(datagram)
            }
            tick()
        }
    }

    private fun handleDatagram(datagram: P2PUdpProtocol.Datagram) {
        if (datagram.type != P2PUdpProtocol.TYPE_SYN &&
            datagram.connectionId != connectionId
        ) {
            return
        }
        lastReceiveMs = System.currentTimeMillis()
        when (datagram.type) {
            P2PUdpProtocol.TYPE_SYN -> {
                if (!isClient) {
                    synchronized(state) {
                        connectionId = datagram.connectionId
                        established = true
                        state.notifyAll()
                    }
                    sendPacket(P2PUdpProtocol.encode(
                        P2PUdpProtocol.TYPE_SYN_ACK, connectionId, 0, recvNext
                    ))
                    synLatch.countDown()
                }
            }
            P2PUdpProtocol.TYPE_SYN_ACK -> {
                if (isClient && datagram.connectionId == connectionId) {
                    synchronized(state) {
                        established = true
                        state.notifyAll()
                    }
                    synLatch.countDown()
                }
            }
            P2PUdpProtocol.TYPE_DATA -> handleData(datagram)
            P2PUdpProtocol.TYPE_ACK -> handleAck(datagram.ack)
            P2PUdpProtocol.TYPE_FIN -> handleFin(datagram.seq)
            P2PUdpProtocol.TYPE_RST -> fault(IOException("对方已重置 UDP 连接"))
        }
    }

    private fun handleData(datagram: P2PUdpProtocol.Datagram) {
        if (datagram.connectionId != connectionId) return
        synchronized(state) {
            if (fault != null) return
            if (datagram.seq == recvNext) {
                deliver(datagram.payload)
                recvNext += datagram.payload.size
                while (true) {
                    val next = outOfOrder.remove(recvNext) ?: break
                    deliver(next)
                    recvNext += next.size
                }
            } else if (datagram.seq > recvNext) {
                if (outOfOrder.size < P2PUdpProtocol.MAX_OUT_OF_ORDER_SEGMENTS &&
                    !outOfOrder.containsKey(datagram.seq)
                ) {
                    outOfOrder[datagram.seq] = datagram.payload
                }
            }
            val finished = finSeq?.let { recvNext >= it && outOfOrder.isEmpty() } == true
            if (finished) {
                remoteFin = true
                state.notifyAll()
            }
        }
        sendAck()
    }

    private fun deliver(payload: ByteArray) {
        if (payload.isEmpty()) return
        if (readQueue.size >= P2PUdpProtocol.MAX_OUT_OF_ORDER_SEGMENTS) {
            // 读端长期不消费：丢弃并终止，避免内存无限增长。
            fault(IOException("UDP 接收缓冲溢出"))
            return
        }
        readQueue.addLast(payload)
        state.notifyAll()
    }

    private fun handleAck(ack: Long) {
        synchronized(state) {
            val iterator = unacked.entries.iterator()
            var removed = false
            while (iterator.hasNext()) {
                val entry = iterator.next()
                if (entry.key + entry.value.data.size <= ack) {
                    iterator.remove()
                    removed = true
                } else {
                    break
                }
            }
            if (removed) state.notifyAll()
        }
    }

    private fun handleFin(seq: Long) {
        synchronized(state) {
            finSeq = seq
            if (recvNext >= seq && outOfOrder.isEmpty()) {
                remoteFin = true
            }
            state.notifyAll()
        }
        sendAck()
    }

    private fun tick() {
        val now = System.currentTimeMillis()
        val resend = ArrayList<Pair<Long, Segment>>()
        synchronized(state) {
            if (fault != null || closed) return
            val iterator = unacked.entries.iterator()
            while (iterator.hasNext()) {
                val entry = iterator.next()
                val segment = entry.value
                val rto = minOf(2000L, 300L shl minOf(segment.retries, 3))
                if (now - segment.lastSentMs >= rto) {
                    if (segment.retries >= 10) {
                        fault(IOException("UDP 重传超过上限"))
                        return
                    }
                    segment.retries++
                    segment.lastSentMs = now
                    resend.add(entry.key to segment)
                }
            }
            if (unacked.isEmpty() && now - lastSendMs >= 10_000) {
                sendPacket(P2PUdpProtocol.encode(
                    P2PUdpProtocol.TYPE_ACK, connectionId, 0, recvNext
                ))
            }
            if (now - lastReceiveMs >= 60_000) {
                fault(IOException("UDP 连接空闲超时"))
            }
        }
        for ((seq, segment) in resend) {
            sendPacket(P2PUdpProtocol.encode(
                P2PUdpProtocol.TYPE_DATA, connectionId, seq, recvNext, segment.data
            ))
        }
    }

    private fun sendAck() {
        sendPacket(P2PUdpProtocol.encode(
            P2PUdpProtocol.TYPE_ACK, connectionId, 0, recvNext
        ))
    }

    private fun sendPacket(packet: ByteArray) {
        if (closed) return
        synchronized(sendLock) {
            try {
                socket.send(DatagramPacket(packet, packet.size, remote))
                lastSendMs = System.currentTimeMillis()
            } catch (e: Exception) {
                // UDP 发送失败通常是瞬时 ICMP；不在这里抢状态锁（避免与 tick 死锁），
                // 由重传/空闲超时统一判定连接失败。
            }
        }
    }

    private fun fault(error: IOException) {
        synchronized(state) {
            if (fault != null) return
            fault = error
            state.notifyAll()
        }
        synLatch.countDown()
    }

    fun read(b: ByteArray, off: Int, len: Int): Int {
        synchronized(state) {
            val timeout = readTimeoutMs
            val deadline = if (timeout > 0) System.currentTimeMillis() + timeout else Long.MAX_VALUE
            while (true) {
                val data = currentRead
                if (data != null && currentReadOffset < data.size) {
                    val count = minOf(len, data.size - currentReadOffset)
                    data.copyInto(b, off, currentReadOffset, currentReadOffset + count)
                    currentReadOffset += count
                    if (currentReadOffset >= data.size) {
                        currentRead = null
                        currentReadOffset = 0
                    }
                    return count
                }
                fault?.let { throw it }

                // 先交付已排队数据，再判断 FIN；否则 FIN 早到会丢掉末尾数据。
                val queued = readQueue.removeFirstOrNull()
                if (queued != null) {
                    currentRead = queued
                    currentReadOffset = 0
                    continue
                }
                if (remoteFin) return -1

                val waitMs = if (timeout > 0) {
                    val remaining = deadline - System.currentTimeMillis()
                    if (remaining <= 0) throw SocketTimeoutException("P2P UDP 读取超时")
                    remaining
                } else {
                    0L
                }
                try {
                    if (waitMs == 0L) state.wait() else state.wait(waitMs)
                } catch (e: InterruptedException) {
                    Thread.currentThread().interrupt()
                    throw IOException("UDP 读取被中断")
                }
            }
        }
    }

    fun write(b: ByteArray, off: Int, len: Int) {
        var offset = off
        val end = off + len
        while (offset < end) {
            while (true) {
                val full = synchronized(state) {
                    fault?.let { throw it }
                    unacked.size >= P2PUdpProtocol.MAX_WINDOW_SEGMENTS
                }
                if (!full) break
                try {
                    synchronized(state) {
                        fault?.let { throw it }
                        if (unacked.size >= P2PUdpProtocol.MAX_WINDOW_SEGMENTS) {
                            state.wait(200)
                        }
                    }
                } catch (e: InterruptedException) {
                    Thread.currentThread().interrupt()
                    throw IOException("UDP 写入被中断")
                }
            }
            val count = minOf(P2PUdpProtocol.MAX_PAYLOAD, end - offset)
            val segment = b.copyOfRange(offset, offset + count)
            val seq = synchronized(state) {
                fault?.let { throw it }
                val value = sendNextSeq
                sendNextSeq += count
                unacked[value] = Segment(segment, System.currentTimeMillis(), 0)
                value
            }
            sendPacket(P2PUdpProtocol.encode(
                P2PUdpProtocol.TYPE_DATA, connectionId, seq, recvNext, segment
            ))
            offset += count
        }
    }

    fun close() {
        if (closed) return
        // 先等未确认数据排空（最多 2 秒），避免最后几帧丢失。
        val deadline = System.currentTimeMillis() + 2000
        while (System.currentTimeMillis() < deadline) {
            val empty = synchronized(state) { unacked.isEmpty() || fault != null }
            if (empty) break
            try {
                Thread.sleep(20)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
                break
            }
        }
        try {
            sendPacket(P2PUdpProtocol.encode(
                P2PUdpProtocol.TYPE_FIN, connectionId, sendNextSeq, recvNext
            ))
            Thread.sleep(80)
        } catch (e: Exception) {
            // 尽力而为。
        }
        closed = true
        synchronized(state) {
            state.notifyAll()
        }
        try {
            socket.close()
        } catch (e: Exception) {
            // 忽略。
        }
        if (Thread.currentThread() !== receiverThread) {
            try {
                receiverThread.join(300)
            } catch (e: InterruptedException) {
                Thread.currentThread().interrupt()
            }
        }
    }
}
