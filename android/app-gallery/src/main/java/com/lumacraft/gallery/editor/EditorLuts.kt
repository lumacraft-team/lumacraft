package com.lumacraft.gallery.editor

import com.lumacraft.shared.lut.Lut3D
import com.lumacraft.shared.lut.LutPresets

/** 滤镜分类，与相机/桌面端分类命名对齐。 */
enum class LutCategory(val label: String) {
    POPULAR("热门"),
    PORTRAIT("人像"),
    LANDSCAPE("风光"),
    FILM("胶片"),
    NIGHT("夜景"),
    FOOD("美食"),
    MONO("黑白"),
    CINEMA("电影"),
    TREND("潮流")
}

typealias LutTransform = (Float, Float, Float, FloatArray) -> Unit

/** 编辑器滤镜列表项：内置公式或用户导入的 .cube。 */
data class EditorLutItem(
    val id: String,
    val name: String,
    val categoryLabel: String,
    val builtIn: EditorLutDef? = null,
    val info: com.lumacraft.shared.lut.LutInfo? = null
) {
    val isUser: Boolean get() = info != null
}

/**
 * 内置滤镜定义。shared 只提供 6 个基础预设，本模块按比赛要求扩展到 30 款：
 * 复用 shared 的 6 个预设，其余 24 款由代码公式生成（原创近似风格，不使用第三方付费预设名称）。
 *
 * 缩略图使用 17³ LUT 快速生成，实际预览/导出使用 33³，兼顾速度与质量。
 */
data class EditorLutDef(
    val id: String,
    val name: String,
    val category: LutCategory,
    val sharedId: String? = null,
    val transform: LutTransform? = null
)

object EditorLuts {

    private const val PREVIEW_SIZE = 17
    private const val FULL_SIZE = 33

    val all: List<EditorLutDef> by lazy {
        listOf(
            // 热门（shared 预设）
            EditorLutDef("identity", "原始", LutCategory.POPULAR, sharedId = LutPresets.IDENTITY),
            EditorLutDef("film", "胶片", LutCategory.POPULAR, sharedId = LutPresets.FILM),
            EditorLutDef(
                "teal-orange", "青橙", LutCategory.POPULAR,
                sharedId = LutPresets.TEAL_ORANGE
            ),
            EditorLutDef("sunset", "日落", LutCategory.POPULAR, sharedId = LutPresets.SUNSET),
            EditorLutDef("cool", "冷调", LutCategory.POPULAR, sharedId = LutPresets.COOL),

            // 人像
            EditorLutDef("portrait-soft", "柔光人像", LutCategory.PORTRAIT, transform = ::softPortrait),
            EditorLutDef("cream-skin", "奶油肌", LutCategory.PORTRAIT, transform = ::creamSkin),
            EditorLutDef("clear-skin", "通透人像", LutCategory.PORTRAIT, transform = ::clearSkin),
            EditorLutDef("peach", "蜜桃", LutCategory.PORTRAIT, transform = ::peach),

            // 风光
            EditorLutDef("verdant", "山野青翠", LutCategory.LANDSCAPE, transform = ::verdant),
            EditorLutDef("alpine-blue", "高原蓝", LutCategory.LANDSCAPE, transform = ::alpineBlue),
            EditorLutDef("golden-land", "暖阳大地", LutCategory.LANDSCAPE, transform = ::goldenLand),
            EditorLutDef("vivid-land", "风光鲜明", LutCategory.LANDSCAPE, transform = ::vividLand),

            // 胶片
            EditorLutDef("faded-film", "褪色胶片", LutCategory.FILM, transform = ::fadedFilm),
            EditorLutDef("warm-negative", "暖调负片", LutCategory.FILM, transform = ::warmNegative),
            EditorLutDef("cool-negative", "冷调负片", LutCategory.FILM, transform = ::coolNegative),

            // 夜景
            EditorLutDef("neon-night", "霓虹夜色", LutCategory.NIGHT, transform = ::neonNight),
            EditorLutDef("blue-night", "蓝调夜景", LutCategory.NIGHT, transform = ::blueNight),
            EditorLutDef("city-glow", "城市灯火", LutCategory.NIGHT, transform = ::cityGlow),

            // 美食
            EditorLutDef("warm-food", "暖食", LutCategory.FOOD, transform = ::warmFood),
            EditorLutDef("fresh-food", "清新鲜食", LutCategory.FOOD, transform = ::freshFood),

            // 黑白
            EditorLutDef("bw", "黑白", LutCategory.MONO, sharedId = LutPresets.BLACK_WHITE),
            EditorLutDef("silver-contrast", "银盐高反差", LutCategory.MONO, transform = ::silverContrast),
            EditorLutDef("soft-mono", "灰调柔黑", LutCategory.MONO, transform = ::softMono),

            // 电影
            EditorLutDef("cinema-noir", "暗夜电影", LutCategory.CINEMA, transform = ::cinemaNoir),
            EditorLutDef("cinema-warm", "暖影电影", LutCategory.CINEMA, transform = ::cinemaWarm),

            // 潮流
            EditorLutDef("cyber-purple", "赛博紫", LutCategory.TREND, transform = ::cyberPurple),
            EditorLutDef("mint-fresh", "薄荷", LutCategory.TREND, transform = ::mintFresh),
            EditorLutDef("milk-coffee", "奶咖", LutCategory.TREND, transform = ::milkCoffee),
            EditorLutDef("urban-grey", "城市灰", LutCategory.TREND, transform = ::urbanGrey)
        )
    }

    private val byId: Map<String, EditorLutDef> by lazy { all.associateBy { it.id } }

    fun find(id: String?): EditorLutDef? = if (id == null) null else byId[id]

    fun findBySharedId(sharedId: String?): EditorLutDef? {
        if (sharedId.isNullOrBlank()) return null
        return all.firstOrNull { it.sharedId == sharedId } ?: byId[sharedId]
    }

    /** 完整 33³ LUT；内置 shared 预设直接复用内存对象。 */
    fun fullLut(def: EditorLutDef): Lut3D? {
        def.sharedId?.let { shared -> return LutPresets.find(shared)?.lut }
        val transform = def.transform ?: return null
        return buildLut(FULL_SIZE, transform)
    }

    /** 预览用 17³ LUT（shared 预设为 33³，直接复用）。 */
    fun previewLut(def: EditorLutDef): Lut3D? {
        def.sharedId?.let { shared -> return LutPresets.find(shared)?.lut }
        val transform = def.transform ?: return null
        return buildLut(PREVIEW_SIZE, transform)
    }

    private fun buildLut(size: Int, transform: LutTransform): Lut3D {
        val data = FloatArray(size * size * size * 3)
        val denominator = (size - 1).toFloat()
        val out = FloatArray(3)
        var index = 0
        for (b in 0 until size) {
            for (g in 0 until size) {
                for (r in 0 until size) {
                    transform(r / denominator, g / denominator, b / denominator, out)
                    data[index++] = clamp01(out[0])
                    data[index++] = clamp01(out[1])
                    data[index++] = clamp01(out[2])
                }
            }
        }
        return Lut3D(size, data)
    }

    // ---------------------------------------------------------------------
    // 公式（输入/输出 0..1；全部纯函数，可在预览与导出间复用）
    // ---------------------------------------------------------------------

    private fun lum(r: Float, g: Float, b: Float) = 0.2126f * r + 0.7152f * g + 0.0722f * b

    private fun smooth(v: Float): Float {
        val x = clamp01(v)
        return x * x * (3f - 2f * x)
    }

    private fun clamp01(v: Float): Float =
        if (!v.isFinite() || v < 0f) 0f else if (v > 1f) 1f else v

    private fun softPortrait(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = r * 1.02f + 0.015f
        var gg = g * 1.0f + 0.012f
        var bb = b * 0.985f + 0.02f
        rr = (rr - 0.5f) * 0.95f + 0.5f
        gg = (gg - 0.5f) * 0.95f + 0.5f
        bb = (bb - 0.5f) * 0.95f + 0.5f
        rr += (l - rr) * 0.04f
        gg += (l - gg) * 0.04f
        bb += (l - bb) * 0.04f
        out[0] = rr
        out[1] = gg
        out[2] = bb
    }

    private fun creamSkin(r: Float, g: Float, b: Float, out: FloatArray) {
        out[0] = r * 1.06f + 0.035f
        out[1] = g * 1.02f + 0.018f
        out[2] = b * 0.93f + 0.01f
    }

    private fun clearSkin(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val lift = 0.02f * (1f - l)
        out[0] = (r - 0.5f) * 1.05f + 0.5f + lift
        out[1] = (g - 0.5f) * 1.04f + 0.5f + lift
        out[2] = (b - 0.5f) * 1.03f + 0.5f + lift
    }

    private fun peach(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        out[0] = r * 1.08f + 0.02f + 0.015f * l
        out[1] = g * 0.99f + 0.008f
        out[2] = b * 0.94f + 0.012f
    }

    private fun verdant(r: Float, g: Float, b: Float, out: FloatArray) {
        out[0] = (r - 0.5f) * 1.02f + 0.5f
        out[1] = g * 1.09f + 0.012f
        out[2] = b * 0.97f
    }

    private fun alpineBlue(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val shadow = 1f - l
        out[0] = (r - 0.5f) * 1.08f + 0.5f - 0.02f * shadow
        out[1] = (g - 0.5f) * 1.08f + 0.5f + 0.01f * shadow
        out[2] = b * 1.10f + 0.02f + 0.02f * shadow
    }

    private fun goldenLand(r: Float, g: Float, b: Float, out: FloatArray) {
        out[0] = r * 1.08f + 0.02f
        out[1] = g * 1.02f + 0.008f
        out[2] = b * 0.88f
    }

    private fun vividLand(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = (r - 0.5f) * 1.15f + 0.5f
        var gg = (g - 0.5f) * 1.15f + 0.5f
        var bb = (b - 0.5f) * 1.15f + 0.5f
        rr = l + (rr - l) * 1.12f
        gg = l + (gg - l) * 1.12f
        bb = l + (bb - l) * 1.12f
        out[0] = rr
        out[1] = gg
        out[2] = bb
    }

    private fun fadedFilm(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = 0.055f + r * 0.90f
        var gg = 0.06f + g * 0.89f
        var bb = 0.05f + b * 0.88f
        rr += (l - rr) * 0.08f
        gg += (l - gg) * 0.08f
        bb += (l - bb) * 0.08f
        out[0] = rr
        out[1] = gg
        out[2] = bb
    }

    private fun warmNegative(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = smooth(r) * 0.4f + r * 0.6f
        var gg = smooth(g) * 0.3f + g * 0.7f
        var bb = smooth(b) * 0.25f + b * 0.75f
        rr += (l - rr) * 0.06f
        gg += (l - gg) * 0.06f
        bb += (l - bb) * 0.06f
        out[0] = rr + 0.025f
        out[1] = gg + 0.01f
        out[2] = bb - 0.012f
    }

    private fun coolNegative(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = (r - 0.5f) * 1.06f + 0.5f
        var gg = (g - 0.5f) * 1.06f + 0.5f
        var bb = (b - 0.5f) * 1.06f + 0.5f
        rr += (l - rr) * 0.05f
        gg += (l - gg) * 0.03f
        bb += (l - bb) * 0.0f
        out[0] = rr - 0.01f
        out[1] = gg + 0.005f
        out[2] = bb + 0.02f
    }

    private fun neonNight(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val highlight = l
        val shadow = 1f - l
        out[0] = (r - 0.5f) * 1.12f + 0.5f + 0.04f * highlight - 0.02f * shadow
        out[1] = (g - 0.5f) * 1.10f + 0.5f + 0.01f * highlight
        out[2] = (b - 0.5f) * 1.15f + 0.5f + 0.06f * highlight + 0.03f * shadow
    }

    private fun blueNight(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val shadow = 1f - l
        out[0] = r * 0.95f
        out[1] = g * 1.0f + 0.01f * shadow
        out[2] = b * 1.08f + 0.03f * shadow + 0.008f
    }

    private fun cityGlow(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val highlight = l
        val shadow = 1f - l
        out[0] = r + 0.06f * highlight - 0.02f * shadow
        out[1] = g + 0.02f * highlight + 0.01f * shadow
        out[2] = b - 0.02f * highlight + 0.05f * shadow
    }

    private fun warmFood(r: Float, g: Float, b: Float, out: FloatArray) {
        out[0] = r * 1.10f + 0.02f
        out[1] = g * 1.02f + 0.008f
        out[2] = b * 0.89f
    }

    private fun freshFood(r: Float, g: Float, b: Float, out: FloatArray) {
        out[0] = r * 1.02f
        out[1] = g * 1.05f + 0.008f
        out[2] = b * 1.01f + 0.004f
    }

    private fun silverContrast(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val contrasted = (l - 0.5f) * 1.25f + 0.5f
        out[0] = contrasted * 0.98f
        out[1] = contrasted * 0.99f
        out[2] = contrasted
    }

    private fun softMono(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val lifted = 0.03f + l * 0.92f
        out[0] = lifted
        out[1] = lifted
        out[2] = lifted
    }

    private fun cinemaNoir(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = (r - 0.5f) * 1.15f + 0.5f
        var gg = (g - 0.5f) * 1.15f + 0.5f
        var bb = (b - 0.5f) * 1.18f + 0.5f
        rr = l + (rr - l) * 0.72f
        gg = l + (gg - l) * 0.72f
        bb = l + (bb - l) * 0.78f
        out[0] = rr + 0.01f
        out[1] = gg
        out[2] = bb + 0.02f
    }

    private fun cinemaWarm(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val highlight = l
        val shadow = 1f - l
        out[0] = (r - 0.5f) * 1.08f + 0.5f + 0.05f * highlight - 0.02f * shadow
        out[1] = (g - 0.5f) * 1.06f + 0.5f + 0.005f * highlight
        out[2] = (b - 0.5f) * 1.10f + 0.5f + 0.04f * shadow - 0.02f * highlight
    }

    private fun cyberPurple(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        val shadow = 1f - l
        out[0] = r * 1.02f + 0.04f * shadow
        out[1] = g * 0.94f
        out[2] = b * 1.08f + 0.06f * shadow + 0.01f
    }

    private fun mintFresh(r: Float, g: Float, b: Float, out: FloatArray) {
        out[0] = (r - 0.5f) * 0.98f + 0.5f
        out[1] = g * 1.05f + 0.015f
        out[2] = b * 1.03f + 0.01f
    }

    private fun milkCoffee(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = 0.03f + r * 0.94f
        var gg = 0.02f + g * 0.92f
        var bb = 0.01f + b * 0.88f
        rr += (l - rr) * 0.10f
        gg += (l - gg) * 0.10f
        bb += (l - bb) * 0.10f
        out[0] = rr + 0.015f
        out[1] = gg + 0.005f
        out[2] = bb - 0.01f
    }

    private fun urbanGrey(r: Float, g: Float, b: Float, out: FloatArray) {
        val l = lum(r, g, b)
        var rr = l + (r - l) * 0.55f
        var gg = l + (g - l) * 0.55f
        var bb = l + (b - l) * 0.55f
        rr = (rr - 0.5f) * 1.12f + 0.5f
        gg = (gg - 0.5f) * 1.10f + 0.5f
        bb = (bb - 0.5f) * 1.14f + 0.5f
        out[0] = rr - 0.005f
        out[1] = gg
        out[2] = bb + 0.005f
    }
}
