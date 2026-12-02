package com.lumacraft.shared.smart

import com.lumacraft.shared.metadata.CaptureMetadata

/**
 * 轻量风格模型的预测结果。
 *
 * @param scores 风格 id → 0..1 分数；键名应与 [AutoGradeEngine.availableStyleIds] 对齐，
 *   未知键会被忽略（保证模型可独立升级）。
 * @param confidence 0..1，模型自报置信度；融合时作为权重，0 表示不采信。
 * @param note 可选说明（模型名/警告），会原样透传给 UI。
 */
data class StyleModelPrediction(
    val scores: Map<String, Float>,
    val confidence: Float = 1f,
    val note: String? = null
) {
    /** 清洗非法分数与置信度；未知键保留给引擎自行忽略。 */
    fun sanitized(): StyleModelPrediction = StyleModelPrediction(
        scores = scores.mapNotNull { (id, value) ->
            if (value.isFinite()) id.trim() to value.coerceIn(0f, 1f) else null
        }.toMap(),
        confidence = if (confidence.isFinite()) confidence.coerceIn(0f, 1f) else 0f,
        note = note?.trim()?.take(160)?.takeIf { it.isNotEmpty() }
    )
}

/**
 * 可选轻量风格模型接口（TFLite / ONNX 均可）。
 *
 * 为什么 shared 不直接依赖 TFLite/ONNX：移动端禁止 GMS/ML Kit，运行时体积与 ABI 也要由
 * 各 App 决定；因此本模块只定义接口，默认 [EmptyStyleModel] 完全回退到启发式。
 * App 层可按需实现并注入 [AutoGradeEngine.analyze]，模型缺失/损坏/超时都返回 null。
 *
 * 约定：
 * - [predict] 不得抛异常；即使抛出，引擎也会捕获并回退启发式；
 * - 输入特征只有统计量（不含像素），模型可只做小型分类/回归，离线运行；
 * - 模型输出键名使用 [AutoGradeEngine.availableStyleIds] 中的稳定 id。
 */
interface StyleModel {

    /** 稳定标识，用于日志/调试。 */
    val id: String

    /** 模型是否就绪。返回 false 时引擎不会调用 [predict]。 */
    fun isAvailable(): Boolean

    /**
     * 预测风格分数。模型不可用、输入不可信或推理失败时返回 null。
     *
     * TODO：接入真实 TFLite/ONNX 时建议在后台线程推理，并设置单次推理超时（如 300ms），
     * 超时直接返回 null 由启发式兜底；当前 shared 模块不包含任何模型权重。
     */
    fun predict(features: AutoGradeFeatures, metadata: CaptureMetadata?): StyleModelPrediction?
}

/** 默认空模型：不可用、永不预测，保证引擎始终走启发式路径。 */
object EmptyStyleModel : StyleModel {
    override val id: String = "empty"

    override fun isAvailable(): Boolean = false

    override fun predict(
        features: AutoGradeFeatures,
        metadata: CaptureMetadata?
    ): StyleModelPrediction? = null
}

/**
 * TFLite/ONNX 适配基类骨架：帮助实现方把异常、非法输出、低置信度统一挡在引擎之外。
 *
 * 典型用法（App 层）：
 * ```kotlin
 * class MyTfliteModel(private val interpreter: Interpreter) : SafeStyleModel("tflite-aesthetic") {
 *     override fun infer(features, metadata) = ... // 返回风格 id → 分数
 * }
 * ```
 * [infer] 只返回分数；置信度自动取最大分数。子类在模型加载失败时让 [isModelReady] 返回 false。
 */
abstract class SafeStyleModel(
    override val id: String,
    private val minConfidence: Float = 0.05f
) : StyleModel {

    override fun isAvailable(): Boolean = try {
        isModelReady()
    } catch (e: Exception) {
        false
    } catch (e: OutOfMemoryError) {
        false
    }

    /** 子类可覆写以检查模型文件/解释器是否可用。 */
    protected open fun isModelReady(): Boolean = true

    /** 子类实现模型推理；返回 null 表示本次推理失败，引擎回退启发式。 */
    protected abstract fun infer(
        features: AutoGradeFeatures,
        metadata: CaptureMetadata?
    ): Map<String, Float>?

    final override fun predict(
        features: AutoGradeFeatures,
        metadata: CaptureMetadata?
    ): StyleModelPrediction? {
        return try {
            val raw = infer(features, metadata) ?: return null
            val scores = raw.mapNotNull { (styleId, value) ->
                if (value.isFinite()) styleId.trim() to value.coerceIn(0f, 1f) else null
            }.toMap()
            if (scores.isEmpty()) return null
            val confidence = (scores.values.maxOrNull() ?: 0f).coerceIn(0f, 1f)
            if (confidence < minConfidence.coerceIn(0f, 1f)) {
                null
            } else {
                StyleModelPrediction(scores = scores, confidence = confidence)
            }
        } catch (e: Exception) {
            // 模型接口约定不向调用方抛异常；这里统一吞掉并回退。
            null
        } catch (e: OutOfMemoryError) {
            null
        }
    }
}
