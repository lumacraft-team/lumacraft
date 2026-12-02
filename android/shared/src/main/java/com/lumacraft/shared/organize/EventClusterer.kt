package com.lumacraft.shared.organize

import kotlin.math.asin
import kotlin.math.cos
import kotlin.math.sin
import kotlin.math.sqrt

/**
 * 事件聚类参数。
 *
 * 默认值对应架构文档：相邻照片时间差 ≤ 6 小时且 GPS 距离 ≤ 5km 归为同一事件；
 * 事件之间时间差 ≤ 24 小时可合并为"旅行"候选。
 */
data class ClusterOptions(
    val maxTimeGapMs: Long = 6L * 60 * 60 * 1000,
    val maxGpsDistanceMeters: Double = 5_000.0,
    val maxTripGapMs: Long = 24L * 60 * 60 * 1000,
    val maxTripSpanMs: Long = 7L * 24 * 60 * 60 * 1000,
    val maxItems: Int = 100_000
) {
    init {
        require(maxTimeGapMs > 0L) { "maxTimeGapMs 必须大于 0" }
        require(maxGpsDistanceMeters > 0.0 && maxGpsDistanceMeters.isFinite()) {
            "maxGpsDistanceMeters 必须是有限的正数"
        }
        require(maxTripGapMs > 0L) { "maxTripGapMs 必须大于 0" }
        require(maxTripSpanMs > 0L) { "maxTripSpanMs 必须大于 0" }
        require(maxItems > 0) { "maxItems 必须大于 0" }
    }
}

/**
 * 事件聚类：按时间 + GPS 距离把媒体切成事件。
 *
 * 边界处理：
 * - 任一相邻项缺少 GPS 时不因 GPS 拆组（未知不等于距离远），仅按时间判断；
 * - 时间差与 GPS 距离都与"最近一个带 GPS 的项"比较，避免中间夹一张无 GPS 照片导致误拆；
 * - 输入数量超过 [ClusterOptions.maxItems] 时截断，保证内存可控（会按时间排序后截断）。
 */
object EventClusterer {

    const val EARTH_RADIUS_METERS = 6_371_000.0

    fun cluster(
        items: List<MediaItem>,
        options: ClusterOptions = ClusterOptions()
    ): List<EventCluster> {
        if (items.isEmpty()) return emptyList()

        val sorted = items.asSequence()
            .take(options.maxItems)
            .sortedWith(compareBy<MediaItem> { it.effectiveTimeMs }.thenBy { it.id })
            .toList()

        val clusters = ArrayList<EventCluster>()
        var current = ArrayList<MediaItem>()
        var lastGpsLat: Double? = null
        var lastGpsLon: Double? = null

        fun flush() {
            if (current.isEmpty()) return
            clusters.add(buildCluster(clusters.size, current))
            current = ArrayList()
            lastGpsLat = null
            lastGpsLon = null
        }

        for (item in sorted) {
            val previous = current.lastOrNull()
            if (previous != null && shouldSplit(previous, item, lastGpsLat, lastGpsLon, options)) {
                flush()
            }
            current.add(item)
            if (item.hasValidGps) {
                lastGpsLat = item.latitude
                lastGpsLon = item.longitude
            }
        }
        flush()
        return clusters
    }

    /**
     * 把相邻事件合并为旅行候选。合并条件：时间间隔不超过 [ClusterOptions.maxTripGapMs]
     * 且整个合并跨度不超过 [ClusterOptions.maxTripSpanMs]。
     * 合并后的 isTripCandidate=true，用于相册侧生成"旅行"智能相册。
     */
    fun mergeTrips(
        events: List<EventCluster>,
        options: ClusterOptions = ClusterOptions()
    ): List<EventCluster> {
        if (events.isEmpty()) return emptyList()
        if (events.size == 1) return events

        val sorted = events.sortedWith(compareBy<EventCluster> { it.startTimeMs }.thenBy { it.id })
        val result = ArrayList<EventCluster>()

        var startTime = sorted[0].startTimeMs
        var endTime = sorted[0].endTimeMs
        var firstId = sorted[0].id
        var latWeighted = 0.0
        var lonWeighted = 0.0
        var gpsWeight = 0L
        var eventCount = 0
        var ids = ArrayList<Long>()

        fun accumulate(event: EventCluster) {
            startTime = minOf(startTime, event.startTimeMs)
            endTime = maxOf(endTime, event.endTimeMs)
            ids.addAll(event.mediaIds)
            val lat = event.centerLatitude
            val lon = event.centerLongitude
            if (lat != null && lon != null) {
                // 按事件内媒体数量加权，避免只有一张照片的事件被过度放大。
                val weight = maxOf(1, event.mediaIds.size).toLong()
                latWeighted += lat * weight
                lonWeighted += lon * weight
                gpsWeight += weight
            }
            eventCount++
        }

        fun flush() {
            if (eventCount == 0) return
            result.add(
                EventCluster(
                    id = firstId,
                    startTimeMs = startTime,
                    endTimeMs = endTime,
                    mediaIds = ids,
                    centerLatitude = if (gpsWeight > 0L) latWeighted / gpsWeight else null,
                    centerLongitude = if (gpsWeight > 0L) lonWeighted / gpsWeight else null,
                    isTripCandidate = eventCount > 1
                )
            )
        }

        accumulate(sorted[0])
        for (index in 1 until sorted.size) {
            val next = sorted[index]
            val gap = next.startTimeMs - endTime
            val span = next.endTimeMs - startTime
            val canMerge = gap >= 0L && gap <= options.maxTripGapMs && span <= options.maxTripSpanMs
            if (canMerge) {
                accumulate(next)
            } else {
                flush()
                // 重新开始一个新候选，避免上一组的状态泄漏。
                startTime = next.startTimeMs
                endTime = next.endTimeMs
                firstId = next.id
                latWeighted = 0.0
                lonWeighted = 0.0
                gpsWeight = 0L
                eventCount = 0
                ids = ArrayList()
                accumulate(next)
            }
        }
        flush()
        return result
    }

    /** Haversine 球面距离（米）。非法坐标返回 NaN，调用方按"不可比较"处理。 */
    fun haversineMeters(lat1: Double, lon1: Double, lat2: Double, lon2: Double): Double {
        if (!isValidCoordinate(lat1, lon1) || !isValidCoordinate(lat2, lon2)) return Double.NaN
        val deltaLat = Math.toRadians(lat2 - lat1)
        val deltaLon = Math.toRadians(lon2 - lon1)
        val sinHalfLat = sin(deltaLat / 2.0)
        val sinHalfLon = sin(deltaLon / 2.0)
        val a = sinHalfLat * sinHalfLat +
            cos(Math.toRadians(lat1)) * cos(Math.toRadians(lat2)) * sinHalfLon * sinHalfLon
        val clamped = a.coerceIn(0.0, 1.0)
        return 2.0 * EARTH_RADIUS_METERS * asin(sqrt(clamped))
    }

    fun isValidCoordinate(latitude: Double, longitude: Double): Boolean =
        latitude.isFinite() && longitude.isFinite() &&
            latitude in -90.0..90.0 && longitude in -180.0..180.0

    private fun shouldSplit(
        previous: MediaItem,
        next: MediaItem,
        lastGpsLat: Double?,
        lastGpsLon: Double?,
        options: ClusterOptions
    ): Boolean {
        val timeGap = next.effectiveTimeMs - previous.effectiveTimeMs
        // 排序后时间应非递减；溢出或异常的负值直接拆组，避免把无关照片串在一起。
        if (timeGap < 0L || timeGap > options.maxTimeGapMs) return true

        val nextLat = next.latitude
        val nextLon = next.longitude
        if (next.hasValidGps && lastGpsLat != null && lastGpsLon != null &&
            nextLat != null && nextLon != null
        ) {
            val distance = haversineMeters(lastGpsLat, lastGpsLon, nextLat, nextLon)
            if (distance.isNaN() || distance > options.maxGpsDistanceMeters) return true
        }
        return false
    }

    private fun buildCluster(id: Int, items: List<MediaItem>): EventCluster {
        var latSum = 0.0
        var lonSum = 0.0
        var gpsCount = 0
        val ids = ArrayList<Long>(items.size)
        for (item in items) {
            ids.add(item.id)
            val lat = item.latitude
            val lon = item.longitude
            if (lat != null && lon != null && item.hasValidGps) {
                latSum += lat
                lonSum += lon
                gpsCount++
            }
        }
        val start = items.first().effectiveTimeMs
        val end = items.last().effectiveTimeMs
        return EventCluster(
            id = id,
            startTimeMs = minOf(start, end),
            endTimeMs = maxOf(start, end),
            mediaIds = ids,
            centerLatitude = if (gpsCount > 0) latSum / gpsCount else null,
            centerLongitude = if (gpsCount > 0) lonSum / gpsCount else null
        )
    }
}
