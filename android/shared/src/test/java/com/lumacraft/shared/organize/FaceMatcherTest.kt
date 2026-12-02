package com.lumacraft.shared.organize

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class FaceMatcherTest {

    private fun feature(
        hash: Long,
        embeddingValue: Int,
        quality: Float = 0.9f
    ): FaceFeature = FaceFeature(
        hash = hash,
        embedding = ByteArray(FaceMatcher.EMBEDDING_SIZE) { embeddingValue.toByte() },
        quality = quality,
        sizePx = 96
    )

    @Test
    fun `相同特征距离为零且判定为同一人`() {
        val face = feature(0x1234L, 100)
        assertEquals(0f, FaceMatcher.distance(face, face), 0f)
        assertTrue(FaceMatcher.isSamePerson(face, face))
    }

    @Test
    fun `轻微光照噪声仍可匹配`() {
        val first = FaceFeature(
            hash = 0x00FFL,
            embedding = ByteArray(FaceMatcher.EMBEDDING_SIZE) { (120 + it % 5).toByte() },
            quality = 0.8f,
            sizePx = 96
        )
        val second = FaceFeature(
            hash = 0x00FFL,
            embedding = ByteArray(FaceMatcher.EMBEDDING_SIZE) { (123 + it % 5).toByte() },
            quality = 0.8f,
            sizePx = 96
        )
        assertTrue(FaceMatcher.distance(first, second) < FaceMatcher.MAX_MATCH_DISTANCE)
        assertTrue(FaceMatcher.isSamePerson(first, second))
    }

    @Test
    fun `dHash 差异过大时直接拒绝`() {
        val first = feature(0L, 128)
        val second = feature(-1L, 128)
        assertEquals(64, FaceMatcher.hammingDistance(0L, -1L))
        assertFalse(FaceMatcher.isSamePerson(first, second))
    }

    @Test
    fun `dHash 相同但 embedding 差异过大也拒绝`() {
        val first = feature(0x55AAL, 0)
        val second = feature(0x55AAL, 255)
        assertTrue(FaceMatcher.embeddingDistance(first.embedding, second.embedding) > 0.9f)
        assertFalse(FaceMatcher.isSamePerson(first, second))
    }

    @Test
    fun `综合距离按 Hamming 与 embedding 加权`() {
        val first = feature(0L, 128)
        val second = feature(0L, 138)
        val embeddingDistance = FaceMatcher.embeddingDistance(first.embedding, second.embedding)
        val expected = embeddingDistance * FaceMatcher.EMBEDDING_WEIGHT
        assertEquals(expected, FaceMatcher.distance(first, second), 0.0001f)
    }
}
