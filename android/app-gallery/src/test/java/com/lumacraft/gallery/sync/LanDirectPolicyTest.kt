package com.lumacraft.gallery.sync

import java.net.Inet4Address
import java.net.InetAddress
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LanDirectPolicyTest {

    @Test
    fun sameSubnetRequiresMatchingPrefix() {
        assertTrue(LanDirectPolicy.sameSubnet("192.168.1.10", 24, "192.168.1.99"))
        assertFalse(LanDirectPolicy.sameSubnet("192.168.1.10", 24, "192.168.2.99"))
        assertTrue(LanDirectPolicy.sameSubnet("10.0.5.10", 16, "10.0.99.20"))
        assertFalse(LanDirectPolicy.sameSubnet("10.0.5.10", 16, "10.1.99.20"))
    }

    @Test
    fun invalidOrIpv6HostIsNotLan() {
        assertFalse(LanDirectPolicy.sameSubnet("192.168.1.10", 24, "not-an-ip"))
        assertFalse(LanDirectPolicy.sameSubnet("192.168.1.10", 24, "300.1.1.1"))
        assertFalse(LanDirectPolicy.sameSubnet("192.168.1.10", 24, "fe80::1"))
    }

    @Test
    fun isSameLanMatchesLocalSubnet() {
        val subnets = listOf(
            LanDirectPolicy.LocalSubnet(
                InetAddress.getByName("192.168.1.10") as Inet4Address,
                24
            )
        )
        assertTrue(LanDirectPolicy.isSameLan("192.168.1.20", subnets))
        assertFalse(LanDirectPolicy.isSameLan("10.0.0.5", subnets))
    }
}
