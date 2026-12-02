package com.lumacraft.shared.organize

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.util.Base64

class FacePersonStoreTest {

    private val faceA = feature(hash = 0x1111L, fill = 40)
    private val faceB = feature(hash = -1L, fill = 220)

    private fun feature(hash: Long, fill: Int, quality: Float = 0.9f): FaceFeature =
        FaceFeature(
            hash = hash,
            embedding = ByteArray(FaceMatcher.EMBEDDING_SIZE) { fill.toByte() },
            quality = quality,
            sizePx = 96
        )

    private fun newFile(): File {
        val dir = Files.createTempDirectory("face-person-store").toFile()
        return File(dir, FacePersonStore.FILE_NAME)
    }

    private fun observations(): List<ObservedFace> = listOf(
        ObservedFace(1L, faceA),
        ObservedFace(2L, faceA),
        ObservedFace(3L, faceB)
    )

    private fun seed(store: FacePersonStore): FacePersonSnapshot =
        store.mergeScan(
            observations = observations(),
            fullScan = true,
            existingMediaIds = setOf(1L, 2L, 3L),
            observedMaxAddedMs = 1_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 5_000L
        ).snapshot

    @Test
    fun `JSON 写入与读取保持人物 名称 成员与代表特征`() {
        val file = newFile()
        val store = FacePersonStore(file)
        val snapshot = seed(store)

        assertEquals(2, snapshot.persons.size)
        val first = snapshot.persons[0]
        assertEquals(1L, first.id)
        assertEquals("人物 1", first.name)
        assertEquals(listOf(1L, 2L), first.mediaIds)
        assertEquals(1, first.representatives.size)
        assertTrue(snapshot.fullScanCompleted)
        assertEquals(1_000L, snapshot.watermark.addedAfterMs)
        assertEquals(3L, snapshot.watermark.maxMediaId)
        assertTrue(file.isFile)

        val reopened = FacePersonStore(file).snapshot()
        assertEquals(snapshot.persons.map { it.id }, reopened.persons.map { it.id })
        assertEquals(first.name, reopened.persons[0].name)
        assertEquals(first.mediaIds, reopened.persons[0].mediaIds)
        assertEquals(first.representatives[0], reopened.persons[0].representatives[0])
        assertTrue(reopened.fullScanCompleted)
    }

    @Test
    fun `完整扫描清除不再匹配的自动成员但保留手动成员`() {
        val file = newFile()
        val store = FacePersonStore(file)
        seed(store)

        // 手动把 1 从人物 1 移到人物 2；人物 1 只剩自动成员 2。
        assertTrue(store.moveMedia(listOf(1L), fromPersonId = 1L, toPersonId = 2L))

        // 完整扫描只观测到人物 2 的 3；1 是手动成员，2 不再被检测到。
        store.mergeScan(
            observations = listOf(ObservedFace(3L, faceB)),
            fullScan = true,
            existingMediaIds = setOf(1L, 2L, 3L),
            observedMaxAddedMs = 2_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 6_000L
        )

        val snapshot = store.snapshot()
        // 人物 1 的自动成员 2 被清除，人物 1 变空后被移除；旧的错误分组不会残留。
        assertTrue(snapshot.persons.none { it.id == 1L })
        val target = snapshot.persons.first { it.id == 2L }
        assertTrue(target.mediaIds.contains(1L))
        assertTrue(target.manualMediaIds.contains(1L))
        assertTrue(target.mediaIds.contains(3L))
    }

    @Test
    fun `重命名立即持久化且拒绝空白名称`() {
        val file = newFile()
        val store = FacePersonStore(file)
        seed(store)

        assertTrue(store.rename(1L, "  妈妈  "))
        assertFalse(store.rename(1L, "   "))
        assertFalse(store.rename(99L, "不存在"))
        assertEquals("妈妈", store.snapshot().persons.first { it.id == 1L }.name)

        // 完整扫描重建自动成员时，用户名称必须保留。
        store.mergeScan(
            observations = observations(),
            fullScan = true,
            existingMediaIds = setOf(1L, 2L, 3L),
            observedMaxAddedMs = 2_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 6_000L
        )
        assertEquals("妈妈", store.snapshot().persons.first { it.id == 1L }.name)

        val reopened = FacePersonStore(file).snapshot()
        assertEquals("妈妈", reopened.persons.first { it.id == 1L }.name)
    }

    @Test
    fun `手动移动到另一人物后完整扫描不会覆盖`() {
        val file = newFile()
        val store = FacePersonStore(file)
        seed(store)

        assertTrue(store.moveMedia(listOf(1L), fromPersonId = 1L, toPersonId = 2L))
        var snapshot = store.snapshot()
        val source = snapshot.persons.first { it.id == 1L }
        val target = snapshot.persons.first { it.id == 2L }
        assertEquals(listOf(2L), source.mediaIds)
        assertTrue(source.excludedMediaIds.contains(1L))
        assertTrue(target.mediaIds.contains(1L))
        assertTrue(target.manualMediaIds.contains(1L))
        assertFalse(snapshot.detachedMediaIds.contains(1L))

        // 完整重扫：自动成员清空后重新匹配，但手动改派必须保留。
        store.mergeScan(
            observations = observations(),
            fullScan = true,
            existingMediaIds = setOf(1L, 2L, 3L),
            observedMaxAddedMs = 2_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 6_000L
        )
        snapshot = store.snapshot()
        val sourceAfter = snapshot.persons.first { it.id == 1L }
        val targetAfter = snapshot.persons.first { it.id == 2L }
        assertFalse(sourceAfter.mediaIds.contains(1L))
        assertTrue(targetAfter.mediaIds.contains(1L))
        assertTrue(targetAfter.manualMediaIds.contains(1L))
        assertEquals(listOf(2L), sourceAfter.mediaIds)

        val reopened = FacePersonStore(file).snapshot()
        val targetReopened = reopened.persons.first { it.id == 2L }
        assertTrue(targetReopened.mediaIds.contains(1L))
        assertTrue(targetReopened.manualMediaIds.contains(1L))
    }

    @Test
    fun `移出人物后扫描不会把照片自动加回该人物`() {
        val file = newFile()
        val store = FacePersonStore(file)
        seed(store)

        assertTrue(store.removeMedia(listOf(1L), personId = 1L))
        val merged = store.mergeScan(
            observations = observations(),
            fullScan = true,
            existingMediaIds = setOf(1L, 2L, 3L),
            observedMaxAddedMs = 2_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 6_000L
        )
        val source = merged.snapshot.persons.first { it.id == 1L }
        assertFalse(source.mediaIds.contains(1L))
        assertEquals(listOf(2L), source.mediaIds)
        assertTrue(source.excludedMediaIds.contains(1L))
        // 已移出的照片不会被自动塞回任何人物（包括新建的“陌生人”组）。
        assertTrue(merged.snapshot.persons.none { it.mediaIds.contains(1L) })
        assertTrue(merged.snapshot.detachedMediaIds.contains(1L))

        val reopened = FacePersonStore(file).snapshot()
        assertTrue(reopened.persons.first { it.id == 1L }.excludedMediaIds.contains(1L))
    }

    @Test
    fun `增量扫描水位只增不减并保留已有成员`() {
        val store = FacePersonStore(newFile())
        seed(store)

        val incremental = store.mergeScan(
            observations = listOf(ObservedFace(11L, faceA)),
            fullScan = false,
            existingMediaIds = setOf(1L, 2L, 3L, 11L),
            observedMaxAddedMs = 2_000L,
            observedMaxMediaId = 11L,
            scanTimeMs = 9_000L
        )
        assertEquals(2_000L, incremental.snapshot.watermark.addedAfterMs)
        assertEquals(11L, incremental.snapshot.watermark.maxMediaId)
        assertEquals(9_000L, incremental.snapshot.watermark.completedAtMs)
        assertTrue(incremental.snapshot.fullScanCompleted)
        assertTrue(incremental.snapshot.persons.first { it.id == 1L }.mediaIds.contains(11L))

        // 旧观测不能把水位往回拨。
        val noop = store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = setOf(1L, 2L, 3L, 11L),
            observedMaxAddedMs = 1_500L,
            observedMaxMediaId = 9L,
            scanTimeMs = 10_000L
        )
        assertEquals(2_000L, noop.snapshot.watermark.addedAfterMs)
        assertEquals(11L, noop.snapshot.watermark.maxMediaId)
        assertEquals(10_000L, noop.snapshot.watermark.completedAtMs)
        assertEquals(2, noop.snapshot.persons.size)
    }

    @Test
    fun `扫描后移除已不存在的媒体及对应手动记录`() {
        val file = newFile()
        val store = FacePersonStore(file)
        seed(store)
        // from == to 时表示把照片标记为手动归属，便于验证手动记录也会被清理。
        assertTrue(store.moveMedia(listOf(2L), fromPersonId = 1L, toPersonId = 1L))
        assertTrue(store.snapshot().persons.first { it.id == 1L }.manualMediaIds.contains(2L))

        store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = setOf(1L, 3L),
            scanTimeMs = 7_000L
        )
        val first = store.snapshot().persons.first { it.id == 1L }
        assertEquals(listOf(1L), first.mediaIds)
        assertFalse(first.manualMediaIds.contains(2L))
        // 被删除的媒体 id 也不应继续占用排除集合。
        assertFalse(first.excludedMediaIds.contains(2L))

        val reopened = FacePersonStore(file).snapshot()
        assertEquals(listOf(1L), reopened.persons.first { it.id == 1L }.mediaIds)
    }

    @Test
    fun `新建人物并移入照片`() {
        val store = FacePersonStore(newFile())
        seed(store)

        val created = store.createPersonWithMedia(listOf(1L), fromPersonId = 1L)
        assertNotNull(created)
        assertEquals(3L, created!!.id)
        assertEquals("人物 3", created.name)
        assertTrue(created.mediaIds.contains(1L))
        assertTrue(created.manualMediaIds.contains(1L))

        val snapshot = store.snapshot()
        assertEquals(listOf(2L), snapshot.persons.first { it.id == 1L }.mediaIds)
        assertTrue(snapshot.persons.first { it.id == 3L }.mediaIds.contains(1L))
    }

    @Test
    fun `未提供媒体校验集合时不清空已有成员`() {
        val store = FacePersonStore(newFile())
        seed(store)

        store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = null,
            scanTimeMs = 8_000L
        )
        val snapshot = store.snapshot()
        assertEquals(2, snapshot.persons.size)
        assertEquals(listOf(1L, 2L), snapshot.persons.first { it.id == 1L }.mediaIds)
        assertEquals(listOf(3L), snapshot.persons.first { it.id == 2L }.mediaIds)
    }

    @Test
    fun `外部照片加入后完整扫描仍保留并可移动与移出`() {
        val file = newFile()
        val store = FacePersonStore(file)
        seed(store)
        val externalA = "content://com.example.provider/photo/a.jpg"
        val externalB = "content://com.example.provider/photo/b.jpg"

        assertTrue(store.addExternalMedia(1L, listOf(externalA, externalB)))
        var snapshot = store.snapshot()
        var first = snapshot.persons.first { it.id == 1L }
        assertEquals(listOf(externalA, externalB), first.externalMediaUris)
        assertEquals(4, first.photoCount)

        // 完整重扫只重建 MediaStore 自动成员，外部照片必须原样保留。
        store.mergeScan(
            observations = observations(),
            fullScan = true,
            existingMediaIds = setOf(1L, 2L, 3L),
            observedMaxAddedMs = 2_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 6_000L
        )
        first = store.snapshot().persons.first { it.id == 1L }
        assertEquals(listOf(externalA, externalB), first.externalMediaUris)

        assertTrue(store.moveExternalMedia(listOf(externalA), fromPersonId = 1L, toPersonId = 2L))
        snapshot = store.snapshot()
        first = snapshot.persons.first { it.id == 1L }
        val second = snapshot.persons.first { it.id == 2L }
        assertEquals(listOf(externalB), first.externalMediaUris)
        assertEquals(listOf(externalA), second.externalMediaUris)

        assertTrue(store.removeExternalMedia(listOf(externalB), personId = 1L))
        first = store.snapshot().persons.first { it.id == 1L }
        assertTrue(first.externalMediaUris.isEmpty())

        val reopened = FacePersonStore(file).snapshot()
        assertEquals(
            listOf(externalA),
            reopened.persons.first { it.id == 2L }.externalMediaUris
        )
    }

    @Test
    fun `已分析媒体集合与修改时间水位持久化`() {
        val file = newFile()
        val store = FacePersonStore(file)
        store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            analyzedMediaIds = listOf(1L, 2L),
            replaceAnalyzedMediaIds = true,
            observedMaxAddedMs = 1_000L,
            observedMaxModifiedMs = 2_000L,
            observedMaxMediaId = 2L,
            scanTimeMs = 5_000L
        )
        var snapshot = store.snapshot()
        assertEquals(setOf(1L, 2L), snapshot.analyzedMediaIds)
        assertEquals(2_000L, snapshot.watermark.modifiedAfterMs)
        assertEquals(1_000L, snapshot.watermark.addedAfterMs)

        store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            analyzedMediaIds = listOf(3L),
            replaceAnalyzedMediaIds = false,
            observedMaxAddedMs = 1_000L,
            observedMaxModifiedMs = 3_000L,
            observedMaxMediaId = 3L,
            scanTimeMs = 6_000L
        )
        snapshot = store.snapshot()
        assertEquals(setOf(1L, 2L, 3L), snapshot.analyzedMediaIds)
        assertEquals(3_000L, snapshot.watermark.modifiedAfterMs)

        val reopened = FacePersonStore(file).snapshot()
        assertEquals(setOf(1L, 2L, 3L), reopened.analyzedMediaIds)
        assertEquals(3_000L, reopened.watermark.modifiedAfterMs)
    }

    @Test
    fun `自动合并高置信重复人物并保留名称手动归属外部照片与移出集合`() {
        val file = newFile()
        // 模拟旧版本阈值或历史扫描遗留的两组同一人（特征距离在高置信范围内）。
        val nearA = feature(hash = 0x2222L, fill = 40)
        val nearB = feature(hash = 0x2222L, fill = 76)
        val externalA = "content://com.example.provider/photo/merge-a.jpg"
        val externalB = "content://com.example.provider/photo/merge-b.jpg"
        writeLegacyStore(
            file,
            listOf(
                LegacyPerson(
                    id = 1L,
                    name = "妈妈",
                    mediaIds = listOf(1L, 2L),
                    manualIds = listOf(2L),
                    externalUris = listOf(externalA),
                    feature = nearA
                ),
                LegacyPerson(
                    id = 2L,
                    mediaIds = listOf(3L),
                    manualIds = listOf(3L),
                    externalUris = listOf(externalB),
                    feature = nearB
                )
            ),
            detached = setOf(99L)
        )
        val store = FacePersonStore(file)
        val result = store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = setOf(1L, 2L, 3L, 99L),
            scanTimeMs = 9_000L
        )

        assertEquals(1, result.mergedPersons)
        val snapshot = result.snapshot
        assertEquals(1, snapshot.persons.size)
        val merged = snapshot.persons.first()
        assertEquals(1L, merged.id)
        // 自定义名称优先保留，且较小 id 作为稳定人物 id。
        assertEquals("妈妈", merged.name)
        assertEquals(listOf(1L, 2L, 3L), merged.mediaIds)
        assertEquals(setOf(2L, 3L), merged.manualMediaIds)
        assertEquals(listOf(externalA, externalB), merged.externalMediaUris)
        // 代表特征合并（距离大于重复代表阈值），便于后续继续匹配同一人。
        assertEquals(2, merged.representatives.size)
        // 用户移出/禁自动分组集合不受合并影响。
        assertEquals(setOf(99L), snapshot.detachedMediaIds)

        val reopened = FacePersonStore(file).snapshot()
        assertEquals(1, reopened.persons.size)
        assertEquals("妈妈", reopened.persons.first().name)
        assertEquals(listOf(1L, 2L, 3L), reopened.persons.first().mediaIds)
    }

    @Test
    fun `手动排除冲突时不会自动合并重复人物组`() {
        val file = newFile()
        val nearA = feature(hash = 0x3333L, fill = 50)
        val nearB = feature(hash = 0x3333L, fill = 58)
        writeLegacyStore(
            file,
            listOf(
                LegacyPerson(
                    id = 1L,
                    mediaIds = listOf(1L),
                    excludedIds = listOf(2L),
                    feature = nearA
                ),
                LegacyPerson(
                    id = 2L,
                    mediaIds = listOf(2L),
                    feature = nearB
                )
            )
        )
        val store = FacePersonStore(file)
        val result = store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = setOf(1L, 2L),
            scanTimeMs = 9_000L
        )

        assertEquals(0, result.mergedPersons)
        assertEquals(2, result.snapshot.persons.size)
        assertTrue(result.snapshot.persons.first { it.id == 1L }.excludedMediaIds.contains(2L))
    }

    @Test
    fun `两个不同自定义名称的人物不会被自动合并`() {
        val file = newFile()
        writeLegacyStore(
            file,
            listOf(
                LegacyPerson(
                    id = 1L,
                    name = "妈妈",
                    mediaIds = listOf(1L),
                    feature = feature(hash = 0x4444L, fill = 60)
                ),
                LegacyPerson(
                    id = 2L,
                    name = "爸爸",
                    mediaIds = listOf(2L),
                    feature = feature(hash = 0x4444L, fill = 66)
                )
            )
        )
        val store = FacePersonStore(file)
        val result = store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = setOf(1L, 2L),
            scanTimeMs = 9_000L
        )

        assertEquals(0, result.mergedPersons)
        assertEquals(
            setOf("妈妈", "爸爸"),
            result.snapshot.persons.map { it.name }.toSet()
        )
    }

    @Test
    fun `低置信相似度不会自动合并不同人物`() {
        val file = newFile()
        writeLegacyStore(
            file,
            listOf(
                LegacyPerson(
                    id = 1L,
                    mediaIds = listOf(1L),
                    feature = feature(hash = 0x5555L, fill = 30)
                ),
                LegacyPerson(
                    id = 2L,
                    mediaIds = listOf(2L),
                    feature = feature(hash = 0x5555L, fill = 140)
                )
            )
        )
        val store = FacePersonStore(file)
        val result = store.mergeScan(
            observations = emptyList(),
            fullScan = false,
            existingMediaIds = setOf(1L, 2L),
            scanTimeMs = 9_000L
        )

        assertEquals(0, result.mergedPersons)
        assertEquals(2, result.snapshot.persons.size)
    }

    private data class LegacyPerson(
        val id: Long,
        val mediaIds: List<Long>,
        val name: String = "人物 $id",
        val manualIds: List<Long> = emptyList(),
        val excludedIds: List<Long> = emptyList(),
        val externalUris: List<String> = emptyList(),
        val feature: FaceFeature
    )

    /** 直接写入 v3 人物库 JSON，模拟旧版本阈值产生的重复人物组。 */
    private fun writeLegacyStore(
        file: File,
        persons: List<LegacyPerson>,
        detached: Set<Long> = emptySet()
    ) {
        fun jsonArrayOfLongs(values: Collection<Long>): JSONArray = JSONArray().apply {
            values.forEach { put(it) }
        }
        fun jsonArrayOfStrings(values: Collection<String>): JSONArray = JSONArray().apply {
            values.forEach { put(it) }
        }
        val personArray = JSONArray()
        val allMediaIds = LinkedHashSet<Long>()
        for (person in persons) {
            allMediaIds.addAll(person.mediaIds)
            personArray.put(
                JSONObject().apply {
                    put("id", person.id)
                    put("name", person.name)
                    put("mediaIds", jsonArrayOfLongs(person.mediaIds))
                    put("manualMediaIds", jsonArrayOfLongs(person.manualIds))
                    put("excludedMediaIds", jsonArrayOfLongs(person.excludedIds))
                    put("externalUris", jsonArrayOfStrings(person.externalUris))
                    put("representatives", JSONArray().apply {
                        put(
                            JSONObject().apply {
                                put("hash", person.feature.hash)
                                put(
                                    "embedding",
                                    Base64.getEncoder()
                                        .encodeToString(person.feature.embedding)
                                )
                                put("quality", person.feature.quality.toDouble())
                                put("sizePx", person.feature.sizePx)
                            }
                        )
                    })
                }
            )
        }
        val json = JSONObject().apply {
            put("version", FacePersonStore.VERSION)
            put("nextPersonId", (persons.maxOfOrNull { it.id } ?: 0L) + 1L)
            put("fullScanCompleted", true)
            put(
                "watermark",
                JSONObject().apply {
                    put("addedAfterMs", 1_000L)
                    put("modifiedAfterMs", 0L)
                    put("maxMediaId", 100L)
                    put("completedAtMs", 2_000L)
                }
            )
            put("analyzedMediaIds", jsonArrayOfLongs(allMediaIds))
            put("detachedMediaIds", jsonArrayOfLongs(detached))
            put("persons", personArray)
        }
        file.writeText(json.toString(), Charsets.UTF_8)
    }

    @Test
    fun `损坏的 JSON 不会崩溃并可被后续写入覆盖`() {
        val file = newFile()
        file.writeText("{not a valid json", Charsets.UTF_8)
        val store = FacePersonStore(file)
        assertTrue(store.snapshot().persons.isEmpty())

        val result = store.mergeScan(
            observations = listOf(ObservedFace(1L, faceA)),
            fullScan = true,
            existingMediaIds = setOf(1L),
            observedMaxAddedMs = 10L,
            observedMaxMediaId = 1L
        )
        assertEquals(1, result.snapshot.persons.size)
        assertTrue(FacePersonStore(file).snapshot().persons.isNotEmpty())
    }
}
