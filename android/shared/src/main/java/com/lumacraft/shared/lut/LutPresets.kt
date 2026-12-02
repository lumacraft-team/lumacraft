package com.lumacraft.shared.lut

import com.lumacraft.shared.color.ColorMath
import kotlin.math.pow

/**
 * 滤镜分类。
 *
 * [POPULAR] 是虚拟的「热门」聚合分类，本身不分配给具体预设；
 * 其余 8 类与产品文档一致（人像/风光/胶片/夜景/美食/黑白/电影/潮流）。
 */
enum class LutCategory(val displayName: String) {
    POPULAR("热门"),
    PORTRAIT("人像"),
    LANDSCAPE("风光"),
    FILM("胶片"),
    NIGHT("夜景"),
    FOOD("美食"),
    MONO("黑白"),
    CINEMA("电影"),
    TREND("潮流");

    companion object {
        /** 真实分类（不含虚拟的热门聚合）。 */
        fun realCategories(): List<LutCategory> = values().filter { it != POPULAR }
    }
}

/**
 * 分离色调的目标颜色，数值是加到阴影/高光上的线性偏移量。
 * 全部为色调方向描述，不绑定任何第三方滤镜名称。
 */
enum class SplitTint(val r: Float, val g: Float, val b: Float) {
    NEUTRAL(0f, 0f, 0f),
    TEAL(-0.08f, 0.04f, 0.10f),
    BLUE(-0.05f, 0.00f, 0.12f),
    ORANGE(0.12f, 0.05f, -0.06f),
    AMBER(0.10f, 0.07f, -0.04f),
    MAGENTA(0.10f, -0.04f, 0.08f),
    GREEN(-0.04f, 0.08f, -0.02f),
    PURPLE(0.07f, -0.05f, 0.12f),
    WARM_BROWN(0.09f, 0.04f, -0.01f),
    COOL_GRAY(-0.03f, 0.00f, 0.05f)
}

/**
 * 程序化滤镜的生成配方。
 *
 * 与用户编辑配方 [com.lumacraft.shared.color.Recipe] 不同：这里是「如何生成 3D LUT」的
 * 固定参数，随预设一起暴露，便于跨端复用同一套公式，也便于测试/调试。
 * 所有字段都在 [LutPresets.generateFromRecipe] 内部再次钳制，非法值不会产生 NaN 像素。
 */
data class LutRecipe(
    /** 线性曝光倍率，1 表示不变。 */
    val exposure: Float = 1f,
    /** 对比度斜率，围绕 0.5 中灰调整。 */
    val contrast: Float = 1f,
    /** S 曲线混合强度 0..1。 */
    val curveStrength: Float = 0f,
    /** 饱和度倍率，1 表示不变。 */
    val saturation: Float = 1f,
    /** 自然饱和度 -1..1，对低饱和颜色作用更明显。 */
    val vibrance: Float = 0f,
    /** 色温 -1（冷）..1（暖）。 */
    val temperature: Float = 0f,
    /** 色调 -1（绿）..1（品红）。 */
    val tint: Float = 0f,
    /** 提黑 0..0.2，模拟胶片抬起暗部。 */
    val blackLift: Float = 0f,
    /** 褪色 0..1，向中灰压缩黑白点。 */
    val fade: Float = 0f,
    /** 是否输出黑白。 */
    val mono: Boolean = false,
    val shadowTint: SplitTint = SplitTint.NEUTRAL,
    val highlightTint: SplitTint = SplitTint.NEUTRAL,
    /** 分离色调强度 0..1。 */
    val splitStrength: Float = 0f,
    /** 色相偏移（度），-30..30。 */
    val hueShift: Float = 0f,
    /** 单通道增益，用于制造轻微的色彩倾向。 */
    val channelR: Float = 1f,
    val channelG: Float = 1f,
    val channelB: Float = 1f
)

/**
 * 内置滤镜预设。
 *
 * 全部由代码生成 33³ LUT，不携带任何二进制资源、不复制第三方付费滤镜：
 * - 预设列表与分类/热度/描述是产品可展示元数据；
 * - [recipe] 是可复现的生成参数；
 * - [lut] 在首次访问时惰性生成并缓存，避免 App 启动时一次性构建 20 多份 33³ 网格。
 *
 * 线程安全：对象不可变；[lut] 使用同步惰性初始化，可被多个线程并发访问。
 */
data class LutPreset(
    val id: String,
    val displayName: String,
    val category: LutCategory,
    val description: String,
    /** 热度 0..100，用于「热门」排序；数值仅代表产品排序权重。 */
    val popularity: Int,
    val recipe: LutRecipe,
    val lutSize: Int = LutPresets.PRESET_SIZE
) {
    /** 与 [displayName] 等价的简写，方便通用 UI 组件使用。 */
    val name: String get() = displayName

    /** 惰性生成并缓存 3D LUT。生成失败属于代码缺陷，直接抛出明确异常。 */
    val lut: Lut3D by lazy(LazyThreadSafetyMode.SYNCHRONIZED) {
        LutPresets.generateFromRecipe(recipe, lutSize)
    }
}

/**
 * 内置原创滤镜库：28 个风格预设 + 原始（恒等）预设。
 *
 * 版权策略：名称与参数均为本项目原创，不包含 VSCO/醒图等第三方付费预设的名称或复刻配方。
 */
object LutPresets {

    const val IDENTITY = "identity"

    // 兼容第一轮已使用的稳定 id；相册/相机模块通过常量引用这些预设。
    const val FILM = "film"
    const val TEAL_ORANGE = "teal-orange"
    const val BLACK_WHITE = "bw"
    const val SUNSET = "sunset"
    const val COOL = "cool"

    /** 预设网格尺寸：33³ 是实时 GPU 采样与精度的常用折中。 */
    const val PRESET_SIZE = 33

    private val identityPreset = LutPreset(
        id = IDENTITY,
        displayName = "原始",
        category = LutCategory.POPULAR,
        description = "不改变颜色，用于强度混合与对比基准。",
        popularity = 1,
        recipe = LutRecipe()
    )

    // 28 个原创风格。每个分类至少 3 款，便于分类页展示与随机推荐。
    private val stylePresets: List<LutPreset> = listOf(
        // ---------------- 人像 ----------------
        LutPreset(
            "portrait-soft", "柔光人像", LutCategory.PORTRAIT,
            "压低对比、柔化高光，让肤色更通透。", 92,
            LutRecipe(
                exposure = 1.04f, contrast = 0.92f, curveStrength = 0.15f,
                saturation = 1.02f, vibrance = 0.12f, temperature = 0.08f, tint = 0.02f,
                blackLift = 0.012f, shadowTint = SplitTint.WARM_BROWN,
                highlightTint = SplitTint.AMBER, splitStrength = 0.18f
            )
        ),
        LutPreset(
            "portrait-cream", "奶油肤色", LutCategory.PORTRAIT,
            "奶油般的暖调与轻微褪色，适合室内人像。", 88,
            LutRecipe(
                exposure = 1.05f, contrast = 0.90f, curveStrength = 0.1f,
                saturation = 0.96f, temperature = 0.12f, tint = 0.04f,
                blackLift = 0.02f, fade = 0.12f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.25f
            )
        ),
        LutPreset(
            "portrait-warm", "暖阳人像", LutCategory.PORTRAIT,
            "增强暖色与高光，适合逆光与日落人像。", 80,
            LutRecipe(
                exposure = 1.03f, contrast = 1.05f, curveStrength = 0.2f,
                saturation = 1.05f, temperature = 0.16f, tint = 0.03f,
                shadowTint = SplitTint.AMBER, highlightTint = SplitTint.ORANGE,
                splitStrength = 0.2f
            )
        ),
        LutPreset(
            "portrait-cool", "冷白皮", LutCategory.PORTRAIT,
            "轻微降温与自然饱和度，肤色干净不蜡黄。", 76,
            LutRecipe(
                exposure = 1.04f, contrast = 0.98f, saturation = 0.94f,
                vibrance = 0.18f, temperature = -0.12f, tint = 0.02f,
                shadowTint = SplitTint.COOL_GRAY, splitStrength = 0.18f,
                channelB = 1.02f
            )
        ),

        // ---------------- 风光 ----------------
        LutPreset(
            "landscape-verdant", "青岚山川", LutCategory.LANDSCAPE,
            "强化绿色与空气感，适合山野与森林。", 90,
            LutRecipe(
                contrast = 1.08f, curveStrength = 0.25f, saturation = 1.1f,
                vibrance = 0.2f, temperature = -0.04f,
                shadowTint = SplitTint.TEAL, highlightTint = SplitTint.AMBER,
                splitStrength = 0.22f, channelG = 1.03f
            )
        ),
        LutPreset(
            "landscape-golden", "金野", LutCategory.LANDSCAPE,
            "暖金色调，适合草原、沙漠与秋景。", 84,
            LutRecipe(
                exposure = 1.03f, contrast = 1.06f, curveStrength = 0.2f,
                saturation = 1.08f, temperature = 0.12f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.25f
            )
        ),
        // ---------------- 胶片 ----------------
        LutPreset(
            FILM, "经典负片", LutCategory.FILM,
            "低饱和、青影暖高光的经典负片质感。", 95,
            LutRecipe(
                contrast = 1.04f, curveStrength = 0.35f, saturation = 0.9f,
                temperature = 0.04f, blackLift = 0.02f, fade = 0.08f,
                shadowTint = SplitTint.TEAL, highlightTint = SplitTint.AMBER,
                splitStrength = 0.2f
            )
        ),
        LutPreset(
            "film-faded", "褪色记忆", LutCategory.FILM,
            "明显的褪色与低对比，适合怀旧日常。", 86,
            LutRecipe(
                contrast = 0.85f, curveStrength = 0.05f, saturation = 0.8f,
                temperature = 0.03f, blackLift = 0.04f, fade = 0.35f,
                shadowTint = SplitTint.TEAL, highlightTint = SplitTint.AMBER,
                splitStrength = 0.25f
            )
        ),
        LutPreset(
            "film-gold", "暖金胶片", LutCategory.FILM,
            "金色高光与棕调阴影，适合黄昏与人文。", 82,
            LutRecipe(
                contrast = 1.06f, curveStrength = 0.3f, saturation = 0.95f,
                temperature = 0.12f, blackLift = 0.015f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.35f
            )
        ),
        LutPreset(
            "film-slide", "冷调正片", LutCategory.FILM,
            "高对比正片风格，色彩扎实、暗部偏蓝。", 68,
            LutRecipe(
                contrast = 1.15f, curveStrength = 0.4f, saturation = 1.12f,
                temperature = -0.08f, shadowTint = SplitTint.BLUE,
                splitStrength = 0.15f
            )
        ),

        // ---------------- 夜景 ----------------
        LutPreset(
            "night-neon", "霓虹夜色", LutCategory.NIGHT,
            "洋红与蓝色分离，强化霓虹灯牌氛围。", 91,
            LutRecipe(
                contrast = 1.12f, saturation = 1.15f, vibrance = 0.25f,
                temperature = -0.1f, blackLift = 0.01f, hueShift = -3f,
                shadowTint = SplitTint.MAGENTA, highlightTint = SplitTint.BLUE,
                splitStrength = 0.4f
            )
        ),
        LutPreset(
            "night-blue", "蓝调夜城", LutCategory.NIGHT,
            "整体蓝调与冷阴影，适合城市夜景。", 83,
            LutRecipe(
                contrast = 1.1f, saturation = 1.02f, temperature = -0.18f,
                blackLift = 0.015f, shadowTint = SplitTint.BLUE,
                splitStrength = 0.35f, channelB = 1.04f
            )
        ),
        LutPreset(
            "night-market", "夜市暖光", LutCategory.NIGHT,
            "暖橙灯光与浓郁色彩，适合夜市与街头。", 74,
            LutRecipe(
                exposure = 1.06f, contrast = 1.05f, saturation = 1.08f,
                temperature = 0.15f, shadowTint = SplitTint.ORANGE,
                highlightTint = SplitTint.AMBER, splitStrength = 0.3f
            )
        ),

        // ---------------- 美食 ----------------
        LutPreset(
            "food-warm", "暖食", LutCategory.FOOD,
            "增强暖色与饱和度，让食物更有食欲。", 85,
            LutRecipe(
                contrast = 1.08f, curveStrength = 0.2f, saturation = 1.12f,
                temperature = 0.12f, tint = 0.04f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.2f
            )
        ),
        LutPreset(
            "food-fresh", "清甜", LutCategory.FOOD,
            "明亮清爽，适合甜品、水果与浅色餐桌。", 77,
            LutRecipe(
                exposure = 1.06f, contrast = 0.98f, saturation = 1.08f,
                vibrance = 0.22f, temperature = 0.04f, tint = -0.02f,
                highlightTint = SplitTint.NEUTRAL, shadowTint = SplitTint.TEAL,
                splitStrength = 0.12f
            )
        ),
        LutPreset(
            "food-cafe", "咖啡厅", LutCategory.FOOD,
            "棕色暖调与柔和对比，适合咖啡馆与烘焙。", 70,
            LutRecipe(
                contrast = 1.03f, saturation = 0.94f, temperature = 0.1f,
                blackLift = 0.02f, fade = 0.08f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.35f
            )
        ),

        // ---------------- 黑白 ----------------
        LutPreset(
            BLACK_WHITE, "经典黑白", LutCategory.MONO,
            "Rec.709 亮度转换与轻微 S 曲线，层次均衡。", 87,
            LutRecipe(
                mono = true, exposure = 1.02f, contrast = 1.08f, curveStrength = 0.3f
            )
        ),
        LutPreset(
            "bw-punch", "高反差", LutCategory.MONO,
            "强对比黑白，突出建筑与街头线条。", 75,
            LutRecipe(
                mono = true, exposure = 0.98f, contrast = 1.25f, curveStrength = 0.45f
            )
        ),
        LutPreset(
            "bw-silver", "银盐柔灰", LutCategory.MONO,
            "提黑与褪色营造银盐暗房的柔灰质感。", 66,
            LutRecipe(
                mono = true, exposure = 1.02f, contrast = 0.88f, curveStrength = 0.05f,
                blackLift = 0.03f, fade = 0.3f
            )
        ),

        // ---------------- 电影 ----------------
        LutPreset(
            TEAL_ORANGE, "青橙电影", LutCategory.CINEMA,
            "青影橙肤的经典电影对比，适合人像与城市。", 94,
            LutRecipe(
                contrast = 1.1f, curveStrength = 0.25f, saturation = 1.05f,
                temperature = 0.03f, shadowTint = SplitTint.TEAL,
                highlightTint = SplitTint.ORANGE, splitStrength = 0.5f
            )
        ),
        LutPreset(
            "cinema-midnight", "暗夜蓝调", LutCategory.CINEMA,
            "压暗整体亮度，蓝调阴影与冷高光。", 81,
            LutRecipe(
                exposure = 0.98f, contrast = 1.12f, saturation = 0.92f,
                temperature = -0.15f, blackLift = 0.005f,
                shadowTint = SplitTint.BLUE, highlightTint = SplitTint.COOL_GRAY,
                splitStrength = 0.4f
            )
        ),
        LutPreset(
            "cinema-sepia", "复古棕褐", LutCategory.CINEMA,
            "棕褐调与轻微褪色，复古纪录片质感。", 73,
            LutRecipe(
                contrast = 1.02f, saturation = 0.78f, temperature = 0.18f,
                blackLift = 0.02f, fade = 0.1f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.45f
            )
        ),
        LutPreset(
            "cinema-cold", "冷青悬疑", LutCategory.CINEMA,
            "低饱和冷青调，营造悬疑与纪实氛围。", 69,
            LutRecipe(
                contrast = 1.14f, saturation = 0.82f, temperature = -0.14f,
                tint = -0.04f, shadowTint = SplitTint.TEAL,
                highlightTint = SplitTint.COOL_GRAY, splitStrength = 0.4f
            )
        ),

        // ---------------- 潮流 ----------------
        LutPreset(
            "trend-cyber", "赛博霓虹", LutCategory.TREND,
            "高饱和的洋红与蓝色碰撞，赛博朋克风格。", 89,
            LutRecipe(
                exposure = 1.02f, contrast = 1.16f, saturation = 1.2f,
                vibrance = 0.3f, hueShift = 4f,
                shadowTint = SplitTint.MAGENTA, highlightTint = SplitTint.BLUE,
                splitStrength = 0.55f
            )
        ),
        LutPreset(
            "trend-morandi", "莫兰迪", LutCategory.TREND,
            "低饱和灰调与柔和对比，安静高级的配色。", 79,
            LutRecipe(
                contrast = 0.9f, curveStrength = 0.05f, saturation = 0.78f,
                blackLift = 0.03f, fade = 0.2f, temperature = 0.02f,
                shadowTint = SplitTint.COOL_GRAY, highlightTint = SplitTint.WARM_BROWN,
                splitStrength = 0.25f
            )
        ),
        LutPreset(
            "trend-cream", "奶油柔焦", LutCategory.TREND,
            "奶油色高光与暖棕阴影，柔和的日系风格。", 84,
            LutRecipe(
                exposure = 1.06f, contrast = 0.88f, curveStrength = 0.1f,
                saturation = 0.95f, vibrance = 0.1f, temperature = 0.08f,
                blackLift = 0.02f, fade = 0.18f,
                shadowTint = SplitTint.WARM_BROWN, highlightTint = SplitTint.AMBER,
                splitStrength = 0.2f
            )
        ),

        // 兼容第一轮的日落/冷调 id：保留名称与大致观感。
        LutPreset(
            SUNSET, "日落暖调", LutCategory.LANDSCAPE,
            "金色暖调与压低的蓝色通道，适合日落场景。", 71,
            LutRecipe(
                contrast = 1.05f, saturation = 1.06f, temperature = 0.14f,
                tint = 0.02f, highlightTint = SplitTint.ORANGE,
                shadowTint = SplitTint.WARM_BROWN, splitStrength = 0.2f,
                channelR = 1.04f, channelB = 0.97f
            )
        ),
        LutPreset(
            COOL, "冷调", LutCategory.LANDSCAPE,
            "整体偏青蓝、亮部保持中性的清冷风格。", 67,
            LutRecipe(
                contrast = 1.03f, saturation = 0.96f, temperature = -0.13f,
                shadowTint = SplitTint.BLUE, splitStrength = 0.18f,
                channelB = 1.04f
            )
        )
    )

    /** 分类 → 预设。用于 UI 直接取分类列表。 */
    private val byCategory: Map<LutCategory, List<LutPreset>> by lazy {
        val map = HashMap<LutCategory, MutableList<LutPreset>>()
        for (category in LutCategory.realCategories()) map[category] = ArrayList()
        for (preset in stylePresets) {
            map.getOrPut(preset.category) { ArrayList() }.add(preset)
        }
        map.mapValues { (_, value) -> value.sortedByDescending { it.popularity } }
    }

    private val presetsById: Map<String, LutPreset> by lazy {
        (stylePresets + identityPreset).associateBy { it.id }
    }

    /**
     * 全部分类预设 + 原始预设（共 29 个，处于 24-30 的目标区间）。
     * 返回不可变列表；调用方无需防御性复制。
     */
    fun all(): List<LutPreset> = stylePresets + identityPreset

    fun styles(): List<LutPreset> = stylePresets

    fun identity(): LutPreset = identityPreset

    fun find(id: String): LutPreset? = presetsById[id]

    fun lut(id: String): Lut3D? = presetsById[id]?.lut

    fun forCategory(category: LutCategory): List<LutPreset> =
        if (category == LutCategory.POPULAR) {
            all().sortedWith(compareByDescending<LutPreset> { it.popularity }.thenBy { it.id })
        } else {
            byCategory[category].orEmpty()
        }

    // ---------------------------------------------------------------------
    // 生成器：输入/输出均为 0..1 的 sRGB 近似值；所有中间结果都会钳制。
    // ---------------------------------------------------------------------

    /**
     * 按配方生成 3D LUT。公开以便跨端复用/单测；网格尺寸只允许 17/32/33/64。
     * 每个网格点调用一次纯函数，不分配临时对象（除复用的 out 数组）。
     */
    fun generateFromRecipe(recipe: LutRecipe, size: Int = PRESET_SIZE): Lut3D {
        require(Lut3D.isSupportedSize(size)) { "不支持的 LUT 尺寸 $size" }
        val data = FloatArray(Lut3D.expectedValueCount(size))
        val denominator = (size - 1).toFloat()
        val out = FloatArray(3)
        var index = 0
        for (b in 0 until size) {
            for (g in 0 until size) {
                for (r in 0 until size) {
                    applyRecipe(recipe, r / denominator, g / denominator, b / denominator, out)
                    data[index++] = out[0]
                    data[index++] = out[1]
                    data[index++] = out[2]
                }
            }
        }
        return Lut3D(size, data)
    }

    /**
     * 单个格点的配方变换。拆分出来便于直接验证算法边界，也避免为每个点创建对象。
     * 所有参数先做有限性检查与钳制：坏配方最多产生“不变色”，不会产生 NaN/越界像素。
     */
    fun applyRecipe(recipe: LutRecipe, rIn: Float, gIn: Float, bIn: Float, out: FloatArray) {
        require(out.size >= 3) { "out 至少需要 3 个元素" }
        val exposure = sanitize(recipe.exposure, 0.1f, 8f, 1f)
        val contrast = sanitize(recipe.contrast, 0.1f, 3f, 1f)
        val curveStrength = sanitize(recipe.curveStrength, 0f, 1f, 0f)
        val saturation = sanitize(recipe.saturation, 0f, 3f, 1f)
        val vibrance = sanitize(recipe.vibrance, -1f, 1f, 0f)
        val temperature = sanitize(recipe.temperature, -1f, 1f, 0f)
        val tint = sanitize(recipe.tint, -1f, 1f, 0f)
        val blackLift = sanitize(recipe.blackLift, 0f, 0.2f, 0f)
        val fade = sanitize(recipe.fade, 0f, 1f, 0f)
        val splitStrength = sanitize(recipe.splitStrength, 0f, 1f, 0f)
        val hueShift = sanitize(recipe.hueShift, -30f, 30f, 0f)
        val channelR = sanitize(recipe.channelR, 0.5f, 1.5f, 1f)
        val channelG = sanitize(recipe.channelG, 0.5f, 1.5f, 1f)
        val channelB = sanitize(recipe.channelB, 0.5f, 1.5f, 1f)

        var r = ColorMath.clamp01(rIn) * exposure * channelR
        var g = ColorMath.clamp01(gIn) * exposure * channelG
        var b = ColorMath.clamp01(bIn) * exposure * channelB

        // 白平衡：色温推红/蓝，色调推绿/品红。
        r *= 1f + 0.22f * temperature
        b *= 1f - 0.22f * temperature
        g *= 1f - 0.15f * tint
        r *= 1f + 0.05f * tint
        b *= 1f + 0.05f * tint

        // 对比与 S 曲线。
        r = (r - 0.5f) * contrast + 0.5f
        g = (g - 0.5f) * contrast + 0.5f
        b = (b - 0.5f) * contrast + 0.5f
        if (curveStrength > 0f) {
            r = ColorMath.lerp(r, smoothStep01(r), curveStrength)
            g = ColorMath.lerp(g, smoothStep01(g), curveStrength)
            b = ColorMath.lerp(b, smoothStep01(b), curveStrength)
        }

        // 提黑与褪色。
        if (blackLift > 0f) {
            r += blackLift * (1f - r)
            g += blackLift * (1f - g)
            b += blackLift * (1f - b)
        }
        if (fade > 0f) {
            r = r * (1f - fade * 0.35f) + fade * 0.18f
            g = g * (1f - fade * 0.35f) + fade * 0.18f
            b = b * (1f - fade * 0.35f) + fade * 0.18f
        }

        var luma = ColorMath.luma(r, g, b)

        if (recipe.mono) {
            r = luma
            g = luma
            b = luma
        } else {
            // 饱和度 + 自然饱和度：低饱和像素受 vibrance 影响更大。
            val maxC = maxOf(r, g, b)
            val minC = minOf(r, g, b)
            val chroma = (maxC - minC).coerceIn(0f, 1f)
            val satFactor = (saturation + vibrance * (1f - chroma) * 0.5f).coerceIn(0f, 3f)
            r = luma + (r - luma) * satFactor
            g = luma + (g - luma) * satFactor
            b = luma + (b - luma) * satFactor
            luma = ColorMath.luma(r, g, b)
        }

        // 分离色调：阴影/高光分别叠加目标颜色。
        if (splitStrength > 0f) {
            val shadowWeight = (1f - luma) * (1f - luma) * splitStrength
            val highlightWeight = luma * luma * splitStrength
            r += recipe.shadowTint.r * shadowWeight + recipe.highlightTint.r * highlightWeight
            g += recipe.shadowTint.g * shadowWeight + recipe.highlightTint.g * highlightWeight
            b += recipe.shadowTint.b * shadowWeight + recipe.highlightTint.b * highlightWeight
        }

        if (hueShift != 0f) {
            ColorMath.applyHueRotation(
                ColorMath.clamp01(r), ColorMath.clamp01(g), ColorMath.clamp01(b), hueShift, out
            )
            out[0] = ColorMath.clamp01(out[0])
            out[1] = ColorMath.clamp01(out[1])
            out[2] = ColorMath.clamp01(out[2])
        } else {
            out[0] = ColorMath.clamp01(r)
            out[1] = ColorMath.clamp01(g)
            out[2] = ColorMath.clamp01(b)
        }
    }

    private fun smoothStep01(v: Float): Float {
        val c = ColorMath.clamp01(v)
        return c * c * (3f - 2f * c)
    }

    private fun sanitize(value: Float, min: Float, max: Float, fallback: Float): Float =
        if (!value.isFinite()) fallback else value.coerceIn(min, max)

    /** 生成恒等 LUT（保持公开，供测试与特殊路径使用）。 */
    fun identityLut(size: Int = PRESET_SIZE): Lut3D = Lut3D.identity(size)

    /** 供调试/文档：某预设的颜色变化强度（0 表示恒等）。 */
    fun isIdentityPreset(id: String): Boolean {
        val preset = find(id) ?: return false
        return preset.id == IDENTITY
    }

    /** 简单的幂函数曝光计算，保留给需要复现曝光参数的调用方。 */
    internal fun exposureFactor(stops: Float): Float = 2f.pow(stops)
}
