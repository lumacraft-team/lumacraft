package com.lumacraft.gallery.sync

import java.net.Inet4Address
import java.net.NetworkInterface

/**
 * 局域网优先判定。
 *
 * 只有当电脑候选地址与手机当前某个 IPv4 接口处于同一子网时，才认为
 * “手机和电脑在同一个局域网”，调用方应直接走局域网 TCP，不启动
 * MQTT 隧道 / UDP 打洞 / 自建中继。
 *
 * 不能只看私有地址段：手机和电脑可能分别在 192.168.1.0/24 与
 * 192.168.2.0/24 两个网络里，私网地址并不保证互通。
 */
object LanDirectPolicy {

    data class LocalSubnet(val address: Inet4Address, val prefixLength: Int)

    /** 当前手机所有可用的 IPv4 子网（排除回环/链路本地）。 */
    fun localSubnets(): List<LocalSubnet> {
        val result = ArrayList<LocalSubnet>()
        try {
            for (network in NetworkInterface.getNetworkInterfaces()) {
                if (!network.isUp || network.isLoopback) continue
                for (info in network.interfaceAddresses) {
                    val address = info.address
                    if (address is Inet4Address &&
                        !address.isLoopbackAddress &&
                        !address.isLinkLocalAddress
                    ) {
                        result.add(LocalSubnet(address, info.networkPrefixLength.toInt()))
                    }
                }
            }
        } catch (e: Exception) {
            // 枚举失败时返回空：调用方按非局域网处理，保留原有远程路径。
        }
        return result
    }

    /** [host] 是否与手机任一 IPv4 接口在同一子网。 */
    fun isSameLan(host: String, subnets: List<LocalSubnet> = localSubnets()): Boolean {
        val remote = parseIpv4(host) ?: return false
        return subnets.any { subnet ->
            sameSubnet(ipv4ToLong(subnet.address), subnet.prefixLength, remote)
        }
    }

    /** 从候选地址中挑出与手机同子网的地址，保持原顺序。 */
    fun sameLanHosts(hosts: List<String>): List<String> {
        val subnets = localSubnets()
        if (subnets.isEmpty()) return emptyList()
        val result = LinkedHashSet<String>()
        for (raw in hosts) {
            val host = raw.trim().removePrefix("[").removeSuffix("]")
            if (isSameLan(host, subnets)) {
                result.add(host)
            }
        }
        return result.toList()
    }

    /** 纯计算：local/remote 的 IPv4 是否在同一前缀内。 */
    fun sameSubnet(localIp: String, prefixLength: Int, remoteIp: String): Boolean {
        val local = parseIpv4(localIp) ?: return false
        val remote = parseIpv4(remoteIp) ?: return false
        return sameSubnet(local, prefixLength, remote)
    }

    private fun sameSubnet(local: Long, prefixLength: Int, remote: Long): Boolean {
        val prefix = prefixLength.coerceIn(0, 32)
        if (prefix == 0) return true
        val mask = (0xFFFFFFFFL shl (32 - prefix)) and 0xFFFFFFFFL
        return (local and mask) == (remote and mask)
    }

    private fun ipv4ToLong(address: Inet4Address): Long {
        var value = 0L
        for (byte in address.address) {
            value = (value shl 8) or (byte.toLong() and 0xFF)
        }
        return value
    }

    private fun parseIpv4(host: String): Long? {
        val parts = host.split('.')
        if (parts.size != 4) return null
        var value = 0L
        for (part in parts) {
            val number = part.toIntOrNull() ?: return null
            if (number !in 0..255) return null
            value = (value shl 8) or number.toLong()
        }
        return value
    }
}
