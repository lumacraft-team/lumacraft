package com.lumacraft.shared.organize

import kotlin.math.sqrt

/**
 * 单张人脸的轻量特征。
 *
 * - [hash]：64 位 dHash，对整体灰度结构敏感，计算代价极低；
 * - [embedding]：16×16（256 字节）灰度图，经过逐脸均值/方差光照归一化后量化，
 *   能比 dHash 更细致地区分不同五官；
 * - [quality]：人脸尺寸/清晰度启发式质量，0..1，低质量人脸不参与代表特征更新；
 * - [sizePx]：人脸裁剪区域短边像素，便于调试和阈值调整。
 *
 * 该类为纯 Kotlin 实现（不含 android.*），可直接参与 JVM 单测。
 */
class FaceFeature(
    val hash: Long,
    val embedding: ByteArray,
    val quality: Float = 0f,
    val sizePx: Int = 0
) {

    init {
        require(embedding.size == FaceMatcher.EMBEDDING_SIZE) {
            "embedding 长度必须为 ${FaceMatcher.EMBEDDING_SIZE}，实际 ${embedding.size}"
        }
    }

    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is FaceFeature) return false
        return hash == other.hash &&
            quality == other.quality &&
            sizePx == other.sizePx &&
            embedding.contentEquals(other.embedding)
    }

    override fun hashCode(): Int {
        var result = hash.hashCode()
        result = 31 * result + embedding.contentHashCode()
        result = 31 * result + quality.hashCode()
        result = 31 * result + sizePx
        return result
    }

    override fun toString(): String =
        "FaceFeature(hash=${java.lang.Long.toHexString(hash)}, quality=$quality, sizePx=$sizePx)"
}

/**
 * 人脸匹配度量。
 *
 * 距离 = dHash 归一化 Hamming × [HASH_WEIGHT] + embedding 归一化 L2 × [EMBEDDING_WEIGHT]。
 * 先做 dHash 硬门槛（> [MAX_HASH_DISTANCE] 直接拒绝），再计算 embedding，避免全量 L2 的开销；
 * 综合距离阈值 [MAX_MATCH_DISTANCE] 与 embedding 硬门槛在保守的基础上适度放宽，
 * 让同一人的轻微姿态/光照变化更容易归入同组，同时仍拒绝相似度不足的不同人。
 */
object FaceMatcher {

    const val EMBEDDING_SIDE = 16
    const val EMBEDDING_SIZE = EMBEDDING_SIDE * EMBEDDING_SIDE

    /** dHash 硬门槛：大于该值的两张脸不可能是同一人（适度放宽，减少同一人被拆组）。 */
    const val MAX_HASH_DISTANCE = 14

    /** embedding 归一化 RMS 差硬门槛，避免“哈希碰巧相同但五官差异很大”。 */
    const val MAX_EMBEDDING_DISTANCE = 0.30f

    /** 综合距离阈值（0..1 左右），适度放宽但仍保持误并风险可控。 */
    const val MAX_MATCH_DISTANCE = 0.18f

    const val HASH_WEIGHT = 0.55f
    const val EMBEDDING_WEIGHT = 0.45f

    fun hammingDistance(a: Long, b: Long): Int = java.lang.Long.bitCount(a xor b)

    fun normalizedHashDistance(a: Long, b: Long): Float =
        hammingDistance(a, b).toFloat() / 64f

    /**
     * 两个 256 字节 embedding 的归一化 L2 距离。
     * 先按元素均方根计算，再除以 255 归一到 0..1，便于与 Hamming 距离加权。
     */
    fun embeddingDistance(first: ByteArray, second: ByteArray): Float {
        require(first.size == EMBEDDING_SIZE && second.size == EMBEDDING_SIZE) {
            "embedding 长度必须为 $EMBEDDING_SIZE"
        }
        var sum = 0.0
        for (i in 0 until EMBEDDING_SIZE) {
            val delta = (first[i].toInt() and 0xFF) - (second[i].toInt() and 0xFF)
            sum += delta.toDouble() * delta
        }
        val rms = sqrt(sum / EMBEDDING_SIZE)
        return (rms / 255.0).toFloat().coerceIn(0f, 1f)
    }

    fun distance(first: FaceFeature, second: FaceFeature): Float {
        val hashDistance = normalizedHashDistance(first.hash, second.hash)
        val embeddingDistance = embeddingDistance(first.embedding, second.embedding)
        return hashDistance * HASH_WEIGHT + embeddingDistance * EMBEDDING_WEIGHT
    }

    /** 综合距离是否达到“可能是同一人”的保守阈值。 */
    fun isAcceptableDistance(distance: Float): Boolean =
        distance.isFinite() && distance <= MAX_MATCH_DISTANCE

    /**
     * 完整判定：dHash 硬门槛 + embedding 硬门槛 + 加权综合距离。
     */
    fun isSamePerson(first: FaceFeature, second: FaceFeature): Boolean {
        if (hammingDistance(first.hash, second.hash) > MAX_HASH_DISTANCE) return false
        if (embeddingDistance(first.embedding, second.embedding) > MAX_EMBEDDING_DISTANCE) {
            return false
        }
        return isAcceptableDistance(distance(first, second))
    }
}
