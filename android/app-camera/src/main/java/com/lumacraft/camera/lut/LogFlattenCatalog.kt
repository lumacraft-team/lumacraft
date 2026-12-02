package com.lumacraft.camera.lut

import android.util.LruCache
import com.lumacraft.shared.color.LogProfile
import com.lumacraft.shared.color.LogProfiles
import com.lumacraft.shared.lut.Lut3D

/**
 * 平化 Log 预览 LUT 生成器（模拟，非真 Log 采集）。
 *
 * 相机只能输出普通 Rec.709 风格画面，因此这里用「普通显示值 → 场景线性 → 厂商 Log 编码」
 * 的近似逆曲线模拟 Log 监看。实现上对 [LogProfiles.toRec709] 做单调二分反查，再按通道
 * 生成 33³ LUT，交给 GL 片元着色器采样；与「还原 LUT」使用同一组公开公式，因此
 * 「平化 → 还原」在近似程度上可互相抵消。
 *
 * 重要：曲线来自公开公式整理，未做色域矩阵/白点适配，也不是任何厂商的官方 Log 管线；
 * UI 必须始终标注「模拟 / 近似」。生成成本约 1ms（每通道 33 个采样点），但仍在后台线程调用。
 */
class LogFlattenCatalog {

    private val cache = object : LruCache<String, Lut3D>(4) {}

    /**
     * 返回指定 Log 曲线的平化 LUT；[LogProfile.NONE] 返回恒等 LUT。
     * 线程安全：内部缓存加锁，结果对象不可变，可跨线程复用。
     */
    fun flattenLut(profile: LogProfile, size: Int = DEFAULT_SIZE): Lut3D {
        require(Lut3D.isSupportedSize(size)) { "不支持的 LUT 尺寸 $size" }
        if (profile == LogProfile.NONE) return Lut3D.identity(size)
        val key = "${profile.name}:$size"
        synchronized(cache) {
            cache.get(key)?.let { return it }
        }
        val generated = generate(profile, size)
        synchronized(cache) {
            cache.put(key, generated)
        }
        return generated
    }

    fun clearCache() {
        synchronized(cache) { cache.evictAll() }
    }

    private fun generate(profile: LogProfile, size: Int): Lut3D {
        val axis = FloatArray(size) { index ->
            invertRestore(profile, index / (size - 1).toFloat())
        }
        val data = FloatArray(Lut3D.expectedValueCount(size))
        var offset = 0
        // 与 shared Lut3D 的索引约定一致：红通道变化最快。
        for (b in 0 until size) {
            val blue = axis[b]
            for (g in 0 until size) {
                val green = axis[g]
                for (r in 0 until size) {
                    data[offset++] = axis[r]
                    data[offset++] = green
                    data[offset++] = blue
                }
            }
        }
        return Lut3D(size, data)
    }

    /**
     * 二分查找 encoded，使 `LogProfiles.toRec709(profile, encoded)` 尽量接近 target。
     * 所有内置曲线在本项目输入范围内单调递增；24 次迭代精度优于 1/255。
     */
    private fun invertRestore(profile: LogProfile, target: Float): Float {
        val goal = target.coerceIn(0f, 1f)
        var low = 0f
        var high = 1f
        repeat(BINARY_SEARCH_STEPS) {
            val mid = (low + high) * 0.5f
            if (LogProfiles.toRec709(profile, mid) < goal) low = mid else high = mid
        }
        return ((low + high) * 0.5f).coerceIn(0f, 1f)
    }

    companion object {
        /** 与实时 LUT 纹理一致的 33³ 网格，避免额外尺寸分支。 */
        const val DEFAULT_SIZE = 33
        private const val BINARY_SEARCH_STEPS = 24
    }
}
