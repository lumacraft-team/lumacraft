package com.lumacraft.shared.lut

import java.util.Locale

/**
 * 缩略图渲染接口。UI 层可注入 Bitmap/GL 实现；shared 默认实现返回 ARGB 像素数组，
 * 避免让纯 JVM 单测依赖 android.graphics。
 */
fun interface LutThumbnailRenderer {
    /**
     * @return 长度为 width*height 的 ARGB 像素数组。
     * @throws IllegalArgumentException 尺寸非法时抛出，由目录层捕获并跳过该缩略图。
     */
    fun render(preset: LutPreset, width: Int, height: Int): IntArray
}

/**
 * 默认缩略图：合成包含肤色、天空、绿植与灰阶的色卡，再套用预设 LUT。
 * 相比纯渐变，色卡更能体现滤镜对肤色/天空/植被的影响，且完全由代码生成。
 */
object SwatchThumbnailRenderer : LutThumbnailRenderer {

    private const val MAX_DIMENSION = 1024
    private const val MAX_PIXELS = 512 * 512

    override fun render(preset: LutPreset, width: Int, height: Int): IntArray {
        require(width in 1..MAX_DIMENSION && height in 1..MAX_DIMENSION) {
            "缩略图尺寸非法：${width}x$height"
        }
        require(width * height <= MAX_PIXELS) { "缩略图像素过多：${width * height}" }

        val pixels = IntArray(width * height)
        val w = width.toFloat()
        val h = height.toFloat()
        var index = 0
        for (y in 0 until height) {
            val v = (y + 0.5f) / h
            for (x in 0 until width) {
                val u = (x + 0.5f) / w
                pixels[index++] = sampleSwatch(u, v)
            }
        }
        return preset.lut.applyToPixels(pixels, 1f)
    }

    /** 色卡布局：上 45% 是三段肤色/天空/阴影，下 55% 是灰阶与高饱和色块。 */
    private fun sampleSwatch(u: Float, v: Float): Int {
        val r: Float
        val g: Float
        val b: Float
        when {
            v < 0.45f -> {
                // 上半部分：从左到右分别为肤色、天空、阴影绿植。
                when {
                    u < 0.34f -> {
                        r = 0.86f - v * 0.25f
                        g = 0.68f - v * 0.22f
                        b = 0.56f - v * 0.20f
                    }
                    u < 0.67f -> {
                        r = 0.36f + v * 0.15f
                        g = 0.58f + v * 0.18f
                        b = 0.88f + v * 0.10f
                    }
                    else -> {
                        r = 0.20f + v * 0.10f
                        g = 0.38f + v * 0.18f
                        b = 0.22f + v * 0.08f
                    }
                }
            }
            else -> {
                val t = (v - 0.45f) / 0.55f
                if (u < 0.5f) {
                    // 左半：灰阶。
                    val level = (u * 2f) * (1f - t) + t * 0.95f
                    r = level
                    g = level
                    b = level
                } else {
                    // 右半：红/黄/绿/蓝四色渐变。
                    val local = ((u - 0.5f) * 2f + t * 0.25f) % 1f
                    when {
                        local < 0.25f -> {
                            r = 0.95f
                            g = 0.15f + local * 2f
                            b = 0.12f
                        }
                        local < 0.5f -> {
                            r = 0.95f
                            g = 0.85f
                            b = 0.10f
                        }
                        local < 0.75f -> {
                            r = 0.15f
                            g = 0.78f
                            b = 0.25f
                        }
                        else -> {
                            r = 0.12f
                            g = 0.35f
                            b = 0.92f
                        }
                    }
                }
            }
        }
        return pack(r, g, b)
    }

    private fun pack(r: Float, g: Float, b: Float): Int {
        val rc = (r.coerceIn(0f, 1f) * 255f + 0.5f).toInt()
        val gc = (g.coerceIn(0f, 1f) * 255f + 0.5f).toInt()
        val bc = (b.coerceIn(0f, 1f) * 255f + 0.5f).toInt()
        return (0xFF shl 24) or (rc shl 16) or (gc shl 8) or bc
    }
}

/**
 * 滤镜目录的可持久化状态（收藏 + 最近使用）。UI 可序列化到 SharedPreferences/JSON，
 * 启动时通过 [LutCatalog.restoreState] 恢复。
 */
data class LutCatalogState(
    val favoriteIds: List<String> = emptyList(),
    val recentIds: List<String> = emptyList()
)

/**
 * 滤镜目录：分类、热门排序、收藏、最近使用、搜索、缩略图。
 *
 * 设计为纯 Kotlin（不依赖 Context），UI 可持有单例；收藏/最近使用状态由调用方持久化
 * （例如 SharedPreferences），目录本身只做内存态排序与去重。
 *
 * 线程安全：所有可变状态由 [lock] 保护；读取方法返回快照列表，调用方遍历时不受并发修改影响。
 */
class LutCatalog(
    presets: List<LutPreset> = LutPresets.all(),
    private val thumbnailRenderer: LutThumbnailRenderer = SwatchThumbnailRenderer,
    private val maxRecent: Int = 12,
    private val maxFavorites: Int = 64
) {

    init {
        require(maxRecent > 0) { "maxRecent 必须大于 0" }
        require(maxFavorites > 0) { "maxFavorites 必须大于 0" }
        val ids = HashSet<String>(presets.size)
        for (preset in presets) {
            require(preset.id.isNotBlank()) { "预设 id 不能为空" }
            require(ids.add(preset.id)) { "预设 id 重复：${preset.id}" }
        }
    }

    private val lock = Any()
    private val presets: List<LutPreset> = presets.toList()
    private val byId: Map<String, LutPreset> = this.presets.associateBy { it.id }
    private val favorites = LinkedHashSet<String>()
    private val recent = ArrayDeque<String>()

    /** 全部分类预设（含原始），顺序与 [LutPresets.all] 一致。 */
    fun all(): List<LutPreset> = presets

    fun find(id: String): LutPreset? = byId[id]

    /** 目录中实际出现的分类（热门除外），按枚举顺序返回。 */
    fun categories(): List<LutCategory> {
        val used = HashSet<LutCategory>()
        for (preset in presets) {
            if (preset.category != LutCategory.POPULAR) used.add(preset.category)
        }
        return LutCategory.realCategories().filter { used.contains(it) }
    }

    /**
     * 分类列表。热门分类按全库热度排序；其他分类内部按热度排序。
     * @param favoritesFirst 是否把收藏项排在分类前面（相机 LUT 条常用）。
     */
    fun list(category: LutCategory, favoritesFirst: Boolean = true): List<LutPreset> {
        val base = if (category == LutCategory.POPULAR) {
            presets.sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
        } else {
            presets.filter { it.category == category }
                .sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
        }
        if (!favoritesFirst) return base
        return favoritesSorted(base)
    }

    /** 热门排序：热度降序，同热度按 id 保证稳定。 */
    fun popular(limit: Int = 12): List<LutPreset> {
        if (limit <= 0) return emptyList()
        return presets
            .sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
            .take(limit)
    }

    /**
     * 搜索：匹配名称、id、描述与分类中文名，忽略大小写与首尾空白。
     * 空查询返回按热度排序的全部预设，便于 UI 复用同一入口。
     */
    fun search(query: String?): List<LutPreset> {
        val keyword = query?.trim()?.lowercase(Locale.US).orEmpty()
        if (keyword.isEmpty()) {
            return presets.sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
        }
        return presets.filter { preset ->
            preset.displayName.lowercase(Locale.US).contains(keyword) ||
                preset.id.lowercase(Locale.US).contains(keyword) ||
                preset.description.lowercase(Locale.US).contains(keyword) ||
                preset.category.displayName.lowercase(Locale.US).contains(keyword)
        }.sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
    }

    // ------------------------------------------------------------------
    // 收藏
    // ------------------------------------------------------------------

    fun isFavorite(id: String): Boolean = synchronized(lock) { favorites.contains(id) }

    fun favoriteIds(): Set<String> = synchronized(lock) { LinkedHashSet(favorites) }

    /**
     * 切换收藏状态。id 不存在或收藏数量已达上限（新增时）返回 false。
     * 已达上限时允许取消已有收藏，避免用户被“锁死”。
     */
    fun toggleFavorite(id: String): Boolean = synchronized(lock) {
        if (!byId.containsKey(id)) return@synchronized false
        if (favorites.contains(id)) {
            favorites.remove(id)
            return@synchronized true
        }
        if (favorites.size >= maxFavorites) return@synchronized false
        favorites.add(id)
        true
    }

    fun setFavorite(id: String, favorite: Boolean): Boolean = synchronized(lock) {
        if (!byId.containsKey(id)) return@synchronized false
        if (favorite) {
            if (favorites.contains(id)) return@synchronized true
            if (favorites.size >= maxFavorites) return@synchronized false
            favorites.add(id)
        } else {
            favorites.remove(id)
        }
        true
    }

    fun favorites(): List<LutPreset> = synchronized(lock) {
        favorites.mapNotNull { byId[it] }
    }

    // ------------------------------------------------------------------
    // 最近使用
    // ------------------------------------------------------------------

    /** 记录一次使用：移动到队首，重复使用不会产生重复项，超过上限淘汰最旧项。 */
    fun markUsed(id: String): Boolean = synchronized(lock) {
        if (!byId.containsKey(id)) return@synchronized false
        recent.remove(id)
        recent.addFirst(id)
        while (recent.size > maxRecent) recent.removeLast()
        true
    }

    fun recent(limit: Int = maxRecent): List<LutPreset> = synchronized(lock) {
        if (limit <= 0) return@synchronized emptyList()
        recent.take(limit).mapNotNull { byId[it] }
    }

    fun clearRecent() {
        synchronized(lock) { recent.clear() }
    }

    /** 供 UI 持久化最近使用（如 SharedPreferences）。 */
    fun recentIds(): List<String> = synchronized(lock) { recent.toList() }

    /** 导出收藏 + 最近使用快照，供 UI 持久化。 */
    fun snapshotState(): LutCatalogState = synchronized(lock) {
        LutCatalogState(favorites.toList(), recent.toList())
    }

    /**
     * 恢复收藏 + 最近使用。未知 id 会被丢弃，数量按构造参数上限裁剪；
     * 重复 id 去重，保证目录内部状态始终合法。
     */
    fun restoreState(state: LutCatalogState) {
        synchronized(lock) {
            favorites.clear()
            state.favoriteIds.asSequence()
                .filter { byId.containsKey(it) }
                .distinct()
                .take(maxFavorites)
                .forEach { favorites.add(it) }
            recent.clear()
            state.recentIds.asSequence()
                .filter { byId.containsKey(it) }
                .distinct()
                .take(maxRecent)
                .forEach { recent.addLast(it) }
        }
    }

    // ------------------------------------------------------------------
    // 缩略图
    // ------------------------------------------------------------------

    /**
     * 渲染单个预设缩略图。未知 id、非法尺寸或渲染异常都返回 null，绝不把异常抛给列表 UI。
     */
    fun renderThumbnail(presetId: String, width: Int, height: Int): IntArray? {
        val preset = byId[presetId] ?: return null
        return try {
            thumbnailRenderer.render(preset, width, height)
        } catch (oom: OutOfMemoryError) {
            // 缩略图属于可降级资源：内存不足时让 UI 显示占位图，而不是让进程崩溃。
            null
        } catch (e: Exception) {
            null
        }
    }

    /**
     * 批量渲染缩略图（顺序执行，避免同时生成过多 33³ LUT 造成内存峰值）。
     * 失败的项直接跳过；[maxCount] 防止一次请求过多。
     */
    fun renderThumbnails(
        presetIds: List<String>,
        width: Int,
        height: Int,
        maxCount: Int = 64
    ): Map<String, IntArray> {
        if (maxCount <= 0) return emptyMap()
        val result = LinkedHashMap<String, IntArray>()
        for (id in presetIds) {
            if (result.size >= maxCount) break
            if (result.containsKey(id)) continue
            val pixels = renderThumbnail(id, width, height) ?: continue
            result[id] = pixels
        }
        return result
    }

    private fun favoritesSorted(base: List<LutPreset>): List<LutPreset> {
        val favoriteSet = synchronized(lock) { favorites.toSet() }
        if (favoriteSet.isEmpty()) return base
        val first = base.filter { favoriteSet.contains(it.id) }
            .sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
        val rest = base.filter { !favoriteSet.contains(it.id) }
        return first + rest
    }
}
