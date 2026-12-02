package com.lumacraft.shared.batch

import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class BatchProcessorTest {

    private val items = listOf(
        BatchItem("1", "IMG_0001.jpg", "/sdcard/DCIM/IMG_0001.jpg"),
        BatchItem("2", "IMG_0002.jpg", "/sdcard/DCIM/IMG_0002.jpg"),
        BatchItem("3", "IMG_0003.jpg", null)
    )

    @Test
    fun `成功处理并生成唯一输出文件名`() = runBlocking {
        val outputs = ArrayList<BatchOutput>()
        val progress = ArrayList<BatchProgress>()
        val processor = BatchProcessor(itemTimeoutMs = 5_000)
        val result = processor.process(
            items = items,
            options = BatchOptions(suffix = "_edit", format = BatchFormat.WEBP, quality = 75, maxLongEdge = 2048),
            onProgress = { progress.add(it) }
        ) { _, output ->
            outputs.add(output)
        }

        assertEquals(3, result.total)
        assertEquals(3, result.successCount)
        assertEquals(0, result.failureCount)
        assertFalse(result.cancelled)
        assertEquals(3, outputs.size)
        assertEquals(3, outputs.map { it.fileName }.toSet().size)
        assertTrue(outputs.all { it.fileName.endsWith("_edit.webp") })
        assertTrue(outputs.all { it.format == BatchFormat.WEBP && it.quality == 75 && it.maxLongEdge == 2048 })
        assertEquals(listOf("1", "2", "3"), result.succeeded)
        // 进度必须单调递增并以 total 结束。
        assertEquals(0, progress.first().completed)
        assertEquals(3, progress.last().completed)
        assertEquals(3, progress.last().total)
        assertEquals(1f, progress.last().fraction, 0f)
        var previous = 0
        for (event in progress) {
            assertTrue("进度回退：$previous -> ${event.completed}", event.completed >= previous)
            previous = event.completed
        }
    }

    @Test
    fun `单张失败不中断整批并汇总原因`() = runBlocking {
        val result = BatchProcessor(itemTimeoutMs = 5_000).process(items) { item, _ ->
            if (item.id == "2") throw IllegalStateException("boom")
        }
        assertEquals(2, result.successCount)
        assertEquals(1, result.failureCount)
        assertEquals(listOf("2"), result.failures.map { it.itemId })
        assertTrue(result.failures[0].reason.contains("boom"))
        assertEquals("IMG_0002.jpg", result.failures[0].displayName)
        assertTrue(result.succeeded.containsAll(listOf("1", "3")))
    }

    @Test
    fun `取消令牌只停止后续任务`() = runBlocking {
        val token = BatchCancellation()
        val encoded = ArrayList<String>()
        val result = BatchProcessor(itemTimeoutMs = 5_000).process(
            items = items,
            options = BatchOptions(),
            cancellation = token
        ) { item, _ ->
            encoded.add(item.id)
            if (item.id == "1") token.cancel()
        }

        assertTrue(result.cancelled)
        assertEquals(3, result.total)
        assertEquals(1, result.successCount)
        assertEquals(listOf("1"), result.succeeded)
        assertEquals(listOf("1"), encoded)
        assertEquals(0, result.failureCount)
    }

    @Test
    fun `处理超时被记录为失败`() = runBlocking {
        val slow = listOf(BatchItem("slow", "slow.jpg"))
        val result = BatchProcessor(itemTimeoutMs = 50).process(slow) { _, _ ->
            delay(5_000)
        }
        assertEquals(1, result.failureCount)
        assertTrue(result.failures[0].reason.contains("超时"))
        assertEquals(0, result.successCount)
        assertFalse(result.cancelled)
    }

    @Test
    fun `输出文件名不会覆盖源文件且冲突自动编号`() = runBlocking {
        val duplicates = listOf(
            BatchItem("a", "photo.jpg", "/sdcard/DCIM/photo.jpg"),
            BatchItem("b", "photo.jpg", "/sdcard/DCIM/photo.jpg"),
            BatchItem("c", "照片 01.jpg", null)
        )
        val names = ArrayList<String>()
        BatchProcessor(itemTimeoutMs = 5_000).process(
            duplicates,
            BatchOptions(suffix = "", format = BatchFormat.JPEG)
        ) { _, output -> names.add(output.fileName) }

        assertEquals(3, names.size)
        assertEquals(3, names.toSet().size)
        assertFalse(names.contains("photo.jpg"))
        assertTrue(names[0] == "photo_1.jpg" || names[0] == "photo_2.jpg")
        assertTrue(names.all { !it.contains(" ") })
        assertTrue(names.all { it.endsWith(".jpg") })
    }

    @Test
    fun `空白任务 id 被记录为失败并继续`() = runBlocking {
        val mixed = listOf(
            BatchItem("", "bad.jpg", null),
            BatchItem("ok", "good.jpg", null)
        )
        val result = BatchProcessor(itemTimeoutMs = 5_000).process(mixed) { _, _ -> }
        assertEquals(1, result.successCount)
        assertEquals(1, result.failureCount)
        assertEquals("", result.failures[0].itemId)
        assertTrue(result.failures[0].reason.contains("ID"))
        assertEquals(listOf("ok"), result.succeeded)
    }

    @Test
    fun `空任务列表立即返回`() = runBlocking {
        var lastProgress: BatchProgress? = null
        val result = BatchProcessor().process(
            emptyList(),
            BatchOptions(),
            onProgress = { lastProgress = it }
        ) { _, _ -> throw AssertionError("不应调用编码器") }
        assertEquals(0, result.total)
        assertEquals(0, result.processedCount)
        assertFalse(result.cancelled)
        assertEquals(0, lastProgress?.completed)
        assertEquals(0, lastProgress?.total)
    }

    @Test
    fun `导出参数被清洗到安全范围`() {
        val dirty = BatchOptions(
            maxLongEdge = -10,
            format = BatchFormat.PNG,
            quality = 500,
            suffix = "a/b:c\\d*e?f\"g<h>i|j".replace("\\", "/"),
            outputDirectory = "   "
        )
        val clean = dirty.sanitized()
        assertEquals(null, clean.maxLongEdge)
        assertEquals(100, clean.quality)
        assertEquals("abcdefghij", clean.suffix)
        assertEquals(null, clean.outputDirectory)

        assertEquals(65536, BatchOptions(maxLongEdge = 1_000_000).sanitized().maxLongEdge)
        assertEquals(1, BatchOptions(quality = -5).sanitized().quality)
        assertEquals(BatchFormat.JPEG, BatchOptions().sanitized().format)
    }

    @Test
    fun `采样解码的采样率计算`() {
        assertEquals(1, BatchImageEncoder.calculateSampleSize(4000, 3000, 4096))
        assertEquals(1, BatchImageEncoder.calculateSampleSize(4000, 3000, null))
        assertEquals(2, BatchImageEncoder.calculateSampleSize(6000, 4000, 2048))
        assertEquals(4, BatchImageEncoder.calculateSampleSize(10_000, 5000, 2048))
        assertEquals(1, BatchImageEncoder.calculateSampleSize(0, 100, 1024))
    }

    @Test
    fun `文件名清洗保留中文并处理空名称`() = runBlocking {
        val names = ArrayList<String>()
        BatchProcessor(itemTimeoutMs = 5_000).process(
            listOf(
                BatchItem("1", "   ", null),
                BatchItem("2", "图:片*名?.png", null)
            ),
            BatchOptions()
        ) { _, output -> names.add(output.fileName) }
        assertEquals(2, names.size)
        assertTrue(names[0].startsWith("1_"))
        assertTrue(names[1].startsWith("图_片_名_"))
        assertTrue(names[1].endsWith(".jpg"))
    }
}
