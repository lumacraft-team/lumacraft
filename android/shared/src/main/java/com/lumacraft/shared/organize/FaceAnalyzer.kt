package com.lumacraft.shared.organize

import android.graphics.Bitmap
import android.graphics.PointF
import android.media.FaceDetector
import android.util.Log
import kotlin.math.sqrt

/**
 * 端侧人脸检测与轻量特征提取（不依赖 GMS / ML Kit）。
 *
 * 使用系统 [FaceDetector] 找到人脸，再对人脸区域计算：
 * - 9×8 水平梯度哈希（dHash，64 bit）；
 * - 16×16 灰度 embedding（256 字节），逐脸做均值/方差光照归一化。
 *
 * 为防止聊天截图、零食包装、卡通贴纸等被误判成人物，检测后再做严格校验：
 * 人脸框绝对/相对尺寸、姿态、肤色占比、肤色区域宽高比、颜色丰富度、饱和度与亮度。
 * 校验不通过的脸直接丢弃（宁可不分组，也不把非真人塞进人物小类）。
 *
 * 系统 FaceDetector 对角度、遮挡和侧脸较敏感，结果仍标注为“实验性”，
 * 不作为身份识别或实名相册使用。
 */
object FaceAnalyzer {

    private const val TAG = "FaceAnalyzer"
    private const val MAX_FACES = 5
    private const val MIN_EYE_DISTANCE = 10f
    private const val HASH_WIDTH = 9
    private const val HASH_HEIGHT = 8

    /** 太小的脸（裁剪短边小于该值）无法得到可靠 embedding，直接跳过。 */
    private const val MIN_FACE_CROP = 40

    /** 人脸框相对整张检测图的最小面积占比（0.6%），过滤背景/贴纸小色块。 */
    private const val MIN_FACE_RELATIVE_AREA = 0.006f

    /** 人脸区域肤色像素占比下限。 */
    private const val MIN_SKIN_RATIO = 0.12f

    /** 人脸区域颜色丰富度下限（32×32 量化色桶数），卡通平涂贴纸通常很低。 */
    private const val MIN_COLOR_BUCKETS = 9

    /** 肤色区域宽高比范围，过滤长条色块/聊天气泡。 */
    private const val MIN_SKIN_ASPECT = 0.40f
    private const val MAX_SKIN_ASPECT = 2.4f

    /** 高饱和像素占比与平均饱和度上限，过滤荧光卡通贴纸。 */
    private const val MAX_HIGH_SATURATION_RATIO = 0.72f
    private const val MAX_MEAN_SATURATION = 0.85f

    /** FaceDetector 自带置信度（部分 OEM 恒为 0，此时不参与硬过滤）。 */
    private const val MIN_FACE_CONFIDENCE = 0.08f

    /** embedding 灰度标准差过低说明区域几乎纯色，多半是误检，跳过。 */
    private const val MIN_EMBEDDING_STD = 2.5

    /**
     * 返回图中每张人脸的轻量特征；没有检测到人脸或检测失败时返回空列表。
     * 调用方传入的 [source] 不会被回收。
     */
    @Suppress("DEPRECATION")
    fun detectFeatures(source: Bitmap): List<FaceFeature> {
        if (source.width < 48 || source.height < 48 || source.isRecycled) return emptyList()
        var evenBitmap: Bitmap? = null
        try {
            // FaceDetector 只接受 RGB_565；复制一份，避免影响调用方位图。
            val rgb565 = source.copy(Bitmap.Config.RGB_565, false) ?: return emptyList()
            val width = rgb565.width and 1.inv()
            val height = rgb565.height and 1.inv()
            if (width < 48 || height < 48) {
                rgb565.recycle()
                return emptyList()
            }
            evenBitmap = if (rgb565.width == width && rgb565.height == height) {
                rgb565
            } else {
                val cropped = Bitmap.createBitmap(rgb565, 0, 0, width, height)
                rgb565.recycle()
                cropped
            }
            val detector = FaceDetector(width, height, MAX_FACES)
            val faces = arrayOfNulls<FaceDetector.Face>(MAX_FACES)
            val count = detector.findFaces(evenBitmap, faces)
            if (count <= 0) return emptyList()
            val features = ArrayList<FaceFeature>(count)
            val midpoint = PointF()
            val imageArea = evenBitmap.width.toLong() * evenBitmap.height.toLong()
            for (index in 0 until count) {
                val face = faces[index] ?: continue
                face.getMidPoint(midpoint)
                val eyesDistance = face.eyesDistance()
                if (!eyesDistance.isFinite() || eyesDistance < MIN_EYE_DISTANCE) continue
                val confidence = readConfidence(face)
                if (confidence > 0f && confidence < MIN_FACE_CONFIDENCE) continue
                val half = eyesDistance * 1.6f
                val left = (midpoint.x - half).toInt().coerceIn(0, evenBitmap.width - 1)
                val top = (midpoint.y - half).toInt().coerceIn(0, evenBitmap.height - 1)
                val right = (midpoint.x + half).toInt().coerceIn(left + 1, evenBitmap.width)
                val bottom = (midpoint.y + half).toInt().coerceIn(top + 1, evenBitmap.height)
                val cropWidth = right - left
                val cropHeight = bottom - top
                if (cropWidth < MIN_FACE_CROP || cropHeight < MIN_FACE_CROP) continue
                val relativeArea = (cropWidth.toLong() * cropHeight).toFloat() /
                    imageArea.toFloat().coerceAtLeast(1f)
                if (relativeArea < MIN_FACE_RELATIVE_AREA) continue
                val faceCrop = Bitmap.createBitmap(evenBitmap, left, top, cropWidth, cropHeight)
                try {
                    val cropStats = sampleCropStats(faceCrop)
                    if (!isLikelyRealFace(cropStats)) continue
                    val hash = dHash(faceCrop)
                    val embedding = buildEmbedding(faceCrop) ?: continue
                    if (hash == 0L) continue
                    val shortSide = minOf(cropWidth, cropHeight)
                    val sizeScore = (shortSide / 320f).coerceIn(0f, 1f)
                    val quality = (
                        sizeScore * 0.45f +
                            cropStats.skinRatio.coerceIn(0f, 1f) * 0.25f +
                            confidence.coerceIn(0f, 1f) * 0.20f +
                            (1f - cropStats.highSaturationRatio.coerceIn(0f, 1f)) * 0.10f
                        ).coerceIn(0f, 1f)
                    features.add(
                        FaceFeature(
                            hash = hash,
                            embedding = embedding,
                            quality = quality,
                            sizePx = shortSide
                        )
                    )
                } finally {
                    faceCrop.recycle()
                }
            }
            return features
        } catch (t: Throwable) {
            // 部分 OEM 的 FaceDetector 在异常位图/内存不足时会抛出 Error；整理流程跳过该张。
            Log.w(TAG, "人脸检测失败", t)
            return emptyList()
        } finally {
            evenBitmap?.recycle()
        }
    }

    /** 兼容旧调用：只返回 dHash。新代码应使用 [detectFeatures]。 */
    @Deprecated("使用 detectFeatures 获取 dHash + embedding")
    fun detectSignatures(source: Bitmap): List<Long> =
        detectFeatures(source).map { it.hash }

    // ---------------------------------------------------------------------
    // 真伪人脸校验
    // ---------------------------------------------------------------------

    private data class CropStats(
        val skinRatio: Float,
        val colorBuckets: Int,
        val highSaturationRatio: Float,
        val meanSaturation: Float,
        val meanLuma: Float,
        val skinAspect: Float
    )

    @Suppress("DEPRECATION")
    private fun readConfidence(face: FaceDetector.Face): Float {
        return try {
            val value = face.confidence()
            if (value.isFinite()) value.coerceIn(0f, 1f) else 0f
        } catch (e: Exception) {
            0f
        }
    }

    /**
     * 从 32×32 采样估计肤色占比、颜色丰富度、饱和度与肤色区域宽高比。
     * 32×32 已足够区分真实人脸与平涂卡通/聊天气泡，且计算量很小。
     */
    private fun sampleCropStats(bitmap: Bitmap): CropStats {
        val side = 32
        val scaled = Bitmap.createScaledBitmap(bitmap, side, side, true)
        val pixels = IntArray(side * side)
        scaled.getPixels(pixels, 0, side, 0, 0, side, side)
        if (scaled !== bitmap) scaled.recycle()
        var skinCount = 0
        var highSaturationCount = 0
        var saturationSum = 0.0
        var lumaSum = 0.0
        var minX = side
        var maxX = -1
        var minY = side
        var maxY = -1
        val buckets = HashSet<Int>(128)
        for (index in pixels.indices) {
            val color = pixels[index]
            val r = ((color ushr 16) and 0xFF) / 255.0
            val g = ((color ushr 8) and 0xFF) / 255.0
            val b = (color and 0xFF) / 255.0
            val maxChannel = maxOf(r, g, b)
            val minChannel = minOf(r, g, b)
            val saturation = if (maxChannel <= 0.0) 0.0 else {
                (maxChannel - minChannel) / maxChannel
            }
            val luma = 0.2126 * r + 0.7152 * g + 0.0722 * b
            saturationSum += saturation
            lumaSum += luma
            if (saturation > 0.72) highSaturationCount++
            if (isSkinPixel(r, g, b, saturation)) {
                skinCount++
                val x = index % side
                val y = index / side
                if (x < minX) minX = x
                if (x > maxX) maxX = x
                if (y < minY) minY = y
                if (y > maxY) maxY = y
            }
            val rq = (r * 15.0).toInt().coerceIn(0, 15)
            val gq = (g * 15.0).toInt().coerceIn(0, 15)
            val bq = (b * 15.0).toInt().coerceIn(0, 15)
            buckets.add((rq shl 8) or (gq shl 4) or bq)
        }
        val count = pixels.size.toFloat()
        val skinAspect = if (skinCount > 0) {
            (maxX - minX + 1).toFloat() / (maxY - minY + 1).toFloat()
        } else {
            0f
        }
        return CropStats(
            skinRatio = skinCount / count,
            colorBuckets = buckets.size,
            highSaturationRatio = highSaturationCount / count,
            meanSaturation = (saturationSum / count).toFloat(),
            meanLuma = (lumaSum / count).toFloat(),
            skinAspect = skinAspect
        )
    }

    /**
     * 组合肤色（YCbCr + RGB 双规则，兼顾不同肤色/光照）与颜色统计。
     * 任一硬条件不满足即丢弃，宁可在人物分组中留空，也不收入非真人图片。
     */
    private fun isSkinPixel(r: Double, g: Double, b: Double, saturation: Double): Boolean {
        val y = 0.299 * r + 0.587 * g + 0.114 * b
        val cb = -0.168736 * r - 0.331264 * g + 0.5 * b + 0.5
        val cr = 0.5 * r - 0.418688 * g - 0.081312 * b + 0.5
        val ycbcrRule = y in 0.14..0.96 && cb in 0.28..0.54 && cr in 0.50..0.74
        val rgbRule = r > 0.18 && r > g && g >= b && (r - b) > 0.04 &&
            saturation in 0.06..0.78
        return ycbcrRule || rgbRule
    }

    private fun isLikelyRealFace(stats: CropStats): Boolean {
        if (stats.skinRatio < MIN_SKIN_RATIO) return false
        if (stats.colorBuckets < MIN_COLOR_BUCKETS) return false
        if (stats.meanSaturation > MAX_MEAN_SATURATION) return false
        if (stats.highSaturationRatio > MAX_HIGH_SATURATION_RATIO &&
            stats.skinRatio < 0.26f
        ) {
            return false
        }
        if (stats.skinAspect < MIN_SKIN_ASPECT || stats.skinAspect > MAX_SKIN_ASPECT) {
            return false
        }
        // 近乎纯白/纯黑且缺少肤色的区域通常是聊天气泡、白纸或误检。
        if (stats.meanLuma > 0.95f && stats.skinRatio < 0.20f) return false
        if (stats.meanLuma < 0.05f) return false
        return true
    }

    private fun dHash(bitmap: Bitmap): Long {
        val scaled = Bitmap.createScaledBitmap(bitmap, HASH_WIDTH, HASH_HEIGHT, true)
        val pixels = IntArray(HASH_WIDTH * HASH_HEIGHT)
        scaled.getPixels(pixels, 0, HASH_WIDTH, 0, 0, HASH_WIDTH, HASH_HEIGHT)
        if (scaled !== bitmap) scaled.recycle()
        var hash = 0L
        var bit = 0
        for (y in 0 until HASH_HEIGHT) {
            for (x in 0 until HASH_WIDTH - 1) {
                val left = luma(pixels[y * HASH_WIDTH + x])
                val right = luma(pixels[y * HASH_WIDTH + x + 1])
                if (left > right) hash = hash or (1L shl bit)
                bit++
            }
        }
        return hash
    }

    /**
     * 生成 16×16 光照归一化灰度 embedding。
     *
     * 先缩放到 16×16，再按整张脸的均值和标准差做 z-score：
     * `byte = (gray - mean) / std * 32 + 128`。
     * 这样整体变亮/变暗、轻微对比度变化对 L2 距离影响很小。
     * 纯色区域（std 太低）返回 null，视为低质量误检。
     */
    private fun buildEmbedding(bitmap: Bitmap): ByteArray? {
        val side = FaceMatcher.EMBEDDING_SIDE
        val scaled = Bitmap.createScaledBitmap(bitmap, side, side, true)
        val pixels = IntArray(side * side)
        scaled.getPixels(pixels, 0, side, 0, 0, side, side)
        if (scaled !== bitmap) scaled.recycle()
        val gray = DoubleArray(side * side)
        var sum = 0.0
        for (i in gray.indices) {
            val value = luma(pixels[i]).toDouble()
            gray[i] = value
            sum += value
        }
        val mean = sum / gray.size
        var variance = 0.0
        for (value in gray) {
            val delta = value - mean
            variance += delta * delta
        }
        val std = sqrt(variance / gray.size)
        if (!std.isFinite() || std < MIN_EMBEDDING_STD) return null
        val scale = 32.0 / std
        val embedding = ByteArray(gray.size)
        for (i in gray.indices) {
            val normalized = ((gray[i] - mean) * scale + 128.0)
                .toInt()
                .coerceIn(0, 255)
            embedding[i] = normalized.toByte()
        }
        return embedding
    }

    private fun luma(color: Int): Int {
        val r = (color ushr 16) and 0xFF
        val g = (color ushr 8) and 0xFF
        val b = color and 0xFF
        return (r * 299 + g * 587 + b * 114) / 1000
    }

    fun hammingDistance(a: Long, b: Long): Int = FaceMatcher.hammingDistance(a, b)

    /** 两个签名是否足够接近；阈值偏保守，宁可多分几组也不要把不同人强行合并。 */
    fun isSimilar(a: Long, b: Long, maxDistance: Int = FaceMatcher.MAX_HASH_DISTANCE): Boolean =
        hammingDistance(a, b) <= maxDistance
}
