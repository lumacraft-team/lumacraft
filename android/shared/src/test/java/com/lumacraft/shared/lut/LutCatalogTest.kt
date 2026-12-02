package com.lumacraft.shared.lut

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 滤镜库与目录测试：数量/唯一性/分类/热门/搜索/收藏/最近/缩略图/恒等预设。
 */
class LutCatalogTest {

    @Test
    fun `内置预设数量在 24 到 30 之间且 id 与名称唯一`() {
        val presets = LutPresets.all()
        assertTrue("预设数量应在 24-30，实际 ${presets.size}", presets.size in 24..30)
        assertEquals(presets.size, presets.map { it.id }.toSet().size)
        assertEquals(presets.size, presets.map { it.displayName }.toSet().size)
        assertTrue(presets.all { it.id.isNotBlank() })
        assertTrue(presets.all { it.description.isNotBlank() })
        assertTrue(presets.all { it.popularity in 1..100 })
        // 除原始预设外，每个预设都应有实际的程序化配方（而不是空对象）。
        assertTrue(presets.all { preset ->
            preset.id == LutPresets.IDENTITY || preset.recipe != LutRecipe()
        })
    }

    @Test
    fun `全部风格预设 LUT 数据合法`() {
        for (preset in LutPresets.styles()) {
            val data = preset.lut.copyData()
            assertEquals(33 * 33 * 33 * 3, data.size)
            for ((index, value) in data.withIndex()) {
                assertTrue(
                    "预设 ${preset.id} 第 $index 个值非法：$value",
                    value.isFinite() && value in 0f..1f
                )
            }
        }
    }

    @Test
    fun `分类覆盖全部真实分类且热门是虚拟分类`() {
        val catalog = LutCatalog()
        val categories = catalog.categories()
        assertEquals(LutCategory.realCategories().size, categories.size)
        assertFalse(categories.contains(LutCategory.POPULAR))
        for (category in LutCategory.realCategories()) {
            val list = catalog.list(category, favoritesFirst = false)
            assertTrue("分类 $category 至少包含一个预设", list.isNotEmpty())
            assertTrue(list.all { it.category == category })
        }
        // 热门聚合包含全库并按热度排序。
        val popularList = catalog.list(LutCategory.POPULAR, favoritesFirst = false)
        assertEquals(catalog.all().size, popularList.size)
        for (i in 1 until popularList.size) {
            assertTrue(popularList[i - 1].popularity >= popularList[i].popularity)
        }
    }

    @Test
    fun `热门排序限制数量并按热度降序`() {
        val catalog = LutCatalog()
        val popular = catalog.popular(limit = 10)
        assertEquals(10, popular.size)
        for (i in 1 until popular.size) {
            assertTrue(popular[i - 1].popularity >= popular[i].popularity)
        }
        assertTrue(catalog.popular(0).isEmpty())
        assertEquals(LutPresets.all().size, catalog.search("").size)
    }

    @Test
    fun `搜索匹配名称 id 描述与分类`() {
        val catalog = LutCatalog()
        assertTrue(catalog.search("胶片").any { it.id == LutPresets.FILM })
        assertTrue(catalog.search("teal").any { it.id == LutPresets.TEAL_ORANGE })
        assertTrue(catalog.search("  人像  ").all {
            it.category == LutCategory.PORTRAIT || it.description.contains("人像")
        })
        assertTrue(catalog.search("不存在的滤镜关键字").isEmpty())
    }

    @Test
    fun `收藏切换幂等且未知 id 被拒绝`() {
        val catalog = LutCatalog()
        val id = "portrait-soft"
        assertFalse(catalog.isFavorite(id))
        assertTrue(catalog.toggleFavorite(id))
        assertTrue(catalog.isFavorite(id))
        assertTrue(catalog.favorites().any { it.id == id })
        // 重复 setFavorite(true) 不重复添加。
        assertTrue(catalog.setFavorite(id, true))
        assertEquals(1, catalog.favorites().size)
        assertTrue(catalog.toggleFavorite(id))
        assertFalse(catalog.isFavorite(id))
        assertFalse(catalog.toggleFavorite("missing-preset"))
    }

    @Test
    fun `最近使用去重并保持最新优先`() {
        val catalog = LutCatalog(maxRecent = 2)
        assertTrue(catalog.markUsed("film"))
        assertTrue(catalog.markUsed("bw"))
        assertEquals(listOf("bw", "film"), catalog.recent().map { it.id })
        // 重复使用移到队首，不产生重复项。
        assertTrue(catalog.markUsed("film"))
        assertEquals(listOf("film", "bw"), catalog.recent().map { it.id })
        // 超过上限淘汰最旧项。
        assertTrue(catalog.markUsed("sunset"))
        assertEquals(listOf("sunset", "film"), catalog.recent().map { it.id })
        assertEquals(listOf("sunset", "film"), catalog.recentIds())
        assertFalse(catalog.markUsed("missing"))
        catalog.clearRecent()
        assertTrue(catalog.recent().isEmpty())
    }

    @Test
    fun `目录状态可持久化与恢复`() {
        val catalog = LutCatalog(maxRecent = 2)
        catalog.restoreState(
            LutCatalogState(
                favoriteIds = listOf("film", "missing", "film"),
                recentIds = listOf("bw", "film", "bw", "missing", "sunset")
            )
        )
        assertEquals(setOf("film"), catalog.favoriteIds())
        assertEquals(listOf("bw", "film"), catalog.recentIds())
        assertEquals(setOf("film"), catalog.snapshotState().favoriteIds.toSet())
        assertEquals(listOf("bw", "film"), catalog.snapshotState().recentIds)
    }

    @Test
    fun `缩略图尺寸正确且完全不透明`() {
        val catalog = LutCatalog()
        val pixels = catalog.renderThumbnail("portrait-soft", 16, 12)
        assertNotNull(pixels)
        assertEquals(16 * 12, pixels!!.size)
        assertTrue(pixels.all { ((it ushr 24) and 0xFF) == 0xFF })
        assertNull(catalog.renderThumbnail("missing", 16, 16))
        assertNull(catalog.renderThumbnail("portrait-soft", 0, 16))
        assertNull(catalog.renderThumbnail("portrait-soft", 4096, 4096))

        val batch = catalog.renderThumbnails(
            listOf("film", "bw", "missing", "film"),
            8, 8,
            maxCount = 10
        )
        assertEquals(2, batch.size)
        assertTrue(batch.containsKey("film") && batch.containsKey("bw"))
    }

    @Test
    fun `恒等预设不改变像素`() {
        val preset = LutPresets.find(LutPresets.IDENTITY)
        assertNotNull(preset)
        val lut = preset!!.lut
        assertEquals(33, lut.size)
        val pixels = intArrayOf(
            0xFF000000.toInt(),
            0xFFFFFFFF.toInt(),
            0xFF336699.toInt(),
            0x8012ABCD.toInt()
        )
        val original = pixels.copyOf()
        lut.applyToPixels(pixels, 1f)
        for (i in original.indices) {
            assertEquals(original[i], pixels[i])
        }
    }

    @Test
    fun `风格预设生成 33 立方 LUT 并产生颜色变化`() {
        val preset = LutPresets.find(LutPresets.TEAL_ORANGE)
        assertNotNull(preset)
        val lut = preset!!.lut
        assertEquals(33, lut.size)
        assertEquals(33 * 33 * 33 * 3, lut.copyData().size)
        val pixel = intArrayOf(0xFF4080C0.toInt())
        val original = pixel.copyOf()
        lut.applyToPixels(pixel, 1f)
        assertTrue("青橙预设应改变测试像素", pixel[0] != original[0])
        // alpha 必须保持。
        assertEquals(0xFF, (pixel[0] ushr 24) and 0xFF)

        // strength=0 必须原样返回。
        val untouched = original.copyOf()
        lut.applyToPixels(untouched, 0f)
        assertArrayEquals(original, untouched)
    }

    @Test
    fun `按 id 查找与分类过滤结果一致`() {
        for (preset in LutPresets.all()) {
            assertEquals(preset.id, LutPresets.find(preset.id)?.id)
        }
        val landscape = LutPresets.forCategory(LutCategory.LANDSCAPE)
        assertTrue(landscape.all { it.category == LutCategory.LANDSCAPE })
        assertEquals(landscape.size, landscape.map { it.id }.toSet().size)
        assertTrue(LutPresets.isIdentityPreset(LutPresets.IDENTITY))
        assertFalse(LutPresets.isIdentityPreset(LutPresets.FILM))
    }
}
