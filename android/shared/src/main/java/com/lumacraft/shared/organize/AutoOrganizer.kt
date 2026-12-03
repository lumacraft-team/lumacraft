package com.lumacraft.shared.organize

import android.content.Context
import android.net.Uri
import android.util.Log
import com.lumacraft.shared.media.MediaPermissions
import com.lumacraft.shared.media.MediaStoreRepository
import com.lumacraft.shared.organize.OrganizerProgress.Phase
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** 整理进度事件。UI 需要自行切回主线程再刷新界面。 */
data class OrganizerProgress(
    val phase: Phase,
    val processed: Int,
    val total: Int,
    val message: String = ""
) {
    enum class Phase {
        QUERYING,
        ANALYZING,
        GROUPING,
        SAVING,
        DONE,
        CACHED
    }
}

/**
 * 自动整理编排器：扫描 MediaStore → 缩略图分析（dHash/模糊/分类）→ 重复分组 + 事件聚类
 * → 智能相册/清理建议 → JSON 缓存。
 *
 * 性能与鲁棒性：
 * - 分批查询（[BATCH_SIZE] 条/页），避免一次性 Cursor 全量加载；
 * - 每个图片/每批查询之间检查协程取消，UI 返回时立即停止；
 * - 只分析前 [maxAnalyzedImages] 张图片，避免低端机扫描过久；缩略图逐张处理并立即回收；
 * - 单张图片分析失败只跳过该张，不影响整体；
 * - 查询超时返回已拿到的部分结果，而不是无限等待；
 * - 缓存读取失败/版本不符时自动重扫。
 */
class AutoOrganizer(
    context: Context,
    private val repository: MediaStoreRepository = MediaStoreRepository(context),
    private val cacheFile: File = File(context.filesDir, CACHE_FILE_NAME),
    private val maxAnalyzedImages: Int = DEFAULT_MAX_ANALYZED_IMAGES,
    private val maxItems: Int = DEFAULT_MAX_ITEMS,
    private val blurThreshold: Float = BlurDetector.DEFAULT_BLUR_THRESHOLD,
    /** 持久人物小类存储；与整理页/人物详情页按文件路径共享同一实例。 */
    private val faceStore: FacePersonStore =
        FacePersonStore.forFile(File(context.filesDir, FacePersonStore.FILE_NAME))
) {

    private val appContext: Context = context.applicationContext

    init {
        require(maxAnalyzedImages > 0) { "maxAnalyzedImages 必须大于 0" }
        require(maxItems > 0) { "maxItems 必须大于 0" }
        require(blurThreshold.isFinite() && blurThreshold >= 0f) {
            "blurThreshold 必须是有限非负数"
        }
    }

    private data class ImageAnalysis(
        val item: MediaItem,
        val hash: Long,
        val sharpness: Float,
        val stats: ImageStats,
        val category: MediaCategory,
        /** 轻量颜色签名，用于减少重复照片误配。 */
        val colorSignature: Int = 0,
        /** 清晰度 + 曝光 + 色彩的综质量分。 */
        val qualityScore: Float = 0f
    )

    /**
     * 执行整理。
     *
     * @param forceRefresh false 且存在有效缓存时直接返回缓存（Phase.CACHED）；
     * @param mode QUICK 轻量分析 / INCREMENTAL 增量深度 / DEEP 完整深度；
     * @param progress 进度回调，可能在 IO 线程调用。
     */
    suspend fun organize(
        forceRefresh: Boolean = false,
        mode: OrganizerScanMode = OrganizerScanMode.DEEP,
        progress: (OrganizerProgress) -> Unit = {}
    ): OrganizeResult = withContext(Dispatchers.IO) {
        if (!forceRefresh) {
            val cached = loadCached()
            if (cached != null && cached.scanMode == mode.name) {
                notifyProgress(
                    progress,
                    OrganizerProgress(
                        Phase.CACHED,
                        cached.totalScanned,
                        cached.totalScanned,
                        "使用上次整理结果"
                    )
                )
                return@withContext cached
            }
        }

        val startedAt = System.currentTimeMillis()
        var effectiveMode = mode
        val incrementalMode = mode == OrganizerScanMode.INCREMENTAL ||
            mode == OrganizerScanMode.QUICK_INCREMENTAL
        if (incrementalMode) {
            val snapshot = faceStore.snapshot()
            val needsFullScan = !snapshot.watermark.hasValue ||
                loadCached() == null ||
                (mode == OrganizerScanMode.INCREMENTAL && !snapshot.fullScanCompleted)
            if (needsFullScan) {
                // 没有扫描基线/缓存损坏/尚未建立完整人脸基线时，自动回退全量。
                effectiveMode = if (mode == OrganizerScanMode.QUICK_INCREMENTAL) {
                    OrganizerScanMode.QUICK
                } else {
                    OrganizerScanMode.DEEP
                }
                notifyProgress(
                    progress,
                    OrganizerProgress(
                        Phase.QUERYING,
                        0,
                        -1,
                        if (effectiveMode == OrganizerScanMode.DEEP) {
                            "深度续扫缺少完整基线或缓存不可用，已回退完整深度扫描"
                        } else {
                            "快速扫描缺少扫描水位或缓存不可用，已回退完整快速扫描"
                        }
                    )
                )
            }
        }
        if (effectiveMode == OrganizerScanMode.INCREMENTAL ||
            effectiveMode == OrganizerScanMode.QUICK_INCREMENTAL
        ) {
            return@withContext organizeIncremental(
                startedAt = startedAt,
                quick = effectiveMode == OrganizerScanMode.QUICK_INCREMENTAL,
                progress = progress
            )
        }

        val quick = effectiveMode == OrganizerScanMode.QUICK
        notifyProgress(progress, OrganizerProgress(Phase.QUERYING, 0, -1, "正在扫描媒体库"))
        // 全量扫描开始前先读取媒体库水位：扫描期间新增的照片留给下一次增量，不会丢失。
        val libraryWatermark = withTimeoutOrNull(QUERY_TIMEOUT_MS) {
            repository.queryImageWatermark()
        }
        val images = queryPageLoop(isVideo = false, cap = maxItems, progress = progress)
        val videos = queryPageLoop(isVideo = true, cap = MAX_VIDEOS, progress = progress)
        val allItems = images + videos
        val totalScanned = allItems.size

        val effectiveMax = if (quick) {
            minOf(maxAnalyzedImages, QUICK_MAX_ANALYZED_IMAGES)
        } else {
            maxAnalyzedImages
        }
        val analyzeTarget = minOf(images.size, effectiveMax)
        notifyProgress(
            progress,
            OrganizerProgress(
                Phase.ANALYZING, 0, analyzeTarget,
                if (quick) "快速扫描：正在分析图片" else "深度扫描：正在分析图片"
            )
        )
        val observedFaces = if (quick) null else ArrayList<ObservedFace>()
        val analyses = analyzeImages(
            images,
            effectiveMax,
            detectFaces = !quick,
            deep = !quick,
            progress = progress,
            faceCollector = observedFaces
        )

        val imageIds = images.mapTo(HashSet(images.size)) { it.id }
        val observedFacesList = observedFaces ?: emptyList()
        var rebuildPeople = false
        if (!quick) {
            notifyProgress(
                progress,
                OrganizerProgress(
                    Phase.GROUPING,
                    analyses.size,
                    analyses.size,
                    "正在匹配持久人物"
                )
            )
            // 完整扫描不再清空自动成员，因此即使本次漏检/解码失败也不会丢人物；
            // 仅在媒体库不可用或部分授权时跳过“删除清理”，避免误删隐藏照片的归属。
            val knownMediaIds = faceStore.allKnownMediaIds()
            val partialAccess = MediaPermissions.isPartialAccess(appContext)
            rebuildPeople = when {
                partialAccess -> knownMediaIds.isEmpty()
                images.isEmpty() -> knownMediaIds.isEmpty()
                else -> true
            }
        }
        val observedAdded = images.maxOfOrNull { it.dateAddedMs } ?: 0L
        val observedModified = images.maxOfOrNull { it.dateModifiedMs } ?: 0L
        val observedMaxId = images.maxOfOrNull { it.id } ?: 0L
        faceStore.mergeScan(
            observations = if (rebuildPeople) observedFacesList else emptyList(),
            fullScan = rebuildPeople,
            existingMediaIds = if (rebuildPeople) imageIds else null,
            analyzedMediaIds = imageIds,
            replaceAnalyzedMediaIds = true,
            observedMaxAddedMs = maxOf(
                observedAdded,
                libraryWatermark?.addedAfterMs ?: 0L
            ),
            observedMaxModifiedMs = maxOf(
                observedModified,
                libraryWatermark?.modifiedAfterMs ?: 0L
            ),
            observedMaxMediaId = maxOf(
                observedMaxId,
                libraryWatermark?.maxMediaId ?: 0L
            ),
            scanTimeMs = startedAt
        )
        val people = faceStore.snapshot().persons

        notifyProgress(
            progress,
            OrganizerProgress(Phase.GROUPING, analyses.size, analyses.size, "正在分组与聚类")
        )
        currentCoroutineContext().ensureActive()
        val duplicateGroups = DuplicateFinder.findGroups(
            analyses.map {
                HashedMedia(
                    media = it.item,
                    hash = it.hash,
                    sharpness = it.sharpness,
                    colorSignature = it.colorSignature,
                    qualityScore = it.qualityScore
                )
            },
            verifyColor = !quick
        )

        currentCoroutineContext().ensureActive()
        val events = EventClusterer.mergeTrips(EventClusterer.cluster(allItems))

        val smartAlbums = buildSmartAlbums(
            analyses, allItems, duplicateGroups, events, extended = !quick, people = people
        )
        val cleanup = buildCleanup(analyses, allItems, duplicateGroups, startedAt)

        val result = OrganizeResult(
            version = OrganizeResult.CACHE_VERSION,
            scannedAt = startedAt,
            totalScanned = totalScanned,
            scanMode = effectiveMode.name,
            smartAlbums = smartAlbums,
            duplicateGroups = duplicateGroups,
            cleanup = cleanup,
            events = events
        )

        notifyProgress(progress, OrganizerProgress(Phase.SAVING, totalScanned, totalScanned, "正在写入缓存"))
        writeCache(result)
        notifyProgress(
            progress,
            OrganizerProgress(
                Phase.DONE,
                totalScanned,
                totalScanned,
                if (quick) "快速扫描完成" else "完整深度扫描完成"
            )
        )
        result
    }

    /**
     * 增量扫描：
     * - quick=true：只分析新增/变化照片的轻量信息，不检测人脸；
     * - quick=false：只对新增/变化照片检测人脸并合并进持久人物，同时把新照片并入旧缓存分类。
     *
     * 无论是快速还是深度增量，都会与旧缓存合并，保留人物名称/手动归属/已有人物小类；
     * 若检测到水位不可靠（大量已分析照片再次出现、缓存损坏等），自动回退全量并在进度中说明。
     */
    private suspend fun organizeIncremental(
        startedAt: Long,
        quick: Boolean,
        progress: (OrganizerProgress) -> Unit
    ): OrganizeResult {
        val cached = loadCached()
        if (cached == null) {
            notifyProgress(
                progress,
                OrganizerProgress(
                    Phase.QUERYING, 0, -1,
                    "整理缓存不可用，已回退完整${if (quick) "快速" else "深度"}扫描"
                )
            )
            return organize(
                forceRefresh = true,
                mode = if (quick) OrganizerScanMode.QUICK else OrganizerScanMode.DEEP,
                progress = progress
            )
        }
        val snapshotBefore = faceStore.snapshot()
        val watermark = snapshotBefore.watermark
        val analyzedBefore = snapshotBefore.analyzedMediaIds
        notifyProgress(
            progress,
            OrganizerProgress(
                Phase.QUERYING,
                0,
                -1,
                "正在查找上次扫描后的新增/变化照片"
            )
        )
        val newImages = queryImagesIncremental(watermark, maxAnalyzedImages, progress)

        // 水位可靠性检测：大量“已分析过”的照片再次出现，说明 DATE_MODIFIED/ID 水位不可靠
        // （例如系统重扫媒体库、时间列被批量刷新），此时增量会重复分析甚至遗漏，回退全量更安全。
        if (newImages.isNotEmpty()) {
            val alreadyAnalyzed = newImages.count { it.id in analyzedBefore }
            val unreliable = alreadyAnalyzed >= INCREMENTAL_FALLBACK_MIN_ALREADY_ANALYZED &&
                alreadyAnalyzed * 100 >= newImages.size * INCREMENTAL_FALLBACK_ALREADY_PERCENT
            if (unreliable) {
                notifyProgress(
                    progress,
                    OrganizerProgress(
                        Phase.QUERYING, 0, -1,
                        "检测到大量已分析照片发生变化，扫描水位不可靠，已回退完整" +
                            (if (quick) "快速" else "深度") + "扫描"
                    )
                )
                return organize(
                    forceRefresh = true,
                    mode = if (quick) OrganizerScanMode.QUICK else OrganizerScanMode.DEEP,
                    progress = progress
                )
            }
        }

        val effectiveMax = if (quick) {
            minOf(maxAnalyzedImages, QUICK_MAX_ANALYZED_IMAGES)
        } else {
            maxAnalyzedImages
        }
        val observedFaces = if (quick) null else ArrayList<ObservedFace>()
        notifyProgress(
            progress,
            OrganizerProgress(
                Phase.ANALYZING,
                0,
                minOf(newImages.size, effectiveMax),
                if (quick) "快速扫描：正在分析新增照片" else "深度续扫：正在检测新增照片人脸"
            )
        )
        val analyses = analyzeImages(
            newImages,
            effectiveMax,
            detectFaces = !quick,
            deep = !quick,
            progress = progress,
            faceCollector = observedFaces
        )

        var canMerge: Boolean
        var existingIds: Set<Long>? = null
        if (!quick) {
            notifyProgress(
                progress,
                OrganizerProgress(
                    Phase.GROUPING,
                    analyses.size,
                    analyses.size,
                    "正在合并人物小类"
                )
            )
        }
        // 快速增量也要清理已删除的人物成员；只是不做人脸检测和自动匹配。
        val knownIds = HashSet<Long>()
        for (person in snapshotBefore.persons) {
            knownIds.addAll(person.mediaIds)
            knownIds.addAll(person.manualMediaIds)
            knownIds.addAll(person.excludedMediaIds)
        }
        val verifiedKnown = if (knownIds.isEmpty()) {
            emptySet()
        } else {
            withTimeoutOrNull(QUERY_TIMEOUT_MS) {
                repository.queryExistingImageIds(knownIds)
            } ?: knownIds
        }
        // 如果所有已知媒体都“查不到”，需要确认是“照片确实都被删除”还是“权限不可用”，
        // 避免权限被撤销时把人物库误清空。
        val libraryAccessible = if (knownIds.isNotEmpty() && verifiedKnown.isEmpty()) {
            if (MediaPermissions.hasFullAccess(appContext)) {
                true
            } else {
                val sample = withTimeoutOrNull(QUERY_TIMEOUT_MS) {
                    repository.queryImagesPage(0, 1)
                }
                !sample.isNullOrEmpty()
            }
        } else {
            true
        }
        val partialAccess = MediaPermissions.isPartialAccess(appContext)
        canMerge = partialAccess || libraryAccessible
        if (canMerge) {
            existingIds = if (partialAccess) {
                null
            } else {
                HashSet<Long>(verifiedKnown.size + newImages.size).apply {
                    addAll(verifiedKnown)
                    for (item in newImages) add(item.id)
                }
            }
        }
        if (!canMerge) {
            notifyProgress(
                progress,
                OrganizerProgress(
                    Phase.DONE,
                    newImages.size,
                    newImages.size,
                    "媒体库状态不可用，本次续扫未写入；请稍后重试或使用深度扫描"
                )
            )
            return cached
        }

        val observedAdded = newImages.maxOfOrNull { it.dateAddedMs } ?: watermark.addedAfterMs
        val observedModified = newImages.maxOfOrNull { it.dateModifiedMs }
            ?: watermark.modifiedAfterMs
        val observedMaxId = newImages.maxOfOrNull { it.id } ?: watermark.maxMediaId
        faceStore.mergeScan(
            observations = if (quick) emptyList() else (observedFaces ?: emptyList()),
            fullScan = false,
            existingMediaIds = existingIds,
            analyzedMediaIds = newImages.map { it.id },
            replaceAnalyzedMediaIds = false,
            observedMaxAddedMs = observedAdded,
            observedMaxModifiedMs = observedModified,
            observedMaxMediaId = observedMaxId,
            scanTimeMs = startedAt
        )

        val people = faceStore.snapshot().persons
        val mergedAlbums = mergeIncrementalAlbums(cached.smartAlbums, analyses, newImages, quick)
        val updatedAlbums = replacePersonAlbums(mergedAlbums, people)
        val updatedCleanup = mergeIncrementalCleanup(
            cached.cleanup,
            analyses,
            newImages,
            startedAt
        )
        val result = cached.copy(
            version = OrganizeResult.CACHE_VERSION,
            scannedAt = startedAt,
            totalScanned = newImages.size,
            scanMode = if (quick) {
                OrganizerScanMode.QUICK_INCREMENTAL.name
            } else {
                OrganizerScanMode.INCREMENTAL.name
            },
            smartAlbums = updatedAlbums,
            cleanup = updatedCleanup
        )
        notifyProgress(
            progress,
            OrganizerProgress(Phase.SAVING, newImages.size, newImages.size, "正在写入整理结果")
        )
        writeCache(result)
        notifyProgress(
            progress,
            OrganizerProgress(
                Phase.DONE,
                newImages.size,
                newImages.size,
                "${if (quick) "快速" else "深度"}扫描完成：新增/变化 ${newImages.size} 张"
            )
        )
        return result
    }

    /**
     * 把增量照片并入旧缓存的智能相册。
     * 只做“追加”，不重新计算重复组/事件；下一次完整重扫会统一校正。
     */
    private fun mergeIncrementalAlbums(
        cachedAlbums: List<SmartAlbum>,
        analyses: List<ImageAnalysis>,
        newItems: List<MediaItem>,
        quick: Boolean
    ): List<SmartAlbum> {
        val additions = LinkedHashMap<String, LinkedHashSet<Long>>()
        fun add(albumId: String, mediaId: Long) {
            if (mediaId <= 0L) return
            additions.getOrPut(albumId) { LinkedHashSet() }.add(mediaId)
        }
        val analyzedIds = HashSet<Long>(analyses.size)
        for (analysis in analyses) {
            val item = analysis.item
            analyzedIds.add(item.id)
            when (analysis.category) {
                MediaCategory.SCREENSHOT -> add("screenshots", item.id)
                MediaCategory.DOCUMENT -> add("documents", item.id)
                MediaCategory.VIDEO, MediaCategory.PHOTO -> Unit
            }
            if (BlurDetector.isBlurry(analysis.sharpness, blurThreshold)) {
                add("blurry", item.id)
            }
            if (analysis.category == MediaCategory.PHOTO) {
                val stats = analysis.stats
                if (stats.isValid) {
                    if (stats.greenRatio >= NATURE_MIN_GREEN_RATIO &&
                        stats.meanSaturation >= NATURE_MIN_SATURATION &&
                        stats.meanLuma >= NATURE_MIN_LUMA
                    ) {
                        add("nature", item.id)
                    }
                    if (stats.meanLuma <= NIGHT_MAX_LUMA &&
                        stats.darkRatio >= NIGHT_MIN_DARK_RATIO
                    ) {
                        add("night", item.id)
                    }
                    if (stats.warmRatio >= FOOD_MIN_WARM_RATIO &&
                        stats.meanSaturation >= FOOD_MIN_SATURATION &&
                        stats.meanLuma >= FOOD_MIN_LUMA &&
                        stats.meanLuma <= FOOD_MAX_LUMA
                    ) {
                        add("food", item.id)
                    }
                    if (!quick) {
                        if (stats.edgeDensity >= CITY_MIN_EDGE_DENSITY &&
                            stats.meanLuma >= CITY_MIN_LUMA &&
                            stats.darkRatio <= CITY_MAX_DARK_RATIO
                        ) {
                            add("city", item.id)
                        }
                        if (stats.warmRatio >= SUNSET_MIN_WARM_RATIO &&
                            stats.highLumaRatio >= SUNSET_MIN_HIGH_LUMA_RATIO &&
                            stats.skyRatio >= SUNSET_MIN_SKY_RATIO
                        ) {
                            add("sunset", item.id)
                        }
                        if (stats.meanLuma >= SNOW_MIN_LUMA &&
                            stats.meanSaturation <= SNOW_MAX_SATURATION &&
                            stats.highLumaRatio >= SNOW_MIN_HIGH_LUMA_RATIO &&
                            stats.edgeDensity >= SNOW_MIN_EDGE_DENSITY
                        ) {
                            add("snow", item.id)
                        }
                    }
                }
            }
        }
        // 未进入分析上限/解码失败的照片仍可按路径识别截图与收藏。
        for (item in newItems) {
            if (item.id !in analyzedIds && MediaClassifier.isScreenshot(item)) {
                add("screenshots", item.id)
            }
            if (item.isFavorite) add("favorites", item.id)
        }
        if (additions.isEmpty()) return cachedAlbums

        val existingIds = cachedAlbums.mapTo(HashSet(cachedAlbums.size)) { it.id }
        val result = ArrayList<SmartAlbum>(cachedAlbums.size + additions.size)
        for (album in cachedAlbums) {
            val extra = additions[album.id] ?: continue
            val merged = LinkedHashSet<Long>(album.mediaIds)
            merged.addAll(extra)
            val limited = merged.asSequence().take(MAX_ALBUM_IDS).toList()
            if (limited.isEmpty()) continue
            val cover = album.coverMediaId?.takeIf { it in limited } ?: limited.first()
            result.add(album.copy(mediaIds = limited, coverMediaId = cover))
        }
        for ((albumId, ids) in additions) {
            if (albumId in existingIds) continue
            // 快速增量只创建基础分类；扩展场景相册若旧缓存已有则追加（上面已处理）。
            if (quick && albumId !in BASE_INCREMENTAL_ALBUM_IDS) continue
            val meta = incrementalAlbumMeta(albumId) ?: continue
            addAlbum(result, albumId, meta.first, meta.second, ids.toList())
        }
        return result
    }

    private fun incrementalAlbumMeta(albumId: String): Pair<String, SmartAlbumKind>? =
        when (albumId) {
            "screenshots" -> "截图" to SmartAlbumKind.SCREENSHOTS
            "documents" -> "文档" to SmartAlbumKind.DOCUMENTS
            "favorites" -> "收藏" to SmartAlbumKind.FAVORITES
            "blurry" -> "模糊照片" to SmartAlbumKind.BLURRY
            "nature" -> "花鸟" to SmartAlbumKind.NATURE
            "night" -> "夜景" to SmartAlbumKind.NIGHT
            "food" -> "美食" to SmartAlbumKind.FOOD
            "city" -> "城市/建筑" to SmartAlbumKind.NATURE
            "sunset" -> "日落/晚霞" to SmartAlbumKind.NATURE
            "snow" -> "雪景" to SmartAlbumKind.NATURE
            else -> null
        }

    /** 增量照片并入旧清理建议；重复组/事件不在这里重算。 */
    private fun mergeIncrementalCleanup(
        cached: List<CleanupSuggestion>,
        analyses: List<ImageAnalysis>,
        newItems: List<MediaItem>,
        nowMs: Long
    ): List<CleanupSuggestion> {
        val suggestions = LinkedHashMap<Long, CleanupSuggestion>()
        for (suggestion in cached) suggestions[suggestion.mediaId] = suggestion
        for (analysis in analyses) {
            if (analysis.sharpness < blurThreshold) {
                suggestions.putIfAbsent(
                    analysis.item.id,
                    CleanupSuggestion(
                        mediaId = analysis.item.id,
                        reason = CleanupReason.BLURRY,
                        score = analysis.sharpness,
                        detail = "清晰度评分 ${"%.1f".format(Locale.US, analysis.sharpness)}"
                    )
                )
            }
        }
        val oldScreenshotCutoff = nowMs - OLD_SCREENSHOT_DAYS * DAY_MS
        for (item in newItems) {
            if (!item.isVideo && MediaClassifier.isScreenshot(item)) {
                val taken = item.effectiveTimeMs
                if (taken > 0L && taken < oldScreenshotCutoff) {
                    val ageDays = ((nowMs - taken) / DAY_MS).toFloat()
                    suggestions.putIfAbsent(
                        item.id,
                        CleanupSuggestion(
                            mediaId = item.id,
                            reason = CleanupReason.OLD_SCREENSHOT,
                            score = ageDays,
                            detail = "截图已保存约 ${ageDays.toInt()} 天"
                        )
                    )
                }
            }
        }
        return suggestions.values
            .sortedWith(
                compareBy<CleanupSuggestion> { it.reason.ordinal }
                    .thenByDescending { it.score }
            )
            .take(MAX_CLEANUP_ITEMS)
    }

    /** 读取缓存；文件缺失、过大或版本不符返回 null。 */
    fun loadCached(): OrganizeResult? {
        return try {
            if (!cacheFile.isFile) return null
            val length = cacheFile.length()
            if (length <= 0L || length > MAX_CACHE_BYTES) return null
            OrganizeResult.fromJson(JSONObject(cacheFile.readText(Charsets.UTF_8)))
        } catch (e: Exception) {
            Log.w(TAG, "读取整理缓存失败", e)
            null
        }
    }

    /** 保存缓存；原子写入，失败返回 false。 */
    suspend fun saveCache(result: OrganizeResult): Boolean = withContext(Dispatchers.IO) {
        writeCache(result)
    }

    /** 删除缓存（下次打开会重新扫描）。 */
    fun clearCache(): Boolean {
        return try {
            if (!cacheFile.exists()) true else cacheFile.delete()
        } catch (e: Exception) {
            Log.w(TAG, "清理整理缓存失败", e)
            false
        }
    }

    fun getCacheFile(): File = cacheFile

    // ---------------------------------------------------------------------
    // 查询
    // ---------------------------------------------------------------------

    private suspend fun queryPageLoop(
        isVideo: Boolean,
        cap: Int,
        progress: (OrganizerProgress) -> Unit
    ): List<MediaItem> {
        val result = ArrayList<MediaItem>(minOf(cap, BATCH_SIZE))
        val seenIds = HashSet<Long>()
        var offset = 0
        var pages = 0
        while (result.size < cap && pages < MAX_QUERY_PAGES) {
            currentCoroutineContext().ensureActive()
            pages++
            val page = withTimeoutOrNull(QUERY_TIMEOUT_MS) {
                if (isVideo) {
                    repository.queryVideosPage(offset, BATCH_SIZE)
                } else {
                    repository.queryImagesPage(offset, BATCH_SIZE)
                }
            } ?: break

            if (page.isEmpty()) break
            for (item in page) {
                // MediaStore 在扫描期间可能被写入，OFFSET 分页会重复；按 id 去重。
                if (seenIds.add(item.id)) result.add(item)
                if (result.size >= cap) break
            }
            offset += page.size
            val label = if (isVideo) "视频" else "图片"
            notifyProgress(
                progress,
                OrganizerProgress(
                    Phase.QUERYING,
                    result.size,
                    cap,
                    "已发现 ${result.size} 个$label"
                )
            )
            if (page.size < BATCH_SIZE) break
        }
        return result
    }

    /**
     * 从上次水位开始分页查询新增图片，最多 [cap] 张。
     * 返回顺序为 DATE_ADDED 升序；调用方用最后一张推进水位，未取到的留待下次。
     */
    private suspend fun queryImagesIncremental(
        watermark: FaceScanWatermark,
        cap: Int,
        progress: (OrganizerProgress) -> Unit
    ): List<MediaItem> {
        val target = cap.coerceAtLeast(1)
        val result = ArrayList<MediaItem>(minOf(target, BATCH_SIZE))
        val seenIds = HashSet<Long>()
        var offset = 0
        var pages = 0
        while (result.size < target && pages < MAX_QUERY_PAGES) {
            currentCoroutineContext().ensureActive()
            pages++
            val page = withTimeoutOrNull(QUERY_TIMEOUT_MS) {
                repository.queryImagesSince(
                    addedAfterMs = watermark.addedAfterMs,
                    modifiedAfterMs = watermark.modifiedAfterMs,
                    afterMediaId = watermark.maxMediaId,
                    offset = offset,
                    limit = BATCH_SIZE
                )
            } ?: break
            if (page.isEmpty()) break
            for (item in page) {
                if (!seenIds.add(item.id)) continue
                result.add(item)
                if (result.size >= target) break
            }
            offset += page.size
            notifyProgress(
                progress,
                OrganizerProgress(
                    Phase.QUERYING,
                    result.size,
                    target,
                    "已发现 ${result.size} 张新增照片"
                )
            )
            if (page.size < BATCH_SIZE) break
        }
        return result
    }

    // ---------------------------------------------------------------------
    // 缩略图分析
    // ---------------------------------------------------------------------

    private suspend fun analyzeImages(
        images: List<MediaItem>,
        maxCount: Int,
        detectFaces: Boolean,
        deep: Boolean,
        progress: (OrganizerProgress) -> Unit,
        /**
         * 人脸特征收集器：只保留观测，不放进 [ImageAnalysis]，
         * 避免扫描几万张照片时把 embedding 全部留在分析结果里。
         */
        faceCollector: MutableList<ObservedFace>? = null
    ): List<ImageAnalysis> {
        val target = minOf(images.size, maxCount)
        val result = ArrayList<ImageAnalysis>(target)
        var processed = 0

        for (item in images) {
            if (processed >= maxCount) break
            currentCoroutineContext().ensureActive()
            processed++
            if (processed == 1 || processed % PROGRESS_INTERVAL == 0 || processed == target) {
                notifyProgress(
                    progress,
                    OrganizerProgress(Phase.ANALYZING, processed, target, "正在分析第 $processed/$target 张")
                )
            }
            if (item.isVideo) continue

            var bitmap: android.graphics.Bitmap? = null
            try {
                val thumbnailSize = if (deep) DEEP_THUMBNAIL_SIZE else THUMBNAIL_SIZE
                val loaded = repository.loadThumbnail(
                    Uri.parse(item.uri),
                    thumbnailSize,
                    thumbnailSize
                ) ?: continue
                bitmap = loaded
                if (loaded.width < PerceptualHash.HASH_WIDTH ||
                    loaded.height < PerceptualHash.HASH_HEIGHT
                ) {
                    continue
                }
                val width = loaded.width
                val height = loaded.height
                val pixels = IntArray(width * height)
                loaded.getPixels(pixels, 0, width, 0, 0, width, height)
                val gray = PerceptualHash.toGray(pixels, width, height)
                val hash = PerceptualHash.fromGray(gray, width, height)
                val sharpness = BlurDetector.scoreGray(gray, width, height, thumbnailSize)
                val stats = MediaClassifier.computeStats(pixels, width, height)
                val category = MediaClassifier.classify(item, stats)
                // 人脸只在普通照片上检测；截图（含路径/相册名标记）直接跳过。
                if (detectFaces && category == MediaCategory.PHOTO &&
                    !MediaClassifier.isLikelyScreenOrGameForFace(item) &&
                    faceCollector != null && faceCollector.size < MAX_FACE_OBSERVATIONS
                ) {
                    var faceSource: android.graphics.Bitmap? = null
                    try {
                        // 384px 缩略图对较小人脸容易漏检；检测阶段单独加载更大图。
                        faceSource = loadFaceDetectionBitmap(item, loaded)
                        val features = FaceAnalyzer.detectFeatures(faceSource)
                        for (feature in features) {
                            if (faceCollector.size >= MAX_FACE_OBSERVATIONS) break
                            faceCollector.add(ObservedFace(item.id, feature))
                        }
                    } finally {
                        if (faceSource != null && faceSource !== loaded) faceSource.recycle()
                    }
                }
                result.add(
                    ImageAnalysis(
                        item = item,
                        hash = hash,
                        sharpness = sharpness,
                        stats = stats,
                        category = category,
                        colorSignature = MediaClassifier.colorSignature(stats),
                        qualityScore = MediaClassifier.qualityScore(stats, sharpness)
                    )
                )
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                // 损坏缩略图/单张解码失败：跳过该张，继续整体扫描。
                Log.w(TAG, "分析图片失败：id=${item.id}", e)
            } catch (oom: OutOfMemoryError) {
                Log.w(TAG, "分析图片内存不足：id=${item.id}", oom)
                // 内存不足时逐张跳过；若持续发生，后续每张都会失败但不会崩进程。
            } finally {
                bitmap?.recycle()
            }
        }
        return result
    }

    /**
     * 人脸检测专用图像：优先请求 768px 系统缩略图；若 OEM 只返回小缩略图，
     * 再按最长边 1024 采样解码原图。返回的 Bitmap 不是 [fallback] 时由调用方回收。
     */
    private suspend fun loadFaceDetectionBitmap(
        item: MediaItem,
        fallback: android.graphics.Bitmap
    ): android.graphics.Bitmap {
        val uri = Uri.parse(item.uri)
        val large = try {
            repository.loadThumbnail(
                uri,
                FACE_DETECTION_THUMBNAIL_SIZE,
                FACE_DETECTION_THUMBNAIL_SIZE
            )
        } catch (e: Exception) {
            null
        }
        if (large != null && !large.isRecycled &&
            maxOf(large.width, large.height) >= FACE_DETECTION_MIN_SIDE
        ) {
            return large
        }
        if (large != null && large !== fallback) large.recycle()
        val sampled = try {
            repository.loadSampledBitmap(uri, FACE_DETECTION_MAX_DIMENSION)
        } catch (e: Exception) {
            null
        }
        return if (sampled != null && !sampled.isRecycled) sampled else fallback
    }

    // ---------------------------------------------------------------------
    // 智能相册 / 清理建议
    // ---------------------------------------------------------------------

    private fun buildSmartAlbums(
        analyses: List<ImageAnalysis>,
        allItems: List<MediaItem>,
        duplicateGroups: List<DuplicateGroup>,
        events: List<EventCluster>,
        extended: Boolean,
        people: List<FacePerson>
    ): List<SmartAlbum> {
        val albums = ArrayList<SmartAlbum>(24)
        val analyzedIds = HashSet<Long>(analyses.size)
        val screenshots = ArrayList<Long>()
        val documents = ArrayList<Long>()
        val blurry = ArrayList<Long>()
        val nature = ArrayList<Long>()
        val night = ArrayList<Long>()
        val food = ArrayList<Long>()

        for (analysis in analyses) {
            analyzedIds.add(analysis.item.id)
            when (analysis.category) {
                MediaCategory.SCREENSHOT -> screenshots.add(analysis.item.id)
                MediaCategory.DOCUMENT -> documents.add(analysis.item.id)
                MediaCategory.VIDEO, MediaCategory.PHOTO -> Unit
            }
            if (BlurDetector.isBlurry(analysis.sharpness, blurThreshold)) {
                blurry.add(analysis.item.id)
            }
            if (analysis.category == MediaCategory.PHOTO) {
                val stats = analysis.stats
                if (stats.isValid) {
                    if (stats.greenRatio >= NATURE_MIN_GREEN_RATIO &&
                        stats.meanSaturation >= NATURE_MIN_SATURATION &&
                        stats.meanLuma >= NATURE_MIN_LUMA
                    ) {
                        nature.add(analysis.item.id)
                    }
                    if (stats.meanLuma <= NIGHT_MAX_LUMA && stats.darkRatio >= NIGHT_MIN_DARK_RATIO) {
                        night.add(analysis.item.id)
                    }
                    if (stats.warmRatio >= FOOD_MIN_WARM_RATIO &&
                        stats.meanSaturation >= FOOD_MIN_SATURATION &&
                        stats.meanLuma >= FOOD_MIN_LUMA &&
                        stats.meanLuma <= FOOD_MAX_LUMA
                    ) {
                        food.add(analysis.item.id)
                    }
                }
            }
        }

        // 未分析的图片仍可按路径识别截图；不做文档判定（缺少亮度统计）。
        for (item in allItems) {
            if (item.isVideo || item.id in analyzedIds) continue
            if (MediaClassifier.isScreenshot(item)) screenshots.add(item.id)
        }

        val videos = allItems.asSequence().filter { it.isVideo }.map { it.id }.toList()
        val favorites = allItems.asSequence().filter { it.isFavorite }.map { it.id }.toList()
        val duplicateIds = duplicateGroups.asSequence().flatMap { it.mediaIds.asSequence() }.toList()

        addAlbum(albums, "screenshots", "截图", SmartAlbumKind.SCREENSHOTS, screenshots)
        addAlbum(albums, "documents", "文档", SmartAlbumKind.DOCUMENTS, documents)
        addAlbum(albums, "videos", "视频", SmartAlbumKind.VIDEOS, videos)
        addAlbum(albums, "favorites", "收藏", SmartAlbumKind.FAVORITES, favorites)
        addAlbum(albums, "duplicates", "重复照片", SmartAlbumKind.DUPLICATES, duplicateIds)
        addAlbum(albums, "blurry", "模糊照片", SmartAlbumKind.BLURRY, blurry)
        if (extended) {
            addAlbum(albums, "nature", "花鸟", SmartAlbumKind.NATURE, nature)
            addAlbum(albums, "night", "夜景", SmartAlbumKind.NIGHT, night)
            addAlbum(albums, "food", "美食", SmartAlbumKind.FOOD, food)

            val city = ArrayList<Long>()
            val sunset = ArrayList<Long>()
            val snow = ArrayList<Long>()
            for (analysis in analyses) {
                if (analysis.category != MediaCategory.PHOTO) continue
                val stats = analysis.stats
                if (!stats.isValid) continue
                if (stats.edgeDensity >= CITY_MIN_EDGE_DENSITY &&
                    stats.meanLuma >= CITY_MIN_LUMA &&
                    stats.darkRatio <= CITY_MAX_DARK_RATIO
                ) {
                    city.add(analysis.item.id)
                }
                if (stats.warmRatio >= SUNSET_MIN_WARM_RATIO &&
                    stats.highLumaRatio >= SUNSET_MIN_HIGH_LUMA_RATIO &&
                    stats.skyRatio >= SUNSET_MIN_SKY_RATIO
                ) {
                    sunset.add(analysis.item.id)
                }
                if (stats.meanLuma >= SNOW_MIN_LUMA &&
                    stats.meanSaturation <= SNOW_MAX_SATURATION &&
                    stats.highLumaRatio >= SNOW_MIN_HIGH_LUMA_RATIO &&
                    stats.edgeDensity >= SNOW_MIN_EDGE_DENSITY
                ) {
                    snow.add(analysis.item.id)
                }
            }
            addAlbum(albums, "city", "城市/建筑", SmartAlbumKind.NATURE, city)
            addAlbum(albums, "sunset", "日落/晚霞", SmartAlbumKind.NATURE, sunset)
            addAlbum(albums, "snow", "雪景", SmartAlbumKind.NATURE, snow)
        }

        // 持久人物小类：人物大类 + 每个稳定人物一个子相册；快速扫描也沿用已有结果。
        addPersonAlbums(albums, people)

        // 事件相册按规模取前 N 个，避免一次生成上千个标题几乎相同的相册。
        events.sortedByDescending { it.mediaIds.size }
            .take(MAX_EVENT_ALBUMS)
            .forEach { event ->
                val isTrip = event.isTripCandidate
                addAlbum(
                    albums,
                    id = if (isTrip) "trip-${event.id}" else "event-${event.id}",
                    title = formatEventTitle(event),
                    kind = if (isTrip) SmartAlbumKind.TRAVEL else SmartAlbumKind.EVENT,
                    ids = event.mediaIds
                )
            }

        return albums
    }

    private fun addAlbum(
        albums: MutableList<SmartAlbum>,
        id: String,
        title: String,
        kind: SmartAlbumKind,
        ids: List<Long>
    ) {
        if (ids.isEmpty()) return
        val limited = ids.asSequence().distinct().take(MAX_ALBUM_IDS).toList()
        if (limited.isEmpty()) return
        albums.add(
            SmartAlbum(
                id = id,
                title = title,
                kind = kind,
                mediaIds = limited,
                coverMediaId = limited.first()
            )
        )
    }

    /**
     * 把持久人物转换为智能相册：
     * - “人物”聚合相册包含所有人物照片，作为人物大类；
     * - “person-{id}”子相册使用持久 personId 与用户名称，扫描/重命名后保持稳定。
     */
    private fun addPersonAlbums(albums: MutableList<SmartAlbum>, people: List<FacePerson>) {
        val allIds = LinkedHashSet<Long>()
        for (person in people.sortedBy { it.id }) {
            allIds.addAll(person.mediaIds)
        }
        addAlbum(
            albums,
            id = "people",
            title = "人物",
            kind = SmartAlbumKind.PEOPLE,
            ids = allIds.toList()
        )
        for (person in people.sortedBy { it.id }) {
            addAlbum(
                albums,
                id = "person-${person.id}",
                title = person.name,
                kind = SmartAlbumKind.PEOPLE,
                ids = person.mediaIds
            )
        }
    }

    private fun isPersonAlbum(album: SmartAlbum): Boolean =
        album.kind == SmartAlbumKind.PEOPLE ||
            album.id == "people" ||
            album.id.startsWith("person-") ||
            album.id.startsWith("face-")

    private fun replacePersonAlbums(
        albums: List<SmartAlbum>,
        people: List<FacePerson>
    ): List<SmartAlbum> {
        val others = albums.filterNot(::isPersonAlbum)
        val personAlbums = ArrayList<SmartAlbum>()
        addPersonAlbums(personAlbums, people)
        return others + personAlbums
    }

    // ---------------------------------------------------------------------
    // 持久人物操作（供整理页 / 人物详情页调用）
    // ---------------------------------------------------------------------

    /** 读取全部持久人物。 */
    suspend fun loadPeople(): List<FacePerson> = withContext(Dispatchers.IO) {
        faceStore.snapshot().persons
    }

    /** 是否已完成过一次完整深度扫描（决定 UI 的「深度续扫」入口）。 */
    suspend fun hasDeepScanBaseline(): Boolean = withContext(Dispatchers.IO) {
        faceStore.snapshot().fullScanCompleted
    }

    /** 重命名人物并持久化。 */
    suspend fun renamePerson(personId: Long, newName: String): Boolean =
        withContext(Dispatchers.IO) {
            faceStore.rename(personId, newName)
        }

    /** 把照片手动移动到另一个人物；原人物记录排除，目标记录手动归属。 */
    suspend fun movePersonMedia(
        mediaIds: Collection<Long>,
        fromPersonId: Long,
        toPersonId: Long
    ): Boolean = withContext(Dispatchers.IO) {
        faceStore.moveMedia(mediaIds, fromPersonId, toPersonId)
    }

    /** 新建人物并移入照片（可同时移入外部 URI 照片）；返回新人物 id，失败返回 null。 */
    suspend fun movePersonMediaToNewPerson(
        mediaIds: Collection<Long>,
        fromPersonId: Long,
        name: String? = null,
        externalMediaUris: Collection<String> = emptyList()
    ): Long? = withContext(Dispatchers.IO) {
        faceStore.createPersonWithMedia(
            mediaIds = mediaIds,
            fromPersonId = fromPersonId,
            name = name,
            externalMediaUris = externalMediaUris
        )?.id
    }

    /** 把照片移出人物；后续扫描不会自动加回该人物。 */
    suspend fun removePersonMedia(
        mediaIds: Collection<Long>,
        personId: Long
    ): Boolean = withContext(Dispatchers.IO) {
        faceStore.removeMedia(mediaIds, personId)
    }

    /** 把系统文件选择器加入的外部照片归属到某个人物。 */
    suspend fun addExternalPersonMedia(
        personId: Long,
        uris: Collection<String>
    ): Boolean = withContext(Dispatchers.IO) {
        faceStore.addExternalMedia(personId, uris)
    }

    /** 把外部照片手动移动到另一个人物。 */
    suspend fun moveExternalPersonMedia(
        uris: Collection<String>,
        fromPersonId: Long,
        toPersonId: Long
    ): Boolean = withContext(Dispatchers.IO) {
        faceStore.moveExternalMedia(uris, fromPersonId, toPersonId)
    }

    /** 把外部照片移出人物。 */
    suspend fun removeExternalPersonMedia(
        uris: Collection<String>,
        personId: Long
    ): Boolean = withContext(Dispatchers.IO) {
        faceStore.removeExternalMedia(uris, personId)
    }

    /**
     * 手动操作后同步缓存中的人物相册，让相册页无需重新扫描就能看到改名/改派结果。
     * 没有缓存时返回 null。
     */
    suspend fun refreshCachedPersonAlbums(): OrganizeResult? = withContext(Dispatchers.IO) {
        val cached = loadCached() ?: return@withContext null
        val people = faceStore.snapshot().persons
        val updated = cached.copy(smartAlbums = replacePersonAlbums(cached.smartAlbums, people))
        writeCache(updated)
        updated
    }

    private fun buildCleanup(
        analyses: List<ImageAnalysis>,
        allItems: List<MediaItem>,
        duplicateGroups: List<DuplicateGroup>,
        nowMs: Long
    ): List<CleanupSuggestion> {
        val suggestions = LinkedHashMap<Long, CleanupSuggestion>()

        // 重复组里的非最佳项优先建议清理；getOrPut 保证同一张图只出现一次。
        for (group in duplicateGroups) {
            for (id in group.mediaIds) {
                if (id == group.bestMediaId) continue
                suggestions.getOrPut(id) {
                    CleanupSuggestion(
                        mediaId = id,
                        reason = CleanupReason.DUPLICATE,
                        score = group.maxDistance.toFloat(),
                        detail = "相似组内非最佳照片"
                    )
                }
            }
        }

        for (analysis in analyses) {
            if (analysis.sharpness < blurThreshold) {
                suggestions.getOrPut(analysis.item.id) {
                    CleanupSuggestion(
                        mediaId = analysis.item.id,
                        reason = CleanupReason.BLURRY,
                        score = analysis.sharpness,
                        detail = "清晰度评分 ${"%.1f".format(Locale.US, analysis.sharpness)}"
                    )
                }
            }
        }

        val oldScreenshotCutoff = nowMs - OLD_SCREENSHOT_DAYS * DAY_MS
        for (item in allItems) {
            if (!item.isVideo && MediaClassifier.isScreenshot(item)) {
                val taken = item.effectiveTimeMs
                if (taken > 0L && taken < oldScreenshotCutoff) {
                    val ageDays = ((nowMs - taken) / DAY_MS).toFloat()
                    suggestions.getOrPut(item.id) {
                        CleanupSuggestion(
                            mediaId = item.id,
                            reason = CleanupReason.OLD_SCREENSHOT,
                            score = ageDays,
                            detail = "截图已保存约 ${ageDays.toInt()} 天"
                        )
                    }
                }
            }
            if (item.isVideo && item.sizeBytes >= LARGE_VIDEO_BYTES) {
                val sizeMb = item.sizeBytes / (1024.0 * 1024.0)
                suggestions.getOrPut(item.id) {
                    CleanupSuggestion(
                        mediaId = item.id,
                        reason = CleanupReason.LARGE_VIDEO,
                        score = sizeMb.toFloat(),
                        detail = "大视频 ${"%.0f".format(Locale.US, sizeMb)}MB"
                    )
                }
            }
        }

        return suggestions.values
            .sortedWith(
                compareBy<CleanupSuggestion> { it.reason.ordinal }
                    .thenByDescending { it.score }
            )
            .take(MAX_CLEANUP_ITEMS)
    }

    // ---------------------------------------------------------------------
    // 缓存读写
    // ---------------------------------------------------------------------

    private fun writeCache(result: OrganizeResult): Boolean {
        return try {
            val parent = cacheFile.parentFile
            if (parent != null && !parent.exists() && !parent.mkdirs()) {
                Log.w(TAG, "无法创建缓存目录：${parent.absolutePath}")
                return false
            }
            val temp = File(parent, "${cacheFile.name}.${System.nanoTime()}.tmp")
            val json = result.toJsonString()
            // 缓存文件也设上限，避免异常数据把 filesDir 撑爆。
            if (json.length > MAX_CACHE_BYTES) {
                Log.w(TAG, "整理结果过大，跳过缓存写入：${json.length} 字符")
                return false
            }
            temp.writeText(json, Charsets.UTF_8)
            if (!temp.renameTo(cacheFile)) {
                // 部分文件系统不支持覆盖式 rename。
                cacheFile.delete()
                if (!temp.renameTo(cacheFile)) {
                    temp.delete()
                    return false
                }
            }
            true
        } catch (e: Exception) {
            Log.w(TAG, "写入整理缓存失败", e)
            false
        }
    }

    private fun formatEventTitle(event: EventCluster): String {
        val prefix = if (event.isTripCandidate) "旅行 · " else ""
        if (event.startTimeMs <= 0L) return if (event.isTripCandidate) "旅行" else "事件"
        return try {
            val format = SimpleDateFormat("M月d日", Locale.CHINA)
            val start = format.format(Date(event.startTimeMs))
            val end = format.format(Date(event.endTimeMs))
            if (start == end) "$prefix$start" else "$prefix$start-$end"
        } catch (e: Exception) {
            if (event.isTripCandidate) "旅行" else "事件"
        }
    }

    private fun notifyProgress(
        progress: (OrganizerProgress) -> Unit,
        state: OrganizerProgress
    ) {
        try {
            progress(state)
        } catch (e: Exception) {
            // 回调异常不应中断整理。
            Log.w(TAG, "整理进度回调异常", e)
        }
    }

    companion object {
        private const val TAG = "AutoOrganizer"

        const val CACHE_FILE_NAME = "organizer_cache.json"
        const val CACHE_VERSION = OrganizeResult.CACHE_VERSION

        const val BATCH_SIZE = 200
        // 深度模式扫描查询到的全部图片（上限仅防止异常媒体库撑爆内存），不再只取前 2000 张。
        const val DEFAULT_MAX_ANALYZED_IMAGES = 50_000
        /** 快速模式同样遍历全部照片（最多 5 万张），只使用更轻量的分析，不再只取前 400 张。 */
        const val QUICK_MAX_ANALYZED_IMAGES = 50_000
        const val DEFAULT_MAX_ITEMS = 50_000
        const val MAX_VIDEOS = 5_000

        const val THUMBNAIL_SIZE = 256
        /** 深度模式用更大缩略图，提高人脸/边缘/颜色分析质量。 */
        const val DEEP_THUMBNAIL_SIZE = 384

        /** 人脸检测专用图：优先 768px 系统缩略图，不足时按最长边 1024 采样原图。 */
        const val FACE_DETECTION_THUMBNAIL_SIZE = 768
        const val FACE_DETECTION_MAX_DIMENSION = 1024
        const val FACE_DETECTION_MIN_SIDE = 640
        const val PROGRESS_INTERVAL = 25

        /** 旧截图判定：默认 30 天。 */
        const val OLD_SCREENSHOT_DAYS = 30L
        const val LARGE_VIDEO_BYTES = 200L * 1024 * 1024

        const val MAX_CLEANUP_ITEMS = 2_000
        const val MAX_ALBUM_IDS = 5_000
        const val MAX_EVENT_ALBUMS = 20

        // 场景启发式阈值：仅用于“实验性”智能相册，宁可少收也不要大量误收。
        private const val NATURE_MIN_GREEN_RATIO = 0.30f
        private const val NATURE_MIN_SATURATION = 0.28f
        private const val NATURE_MIN_LUMA = 0.25f
        private const val NIGHT_MAX_LUMA = 0.22f
        private const val NIGHT_MIN_DARK_RATIO = 0.55f
        private const val FOOD_MIN_WARM_RATIO = 0.45f
        private const val FOOD_MIN_SATURATION = 0.30f
        private const val FOOD_MIN_LUMA = 0.25f
        private const val FOOD_MAX_LUMA = 0.80f
        private const val CITY_MIN_EDGE_DENSITY = 0.12f
        private const val CITY_MIN_LUMA = 0.20f
        private const val CITY_MAX_DARK_RATIO = 0.55f
        private const val SUNSET_MIN_WARM_RATIO = 0.28f
        private const val SUNSET_MIN_HIGH_LUMA_RATIO = 0.10f
        private const val SUNSET_MIN_SKY_RATIO = 0.12f
        private const val SNOW_MIN_LUMA = 0.68f
        private const val SNOW_MAX_SATURATION = 0.14f
        private const val SNOW_MIN_HIGH_LUMA_RATIO = 0.45f
        private const val SNOW_MIN_EDGE_DENSITY = 0.04f

        // 增量水位可靠性：大量已分析照片再次出现时回退全量。
        private const val INCREMENTAL_FALLBACK_MIN_ALREADY_ANALYZED = 200
        private const val INCREMENTAL_FALLBACK_ALREADY_PERCENT = 30

        /** 快速增量只新建这些基础分类相册；扩展场景相册仅在旧缓存已存在时追加。 */
        private val BASE_INCREMENTAL_ALBUM_IDS = setOf(
            "screenshots", "documents", "favorites", "blurry"
        )

        // 人脸观测上限：embedding 每张 256 字节，限制总数避免低端机扫描大合影库时内存过高。
        private const val MAX_FACE_OBSERVATIONS = 50_000

        const val QUERY_TIMEOUT_MS = 15_000L
        const val MAX_QUERY_PAGES = 1_000

        const val MAX_CACHE_BYTES = 16L * 1024 * 1024

        private const val DAY_MS = 24L * 60 * 60 * 1000
    }
}
