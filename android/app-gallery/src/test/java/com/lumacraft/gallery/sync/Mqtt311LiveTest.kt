package com.lumacraft.gallery.sync

import org.junit.Ignore
import org.junit.Test

/**
 * 临时联网诊断：在 PC 的 JVM 上运行 Android 端 MQTT 客户端代码，
 * 用于区分“代码包格式错误”与“手机网络/代理限制”。
 */
class Mqtt311LiveTest {
    @Ignore("需要联网访问公共 broker；仅作手动诊断")
    @Test(timeout = 40_000)
    fun subscribeBrokerCnPlain() {
        val client = Mqtt311Client()
        client.connect(
            "broker-cn.emqx.io",
            1883,
            "lumacraft-live-${System.nanoTime()}",
            8000
        )
        client.subscribe(listOf("lumacraft/test/${System.nanoTime()}"), 8000)
        client.close()
    }
}
