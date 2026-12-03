package com.lumacraft.shared.organize

import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.util.Base64

/**
 * 一次扫描中检测到的一张人脸。
 *
 * @param mediaId MediaStore 图片 id
 * @param feature 人脸轻量特征
 */
data class ObservedFace(
    val mediaId: Long,
    val feature: FaceFeature
)

/**
 * 持久化人物（不可变快照，供 UI / 整理结果使用）。
 *
 * - [id] 稳定不变，重命名不会改变；
 * - [name] 默认“人物 1/2…”，可重命名并持久化；
 * - [mediaIds] 当前归入该人物的照片；
 * - [manualMediaIds] 用户手动改派到该人物的照片，后续扫描不能覆盖；
 * - [excludedMediaIds] 用户从该人物移出的照片，后续自动匹配不能再加入该人物；
 * - [representatives] 代表特征，用于跨照片匹配。
 */
data class FacePerson(
    val id: Long,
    val name: String,
    val mediaIds: List<Long>,
    val manualMediaIds: Set<Long>,
    val excludedMediaIds: Set<Long>,
    val representatives: List<FaceFeature>,
    /** 通过系统文件选择器加入、持久化 URI 权限的外部照片（不属于 MediaStore 扫描范围）。 */
    val externalMediaUris: List<String> = emptyList()
) {
    val photoCount: Int get() = mediaIds.size + externalMediaUris.size
    val coverMediaId: Long? get() = mediaIds.firstOrNull()
    val coverExternalUri: String? get() = externalMediaUris.firstOrNull()
}

/** 增量扫描水位：上次分析到的 DATE_ADDED / DATE_MODIFIED 与图片 _ID。 */
data class FaceScanWatermark(
    val addedAfterMs: Long = 0L,
    val modifiedAfterMs: Long = 0L,
    val maxMediaId: Long = 0L,
    val completedAtMs: Long = 0L
) {
    val hasValue: Boolean
        get() = addedAfterMs > 0L || modifiedAfterMs > 0L || maxMediaId > 0L
}

/** 人物库完整快照。 */
data class FacePersonSnapshot(
    val persons: List<FacePerson> = emptyList(),
    val watermark: FaceScanWatermark = FaceScanWatermark(),
    val fullScanCompleted: Boolean = false,
    /** 已分析过的 MediaStore 图片 id（用于识别增量水位/媒体变更是否可靠）。 */
    val analyzedMediaIds: Set<Long> = emptySet(),
    /** 用户手动移出人物、禁止自动分组的照片 id。 */
    val detachedMediaIds: Set<Long> = emptySet()
)

/** 一次扫描合并的统计结果。 */
data class FaceMergeResult(
    val snapshot: FacePersonSnapshot,
    val createdPersons: Int,
    val matchedFaces: Int,
    val ignoredFaces: Int,
    /** 本次扫描结束后自动合并的高置信重复人物组数量。 */
    val mergedPersons: Int = 0
)

/**
 * 人物小类持久化存储。
 *
 * 设计要点：
 * - JSON 文件放在调用方提供的 filesDir 下（默认见 [FILE_NAME]），带版本号；
 * - 写入采用“临时文件 + rename”的原子替换，避免进程中断留下半截 JSON；
 * - 所有公开方法 synchronized，进程内同一路径通过 [forFile] 共享实例，
 *   防止整理页与人物详情页各持一份缓存互相覆盖；
 * - 不引用 android.*，JSON 读写、重命名、改派、水位合并均可在 JVM 单测中验证。
 *
 * 手动改派语义：
 * - 照片被手动移动到人物 B 后，B.manualMediaIds 记录该照片，后续扫描不会自动改派；
 * - 原人物 A.excludedMediaIds 记录该照片，即使 A 的代表特征匹配也不会再加回 A；
 * - 用户“移出人物”只影响该人物，其他人物仍可能包含这张照片（合影里有多张脸）。
 */
class FacePersonStore(private val file: File) {

    private class MutablePerson(
        val id: Long,
        var name: String,
        val mediaIds: LinkedHashSet<Long> = LinkedHashSet(),
        val manualMediaIds: LinkedHashSet<Long> = LinkedHashSet(),
        val excludedMediaIds: LinkedHashSet<Long> = LinkedHashSet(),
        val representatives: MutableList<FaceFeature> = ArrayList(),
        val externalUris: LinkedHashSet<String> = LinkedHashSet()
    )

    private var loaded = false
    private var nextPersonId = 1L
    private val persons = ArrayList<MutablePerson>()
    private var watermark = FaceScanWatermark()
    private var fullScanCompleted = false
    private val analyzedMediaIds = LinkedHashSet<Long>()
    private val detachedMediaIds = LinkedHashSet<Long>()

    /** 返回当前内存快照（首次调用会从磁盘加载）。 */
    @Synchronized
    fun snapshot(): FacePersonSnapshot {
        ensureLoaded()
        return buildSnapshotLocked()
    }

    /** 当前已知的所有 mediaId（含手动/排除记录），用于增量扫描时校验媒体是否仍存在。 */
    @Synchronized
    fun allKnownMediaIds(): Set<Long> {
        ensureLoaded()
        val result = HashSet<Long>()
        for (person in persons) {
            result.addAll(person.mediaIds)
            result.addAll(person.manualMediaIds)
            result.addAll(person.excludedMediaIds)
        }
        result.addAll(detachedMediaIds)
        return result
    }

    /** 当前已分析过的 MediaStore 图片 id 快照。 */
    @Synchronized
    fun analyzedMediaIds(): Set<Long> {
        ensureLoaded()
        return LinkedHashSet(analyzedMediaIds)
    }

    /**
     * 合并一次扫描结果。
     *
     * @param observations 扫描检测到的人脸（顺序会影响新建人物的编号，按媒体顺序传入即可）；
     * @param fullScan true = 完整扫描：清空算法自动加入的成员并用本次观测重建，保留名称、
     *                 手动指定成员与外部照片，从而清掉旧的误分组。false = 增量扫描，只追加新照片；
     * @param existingMediaIds 扫描时仍存在的 mediaId 集合；传入后会移除已删除媒体的成员/改派记录。
     * @param analyzedMediaIds 本次已分析的图片 id；用于增量变更可靠性检测。
     * @param replaceAnalyzedMediaIds true = 用本次集合替换（完整扫描），false = 累加（增量）。
     * @param observedMaxAddedMs 本次扫描到的最大 DATE_ADDED（增量水位只增不减）；
     * @param observedMaxModifiedMs 本次扫描到的最大 DATE_MODIFIED；
     * @param observedMaxMediaId 本次扫描到的最大 _ID。
     */
    @Synchronized
    fun mergeScan(
        observations: List<ObservedFace>,
        fullScan: Boolean,
        existingMediaIds: Set<Long>? = null,
        analyzedMediaIds: Collection<Long> = emptyList(),
        replaceAnalyzedMediaIds: Boolean = false,
        observedMaxAddedMs: Long = 0L,
        observedMaxModifiedMs: Long = 0L,
        observedMaxMediaId: Long = 0L,
        scanTimeMs: Long = System.currentTimeMillis()
    ): FaceMergeResult {
        ensureLoaded()
        if (replaceAnalyzedMediaIds) {
            this.analyzedMediaIds.clear()
        }
        for (id in analyzedMediaIds) {
            if (id > 0L) this.analyzedMediaIds.add(id)
        }
        trimAnalyzedMediaIdsLocked()
        if (existingMediaIds != null) {
            pruneMissingMediaLocked(existingMediaIds)
        }
        if (fullScan) {
            // 完整扫描重建自动成员：先清空算法加入的成员，再由本次观测重新匹配；
            // 这样旧的误分组（聊天记录/贴纸）不会永久残留。手动指定成员与外部照片
            // 不在 mediaIds 自动集合中，会被保留；名称与代表特征也保留。
            for (person in persons) {
                person.mediaIds.retainAll(person.manualMediaIds)
            }
            fullScanCompleted = true
        }

        // 手动指定的照片完全由用户控制，任何自动匹配都不能覆盖。
        val manualMediaIds = HashSet<Long>()
        for (person in persons) manualMediaIds.addAll(person.manualMediaIds)

        var created = 0
        var matched = 0
        var ignored = 0
        val limited = if (observations.size > MAX_OBSERVATIONS) {
            observations.subList(0, MAX_OBSERVATIONS)
        } else {
            observations
        }
        for (observation in limited) {
            val mediaId = observation.mediaId
            val feature = observation.feature
            if (mediaId <= 0L) {
                ignored++
                continue
            }
            if (existingMediaIds != null && mediaId !in existingMediaIds) {
                ignored++
                continue
            }
            if (!feature.quality.isFinite() || feature.quality < MIN_FEATURE_QUALITY) {
                ignored++
                continue
            }
            if (mediaId in manualMediaIds) {
                ignored++
                continue
            }
            // 用户明确“移出人物”的照片保持未分组，不再自动创建新人或加入其他人物。
            if (mediaId in detachedMediaIds) {
                ignored++
                continue
            }
            val best = findBestPersonLocked(mediaId, feature)
            if (best != null) {
                val person = best.first
                if (person.mediaIds.size < MAX_MEDIA_IDS_PER_PERSON ||
                    mediaId in person.mediaIds
                ) {
                    person.mediaIds.add(mediaId)
                    maybeAddRepresentativeLocked(person, feature)
                    matched++
                } else {
                    ignored++
                }
            } else if (persons.size < MAX_PERSONS) {
                val newPerson = MutablePerson(
                    id = nextPersonId++,
                    name = defaultNameForId(nextPersonId - 1)
                )
                newPerson.mediaIds.add(mediaId)
                newPerson.representatives.add(feature)
                persons.add(newPerson)
                created++
            } else {
                ignored++
            }
        }

        pruneEmptyPersonsLocked()
        // 阈值调整/历史扫描可能把同一人拆成多组；在每次合并扫描结束时做一次
        // 高置信自动合并，保留名称、手动归属、排除集与外部照片。
        val mergedPersons = autoMergeDuplicatePersonsLocked()
        watermark = FaceScanWatermark(
            addedAfterMs = maxOf(watermark.addedAfterMs, observedMaxAddedMs.coerceAtLeast(0L)),
            modifiedAfterMs = maxOf(
                watermark.modifiedAfterMs,
                observedMaxModifiedMs.coerceAtLeast(0L)
            ),
            maxMediaId = maxOf(watermark.maxMediaId, observedMaxMediaId.coerceAtLeast(0L)),
            completedAtMs = if (scanTimeMs > 0L) scanTimeMs else watermark.completedAtMs
        )
        persistLocked()
        return FaceMergeResult(
            snapshot = buildSnapshotLocked(),
            createdPersons = created,
            matchedFaces = matched,
            ignoredFaces = ignored,
            mergedPersons = mergedPersons
        )
    }

    /** 重命名人物；空白名称或人物不存在返回 false。成功后立即原子写入。 */
    @Synchronized
    fun rename(personId: Long, newName: String): Boolean {
        ensureLoaded()
        val person = persons.firstOrNull { it.id == personId } ?: return false
        val safeName = sanitizeName(newName) ?: return false
        if (person.name == safeName) return true
        val oldName = person.name
        person.name = safeName
        if (!persistLocked()) {
            person.name = oldName
            return false
        }
        return true
    }

    /**
     * 把照片手动移动到另一个人物。
     * 原人物会记录 excluded，目标人物记录 manual；后续扫描不会覆盖。
     */
    @Synchronized
    fun moveMedia(
        mediaIds: Collection<Long>,
        fromPersonId: Long,
        toPersonId: Long
    ): Boolean {
        ensureLoaded()
        val ids = mediaIds.asSequence().filter { it > 0L }.distinct().toList()
        if (ids.isEmpty()) return false
        val target = persons.firstOrNull { it.id == toPersonId } ?: return false
        val source = if (fromPersonId > 0L) {
            persons.firstOrNull { it.id == fromPersonId } ?: return false
        } else {
            null
        }
        if (source != null && source.id != target.id) {
            for (id in ids) {
                source.mediaIds.remove(id)
                source.manualMediaIds.remove(id)
                addExcludedLocked(source, id)
            }
        }
        for (id in ids) {
            if (target.mediaIds.size >= MAX_MEDIA_IDS_PER_PERSON && id !in target.mediaIds) {
                continue
            }
            detachedMediaIds.remove(id)
            target.mediaIds.add(id)
            target.manualMediaIds.add(id)
            target.excludedMediaIds.remove(id)
        }
        pruneEmptyPersonsLocked()
        return persistLocked()
    }

    /** 把照片移出人物（不加入其他人物），并记录排除，避免后续扫描自动加回。 */
    @Synchronized
    fun removeMedia(mediaIds: Collection<Long>, personId: Long): Boolean {
        ensureLoaded()
        val person = persons.firstOrNull { it.id == personId } ?: return false
        val ids = mediaIds.asSequence().filter { it > 0L }.distinct().toList()
        if (ids.isEmpty()) return false
        for (id in ids) {
            person.mediaIds.remove(id)
            person.manualMediaIds.remove(id)
            addExcludedLocked(person, id)
            if (detachedMediaIds.size < MAX_DETACHED_MEDIA_IDS ||
                id in detachedMediaIds
            ) {
                detachedMediaIds.add(id)
            }
        }
        pruneEmptyPersonsLocked()
        return persistLocked()
    }

    /**
     * 新建人物并把照片移入；用于“移动到新人物”。
     * 新人物没有人脸代表特征，后续自动匹配不会把相似新人脸加入，需再次手动移动。
     *
     * [externalMediaUris] 为通过系统文件选择器加入、不在 MediaStore 扫描范围的外部照片。
     */
    @Synchronized
    fun createPersonWithMedia(
        mediaIds: Collection<Long>,
        fromPersonId: Long,
        name: String? = null,
        externalMediaUris: Collection<String> = emptyList()
    ): FacePerson? {
        ensureLoaded()
        if (persons.size >= MAX_PERSONS) return null
        val ids = mediaIds.asSequence().filter { it > 0L }.distinct().toList()
        val externalUris = sanitizeExternalUris(externalMediaUris)
        if (ids.isEmpty() && externalUris.isEmpty()) return null
        val source = if (fromPersonId > 0L) {
            persons.firstOrNull { it.id == fromPersonId } ?: return null
        } else {
            null
        }
        val id = nextPersonId++
        val safeName = sanitizeName(name) ?: defaultNameForId(id)
        val created = MutablePerson(id = id, name = safeName)
        for (mediaId in ids) {
            detachedMediaIds.remove(mediaId)
            created.mediaIds.add(mediaId)
            created.manualMediaIds.add(mediaId)
        }
        created.externalUris.addAll(externalUris)
        if (source != null) {
            for (mediaId in ids) {
                source.mediaIds.remove(mediaId)
                source.manualMediaIds.remove(mediaId)
                addExcludedLocked(source, mediaId)
            }
        }
        // 外部照片同一时间只归属一个人物，避免多组重复。
        for (person in persons) {
            person.externalUris.removeAll(externalUris)
        }
        persons.add(created)
        pruneEmptyPersonsLocked()
        if (!persistLocked()) return null
        return buildPersonLocked(created)
    }

    /** 把外部照片加入人物（系统文件选择器持久化 URI 后调用）。 */
    @Synchronized
    fun addExternalMedia(personId: Long, uris: Collection<String>): Boolean {
        ensureLoaded()
        val target = persons.firstOrNull { it.id == personId } ?: return false
        val safeUris = sanitizeExternalUris(uris)
        if (safeUris.isEmpty()) return false
        for (person in persons) {
            if (person.id != target.id) person.externalUris.removeAll(safeUris)
        }
        for (uri in safeUris) {
            if (target.externalUris.size < MAX_EXTERNAL_URIS_PER_PERSON ||
                uri in target.externalUris
            ) {
                target.externalUris.add(uri)
            }
        }
        return persistLocked()
    }

    /** 把外部照片手动移动到另一个持久人物。 */
    @Synchronized
    fun moveExternalMedia(
        uris: Collection<String>,
        fromPersonId: Long,
        toPersonId: Long
    ): Boolean {
        ensureLoaded()
        val safeUris = sanitizeExternalUris(uris)
        if (safeUris.isEmpty()) return false
        val target = persons.firstOrNull { it.id == toPersonId } ?: return false
        val source = if (fromPersonId > 0L) {
            persons.firstOrNull { it.id == fromPersonId } ?: return false
        } else {
            null
        }
        if (source != null && source.id != target.id) {
            source.externalUris.removeAll(safeUris)
        }
        for (person in persons) {
            if (person.id != target.id) person.externalUris.removeAll(safeUris)
        }
        for (uri in safeUris) {
            if (target.externalUris.size < MAX_EXTERNAL_URIS_PER_PERSON ||
                uri in target.externalUris
            ) {
                target.externalUris.add(uri)
            }
        }
        pruneEmptyPersonsLocked()
        return persistLocked()
    }

    /** 把外部照片移出人物；外部照片不会参与自动扫描，因此无需排除集。 */
    @Synchronized
    fun removeExternalMedia(uris: Collection<String>, personId: Long): Boolean {
        ensureLoaded()
        val person = persons.firstOrNull { it.id == personId } ?: return false
        val safeUris = sanitizeExternalUris(uris)
        if (safeUris.isEmpty()) return false
        person.externalUris.removeAll(safeUris)
        pruneEmptyPersonsLocked()
        return persistLocked()
    }

    // ---------------------------------------------------------------------
    // 匹配 / 清理
    // ---------------------------------------------------------------------

    private fun findBestPersonLocked(
        mediaId: Long,
        feature: FaceFeature
    ): Pair<MutablePerson, Float>? {
        var best: MutablePerson? = null
        var bestDistance = Float.MAX_VALUE
        for (person in persons) {
            if (mediaId in person.excludedMediaIds) continue
            for (representative in person.representatives) {
                // 先用 dHash 硬门槛过滤，绝大多数候选只做一次 bitCount。
                if (FaceMatcher.hammingDistance(representative.hash, feature.hash) >
                    FaceMatcher.MAX_HASH_DISTANCE
                ) {
                    continue
                }
                val distance = FaceMatcher.distance(representative, feature)
                if (distance < bestDistance) {
                    bestDistance = distance
                    best = person
                }
            }
        }
        return if (best != null && FaceMatcher.isAcceptableDistance(bestDistance)) {
            best to bestDistance
        } else {
            null
        }
    }

    private fun maybeAddRepresentativeLocked(
        person: MutablePerson,
        feature: FaceFeature,
        minQuality: Float = MIN_REP_QUALITY
    ) {
        if (feature.quality < minQuality) return
        // 与已有代表过于接近时不重复添加，保持代表特征多样性。
        for (representative in person.representatives) {
            if (FaceMatcher.distance(representative, feature) < REP_DUPLICATE_DISTANCE) return
        }
        if (person.representatives.size < MAX_REPRESENTATIVES) {
            person.representatives.add(feature)
            return
        }
        var worstIndex = -1
        var worstQuality = Float.MAX_VALUE
        for (index in person.representatives.indices) {
            val quality = person.representatives[index].quality
            if (quality < worstQuality) {
                worstQuality = quality
                worstIndex = index
            }
        }
        if (worstIndex >= 0 && feature.quality > worstQuality) {
            person.representatives[worstIndex] = feature
        }
    }

    /**
     * 高置信自动合并重复人物组。
     *
     * 触发条件（全部满足才合并）：
     * - 两组都有人脸代表特征（手动新建、没有代表特征的人物不自动合并）；
     * - 至少一对代表特征距离 <= [AUTO_MERGE_MAX_DISTANCE]，且 dHash/embedding 均通过更严格的硬门槛；
     * - 一组明确排除的照片不在另一组成员中（排除冲突时不合并，尊重用户移出操作）；
     * - 两组都已重命名且名称不同时不合并（无法同时保留两个自定义名称）；
     * - 合并后的成员/排除集/外部照片不超过持久化上限。
     *
     * 合并时保留目标人物的名称（优先自定义名称，其次较小 id），成员、手动归属、
     * 排除集与外部照片取并集，代表特征合并去重。返回成功合并的组数。
     */
    private fun autoMergeDuplicatePersonsLocked(): Int {
        if (persons.size < 2) return 0
        var merged = 0
        var changed = true
        while (changed) {
            changed = false
            val ordered = persons.sortedBy { it.id }
            mergeLoop@ for (i in ordered.indices) {
                val first = ordered[i]
                if (first !in persons) continue
                for (j in i + 1 until ordered.size) {
                    val second = ordered[j]
                    if (second !in persons) continue
                    val target = autoMergeTargetLocked(first, second) ?: continue
                    val source = if (target === first) second else first
                    mergePersonLocked(target, source)
                    persons.remove(source)
                    merged++
                    changed = true
                    break@mergeLoop
                }
            }
        }
        return merged
    }

    /** 判断两组是否满足高置信合并条件；满足时返回应保留的目标人物。 */
    private fun autoMergeTargetLocked(
        first: MutablePerson,
        second: MutablePerson
    ): MutablePerson? {
        if (first.representatives.isEmpty() || second.representatives.isEmpty()) return null
        if (!hasHighConfidenceMatchLocked(first, second)) return null
        // 用户明确从 A 移出的照片如果属于 B，合并会把该照片带回 A，必须跳过。
        if (first.excludedMediaIds.any { it in second.mediaIds } ||
            second.excludedMediaIds.any { it in first.mediaIds }
        ) {
            return null
        }
        val unionMedia = unionSize(first.mediaIds, second.mediaIds)
        if (unionMedia > MAX_MEDIA_IDS_PER_PERSON) return null
        val unionExcluded = unionSize(first.excludedMediaIds, second.excludedMediaIds)
        if (unionExcluded > MAX_EXCLUDED_IDS_PER_PERSON) return null
        val unionExternal = unionSize(first.externalUris, second.externalUris)
        if (unionExternal > MAX_EXTERNAL_URIS_PER_PERSON) return null

        val firstCustom = first.name != defaultNameForId(first.id)
        val secondCustom = second.name != defaultNameForId(second.id)
        return when {
            firstCustom && secondCustom && first.name != second.name -> null
            firstCustom -> first
            secondCustom -> second
            first.id <= second.id -> first
            else -> second
        }
    }

    private fun hasHighConfidenceMatchLocked(
        first: MutablePerson,
        second: MutablePerson
    ): Boolean {
        for (a in first.representatives) {
            for (b in second.representatives) {
                if (FaceMatcher.hammingDistance(a.hash, b.hash) >
                    AUTO_MERGE_MAX_HASH_DISTANCE
                ) {
                    continue
                }
                if (FaceMatcher.embeddingDistance(a.embedding, b.embedding) >
                    AUTO_MERGE_MAX_EMBEDDING_DISTANCE
                ) {
                    continue
                }
                if (FaceMatcher.distance(a, b) <= AUTO_MERGE_MAX_DISTANCE) return true
            }
        }
        return false
    }

    private fun mergePersonLocked(target: MutablePerson, source: MutablePerson) {
        target.mediaIds.addAll(source.mediaIds)
        target.manualMediaIds.addAll(source.manualMediaIds)
        target.excludedMediaIds.addAll(source.excludedMediaIds)
        for (uri in source.externalUris) {
            if (target.externalUris.size < MAX_EXTERNAL_URIS_PER_PERSON ||
                uri in target.externalUris
            ) {
                target.externalUris.add(uri)
            }
        }
        // 代表特征全部尝试并入；低质量代表也保留，避免合并后丢失唯一可匹配特征。
        for (feature in source.representatives) {
            maybeAddRepresentativeLocked(target, feature, minQuality = 0f)
        }
    }

    private fun unionSize(first: Collection<Any?>, second: Collection<Any?>): Int {
        val union = HashSet<Any?>(first.size + second.size)
        union.addAll(first)
        union.addAll(second)
        return union.size
    }

    private fun addExcludedLocked(person: MutablePerson, mediaId: Long) {
        if (person.excludedMediaIds.size < MAX_EXCLUDED_IDS_PER_PERSON ||
            mediaId in person.excludedMediaIds
        ) {
            person.excludedMediaIds.add(mediaId)
        }
    }

    private fun pruneMissingMediaLocked(existingMediaIds: Set<Long>) {
        for (person in persons) {
            person.mediaIds.retainAll(existingMediaIds)
            person.manualMediaIds.retainAll(existingMediaIds)
            person.excludedMediaIds.retainAll(existingMediaIds)
            // 手动记录必须仍是该人物成员，避免损坏 JSON 造成“幽灵手动项”。
            person.manualMediaIds.retainAll(person.mediaIds)
        }
        detachedMediaIds.retainAll(existingMediaIds)
        pruneEmptyPersonsLocked()
    }

    /**
     * 删除空人物（既没有 MediaStore 照片，也没有外部照片）。
     * 注意：完整扫描重建期间不能提前调用，
     * 否则只有自动成员的人物会在重新匹配前被删掉，丢失代表特征。
     */
    private fun pruneEmptyPersonsLocked() {
        persons.removeAll { it.mediaIds.isEmpty() && it.externalUris.isEmpty() }
    }

    private fun trimAnalyzedMediaIdsLocked() {
        while (analyzedMediaIds.size > MAX_ANALYZED_MEDIA_IDS) {
            val iterator = analyzedMediaIds.iterator()
            if (!iterator.hasNext()) break
            iterator.next()
            iterator.remove()
        }
    }

    // ---------------------------------------------------------------------
    // 快照 / JSON
    // ---------------------------------------------------------------------

    private fun buildSnapshotLocked(): FacePersonSnapshot = FacePersonSnapshot(
        persons = persons.sortedBy { it.id }.map(::buildPersonLocked),
        watermark = watermark,
        fullScanCompleted = fullScanCompleted,
        analyzedMediaIds = LinkedHashSet(analyzedMediaIds),
        detachedMediaIds = LinkedHashSet(detachedMediaIds)
    )

    private fun buildPersonLocked(person: MutablePerson): FacePerson = FacePerson(
        id = person.id,
        name = person.name,
        mediaIds = person.mediaIds.toList(),
        manualMediaIds = LinkedHashSet(person.manualMediaIds),
        excludedMediaIds = LinkedHashSet(person.excludedMediaIds),
        representatives = ArrayList(person.representatives),
        externalMediaUris = person.externalUris.toList()
    )

    private fun defaultNameForId(id: Long): String = "人物 $id"

    private fun sanitizeName(raw: String?): String? {
        if (raw == null) return null
        val cleaned = raw
            .replace('\n', ' ')
            .replace('\r', ' ')
            .trim()
            .take(MAX_NAME_LENGTH)
        return cleaned.ifBlank { null }
    }

    private fun sanitizeExternalUris(raw: Collection<String>): List<String> =
        raw.asSequence()
            .map { it.trim() }
            .filter { it.isNotEmpty() && it.length <= MAX_EXTERNAL_URI_LENGTH }
            .distinct()
            .take(MAX_EXTERNAL_URIS_PER_PERSON)
            .toList()

    private fun ensureLoaded() {
        if (loaded) return
        loaded = true
        try {
            if (!file.isFile || file.length() <= 0L || file.length() > MAX_JSON_CHARS) return
            val json = JSONObject(file.readText(Charsets.UTF_8))
            // 兼容旧版本（v1 没有 externalUris / modifiedAfterMs / analyzedMediaIds）。
            val version = json.optInt("version", -1)
            if (version !in 1..VERSION) return
            fullScanCompleted = json.optBoolean("fullScanCompleted", false)
            watermark = json.optJSONObject("watermark")?.let { parseWatermark(it) }
                ?: FaceScanWatermark()
            val analyzed = parseIdArray(
                json.optJSONArray("analyzedMediaIds"),
                MAX_ANALYZED_MEDIA_IDS
            )
            analyzedMediaIds.addAll(analyzed)
            val detached = parseIdArray(
                json.optJSONArray("detachedMediaIds"),
                MAX_DETACHED_MEDIA_IDS
            )
            detachedMediaIds.addAll(detached)
            val array = json.optJSONArray("persons") ?: return
            val count = minOf(array.length(), MAX_PERSONS)
            var maxId = 0L
            for (index in 0 until count) {
                val person = parsePerson(array.optJSONObject(index) ?: continue) ?: continue
                if (persons.any { it.id == person.id }) continue
                persons.add(person)
                if (person.id > maxId) maxId = person.id
            }
            nextPersonId = maxOf(
                json.optLong("nextPersonId", 1L),
                maxId + 1L,
                1L
            )
        } catch (e: Exception) {
            // 文件损坏/被截断：保留空人物库，下一次写入会覆盖为合法 JSON。
            persons.clear()
            analyzedMediaIds.clear()
            detachedMediaIds.clear()
            watermark = FaceScanWatermark()
            fullScanCompleted = false
            nextPersonId = 1L
        }
    }

    private fun parseWatermark(json: JSONObject): FaceScanWatermark = FaceScanWatermark(
        addedAfterMs = json.optLong("addedAfterMs", 0L).coerceAtLeast(0L),
        modifiedAfterMs = json.optLong("modifiedAfterMs", 0L).coerceAtLeast(0L),
        maxMediaId = json.optLong("maxMediaId", 0L).coerceAtLeast(0L),
        completedAtMs = json.optLong("completedAtMs", 0L).coerceAtLeast(0L)
    )

    private fun parsePerson(json: JSONObject?): MutablePerson? {
        if (json == null) return null
        val id = json.optLong("id", -1L)
        if (id <= 0L) return null
        val name = sanitizeName(json.optString("name", "")) ?: defaultNameForId(id)
        val person = MutablePerson(id = id, name = name)
        val mediaIds = parseIdArray(json.optJSONArray("mediaIds"), MAX_MEDIA_IDS_PER_PERSON)
        val manualIds = parseIdArray(json.optJSONArray("manualMediaIds"), MAX_MEDIA_IDS_PER_PERSON)
        val excludedIds = parseIdArray(
            json.optJSONArray("excludedMediaIds"),
            MAX_EXCLUDED_IDS_PER_PERSON
        )
        person.mediaIds.addAll(mediaIds)
        for (mediaId in manualIds) {
            if (mediaId in person.mediaIds) person.manualMediaIds.add(mediaId)
        }
        person.excludedMediaIds.addAll(excludedIds)
        person.externalUris.addAll(
            parseStringArray(json.optJSONArray("externalUris"), MAX_EXTERNAL_URIS_PER_PERSON)
        )
        val reps = json.optJSONArray("representatives") ?: return person
        val repCount = minOf(reps.length(), MAX_REPRESENTATIVES)
        for (index in 0 until repCount) {
            val obj = reps.optJSONObject(index) ?: continue
            val hash = obj.optLong("hash", 0L)
            val encoded = obj.optString("embedding", "")
            if (encoded.isBlank()) continue
            val embedding = try {
                Base64.getDecoder().decode(encoded)
            } catch (e: Exception) {
                continue
            }
            if (embedding.size != FaceMatcher.EMBEDDING_SIZE) continue
            val quality = obj.optDouble("quality", 0.0)
                .let { if (it.isFinite()) it.toFloat().coerceIn(0f, 1f) else 0f }
            val sizePx = obj.optInt("sizePx", 0).coerceAtLeast(0)
            person.representatives.add(FaceFeature(hash, embedding, quality, sizePx))
        }
        return person
    }

    private fun parseStringArray(array: JSONArray?, limit: Int): List<String> {
        if (array == null) return emptyList()
        val result = ArrayList<String>(minOf(array.length(), limit))
        val count = minOf(array.length(), limit)
        for (index in 0 until count) {
            val value = array.optString(index, "").trim()
            if (value.isNotEmpty() && value.length <= MAX_EXTERNAL_URI_LENGTH) {
                result.add(value)
            }
        }
        return result
    }

    private fun parseIdArray(array: JSONArray?, limit: Int): List<Long> {
        if (array == null) return emptyList()
        val result = ArrayList<Long>(minOf(array.length(), limit))
        val count = minOf(array.length(), limit)
        for (index in 0 until count) {
            val id = array.optLong(index, -1L)
            if (id > 0L) result.add(id)
        }
        return result
    }

    private fun serializeLocked(): JSONObject = JSONObject().apply {
        put("version", VERSION)
        put("nextPersonId", nextPersonId)
        put("fullScanCompleted", fullScanCompleted)
        put("watermark", JSONObject().apply {
            put("addedAfterMs", watermark.addedAfterMs)
            put("modifiedAfterMs", watermark.modifiedAfterMs)
            put("maxMediaId", watermark.maxMediaId)
            put("completedAtMs", watermark.completedAtMs)
        })
        put("analyzedMediaIds", analyzedMediaIds.toJsonArray())
        put("detachedMediaIds", detachedMediaIds.toJsonArray())
        put("persons", JSONArray().apply {
            for (person in persons.sortedBy { it.id }) {
                put(JSONObject().apply {
                    put("id", person.id)
                    put("name", person.name)
                    put("mediaIds", person.mediaIds.toJsonArray())
                    put("manualMediaIds", person.manualMediaIds.toJsonArray())
                    put("excludedMediaIds", person.excludedMediaIds.toJsonArray())
                    put("externalUris", JSONArray().apply {
                        for (uri in person.externalUris) put(uri)
                    })
                    put("representatives", JSONArray().apply {
                        for (feature in person.representatives) {
                            put(JSONObject().apply {
                                put("hash", feature.hash)
                                put("embedding", Base64.getEncoder().encodeToString(feature.embedding))
                                put("quality", feature.quality.toDouble())
                                put("sizePx", feature.sizePx)
                            })
                        }
                    })
                })
            }
        })
    }

    private fun Collection<Long>.toJsonArray(): JSONArray = JSONArray().apply {
        for (id in this@toJsonArray) put(id)
    }

    private fun persistLocked(): Boolean {
        return try {
            val parent = file.parentFile
            if (parent != null && !parent.exists() && !parent.mkdirs()) return false
            val json = serializeLocked().toString()
            if (json.length > MAX_JSON_CHARS) return false
            val temp = File(parent, "${file.name}.${System.nanoTime()}.tmp")
            temp.writeText(json, Charsets.UTF_8)
            if (!temp.renameTo(file)) {
                // Windows/部分文件系统不支持覆盖式 rename；先删目标再重试。
                file.delete()
                if (!temp.renameTo(file)) {
                    temp.delete()
                    return false
                }
            }
            true
        } catch (e: Exception) {
            false
        }
    }

    companion object {
        const val VERSION = 3
        const val FILE_NAME = "face_people.json"

        /** 人物数量上限：避免陌生场景里每张脸都新建一个人物。 */
        const val MAX_PERSONS = 100
        const val MAX_REPRESENTATIVES = 12
        const val MAX_MEDIA_IDS_PER_PERSON = 5_000
        const val MAX_EXCLUDED_IDS_PER_PERSON = 10_000
        const val MAX_EXTERNAL_URIS_PER_PERSON = 300
        const val MAX_EXTERNAL_URI_LENGTH = 4_096
        const val MAX_ANALYZED_MEDIA_IDS = 60_000
        const val MAX_DETACHED_MEDIA_IDS = 20_000
        const val MAX_OBSERVATIONS = 50_000
        const val MAX_NAME_LENGTH = 40
        const val MIN_FEATURE_QUALITY = 0.10f
        const val MIN_REP_QUALITY = 0.16f
        const val REP_DUPLICATE_DISTANCE = 0.06f
        /** 自动合并重复人物组要求的高置信距离（比常规匹配更严格）。 */
        const val AUTO_MERGE_MAX_DISTANCE = 0.18f
        const val AUTO_MERGE_MAX_HASH_DISTANCE = 15
        const val AUTO_MERGE_MAX_EMBEDDING_DISTANCE = 0.32f
        const val MAX_JSON_CHARS = 16 * 1024 * 1024

        private val instances = HashMap<String, FacePersonStore>()

        /**
         * 进程内按文件路径共享实例，保证整理页和人物详情页操作的是同一份数据。
         */
        @JvmStatic
        fun forFile(file: File): FacePersonStore = synchronized(instances) {
            val key = try {
                file.canonicalPath
            } catch (e: Exception) {
                file.absolutePath
            }
            instances.getOrPut(key) { FacePersonStore(file) }
        }
    }
}
