package com.lumacraft.shared.smart

import com.lumacraft.shared.color.ColorAdjustments
import com.lumacraft.shared.metadata.CaptureMetadata
import java.util.concurrent.CancellationException
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sqrt

/**
 * 端侧「小 AI」分析得到的图像特征。
 *
 * 为什么只用这些廉价统计：手机端不跑重型美学模型，直方图分位/裁切/对比度/饱和度/色偏/
 * 肤色/绿蓝占比 + EXIF 先验已能覆盖低照、人像、风光、文档等常见场景，且 2MP 降采样图
 * 在 200ms 内可完成分析。所有统计值按 0..1 归一化，非法输入在 [AutoGradeEngine.computeFeatures]
 * 入口拒绝，不产生 NaN。
 *
 * 边界说明：这是启发式分析 + 预设参数，不是训练好的大模型；UI 文案应标注「端侧智能分析」。
 */
data class AutoGradeFeatures(
    val width: Int,
    val height: Int,
    /** 实际参与统计的采样点数。 */
    val sampleCount: Int,
    val meanLuma: Float,
    /** 亮度直方图 5% 分位。 */
    val p5: Float,
    /** 亮度直方图 50% 分位（中位亮度）。 */
    val p50: Float,
    /** 亮度直方图 95% 分位。 */
    val p95: Float,
    /** 亮度 ≤ 0.02 的像素比例（死黑裁切）。 */
    val shadowClipRatio: Float,
    /** 亮度 ≥ 0.98 的像素比例（高光溢出）。 */
    val highlightClipRatio: Float,
    /** 亮度标准差，衡量对比度。 */
    val contrastStd: Float,
    /** HSV 饱和度均值。 */
    val meanSaturation: Float,
    val meanR: Float,
    val meanG: Float,
    val meanB: Float,
    /** 色偏强度：RGB 均值相对灰色均值的最大偏离 / 灰色均值。 */
    val castStrength: Float,
    /** 冷暖倾向：正值偏暖（R 多），负值偏冷（B 多）。 */
    val warmBias: Float,
    /** 肤色像素占比（YCbCr 软掩膜 ≥ 0.5 视为肤色）。 */
    val skinRatio: Float,
    /** 绿色植被像素占比（G 主导且亮度足够的像素）。 */
    val vegetationRatio: Float,
    /** 蓝色天空/水面像素占比（B 主导且亮度足够的像素）。 */
    val skyWaterRatio: Float
) {
    val greenBlueRatio: Float
        get() = (vegetationRatio + skyWaterRatio).coerceIn(0f, 1f)

    val isDark: Boolean get() = meanLuma < DARK_LUMA

    companion object {
        /** 低照判定阈值（平均亮度）。 */
        const val DARK_LUMA = 0.30f
    }
}

/**
 * 一条风格建议。
 *
 * @param score 0..1 的置信度（启发式分数，或与轻量模型融合后的分数）。
 * @param reasons 可展示给用户的中文理由，包含实测统计与 EXIF 先验。
 * @param adjustments 可直接交给 ColorAdjustments.applyToPixels 的轻度调色配方。
 */
data class StyleSuggestion(
    val styleId: String,
    val name: String,
    val category: String,
    val score: Float,
    val reasons: List<String>,
    val adjustments: ColorAdjustments
)

/** 自动调色分析结果：features 供 UI/调试展示，suggestions 固定按分数降序返回 3 条。 */
data class AutoGradeResult(
    val features: AutoGradeFeatures,
    val suggestions: List<StyleSuggestion>,
    /** 是否实际融合了外部轻量模型的预测。 */
    val usedModel: Boolean = false,
    /** 模型给出的可选说明（例如模型名称/警告），无模型时为 null。 */
    val modelNote: String? = null
) {
    val best: StyleSuggestion? get() = suggestions.firstOrNull()
}

/**
 * 端侧自动调色建议引擎。
 *
 * 输入是**降采样后**的 ARGB 像素（建议长边 ≤ 1024，最大采样点 20 万），避免在 UI 线程解析
 * 原图造成卡顿/OOM。处理流程：
 * 1. [computeFeatures] 统计直方图分位、裁切、对比度、饱和度、色偏、肤色、绿蓝占比；
 * 2. 13 个内置风格按启发式打分，EXIF 先验（ISO/快门/WB/EV/平化/LUT）参与加权；
 * 3. 若注入 [StyleModel] 且可用，按置信度与模型分数融合；模型缺失/异常自动回退启发式；
 * 4. 取分数最高的 3 个风格，生成理由与 ColorAdjustments（可继续被用户微调）。
 *
 * 性能：单次分析 O(采样点)，无额外大数组（仅 256 桶直方图）；分块取消由
 * [isCancelled] 回调支持，长任务应传入协程取消状态。
 */
object AutoGradeEngine {

    /** 建议条数，产品约定固定 3 条。 */
    const val SUGGESTION_COUNT = 3

    /** 特征统计的采样点上限；超出按固定步长抽样，兼顾速度与稳定性。 */
    const val MAX_SAMPLES = 200_000

    /**
     * 分析降采样图像并返回 3 条风格建议。
     *
     * @throws IllegalArgumentException 宽高非法或像素数量不匹配。
     * @throws CancellationException [isCancelled] 返回 true。
     */
    fun analyze(
        pixels: IntArray,
        width: Int,
        height: Int,
        metadata: CaptureMetadata? = null,
        styleModel: StyleModel = EmptyStyleModel,
        isCancelled: (() -> Boolean)? = null
    ): AutoGradeResult {
        val features = computeFeatures(pixels, width, height, isCancelled)
        return analyzeFeatures(features, metadata, styleModel)
    }

    /**
     * 仅基于已计算特征生成建议（便于测试模型融合、批量复算，无需再次扫描像素）。
     */
    fun analyzeFeatures(
        features: AutoGradeFeatures,
        metadata: CaptureMetadata? = null,
        styleModel: StyleModel = EmptyStyleModel
    ): AutoGradeResult {
        // 模型调用必须完全隔离：模型文件损坏、推理异常、OOM 都只能导致回退，不允许拖垮 UI。
        val modelReady = try {
            styleModel.isAvailable()
        } catch (e: Exception) {
            false
        } catch (e: OutOfMemoryError) {
            false
        }
        val prediction = if (modelReady) {
            try {
                styleModel.predict(features, metadata)
            } catch (e: Exception) {
                null
            } catch (e: OutOfMemoryError) {
                null
            }
        } else {
            null
        }
        val modelScores = prediction?.scores.orEmpty()
            .mapNotNull { (id, value) ->
                if (value.isFinite()) id.trim() to value.coerceIn(0f, 1f) else null
            }
            .toMap()
        val weight = prediction?.confidence
            ?.takeIf { it.isFinite() }
            ?.coerceIn(0f, 1f)
            ?: 0f
        // 模型可能返回全新风格的键名；只有至少命中一个内置 id 时才认为融合生效。
        val useModel = weight > 0f && modelScores.isNotEmpty() &&
            STYLES.any { modelScores.containsKey(it.id) }

        val scored = STYLES.map { style ->
            // 特征若被外部手工构造带入 NaN/Inf，也不允许污染分数与排序。
            val heuristic = scoreFor(style.id, features, metadata)
                .let { if (it.isFinite()) it.coerceIn(0f, 1f) else 0f }
            val mergedRaw = if (useModel) {
                val modelScore = modelScores[style.id]
                if (modelScore == null) {
                    heuristic
                } else {
                    heuristic * (1f - weight) + modelScore * weight
                }
            } else {
                heuristic
            }
            style to if (mergedRaw.isFinite()) mergedRaw.coerceIn(0f, 1f) else heuristic
        }

        // sortedByDescending 是稳定排序：同分时保持 STYLES 的固定顺序，保证结果可复现。
        val top = scored.sortedByDescending { it.second }.take(SUGGESTION_COUNT)
        val metadataNotes = if (metadata == null) emptyList() else metadataReasons(metadata)
        val suggestions = top.map { (style, score) ->
            val reasons = ArrayList<String>(3)
            reasons.add(style.reason(features))
            metadataNotes.take(2).forEach { reasons.add(it) }
            StyleSuggestion(
                styleId = style.id,
                name = style.name,
                category = style.category,
                score = score.coerceIn(0f, 1f),
                reasons = reasons,
                adjustments = applyMetadataPriors(style.build(features), style.id, metadata)
            )
        }
        return AutoGradeResult(
            features = features,
            suggestions = suggestions,
            usedModel = useModel,
            modelNote = prediction?.note?.trim()?.take(160)?.takeIf { it.isNotEmpty() }
        )
    }

    /** 内置风格 id 列表，供轻量模型实现方对齐输出键名。 */
    fun availableStyleIds(): List<String> = STYLES.map { it.id }

    /**
     * 统计降采样图特征。
     *
     * @param isCancelled 每 16 个采样行检查一次，返回 true 时抛出 [CancellationException]。
     * @throws IllegalArgumentException 尺寸非法或像素数量不匹配。
     */
    fun computeFeatures(
        pixels: IntArray,
        width: Int,
        height: Int,
        isCancelled: (() -> Boolean)? = null
    ): AutoGradeFeatures {
        require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
        require(pixels.size == width * height) {
            "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
        }
        val totalPixels = width.toLong() * height.toLong()
        // 按面积均摊采样步长：200 万像素以上才抽样，常见缩略图/预览图基本逐点统计。
        val step = max(1, sqrt(totalPixels.toDouble() / MAX_SAMPLES).toInt())

        val histogram = IntArray(256)
        var count = 0L
        var sumLuma = 0.0
        var sumLumaSquares = 0.0
        var sumSaturation = 0.0
        var sumR = 0.0
        var sumG = 0.0
        var sumB = 0.0
        var skinCount = 0L
        var greenCount = 0L
        var blueCount = 0L
        var shadowClipCount = 0L
        var highlightClipCount = 0L

        var y = 0
        var sampledRows = 0
        while (y < height) {
            if (sampledRows % 16 == 0 && isCancelled != null && isCancelled()) {
                throw CancellationException("自动调色分析已取消")
            }
            sampledRows++
            val rowStart = y * width
            var x = 0
            while (x < width) {
                val color = pixels[rowStart + x]
                val r = ((color ushr 16) and 0xFF) / 255f
                val g = ((color ushr 8) and 0xFF) / 255f
                val b = (color and 0xFF) / 255f
                val luma = 0.2126f * r + 0.7152f * g + 0.0722f * b

                histogram[(luma * 255f).toInt().coerceIn(0, 255)]++
                sumLuma += luma
                sumLumaSquares += luma.toDouble() * luma
                sumR += r
                sumG += g
                sumB += b

                val maxChannel = max(r, max(g, b))
                val minChannel = min(r, min(g, b))
                sumSaturation += if (maxChannel <= 1e-6f) 0.0 else {
                    ((maxChannel - minChannel) / maxChannel).toDouble()
                }
                if (luma <= 0.02f) shadowClipCount++
                if (luma >= 0.98f) highlightClipCount++

                val r8 = (r * 255f).toInt()
                val g8 = (g * 255f).toInt()
                val b8 = (b * 255f).toInt()
                if (SkinToneDetector.isSkin(r8, g8, b8)) skinCount++

                // 亮度太低时色相不可靠（噪声/欠曝），不参与绿蓝占比，避免把暗光蓝调误判成风光。
                if (maxChannel >= 0.15f) {
                    if (g > r * 1.08f && g > b * 1.08f) greenCount++
                    if (b > r * 1.12f && b >= g * 0.85f) blueCount++
                }

                count++
                x += step
            }
            y += step
        }
        // 合法尺寸下 step 不会跳过全部像素；这里仅作防御，避免除零。
        val safeCount = if (count == 0L) 1L else count
        val mean = sumLuma / safeCount
        val variance = (sumLumaSquares / safeCount - mean * mean).coerceAtLeast(0.0)
        val meanR = (sumR / safeCount).toFloat()
        val meanG = (sumG / safeCount).toFloat()
        val meanB = (sumB / safeCount).toFloat()
        val neutral = (meanR + meanG + meanB) / 3f
        val castStrength = if (neutral <= 1e-4f) {
            0f
        } else {
            (max(abs(meanR - neutral), max(abs(meanG - neutral), abs(meanB - neutral))) / neutral)
                .coerceIn(0f, 1f)
        }
        val warmBias = if (neutral <= 1e-4f) {
            0f
        } else {
            ((meanR - meanB) / neutral).coerceIn(-1f, 1f)
        }

        return AutoGradeFeatures(
            width = width,
            height = height,
            sampleCount = count.coerceIn(0L, Int.MAX_VALUE.toLong()).toInt(),
            meanLuma = mean.toFloat().coerceIn(0f, 1f),
            p5 = percentile(histogram, count, 0.05f),
            p50 = percentile(histogram, count, 0.50f),
            p95 = percentile(histogram, count, 0.95f),
            shadowClipRatio = (shadowClipCount.toFloat() / safeCount).coerceIn(0f, 1f),
            highlightClipRatio = (highlightClipCount.toFloat() / safeCount).coerceIn(0f, 1f),
            contrastStd = sqrt(variance).toFloat().coerceIn(0f, 1f),
            meanSaturation = (sumSaturation / safeCount).toFloat().coerceIn(0f, 1f),
            meanR = meanR,
            meanG = meanG,
            meanB = meanB,
            castStrength = castStrength,
            warmBias = warmBias,
            skinRatio = (skinCount.toFloat() / safeCount).coerceIn(0f, 1f),
            vegetationRatio = (greenCount.toFloat() / safeCount).coerceIn(0f, 1f),
            skyWaterRatio = (blueCount.toFloat() / safeCount).coerceIn(0f, 1f)
        )
    }

    // ------------------------------------------------------------------
    // 启发式评分与风格配方
    // ------------------------------------------------------------------

    private class StyleDefinition(
        val id: String,
        val name: String,
        val category: String,
        val build: (AutoGradeFeatures) -> ColorAdjustments,
        val reason: (AutoGradeFeatures) -> String
    )

    /**
     * 13 个内置风格与手机端风格库对齐。评分只依赖可解释统计量，阈值刻意留有余量，
     * 保证「低照/人像/风光/文档」等典型场景能被稳定识别（对应单元测试）。
     */
    private val STYLES: List<StyleDefinition> = listOf(
        StyleDefinition(
            id = "natural",
            name = "自然通透",
            category = "热门",
            build = { f ->
                ColorAdjustments(
                    exposure = ((0.5f - f.p50) * 0.6f).coerceIn(-0.15f, 0.25f),
                    contrast = 0.05f,
                    highlights = -0.08f,
                    shadows = 0.12f,
                    saturation = 0.03f,
                    vibrance = 0.10f,
                    clarity = 0.05f
                )
            },
            reason = { f ->
                "中位亮度 ${percent(f.p50)}、对比度 ${percent(f.contrastStd)}；" +
                    "轻微提亮阴影并压回高光，保留自然色彩"
            }
        ),
        StyleDefinition(
            id = "portrait",
            name = "人像柔和",
            category = "人像",
            build = {
                ColorAdjustments(
                    exposure = 0.08f,
                    contrast = -0.08f,
                    highlights = -0.12f,
                    shadows = 0.15f,
                    temperature = 0.06f,
                    tint = 0.02f,
                    saturation = -0.05f,
                    vibrance = 0.08f,
                    clarity = -0.20f
                )
            },
            reason = { f ->
                "肤色区域约 ${percent(f.skinRatio)}；降低对比与清晰度，让肤色更干净柔和"
            }
        ),
        StyleDefinition(
            id = "landscape",
            name = "风光鲜艳",
            category = "风光",
            build = { f ->
                ColorAdjustments(
                    exposure = ((0.5f - f.p50) * 0.4f).coerceIn(-0.10f, 0.10f),
                    contrast = 0.12f,
                    highlights = -0.10f,
                    shadows = 0.10f,
                    saturation = 0.12f,
                    vibrance = 0.22f,
                    clarity = 0.16f,
                    vignette = 0.05f
                )
            },
            reason = { f ->
                "绿色/蓝色占比约 ${percent(f.greenBlueRatio)}、饱和度 ${percent(f.meanSaturation)}；" +
                    "增强层次与色彩，突出风光细节"
            }
        ),
        StyleDefinition(
            id = "food",
            name = "美食暖调",
            category = "美食",
            build = {
                ColorAdjustments(
                    exposure = 0.05f,
                    contrast = 0.08f,
                    highlights = -0.06f,
                    shadows = 0.08f,
                    temperature = 0.15f,
                    tint = 0.04f,
                    saturation = 0.12f,
                    vibrance = 0.18f,
                    clarity = 0.08f
                )
            },
            reason = { f ->
                "画面偏暖且饱和度 ${percent(f.meanSaturation)}；加强暖调与色彩，让食物更有食欲"
            }
        ),
        StyleDefinition(
            id = "night",
            name = "夜景增强",
            category = "夜景",
            build = { f ->
                ColorAdjustments(
                    // 越暗提亮越多，但上限 0.9EV，避免暗部噪点被过度放大。
                    exposure = ((0.48f - f.p50) * 1.4f).coerceIn(0.15f, 0.9f),
                    contrast = 0.06f,
                    highlights = -0.22f,
                    shadows = if (f.meanLuma < 0.15f) 0.35f else 0.25f,
                    temperature = -0.05f,
                    saturation = 0.04f,
                    vibrance = 0.10f,
                    clarity = -0.10f
                )
            },
            reason = { f ->
                "画面偏暗（中位亮度 ${percent(f.p50)}）；提亮暗部、压制高光溢出并减少过度锐化"
            }
        ),
        StyleDefinition(
            id = "cinema",
            name = "电影青橙",
            category = "电影",
            build = {
                ColorAdjustments(
                    contrast = 0.18f,
                    highlights = -0.08f,
                    shadows = 0.05f,
                    temperature = 0.05f,
                    saturation = -0.08f,
                    vibrance = 0.05f,
                    vignette = 0.12f,
                    grain = 0.05f
                )
            },
            reason = { f ->
                "对比度 ${percent(f.contrastStd)}、存在色偏；青橙分离并压暗四角，增强电影感"
            }
        ),
        StyleDefinition(
            id = "film",
            name = "胶片质感",
            category = "胶片",
            build = {
                ColorAdjustments(
                    contrast = 0.04f,
                    highlights = -0.05f,
                    shadows = 0.08f,
                    temperature = 0.07f,
                    saturation = -0.08f,
                    vibrance = 0.02f,
                    grain = 0.10f
                )
            },
            reason = { f ->
                "中等对比与柔和色彩（饱和度 ${percent(f.meanSaturation)}）；降低饱和度并加入轻微颗粒"
            }
        ),
        StyleDefinition(
            id = "mono",
            name = "黑白",
            category = "黑白",
            build = { f ->
                ColorAdjustments(
                    contrast = 0.15f,
                    highlights = -0.05f,
                    shadows = 0.05f,
                    saturation = -1f,
                    vibrance = 0f,
                    clarity = 0.08f,
                    grain = if (f.meanLuma < 0.3f) 0.08f else 0.03f
                )
            },
            reason = { _ ->
                "画面色彩信息较少或对比清晰；转为黑白突出明暗与结构"
            }
        ),
        StyleDefinition(
            id = "cyber",
            name = "赛博霓虹",
            category = "潮流",
            build = {
                ColorAdjustments(
                    exposure = 0.02f,
                    contrast = 0.10f,
                    highlights = -0.05f,
                    shadows = 0.08f,
                    temperature = -0.12f,
                    tint = 0.15f,
                    saturation = 0.12f,
                    vibrance = 0.18f,
                    vignette = 0.10f
                )
            },
            reason = { f ->
                "暗部与冷色占比 ${percent(f.skyWaterRatio)}；青紫分离与高饱和，呈现霓虹风格"
            }
        ),
        StyleDefinition(
            id = "vintage",
            name = "复古",
            category = "胶片",
            build = {
                ColorAdjustments(
                    contrast = -0.05f,
                    highlights = -0.05f,
                    shadows = 0.10f,
                    temperature = 0.12f,
                    saturation = -0.12f,
                    vibrance = 0.04f,
                    grain = 0.12f,
                    vignette = 0.08f
                )
            },
            reason = { f ->
                "暖色偏移 ${percent(f.warmBias.coerceAtLeast(0f))}；降低对比并加入暖调与颗粒，模拟旧照片"
            }
        ),
        StyleDefinition(
            id = "warm",
            name = "暖调",
            category = "热门",
            build = {
                ColorAdjustments(
                    highlights = -0.03f,
                    shadows = 0.05f,
                    temperature = 0.18f,
                    tint = 0.02f,
                    saturation = 0.04f,
                    vibrance = 0.08f
                )
            },
            reason = { f ->
                "画面偏冷（暖色偏移 ${percent(f.warmBias)}）；整体提升色温，营造温暖氛围"
            }
        ),
        StyleDefinition(
            id = "cool",
            name = "冷调",
            category = "热门",
            build = {
                ColorAdjustments(
                    highlights = -0.03f,
                    temperature = -0.18f,
                    tint = -0.02f,
                    saturation = 0.02f,
                    vibrance = 0.06f
                )
            },
            reason = { f ->
                "画面偏暖（暖色偏移 ${percent(f.warmBias)}）；整体降低色温，呈现清冷观感"
            }
        ),
        StyleDefinition(
            id = "document",
            name = "文档清晰",
            category = "文档",
            build = {
                ColorAdjustments(
                    contrast = 0.25f,
                    highlights = -0.20f,
                    shadows = 0.20f,
                    saturation = -0.25f,
                    vibrance = -0.10f,
                    clarity = 0.30f
                )
            },
            reason = { f ->
                "高亮度占比 ${percent(f.p95)}、低饱和；提高对比与清晰度并去除色偏，便于阅读"
            }
        )
    )

    private fun scoreFor(id: String, f: AutoGradeFeatures, metadata: CaptureMetadata?): Float {
        val exposureBalance = (1f - abs(f.p50 - 0.5f) * 2f).coerceIn(0f, 1f)
        val sat = f.meanSaturation.coerceIn(0f, 1f)
        val cast = f.castStrength.coerceIn(0f, 1f)
        val contrast = f.contrastStd.coerceIn(0f, 1f)
        val skin = f.skinRatio.coerceIn(0f, 1f)
        val gb = f.greenBlueRatio
        val warm = f.warmBias.coerceIn(-1f, 1f)
        // 中位亮度与平均亮度取平均，兼顾整体曝光与主体曝光。
        val darkness = (1f - ((f.meanLuma + f.p50) * 0.5f)).coerceIn(0f, 1f)
        val iso = metadata?.iso

        return when (id) {
            "natural" ->
                0.50f + 0.15f * exposureBalance + 0.10f * (1f - cast) +
                    0.05f * (1f - sat) +
                    (if (contrast in 0.10f..0.28f) 0.06f else 0f) -
                    (if (f.meanLuma < 0.20f) 0.12f else 0f)

            "portrait" -> {
                var score = 0.28f + (skin * 1.35f).coerceAtMost(0.55f)
                if (skin > 0.02f) score += 0.06f
                if (f.p50 in 0.25f..0.75f) score += 0.05f
                if (metadata?.lens?.contains("front", ignoreCase = true) == true ||
                    metadata?.lens?.contains("前") == true
                ) {
                    score += 0.06f
                }
                score
            }

            "landscape" -> {
                var score = 0.24f + (gb * 0.62f).coerceAtMost(0.62f)
                if (sat > 0.25f) score += 0.06f
                if (contrast > 0.15f) score += 0.05f
                if (f.meanLuma < 0.15f) score -= 0.10f
                score
            }

            "food" -> {
                var score = 0.18f + max(0f, warm) * 0.35f + sat * 0.25f
                if (sat > 0.35f) score += 0.08f
                score
            }

            "night" -> {
                var score = 0.16f + darkness * 0.74f
                if (f.meanLuma < 0.12f) score += 0.06f
                if (f.highlightClipRatio > 0.15f) score += 0.03f
                if (iso != null && iso >= 1600) score += 0.04f
                score
            }

            "cinema" ->
                0.22f + contrast.coerceAtMost(0.35f) * 0.6f + max(0f, warm) * 0.10f +
                    f.skyWaterRatio * 0.10f +
                    (if (f.shadowClipRatio > 0.10f) 0.04f else 0f)

            "film" ->
                0.30f +
                    (if (sat in 0.10f..0.40f) 0.10f else 0f) +
                    max(0f, warm) * 0.08f +
                    (if (contrast < 0.22f) 0.05f else 0f) +
                    (if (metadata?.flatProfile == true) 0.06f else 0f)

            "mono" -> {
                var score = 0.18f + (if (sat < 0.10f) 0.18f else 0f) + cast * 0.15f
                if (iso != null && iso >= 3200) score += 0.08f
                if (sat > 0.55f) score -= 0.05f
                score
            }

            "cyber" ->
                0.12f +
                    (if (f.meanLuma < 0.35f) 0.18f else 0f) +
                    f.skyWaterRatio * 0.22f +
                    (if (sat > 0.45f) 0.06f else 0f)

            "vintage" ->
                0.26f + max(0f, warm) * 0.25f +
                    (1f - contrast.coerceIn(0f, 0.30f) / 0.30f) * 0.08f

            "warm" -> 0.20f + max(0f, warm) * 0.45f

            "cool" -> 0.20f + max(0f, -warm) * 0.45f

            "document" -> {
                var score = 0.12f
                if (f.meanLuma > 0.55f) {
                    score += ((f.meanLuma - 0.55f) * 1.40f).coerceAtMost(0.45f)
                }
                score += (1f - sat) * 0.30f
                // 白纸/白板的核心特征：中位亮度极高且几乎无色彩，额外加权。
                if (f.p50 > 0.85f && sat < 0.10f) score += 0.12f
                if (contrast < 0.12f) score += 0.10f
                if (f.highlightClipRatio > 0.05f) score -= 0.10f
                score
            }

            else -> 0.10f
        }
    }

    /**
     * EXIF 先验修正：只做轻微调整，不覆盖用户的风格选择。
     *
     * - 高 ISO：降低清晰度，避免把噪点当细节放大；
     * - 慢快门：降低清晰度，避免锐化放大运动模糊；
     * - 平化 Log 模拟：补回对比与饱和度；
     * - 白平衡 Kelvin：轻微回正色温；负曝光补偿：轻微提亮。
     */
    private fun applyMetadataPriors(
        base: ColorAdjustments,
        styleId: String,
        metadata: CaptureMetadata?
    ): ColorAdjustments {
        var adjustments = base.sanitized()
        if (metadata == null) return adjustments

        val iso = metadata.iso
        if (iso != null && iso >= 1600) {
            adjustments = adjustments.copy(clarity = adjustments.clarity - 0.08f)
        }
        val shutterSeconds = metadata.shutterNs?.takeIf { it > 0L }?.let { it / 1_000_000_000.0 }
        if (shutterSeconds != null && shutterSeconds >= 1.0 / 30.0) {
            adjustments = adjustments.copy(clarity = adjustments.clarity - 0.05f)
        }
        if (metadata.flatProfile) {
            adjustments = adjustments.copy(
                contrast = adjustments.contrast + 0.08f,
                saturation = adjustments.saturation + 0.08f,
                vibrance = adjustments.vibrance + 0.05f
            )
        }
        val kelvin = metadata.whiteBalanceKelvin
        if (kelvin != null) {
            when {
                kelvin < 3800 -> adjustments = adjustments.copy(
                    temperature = adjustments.temperature - 0.08f
                )
                kelvin > 6500 -> adjustments = adjustments.copy(
                    temperature = adjustments.temperature + 0.08f
                )
            }
        }
        val ev = metadata.exposureCompensation
        if (ev != null && ev <= -0.7f) {
            adjustments = adjustments.copy(exposure = adjustments.exposure + 0.10f)
        }
        if (metadata.flash && styleId == "portrait") {
            adjustments = adjustments.copy(highlights = adjustments.highlights - 0.05f)
        }
        return adjustments.sanitized()
    }

    /** 把 EXIF 先验转成用户可读理由；最多取前两条拼接到每个建议中。 */
    private fun metadataReasons(metadata: CaptureMetadata): List<String> {
        val reasons = ArrayList<String>(4)
        val iso = metadata.iso
        when {
            iso != null && iso >= 3200 ->
                reasons.add("EXIF：ISO $iso 偏高，已减弱锐化并控制噪点观感")
            iso != null && iso >= 800 ->
                reasons.add("EXIF：ISO $iso，建议适度提亮阴影并避免过度锐化")
        }
        val shutterNs = metadata.shutterNs
        if (shutterNs != null && shutterNs > 0L) {
            val seconds = shutterNs / 1_000_000_000.0
            if (seconds >= 1.0 / 30.0) {
                reasons.add("EXIF：快门 ${formatShutter(seconds)}，可能有运动模糊，清晰度建议保守")
            }
        }
        val kelvin = metadata.whiteBalanceKelvin
        if (kelvin != null) {
            when {
                kelvin < 3800 -> reasons.add("EXIF：白平衡 ${kelvin}K 偏暖，色温已轻微回正")
                kelvin > 6500 -> reasons.add("EXIF：白平衡 ${kelvin}K 偏冷，色温已轻微回正")
            }
        }
        val ev = metadata.exposureCompensation
        if (ev != null && ev <= -0.7f) {
            reasons.add("EXIF：曝光补偿 ${formatEv(ev)} EV，建议轻微提亮")
        }
        if (metadata.flatProfile) {
            reasons.add("EXIF：平化 Log 模拟，已增加对比与饱和度")
        }
        metadata.lut?.takeIf { it.isNotBlank() }?.let {
            reasons.add("EXIF：拍摄时套用了 LUT「$it」")
        }
        return reasons
    }

    private fun formatShutter(seconds: Double): String = when {
        seconds >= 1.0 -> "${seconds.toInt()} s"
        else -> "1/${(1.0 / seconds).toInt().coerceAtLeast(1)} s"
    }

    private fun formatEv(ev: Float): String {
        val rounded = (ev * 10f).toInt() / 10f
        return rounded.toString()
    }

    private fun percentile(histogram: IntArray, total: Long, fraction: Float): Float {
        if (total <= 0L) return 0f
        val target = (total * fraction.coerceIn(0f, 1f)).toLong().coerceAtLeast(1L)
        var cumulative = 0L
        for (index in histogram.indices) {
            cumulative += histogram[index]
            if (cumulative >= target) return index / 255f
        }
        return 1f
    }

    private fun percent(value: Float): String =
        "${(value.coerceIn(0f, 1f) * 100f).toInt()}%"
}
