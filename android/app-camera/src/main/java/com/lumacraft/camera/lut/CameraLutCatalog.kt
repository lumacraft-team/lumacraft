package com.lumacraft.camera.lut

import android.util.LruCache
import androidx.annotation.StringRes
import com.lumacraft.camera.R
import com.lumacraft.camera.ai.AiAdaptiveLut
import com.lumacraft.camera.ai.AiLook
import com.lumacraft.camera.ai.SceneType
import com.lumacraft.shared.color.LogProfile
import com.lumacraft.shared.color.LogProfiles
import com.lumacraft.shared.lut.Lut3D
import kotlin.math.pow

/**
 * 相机 LUT 分类。
 *
 * 说明：shared 模块首版只提供 6 个无分类预设，无法满足相机 LUT 条的分类/收藏交互；
 * 按实施计划“shared API 不足时在 app 内实现”，本文件在相机 App 内实现 30 款（含“原始”）
 * 原创程序化 LUT，并复用 shared 的 [Lut3D] 数据结构与 GPU 采样布局。
 * 所有风格均由通用色彩公式生成，不复刻任何第三方付费预设的名称或数据。
 */
enum class LutCategory(@StringRes val titleRes: Int) {
    /** AI 智能风格：每个风格都会按实时场景统计动态生成 LUT，而非固定参数。 */
    AI(R.string.lut_category_ai),
    HOT(R.string.lut_category_hot),
    PORTRAIT(R.string.lut_category_portrait),
    LANDSCAPE(R.string.lut_category_landscape),
    FILM(R.string.lut_category_film),
    NIGHT(R.string.lut_category_night),
    FOOD(R.string.lut_category_food),
    MONO(R.string.lut_category_mono),
    MOVIE(R.string.lut_category_movie),
    TREND(R.string.lut_category_trend),
    /** Log 还原工具组：不计入标准滤镜数量，使用 shared 的近似公式生成 LUT。 */
    LOG_RESTORE(R.string.lut_category_log_restore),
    FAVORITES(R.string.lut_category_favorites)
}

/**
 * LUT 列表项。category 为 null 表示“原始”预设，仅随热门/收藏出现；
 * swatchColors 是 3 个采样色，用于列表渐变缩略图，避免为每个条目生成整张 33³ LUT。
 */
data class CameraLutPreset(
    val id: String,
    val displayName: String,
    val category: LutCategory?,
    val popularity: Int,
    val description: String,
    val restore: Boolean,
    val swatchColors: IntArray,
    /** 非空表示这是 Log 还原工具，LUT 由 shared [LogProfiles] 的近似曲线生成。 */
    val logProfile: LogProfile? = null,
    /** 非空表示这是 AI 智能风格：LUT 会按实时场景统计动态重建。 */
    val aiLook: AiLook? = null
) {
    val isIdentity: Boolean get() = id == CameraLutCatalog.IDENTITY
    val isAi: Boolean get() = aiLook != null
}

/** LUT 风格参数：越靠后的处理越接近最终输出。 */
private data class LutStyle(
    val contrast: Float = 1f,
    val gamma: Float = 1f,
    val saturation: Float = 1f,
    val temperature: Float = 0f,
    val tint: Float = 0f,
    val lift: Float = 0f,
    val fade: Float = 0f,
    val shadowTint: FloatArray? = null,
    val highlightTint: FloatArray? = null,
    val blackAndWhite: Boolean = false
)

private data class PresetSpec(
    val id: String,
    val name: String,
    val category: LutCategory?,
    val popularity: Int,
    val description: String,
    val style: LutStyle,
    val restore: Boolean = false,
    val logProfile: LogProfile? = null,
    val aiLook: AiLook? = null
)

class CameraLutCatalog {

    /** 当前选中的 LUT 会常驻，另外预留 5 个最近使用；33³ Float 约 431KB/个。 */
    private val lutCache = object : LruCache<String, Lut3D>(6) {}

    private val identityLut: Lut3D by lazy { Lut3D.identity(PRESET_SIZE) }

    private val specs: List<PresetSpec> = buildSpecs()

    private val specsById: Map<String, PresetSpec> = specs.associateBy { it.id }

    private val aliasMap: Map<String, String> = mapOf(
        // 与 shared 预设 id 对齐，保证相册通过 InteropContract 传入的 id 可用。
        "film" to "film-gold",
        "bw" to "mono",
        "cool" to "blues",
        "preset:film" to "film-gold",
        "preset:bw" to "mono",
        "preset:cool" to "blues",
        // 旧版本把 Log 还原混在电影分类；保留 id 兼容相册/配方与 Intent 调用。
        "slog3-restore" to "log-slog3",
        "vlog-restore" to "log-vlog",
        "logc-restore" to "log-logc",
        "preset:slog3-restore" to "log-slog3",
        "preset:vlog-restore" to "log-vlog",
        "preset:logc-restore" to "log-logc"
    )

    val presets: List<CameraLutPreset> = specs.map { spec ->
        CameraLutPreset(
            id = spec.id,
            displayName = spec.name,
            category = spec.category,
            popularity = spec.popularity,
            description = spec.description,
            restore = spec.restore || spec.logProfile != null,
            swatchColors = spec.logProfile?.let { buildLogSwatch(it) }
                ?: buildSwatch(spec.style),
            logProfile = spec.logProfile,
            aiLook = spec.aiLook
        )
    }

    private val presetsById: Map<String, CameraLutPreset> = presets.associateBy { it.id }

    /** 分类条顺序：热门 → 各主分类 → 收藏。 */
    val filterCategories: List<LutCategory> = listOf(
        LutCategory.AI,
        LutCategory.HOT,
        LutCategory.PORTRAIT,
        LutCategory.LANDSCAPE,
        LutCategory.FILM,
        LutCategory.NIGHT,
        LutCategory.FOOD,
        LutCategory.MONO,
        LutCategory.MOVIE,
        LutCategory.TREND,
        LutCategory.LOG_RESTORE,
        LutCategory.FAVORITES
    )

    fun find(id: String?): CameraLutPreset? {
        val trimmed = id?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        val normalized = trimmed.substringAfterLast(':')
        val resolvedId = aliasMap[trimmed] ?: aliasMap[normalized] ?: normalized
        return presetsById[resolvedId]
            ?: presetsById[trimmed]
            ?: presets.firstOrNull { it.displayName == normalized }
    }

    fun presetsFor(category: LutCategory, favorites: Set<String>): List<CameraLutPreset> {
        return when (category) {
            LutCategory.HOT -> presets
                // AI 风格只在「AI 智能」分类出现，不挤占热门/收藏列表。
                .filter { !it.isAi && (it.isIdentity || it.popularity >= HOT_POPULARITY_THRESHOLD) }
                .sortedWith(
                    compareByDescending<CameraLutPreset> { it.popularity }
                        .thenBy { it.displayName }
                )
            LutCategory.FAVORITES -> presets
                .filter { favorites.contains(it.id) }
                .sortedWith(compareByDescending<CameraLutPreset> { it.popularity })
            else -> presets
                .filter { it.category == category }
                .sortedWith(compareByDescending<CameraLutPreset> { it.popularity })
        }
    }

    /**
     * 生成/读取 LUT。可能耗时数十毫秒，调用方必须在后台线程执行；
     * 缓存只保留最近 6 个，避免 30 款全部生成后占用约 13MB 堆内存。
     */
    fun lut(preset: CameraLutPreset): Lut3D {
        if (preset.isIdentity) return identityLut
        synchronized(lutCache) {
            lutCache.get(preset.id)?.let { return it }
        }
        val profile = preset.logProfile
        val spec = specsById[preset.id]
            ?: throw IllegalArgumentException("未知 LUT 预设：${preset.id}")
        val generated = when {
            spec.aiLook != null -> AiAdaptiveLut.build(
                spec.aiLook,
                AiAdaptiveLut.NEUTRAL_STATS,
                SceneType.OTHER
            )
            // Log 还原工具：shared 的公开公式反解 + Rec.709 编码（近似，非厂商官方 LUT）。
            profile != null -> LogProfiles.generateLut(profile, PRESET_SIZE)
            else -> generate(spec.style)
        }
        synchronized(lutCache) {
            lutCache.put(preset.id, generated)
        }
        return generated
    }

    fun clearCache() {
        synchronized(lutCache) { lutCache.evictAll() }
    }

    private fun generate(style: LutStyle): Lut3D {
        val size = PRESET_SIZE
        val data = FloatArray(size * size * size * 3)
        val denominator = (size - 1).toFloat()
        val out = FloatArray(3)
        var index = 0
        // 与 shared Lut3D 的索引约定一致：红通道变化最快。
        for (b in 0 until size) {
            for (g in 0 until size) {
                for (r in 0 until size) {
                    applyStyle(style, r / denominator, g / denominator, b / denominator, out)
                    data[index++] = out[0]
                    data[index++] = out[1]
                    data[index++] = out[2]
                }
            }
        }
        return Lut3D(size, data)
    }

    private fun applyStyle(
        style: LutStyle,
        sourceR: Float,
        sourceG: Float,
        sourceB: Float,
        out: FloatArray
    ) {
        var r = sourceR.coerceIn(0f, 1f)
        var g = sourceG.coerceIn(0f, 1f)
        var b = sourceB.coerceIn(0f, 1f)

        // 1) 伽马 + 对比度（围绕 0.5 中灰）。
        r = curve(r, style.gamma, style.contrast)
        g = curve(g, style.gamma, style.contrast)
        b = curve(b, style.gamma, style.contrast)

        // 2) 饱和度（向 Rec.709 亮度混合）。
        val luma = luminance(r, g, b)
        r = luma + (r - luma) * style.saturation
        g = luma + (g - luma) * style.saturation
        b = luma + (b - luma) * style.saturation

        // 3) 分离色调：阴影/高光染色，系数刻意保守，避免肤色完全失真。
        val shadow = (1f - luma).coerceIn(0f, 1f)
        val highlight = luma.coerceIn(0f, 1f)
        style.shadowTint?.let { tint ->
            r += tint[0] * shadow * 0.12f
            g += tint[1] * shadow * 0.12f
            b += tint[2] * shadow * 0.12f
        }
        style.highlightTint?.let { tint ->
            r += tint[0] * highlight * 0.12f
            g += tint[1] * highlight * 0.12f
            b += tint[2] * highlight * 0.12f
        }

        // 4) 色温与色调（近似，非白平衡标定）。
        val warm = style.temperature * (0.06f + 0.10f * shadow)
        r += warm
        b -= warm
        g += style.tint * 0.06f
        r -= style.tint * 0.03f
        b -= style.tint * 0.03f

        // 5) 褪色（向 0.5 混合）与提黑。
        if (style.fade > 0f) {
            val f = style.fade.coerceIn(0f, 0.5f)
            r = r * (1f - f) + 0.5f * f
            g = g * (1f - f) + 0.5f * f
            b = b * (1f - f) + 0.5f * f
        }
        if (style.lift > 0f) {
            val l = style.lift.coerceIn(0f, 0.2f)
            r = l + r * (1f - l)
            g = l + g * (1f - l)
            b = l + b * (1f - l)
        }

        // 6) 黑白：最后一步去色，保留曲线/褪色的明暗关系。
        if (style.blackAndWhite) {
            val y = luminance(r, g, b)
            r = y
            g = y
            b = y
        }

        out[0] = r.coerceIn(0f, 1f)
        out[1] = g.coerceIn(0f, 1f)
        out[2] = b.coerceIn(0f, 1f)
    }

    private fun curve(value: Float, gamma: Float, contrast: Float): Float {
        val v = value.coerceIn(0f, 1f).pow(gamma.coerceIn(0.5f, 2f))
        return (v - 0.5f) * contrast.coerceIn(0.5f, 2f) + 0.5f
    }

    private fun luminance(r: Float, g: Float, b: Float): Float =
        0.2126f * r + 0.7152f * g + 0.0722f * b

    /** Log 还原工具的缩略色：把相同采样输入按还原曲线映射，提示工具语义。 */
    private fun buildLogSwatch(profile: LogProfile): IntArray {
        val samples = arrayOf(
            floatArrayOf(0.18f, 0.24f, 0.32f),
            floatArrayOf(0.52f, 0.46f, 0.40f),
            floatArrayOf(0.90f, 0.80f, 0.66f)
        )
        return IntArray(samples.size) { index ->
            val sample = samples[index]
            argb(
                LogProfiles.toRec709(profile, sample[0]),
                LogProfiles.toRec709(profile, sample[1]),
                LogProfiles.toRec709(profile, sample[2])
            )
        }
    }

    private fun buildSwatch(style: LutStyle): IntArray {
        // 三个代表色：暗部、中间调、亮部；用于列表渐变的色彩印象。
        val samples = arrayOf(
            floatArrayOf(0.18f, 0.24f, 0.32f),
            floatArrayOf(0.52f, 0.46f, 0.40f),
            floatArrayOf(0.90f, 0.80f, 0.66f)
        )
        val out = FloatArray(3)
        return IntArray(samples.size) { index ->
            val sample = samples[index]
            applyStyle(style, sample[0], sample[1], sample[2], out)
            argb(out[0], out[1], out[2])
        }
    }

    private fun argb(r: Float, g: Float, b: Float): Int {
        val ri = (r.coerceIn(0f, 1f) * 255f + 0.5f).toInt().coerceIn(0, 255)
        val gi = (g.coerceIn(0f, 1f) * 255f + 0.5f).toInt().coerceIn(0, 255)
        val bi = (b.coerceIn(0f, 1f) * 255f + 0.5f).toInt().coerceIn(0, 255)
        return (0xFF shl 24) or (ri shl 16) or (gi shl 8) or bi
    }

    private fun buildSpecs(): List<PresetSpec> {
        val identity = LutStyle()
        // AI 智能风格：LUT 在运行时按场景统计重建；这里只登记预设与基础说明。
        val aiSpecs = AiLook.entries.map { look ->
            PresetSpec(
                id = look.presetId,
                name = look.displayName,
                category = LutCategory.AI,
                popularity = 100,
                description = look.description,
                style = identity,
                aiLook = look
            )
        }
        return aiSpecs + listOf(
            PresetSpec(
                IDENTITY, "原始", null, 100,
                "不应用 LUT，保留相机原始色彩", identity
            ),

            // 人像
            PresetSpec(
                "clear", "清透", LutCategory.PORTRAIT, 96,
                "轻微提亮与去灰，肤色干净通透",
                LutStyle(contrast = 1.07f, gamma = 0.98f, saturation = 1.05f, temperature = 0.05f)
            ),
            PresetSpec(
                "milk-coffee", "奶咖", LutCategory.PORTRAIT, 84,
                "低饱和暖调，柔和的咖啡馆氛围",
                LutStyle(
                    contrast = 0.96f, saturation = 0.92f, temperature = 0.28f,
                    fade = 0.10f, lift = 0.03f,
                    highlightTint = floatArrayOf(0.6f, 0.35f, 0.1f)
                )
            ),
            PresetSpec(
                "cool-white", "冷白", LutCategory.PORTRAIT, 93,
                "冷色白平衡与干净高光，适合日常人像",
                LutStyle(
                    contrast = 1.04f, saturation = 0.95f, temperature = -0.25f,
                    highlightTint = floatArrayOf(0.1f, 0.3f, 0.8f)
                )
            ),
            PresetSpec(
                "cream", "奶油", LutCategory.PORTRAIT, 90,
                "奶油质感低对比，柔化高光",
                LutStyle(
                    contrast = 0.95f, saturation = 0.9f, temperature = 0.18f,
                    fade = 0.12f, lift = 0.05f
                )
            ),

            // 风光
            PresetSpec(
                "forest", "森林", LutCategory.LANDSCAPE, 82,
                "强化绿色层次与自然通透感",
                LutStyle(
                    contrast = 1.1f, saturation = 1.12f, temperature = 0.02f, tint = 0.08f,
                    shadowTint = floatArrayOf(0.05f, 0.55f, 0.2f)
                )
            ),
            PresetSpec(
                "coast", "海岸", LutCategory.LANDSCAPE, 80,
                "青蓝水面与暖色沙滩的冷暖对比",
                LutStyle(
                    contrast = 1.12f, saturation = 1.06f, temperature = -0.15f,
                    shadowTint = floatArrayOf(0.0f, 0.35f, 0.75f),
                    highlightTint = floatArrayOf(0.5f, 0.45f, 0.2f)
                )
            ),
            PresetSpec(
                "mountain", "山野", LutCategory.LANDSCAPE, 78,
                "高对比山脊与沉稳的自然色",
                LutStyle(
                    contrast = 1.14f, saturation = 1.08f, temperature = 0.05f,
                    shadowTint = floatArrayOf(0.1f, 0.4f, 0.3f),
                    highlightTint = floatArrayOf(0.6f, 0.4f, 0.15f)
                )
            ),
            PresetSpec(
                "sunset", "落日", LutCategory.LANDSCAPE, 95,
                "暖橙高光与紫调阴影，强化日落氛围",
                LutStyle(
                    contrast = 1.06f, saturation = 1.15f, temperature = 0.38f,
                    highlightTint = floatArrayOf(0.9f, 0.45f, 0.1f),
                    shadowTint = floatArrayOf(0.35f, 0.05f, 0.4f)
                )
            ),
            PresetSpec(
                "mist", "薄雾", LutCategory.LANDSCAPE, 74,
                "低对比雾感与空气透视",
                LutStyle(
                    contrast = 0.9f, saturation = 0.88f, temperature = -0.05f,
                    fade = 0.2f, lift = 0.07f
                )
            ),

            // 胶片
            PresetSpec(
                "film-gold", "胶片金", LutCategory.FILM, 94,
                "暖金色胶片，轻微褪色与柔和高光",
                LutStyle(
                    contrast = 1.06f, saturation = 0.92f, temperature = 0.22f,
                    fade = 0.08f,
                    highlightTint = floatArrayOf(0.8f, 0.55f, 0.15f),
                    shadowTint = floatArrayOf(0.2f, 0.25f, 0.3f)
                )
            ),
            PresetSpec(
                "film-teal", "胶片青", LutCategory.FILM, 81,
                "青绿阴影与暖黄高光的经典胶片配色",
                LutStyle(
                    contrast = 1.03f, saturation = 0.9f, temperature = 0.03f,
                    fade = 0.1f,
                    shadowTint = floatArrayOf(0.0f, 0.5f, 0.6f),
                    highlightTint = floatArrayOf(0.7f, 0.45f, 0.2f)
                )
            ),
            PresetSpec(
                "silver", "银盐", LutCategory.FILM, 76,
                "细腻银盐黑白，保留柔和灰阶",
                LutStyle(contrast = 1.12f, gamma = 0.96f, fade = 0.04f, blackAndWhite = true)
            ),
            PresetSpec(
                "vintage", "复古", LutCategory.FILM, 85,
                "褪色暖调与棕褐阴影，复古胶片观感",
                LutStyle(
                    contrast = 1.0f, saturation = 0.8f, temperature = 0.3f,
                    fade = 0.16f, lift = 0.05f,
                    shadowTint = floatArrayOf(0.5f, 0.3f, 0.1f)
                )
            ),

            // 夜景
            PresetSpec(
                "nightfall", "夜幕", LutCategory.NIGHT, 79,
                "深蓝阴影与高对比，强化夜色层次",
                LutStyle(
                    contrast = 1.2f, gamma = 0.92f, saturation = 1.05f, temperature = -0.22f,
                    shadowTint = floatArrayOf(0.05f, 0.15f, 0.6f)
                )
            ),
            PresetSpec(
                "neon", "霓虹", LutCategory.NIGHT, 92,
                "洋红阴影与青色高光的城市霓虹",
                LutStyle(
                    contrast = 1.18f, saturation = 1.35f, temperature = -0.1f, tint = 0.12f,
                    shadowTint = floatArrayOf(0.7f, 0.0f, 0.6f),
                    highlightTint = floatArrayOf(0.0f, 0.6f, 0.9f)
                )
            ),
            PresetSpec(
                "blues", "蓝调", LutCategory.NIGHT, 77,
                "冷蓝夜景与安静的蓝调氛围",
                LutStyle(
                    contrast = 1.1f, saturation = 1.0f, temperature = -0.35f,
                    shadowTint = floatArrayOf(0.0f, 0.25f, 0.8f)
                )
            ),

            // 美食
            PresetSpec(
                "warm-food", "暖食", LutCategory.FOOD, 83,
                "提升暖色与饱和度，让食物更诱人",
                LutStyle(
                    contrast = 1.05f, saturation = 1.18f, temperature = 0.32f,
                    highlightTint = floatArrayOf(0.9f, 0.55f, 0.2f)
                )
            ),
            PresetSpec(
                "honey", "蜜糖", LutCategory.FOOD, 75,
                "蜂蜜般的金色高光与柔和中间调",
                LutStyle(
                    contrast = 1.03f, saturation = 1.12f, temperature = 0.25f,
                    highlightTint = floatArrayOf(1.0f, 0.7f, 0.25f)
                )
            ),
            PresetSpec(
                "warm-sun", "暖阳", LutCategory.FOOD, 72,
                "午后阳光般的暖色与轻微低对比",
                LutStyle(
                    contrast = 0.98f, saturation = 1.04f, temperature = 0.28f,
                    fade = 0.05f,
                    highlightTint = floatArrayOf(0.9f, 0.6f, 0.3f)
                )
            ),

            // 黑白
            PresetSpec(
                "mono", "黑白", LutCategory.MONO, 88,
                "中性黑白，灰阶过渡自然",
                LutStyle(contrast = 1.0f, blackAndWhite = true)
            ),
            PresetSpec(
                "mono-high", "高反差黑白", LutCategory.MONO, 71,
                "强对比黑白，强调结构与光影",
                LutStyle(contrast = 1.36f, gamma = 0.9f, blackAndWhite = true)
            ),

            // 电影
            PresetSpec(
                "movie-green", "电影绿", LutCategory.MOVIE, 86,
                "青绿阴影与暖肤色，电影感正片",
                LutStyle(
                    contrast = 1.14f, saturation = 0.96f, fade = 0.04f,
                    shadowTint = floatArrayOf(0.0f, 0.45f, 0.4f),
                    highlightTint = floatArrayOf(0.8f, 0.45f, 0.2f)
                )
            ),
            PresetSpec(
                "movie-warm", "电影暖", LutCategory.MOVIE, 84,
                "暖高光与蓝阴影的电影级冷暖分离",
                LutStyle(
                    contrast = 1.1f, saturation = 0.98f, temperature = 0.2f, fade = 0.06f,
                    shadowTint = floatArrayOf(0.1f, 0.2f, 0.5f),
                    highlightTint = floatArrayOf(0.9f, 0.5f, 0.2f)
                )
            ),
            PresetSpec(
                "teal-orange", "青橙", LutCategory.MOVIE, 98,
                "青橙对比，人像与城市夜色的通用电影色",
                LutStyle(
                    contrast = 1.16f, saturation = 1.1f,
                    shadowTint = floatArrayOf(0.0f, 0.55f, 0.65f),
                    highlightTint = floatArrayOf(1.0f, 0.5f, 0.1f)
                )
            ),
            // 潮流
            PresetSpec(
                "cyber", "赛博", LutCategory.TREND, 89,
                "高饱和洋红/青色，赛博朋克夜色",
                LutStyle(
                    contrast = 1.22f, saturation = 1.4f, temperature = -0.08f, tint = 0.18f,
                    shadowTint = floatArrayOf(0.8f, 0.0f, 0.7f),
                    highlightTint = floatArrayOf(0.0f, 0.65f, 1.0f)
                )
            ),
            PresetSpec(
                "dream", "梦境", LutCategory.TREND, 70,
                "柔焦般的低对比与紫粉高光",
                LutStyle(
                    contrast = 0.9f, saturation = 0.92f, temperature = 0.12f,
                    fade = 0.22f, lift = 0.08f,
                    highlightTint = floatArrayOf(0.6f, 0.4f, 0.8f)
                )
            ),

            // Log 还原工具组（独立组，不计入标准滤镜数量）。
            // 使用 shared LogProfiles 的公开公式近似反解，非厂商官方 Log 管线。
            PresetSpec(
                "log-slog3", "S-Log3 还原", LutCategory.LOG_RESTORE, 64,
                "S-Log3 近似还原（模拟；非真 Log 采集，非厂商官方 LUT）",
                LutStyle(), restore = true, logProfile = LogProfile.S_LOG3
            ),
            PresetSpec(
                "log-vlog", "V-Log 还原", LutCategory.LOG_RESTORE, 62,
                "V-Log 近似还原（模拟；非真 Log 采集，非厂商官方 LUT）",
                LutStyle(), restore = true, logProfile = LogProfile.V_LOG
            ),
            PresetSpec(
                "log-logc", "LogC 还原", LutCategory.LOG_RESTORE, 60,
                "LogC 近似还原（模拟；非真 Log 采集，非厂商官方 LUT）",
                LutStyle(), restore = true, logProfile = LogProfile.LOG_C
            ),
            PresetSpec(
                "log-hlg", "HLG 还原", LutCategory.LOG_RESTORE, 58,
                "HLG 近似还原（模拟；BT.2100 近似映射到 SDR，非厂商官方 LUT）",
                LutStyle(), restore = true, logProfile = LogProfile.HLG
            )
        )
    }

    companion object {
        const val IDENTITY = "identity"
        const val PRESET_SIZE = 33

        /** 热门分类只展示高热度预设；其余通过主分类访问。 */
        private const val HOT_POPULARITY_THRESHOLD = 85
    }
}
