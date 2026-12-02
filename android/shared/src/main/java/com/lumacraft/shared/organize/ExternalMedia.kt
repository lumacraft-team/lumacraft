package com.lumacraft.shared.organize

/**
 * 外部照片（系统文件选择器加入、不属于 MediaStore 扫描范围）的工具方法。
 *
 * 外部照片没有 MediaStore 自增 id，UI/选择集使用稳定的负数 id 区分：
 * MediaStore id 恒为正数，负数 id 只会来自外部 URI。
 */
object ExternalMedia {

    /** 64 位 FNV-1a 哈希得到的稳定负数 id。 */
    fun stableId(uri: String): Long {
        var hash = -0x340d631b7bdddcdbL
        for (char in uri) {
            hash = hash xor char.code.toLong()
            hash *= 0x100000001b3L
        }
        return if (hash >= 0L) -hash - 1L else hash
    }

    fun isExternalId(id: Long): Boolean = id < 0L
}
