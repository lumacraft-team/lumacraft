package com.lumacraft.camera.ai

import android.content.Context
import android.util.Log
import org.tensorflow.lite.Interpreter
import java.io.Closeable
import java.io.FileInputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.channels.FileChannel

/** NIMA 小模型输出：1..10 分，越高质量越好。 */
data class ImageQualityScores(
    val aesthetic: Float,
    val technical: Float
)

/**
 * 端侧 NIMA 图像质量小模型（LiteRT/TFLite，224×224，Apache-2.0）。
 *
 * - aesthetic：构图/色彩/观感；
 * - technical：噪声、模糊、曝光等技术质量。
 *
 * 两个模型各约 6.4MB，只在本地解释，不联网、不使用 GMS/ML Kit。
 * 输入为 GL 预览低频采样的 ARGB 像素；模型不可用或初始化失败时返回 null，
 * 由 [AiAdaptiveLut] 继续使用纯统计规则，保证旧设备不受影响。
 */
class ImageQualityModel(context: Context) : Closeable {

    private val aesthetic: Interpreter?
    private val technical: Interpreter?

    private val inputBuffer: ByteBuffer =
        ByteBuffer.allocateDirect(INPUT_SIZE * INPUT_SIZE * 3 * 4).order(ByteOrder.nativeOrder())
    private val outputBuffer: ByteBuffer =
        ByteBuffer.allocateDirect(OUTPUT_BINS * 4).order(ByteOrder.nativeOrder())

    init {
        aesthetic = load(context, "nima_aesthetic_fp16.tflite")
        technical = load(context, "nima_technical_fp16.tflite")
    }

    val available: Boolean
        get() = aesthetic != null || technical != null

    /**
     * 评估一帧 ARGB 预览。调用方应在后台线程执行；内部串行化，
     * 避免预览线程与拍摄线程同时访问 Interpreter。
     */
    @Synchronized
    fun evaluate(pixels: IntArray, width: Int, height: Int): ImageQualityScores? {
        if (width <= 0 || height <= 0 || pixels.size < width * height) {
            return null
        }
        fillInput(pixels, width, height)
        val aestheticScore = runModel(aesthetic)
        val technicalScore = runModel(technical)
        if (aestheticScore == null && technicalScore == null) {
            return null
        }
        return ImageQualityScores(
            aesthetic = aestheticScore ?: technicalScore ?: 5f,
            technical = technicalScore ?: aestheticScore ?: 5f
        )
    }

    private fun fillInput(pixels: IntArray, width: Int, height: Int) {
        inputBuffer.rewind()
        for (y in 0 until INPUT_SIZE) {
            val sourceY = (y * height / INPUT_SIZE).coerceIn(0, height - 1)
            val row = sourceY * width
            for (x in 0 until INPUT_SIZE) {
                val sourceX = (x * width / INPUT_SIZE).coerceIn(0, width - 1)
                val color = pixels[row + sourceX]
                inputBuffer.putFloat((((color ushr 16) and 0xFF) / 127.5f) - 1f)
                inputBuffer.putFloat((((color ushr 8) and 0xFF) / 127.5f) - 1f)
                inputBuffer.putFloat(((color and 0xFF) / 127.5f) - 1f)
            }
        }
        inputBuffer.rewind()
    }

    private fun runModel(interpreter: Interpreter?): Float? {
        if (interpreter == null) {
            return null
        }
        return try {
            inputBuffer.rewind()
            outputBuffer.rewind()
            interpreter.run(inputBuffer, outputBuffer)
            outputBuffer.rewind()
            var weighted = 0f
            for (bin in 0 until OUTPUT_BINS) {
                weighted += (bin + 1) * outputBuffer.float
            }
            weighted.coerceIn(1f, 10f)
        } catch (error: RuntimeException) {
            Log.w(TAG, "NIMA 推理失败：${error.message}")
            null
        }
    }

    override fun close() {
        aesthetic?.close()
        technical?.close()
    }

    private fun load(context: Context, name: String): Interpreter? {
        return try {
            context.assets.openFd(name).use { descriptor ->
                FileInputStream(descriptor.fileDescriptor).use { stream ->
                    val mapped = stream.channel.map(
                        FileChannel.MapMode.READ_ONLY,
                        descriptor.startOffset,
                        descriptor.declaredLength
                    )
                    Interpreter(
                        mapped,
                        Interpreter.Options().apply {
                            setNumThreads(2)
                            setUseXNNPACK(true)
                        }
                    )
                }
            }
        } catch (error: Exception) {
            Log.w(TAG, "无法加载端侧模型 $name：${error.message}")
            null
        }
    }

    private companion object {
        const val TAG = "ImageQualityModel"
        const val INPUT_SIZE = 224
        const val OUTPUT_BINS = 10
    }
}
