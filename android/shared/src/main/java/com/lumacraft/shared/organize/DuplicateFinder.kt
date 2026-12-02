package com.lumacraft.shared.organize

/**
 * 参与重复检测的媒体条目：媒体信息 + 感知哈希 + 清晰度分数。
 *
 * sharpness 越大越清晰（通常来自 [BlurDetector.scoreGray]）。
 */
data class HashedMedia(
    val media: MediaItem,
    val hash: Long,
    val sharpness: Float,
    /** 轻量颜色签名；0 表示未计算，不参与颜色校验。 */
    val colorSignature: Int = 0,
    /** 综合质量分（清晰度+曝光+色彩）；默认退回清晰度。 */
    val qualityScore: Float = sharpness
)

/**
 * 相似照片分组（并查集）。
 *
 * 优化：
 * - 先按完全相同的哈希归组，可把"连拍/重复保存"的 O(n²) 比较降为 O(n)；
 * - 再用 6 段鸽巢分桶（11+11+11+11+10+10 = 64 bit）筛选候选：
 *   Hamming ≤ 5 必然至少有一段完全相同，因此无需两两比较全部 pair；
 * - 组内保留"清晰度 > 分辨率 > 文件大小 > 较小 id"的照片作为最佳项。
 *
 * 最坏情况下（大量互不相同的哈希但彼此都 ≤5）仍需平方级比较，属于分组问题的固有限制；
 * 通过 [DEFAULT_MAX_ITEMS] 限制单次参与数量。
 */
object DuplicateFinder {

    const val DEFAULT_MAX_DISTANCE = PerceptualHash.DEFAULT_MAX_DISTANCE
    const val DEFAULT_MAX_ITEMS = 20_000

    private const val COLOR_MAX_DISTANCE = 0.22f
    private const val SEGMENT_COUNT = 6
    private const val SEGMENT_11_BITS = 0x7FFL
    private const val SEGMENT_10_BITS = 0x3FFL

    fun findGroups(
        entries: List<HashedMedia>,
        maxDistance: Int = DEFAULT_MAX_DISTANCE,
        maxItems: Int = DEFAULT_MAX_ITEMS,
        /** 深度模式：哈希相近后再校验颜色签名，减少相似构图误合并。 */
        verifyColor: Boolean = false
    ): List<DuplicateGroup> {
        require(maxDistance in 0..PerceptualHash.HASH_BITS) {
            "maxDistance 必须在 0..${PerceptualHash.HASH_BITS} 之间"
        }
        require(maxItems > 0) { "maxItems 必须大于 0" }
        if (entries.size < 2) return emptyList()

        val limited = if (entries.size > maxItems) entries.subList(0, maxItems) else entries
        val n = limited.size
        if (n < 2) return emptyList()

        val parent = IntArray(n) { it }
        val rank = IntArray(n)

        // 1) 完全相同哈希先合并，并保留每个哈希的一个代表。
        val exactGroups = HashMap<Long, MutableList<Int>>()
        for (index in 0 until n) {
            exactGroups.getOrPut(limited[index].hash) { ArrayList() }.add(index)
        }
        val representatives = ArrayList<Int>(exactGroups.size)
        for (indices in exactGroups.values) {
            val first = indices.first()
            representatives.add(first)
            for (i in 1 until indices.size) {
                union(parent, rank, first, indices[i])
            }
        }

        // 2) 只比较不同哈希的代表，候选由 6 段分桶给出。
        val buckets = Array(SEGMENT_COUNT) { HashMap<Long, MutableList<Int>>() }
        for (representative in representatives) {
            val hash = limited[representative].hash
            for (segment in 0 until SEGMENT_COUNT) {
                val key = segmentKey(hash, segment)
                val candidates = buckets[segment][key]
                if (candidates != null) {
                    for (other in candidates) {
                        if (find(parent, representative) == find(parent, other)) continue
                        val distance = PerceptualHash.hammingDistance(hash, limited[other].hash)
                        if (distance <= maxDistance) {
                            val colorOk = !verifyColor ||
                                MediaClassifier.colorDistance(
                                    limited[representative].colorSignature,
                                    limited[other].colorSignature
                                ) <= COLOR_MAX_DISTANCE
                            if (colorOk) union(parent, rank, representative, other)
                        }
                    }
                }
                buckets[segment].getOrPut(key) { ArrayList() }.add(representative)
            }
        }

        // 3) 汇总连通分量，只输出成员数 ≥ 2 的组。
        val components = HashMap<Int, MutableList<Int>>()
        for (index in 0 until n) {
            components.getOrPut(find(parent, index)) { ArrayList() }.add(index)
        }

        val groups = ArrayList<DuplicateGroup>()
        for (indices in components.values) {
            if (indices.size < 2) continue
            val members = indices.map { limited[it] }
            val best = members.maxWithOrNull(
                compareBy<HashedMedia> { safeQuality(it.qualityScore) }
                    .thenBy { safeSharpness(it.sharpness) }
                    .thenBy { it.media.pixelCount }
                    .thenBy { it.media.sizeBytes }
                    // id 较小的更稳定（同分时保留更早入库的一张）。
                    .thenByDescending { it.media.id }
            ) ?: members.first()

            val chronological = members.sortedWith(
                compareBy<HashedMedia> { it.media.effectiveTimeMs }.thenBy { it.media.id }
            )
            val maxDistanceToBest = members.maxOf {
                PerceptualHash.hammingDistance(best.hash, it.hash)
            }
            groups.add(
                DuplicateGroup(
                    mediaIds = chronological.map { it.media.id },
                    bestMediaId = best.media.id,
                    maxDistance = maxDistanceToBest
                )
            )
        }

        groups.sortWith(
            compareByDescending<DuplicateGroup> { it.mediaIds.size }.thenBy { it.bestMediaId }
        )
        return groups
    }

    private fun safeSharpness(value: Float): Float =
        if (value.isFinite()) value else Float.NEGATIVE_INFINITY

    private fun safeQuality(value: Float): Float =
        if (value.isFinite()) value else Float.NEGATIVE_INFINITY

    private fun segmentKey(hash: Long, segment: Int): Long = when (segment) {
        0 -> hash and SEGMENT_11_BITS
        1 -> (hash ushr 11) and SEGMENT_11_BITS
        2 -> (hash ushr 22) and SEGMENT_11_BITS
        3 -> (hash ushr 33) and SEGMENT_11_BITS
        4 -> (hash ushr 44) and SEGMENT_10_BITS
        5 -> (hash ushr 54) and SEGMENT_10_BITS
        else -> 0L
    }

    private fun find(parent: IntArray, index: Int): Int {
        var root = index
        while (parent[root] != root) {
            root = parent[root]
        }
        // 路径压缩：第二轮把沿途节点直接指向根。
        var current = index
        while (parent[current] != current) {
            val next = parent[current]
            parent[current] = root
            current = next
        }
        return root
    }

    private fun union(parent: IntArray, rank: IntArray, first: Int, second: Int) {
        val rootFirst = find(parent, first)
        val rootSecond = find(parent, second)
        if (rootFirst == rootSecond) return
        when {
            rank[rootFirst] < rank[rootSecond] -> parent[rootFirst] = rootSecond
            rank[rootFirst] > rank[rootSecond] -> parent[rootSecond] = rootFirst
            else -> {
                parent[rootSecond] = rootFirst
                rank[rootFirst]++
            }
        }
    }
}
