package com.lumacraft.shared.organize

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

class EventClustererTest {

    private val base = 1_700_000_000_000L
    private val hour = 60L * 60 * 1000

    @Test
    fun `空列表返回空结果`() {
        assertTrue(EventClusterer.cluster(emptyList()).isEmpty())
    }

    @Test
    fun `单张照片形成一个事件`() {
        val clusters = EventClusterer.cluster(listOf(item(1, base)))
        assertEquals(1, clusters.size)
        assertEquals(listOf(1L), clusters[0].mediaIds)
        assertEquals(base, clusters[0].startTimeMs)
        assertEquals(base, clusters[0].endTimeMs)
    }

    @Test
    fun `时间接近且 GPS 接近归为同一事件`() {
        val items = listOf(
            item(1, base, lat = 39.900, lon = 116.400),
            item(2, base + hour, lat = 39.905, lon = 116.400)
        )
        val clusters = EventClusterer.cluster(items)
        assertEquals(1, clusters.size)
        assertEquals(listOf(1L, 2L), clusters[0].mediaIds)
    }

    @Test
    fun `时间超过 6 小时拆分为两个事件`() {
        val items = listOf(
            item(1, base, lat = 39.900, lon = 116.400),
            item(2, base + 7 * hour, lat = 39.900, lon = 116.400)
        )
        val clusters = EventClusterer.cluster(items)
        assertEquals(2, clusters.size)
        assertEquals(listOf(1L), clusters[0].mediaIds)
        assertEquals(listOf(2L), clusters[1].mediaIds)
    }

    @Test
    fun `GPS 超过 5 公里拆分为两个事件`() {
        val items = listOf(
            item(1, base, lat = 39.900, lon = 116.400),
            // 纬度差 0.1 度约 11km。
            item(2, base + hour, lat = 40.000, lon = 116.400)
        )
        val clusters = EventClusterer.cluster(items)
        assertEquals(2, clusters.size)
    }

    @Test
    fun `缺少 GPS 不按距离拆分`() {
        val withoutGpsThenGps = listOf(
            item(1, base),
            item(2, base + hour, lat = 40.000, lon = 116.400)
        )
        assertEquals(1, EventClusterer.cluster(withoutGpsThenGps).size)

        val gpsThenWithoutGps = listOf(
            item(1, base, lat = 39.900, lon = 116.400),
            item(2, base + hour),
            item(3, base + 2 * hour)
        )
        assertEquals(1, EventClusterer.cluster(gpsThenWithoutGps).size)
    }

    @Test
    fun `输入乱序仍按时间聚类`() {
        val items = listOf(
            item(2, base + 7 * hour),
            item(1, base)
        )
        val clusters = EventClusterer.cluster(items)
        assertEquals(2, clusters.size)
        assertEquals(listOf(1L), clusters[0].mediaIds)
        assertEquals(listOf(2L), clusters[1].mediaIds)
        assertTrue(clusters[0].startTimeMs < clusters[1].startTimeMs)
    }

    @Test
    fun `拍摄时间为 0 时回退到入库时间`() {
        val first = MediaItem(id = 1, dateTakenMs = 0L, dateAddedMs = base)
        val second = MediaItem(id = 2, dateTakenMs = 0L, dateAddedMs = base + hour)
        val clusters = EventClusterer.cluster(listOf(first, second))
        assertEquals(1, clusters.size)
        assertEquals(listOf(1L, 2L), clusters[0].mediaIds)
    }

    @Test
    fun `haversine 1 度纬度约 111 公里`() {
        val distance = EventClusterer.haversineMeters(0.0, 0.0, 1.0, 0.0)
        assertTrue("实际距离 $distance", abs(distance - 111_194.93) < 500.0)
    }

    @Test
    fun `非法坐标返回 NaN`() {
        assertTrue(EventClusterer.haversineMeters(91.0, 0.0, 0.0, 0.0).isNaN())
        assertTrue(EventClusterer.haversineMeters(0.0, 181.0, 0.0, 0.0).isNaN())
    }

    @Test
    fun `跨天事件可合并为旅行候选`() {
        val events = EventClusterer.cluster(
            listOf(
                item(1, base, lat = 39.900, lon = 116.400),
                item(2, base + 7 * hour, lat = 39.900, lon = 116.400)
            )
        )
        assertEquals(2, events.size)
        val trips = EventClusterer.mergeTrips(events)
        assertEquals(1, trips.size)
        assertTrue(trips[0].isTripCandidate)
        assertEquals(listOf(1L, 2L), trips[0].mediaIds)
    }

    private fun item(
        id: Long,
        time: Long,
        lat: Double? = null,
        lon: Double? = null
    ): MediaItem = MediaItem(id = id, dateTakenMs = time, latitude = lat, longitude = lon)
}
