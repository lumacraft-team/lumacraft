package com.lumacraft.gallery.util

import android.content.Context

/**
 * 按屏幕宽度计算网格列数，适配 16:9 / 19.5:9 / 折叠屏 / 平板等不同比例。
 * 以 dp 而不是像素计算，保证高密度与低密度设备观感一致。
 */
object GridColumns {

    fun photos(context: Context): Int {
        val widthDp = context.resources.configuration.screenWidthDp
        return (widthDp / 120).coerceIn(2, 8)
    }

    fun albums(context: Context): Int {
        val widthDp = context.resources.configuration.screenWidthDp
        return (widthDp / 180).coerceIn(2, 6)
    }

    fun albumDetail(context: Context): Int {
        val widthDp = context.resources.configuration.screenWidthDp
        return (widthDp / 110).coerceIn(2, 8)
    }
}
