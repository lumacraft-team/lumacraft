package com.lumacraft.gallery.sync

import android.content.Context
import android.media.MediaExtractor
import android.media.MediaFormat
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.util.Log
import org.json.JSONObject
import java.io.BufferedWriter
import java.io.File
import java.io.OutputStreamWriter
import java.util.Locale

/**
 * 把“LumaCamera 录像 + 陀螺仪/加速度 CSV + 拍摄元数据”整理成可直接用于
 * SLAM 的数据集目录，并通过电脑同步协议按相对路径上传。
 *
 * 目标目录（电脑端同步目录下）：
 * ```
 * <base>/
 *   video.mp4
 *   cam0/frames.csv       # 帧序号、MP4 PTS、对齐到录像起点的 ns/s 时间戳
 *   cam0/sensor.yaml      # 分辨率/内参/畸变
 *   imu0/data.csv         # timestamp_s,wx,wy,wz,ax,ay,az,qx,qy,qz,qw
 *   imu0/sensor.yaml      # 采样率、量纲、时间基准
 *   meta.json             # 录像开始墙钟/单调钟、时长、文件清单
 *   README.md
 * ```
 *
 * 时间基准：
 * - `videoStartElapsedNs` 来自相机 Start 事件，与 `SensorEvent.timestamp` 同为
 *   `elapsedRealtimeNanos`；IMU 的 `timestamp_s` 以视频首帧为 0；
 * - `frames.csv` 的 `timestamp_ns` 也以视频首帧为 0，`timestamp_wall_ns` 为 Unix 墙钟；
 * - 没有相机旁车（例如旧视频/第三方视频）时仍生成帧时间戳，但没有 IMU 目录。
 *
 * 数据集构建失败不会阻断视频上传；调用方回退为普通单文件上传。
 */
object SlamDatasetBuilder {

    private const val TAG = "SlamDatasetBuilder"
    private const val MAX_FRAMES = 2_000_000
    private const val MAX_IMU_ROWS = 2_000_000
    private const val IMU_MARGIN_NS = 100_000_000L

    data class Attachment(val relativePath: String, val file: File)

    data class Dataset(
        val folder: String,
        val videoRelativePath: String,
        val attachments: List<Attachment>,
        val tempDir: File
    )

    private data class FrameInfo(
        val frameCount: Int,
        val width: Int,
        val height: Int,
        val durationNs: Long
    )

    private data class ImuInfo(
        val rowCount: Int,
        val rateHz: Double,
        val startElapsedNs: Long
    )

    /**
     * 为 [uri] 构建数据集；返回 null 表示无法创建临时文件，调用方直接上传原视频。
     * [displayName] 使用相册查询到的展示名（含扩展名）。
     */
    fun build(
        context: Context,
        uri: Uri,
        displayName: String,
        mimeType: String?
    ): Dataset? {
        val safeName = SyncProtocol.sanitizeUploadFilename(displayName, mimeType)
        val extension = safeName.substringAfterLast('.', "mp4")
            .lowercase(Locale.US)
            .takeIf { it in VIDEO_EXTENSIONS } ?: "mp4"
        val rawBase = safeName.substringBeforeLast('.', safeName)
            .ifBlank { "video_${System.currentTimeMillis()}" }
            .take(96)
        val folder = sanitizeFolder(rawBase)
        if (folder.isBlank()) return null

        val tempRoot = File(context.cacheDir, "slam_export")
        val tempDir = File(tempRoot, "$folder-${System.currentTimeMillis()}")
        if (!tempDir.mkdirs() && !tempDir.isDirectory) {
            Log.w(TAG, "无法创建 SLAM 临时目录")
            return null
        }

        return try {
            val meta = readMeta(context, rawBase)
            val startElapsedNs = meta?.optLong("videoStartElapsedNs", -1L)
                ?.takeIf { it > 0L }
            val startWallMs = meta?.optLong("videoStartWallMs", -1L)
                ?.takeIf { it > 0L }
            val declaredDurationNs = meta?.optLong("videoDurationNs", -1L)
                ?.takeIf { it > 0L }

            val camDir = File(tempDir, "cam0").apply { mkdirs() }
            val framesFile = File(camDir, "frames.csv")
            val frames = extractFrames(
                context = context,
                uri = uri,
                target = framesFile,
                startElapsedNs = startElapsedNs,
                startWallMs = startWallMs
            )
            if (!framesFile.isFile || framesFile.length() == 0L) {
                // 无法解析视频时也保留表头，避免上传 0 字节附件导致整次同步失败。
                framesFile.writeText(
                    "frame_index,pts_us,relative_s,timestamp_ns,timestamp_wall_ns," +
                        "elapsed_ns,keyframe\n",
                    Charsets.UTF_8
                )
            }
            val width = meta?.optInt("width", 0)
                ?.takeIf { it > 0 } ?: frames.width
            val height = meta?.optInt("height", 0)
                ?.takeIf { it > 0 } ?: frames.height
            val durationNs = declaredDurationNs
                ?: frames.durationNs.takeIf { it > 0L }
                ?: 0L

            val imuDir = File(tempDir, "imu0").apply { mkdirs() }
            val imuFile = File(imuDir, "data.csv")
            val rawImuFile = File(imuDir, "raw.gyro.csv")
            CaptureSidecarClient.copyTo(context, "$rawBase.gyro.csv", rawImuFile)
            val imu = extractImu(
                context = context,
                baseName = rawBase,
                target = imuFile,
                startElapsedNs = startElapsedNs,
                durationNs = durationNs
            )

            writeCameraSensorYaml(
                target = File(camDir, "sensor.yaml"),
                meta = meta,
                width = width,
                height = height,
                durationNs = durationNs,
                frameCount = frames.frameCount,
                videoName = "video.$extension"
            )
            if (imu != null) {
                writeImuSensorYaml(
                    target = File(imuDir, "sensor.yaml"),
                    imu = imu
                )
            } else {
                imuDir.deleteRecursively()
            }
            writeMetaJson(
                target = File(tempDir, "meta.json"),
                baseName = rawBase,
                videoName = "video.$extension",
                meta = meta,
                width = width,
                height = height,
                durationNs = durationNs,
                frameCount = frames.frameCount,
                imu = imu,
                alignedToVideo = startElapsedNs != null
            )
            writeReadme(
                target = File(tempDir, "README.md"),
                hasImu = imu != null,
                videoName = "video.$extension",
                alignedToVideo = startElapsedNs != null
            )

            val attachments = ArrayList<Attachment>(8)
            attachments.add(Attachment("$folder/cam0/frames.csv", framesFile))
            attachments.add(Attachment("$folder/cam0/sensor.yaml", File(camDir, "sensor.yaml")))
            if (imu != null) {
                attachments.add(Attachment("$folder/imu0/data.csv", imuFile))
                attachments.add(Attachment("$folder/imu0/sensor.yaml", File(imuDir, "sensor.yaml")))
                if (rawImuFile.isFile && rawImuFile.length() > 0L) {
                    attachments.add(Attachment("$folder/imu0/raw.gyro.csv", rawImuFile))
                }
            }
            attachments.add(Attachment("$folder/meta.json", File(tempDir, "meta.json")))
            attachments.add(Attachment("$folder/README.md", File(tempDir, "README.md")))
            attachments.removeAll { !it.file.isFile || it.file.length() <= 0L }

            Dataset(
                folder = folder,
                videoRelativePath = "$folder/video.$extension",
                attachments = attachments,
                tempDir = tempDir
            )
        } catch (e: Exception) {
            Log.w(TAG, "构建 SLAM 数据集失败，回退普通上传", e)
            tempDir.deleteRecursively()
            null
        }
    }

    private fun readMeta(context: Context, baseName: String): JSONObject? {
        val raw = CaptureSidecarClient.readText(context, "$baseName.meta.json") ?: return null
        return try {
            JSONObject(raw)
        } catch (e: Exception) {
            Log.w(TAG, "相机 meta.json 解析失败")
            null
        }
    }

    /**
     * 从 MP4 提取每帧 PTS，写 `frame_index,pts_us,relative_s,timestamp_ns,timestamp_wall_ns,keyframe`。
     * 首帧 PTS 对齐录像开始时间；编码器延迟不修正（后续可用 IMU 与画面特征再优化）。
     */
    private fun extractFrames(
        context: Context,
        uri: Uri,
        target: File,
        startElapsedNs: Long?,
        startWallMs: Long?
    ): FrameInfo {
        var frameCount = 0
        var width = 0
        var height = 0
        var durationNs = 0L
        val extractor = MediaExtractor()
        try {
            val descriptor = context.contentResolver.openFileDescriptor(uri, "r")
                ?: return FrameInfo(0, 0, 0, 0)
            descriptor.use { pfd ->
                extractor.setDataSource(pfd.fileDescriptor)
                var trackIndex = -1
                var format: MediaFormat? = null
                for (index in 0 until extractor.trackCount) {
                    val candidate = extractor.getTrackFormat(index)
                    val mime = candidate.getString(MediaFormat.KEY_MIME).orEmpty()
                    if (mime.startsWith("video/")) {
                        trackIndex = index
                        format = candidate
                        break
                    }
                }
                if (trackIndex < 0) return FrameInfo(0, 0, 0, 0)
                extractor.selectTrack(trackIndex)
                width = runCatching {
                    format?.getInteger(MediaFormat.KEY_WIDTH) ?: 0
                }.getOrDefault(0)
                height = runCatching {
                    format?.getInteger(MediaFormat.KEY_HEIGHT) ?: 0
                }.getOrDefault(0)

                BufferedWriter(OutputStreamWriter(target.outputStream(), Charsets.UTF_8)).use { writer ->
                    writer.write(
                        "frame_index,pts_us,relative_s,timestamp_ns,timestamp_wall_ns," +
                            "elapsed_ns,keyframe\n"
                    )
                    var firstPtsUs = -1L
                    var lastPtsUs = 0L
                    while (frameCount < MAX_FRAMES) {
                        val ptsUs = extractor.sampleTime
                        if (ptsUs < 0L) break
                        if (firstPtsUs < 0L) firstPtsUs = ptsUs
                        lastPtsUs = ptsUs
                        val relativeUs = (ptsUs - firstPtsUs).coerceAtLeast(0L)
                        val relativeNs = relativeUs * 1_000L
                        // timestamp_ns 与 IMU 的 timestamp_ns 一样，以视频首帧为 0；
                        // elapsed_ns 保留相机传感器时钟的绝对值，便于进一步校准。
                        val elapsedNs = startElapsedNs?.let { it + relativeNs } ?: 0L
                        val timestampWallNs = startWallMs?.let {
                            it * 1_000_000L + relativeNs
                        } ?: 0L
                        val keyframe = if (
                            extractor.sampleFlags and MediaExtractor.SAMPLE_FLAG_SYNC != 0
                        ) 1 else 0
                        writer.write(
                            "$frameCount,$ptsUs," +
                                formatSeconds(relativeUs / 1_000_000.0) + "," +
                                "$relativeNs,$timestampWallNs,$elapsedNs,$keyframe\n"
                        )
                        frameCount++
                        if (!extractor.advance()) break
                    }
                    if (firstPtsUs >= 0L && lastPtsUs >= firstPtsUs) {
                        durationNs = (lastPtsUs - firstPtsUs) * 1_000L
                    }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "提取视频帧时间戳失败", e)
        } finally {
            runCatching { extractor.release() }
        }
        if (width <= 0 || height <= 0) {
            val bounds = readVideoBounds(context, uri)
            if (width <= 0) width = bounds.first
            if (height <= 0) height = bounds.second
        }
        return FrameInfo(frameCount, width, height, durationNs)
    }

    private fun readVideoBounds(context: Context, uri: Uri): Pair<Int, Int> {
        val retriever = MediaMetadataRetriever()
        return try {
            retriever.setDataSource(context, uri)
            val width = retriever.extractMetadata(
                MediaMetadataRetriever.METADATA_KEY_VIDEO_WIDTH
            )?.toIntOrNull() ?: 0
            val height = retriever.extractMetadata(
                MediaMetadataRetriever.METADATA_KEY_VIDEO_HEIGHT
            )?.toIntOrNull() ?: 0
            width to height
        } catch (e: Exception) {
            0 to 0
        } finally {
            runCatching { retriever.release() }
        }
    }

    /**
     * 把相机的 `<base>.gyro.csv` 转成标准 IMU CSV：首列秒级时间戳（视频首帧=0），
     * 同时保留纳秒时间戳便于高精度工具使用。旧版 8 列 CSV（无加速度）仍可读取。
     */
    private fun extractImu(
        context: Context,
        baseName: String,
        target: File,
        startElapsedNs: Long?,
        durationNs: Long
    ): ImuInfo? {
        val stream = CaptureSidecarClient.open(context, "$baseName.gyro.csv") ?: return null
        var rowCount = 0
        var firstNs = -1L
        var lastNs = -1L
        var originNs = startElapsedNs ?: -1L
        try {
            stream.bufferedReader(Charsets.UTF_8).use { reader ->
                val headerLine = reader.readLine() ?: return null
                val columns = headerLine.split(',').map { it.trim() }
                val index = columns.withIndex().associate { it.value to it.index }
                val tIndex = index["t_ns"] ?: index["timestamp_ns"] ?: return null
                val gxIndex = index["gx"] ?: 1
                val gyIndex = index["gy"] ?: 2
                val gzIndex = index["gz"] ?: 3
                val qxIndex = index["qx"] ?: 4
                val qyIndex = index["qy"] ?: 5
                val qzIndex = index["qz"] ?: 6
                val qwIndex = index["qw"] ?: 7
                val axIndex = index["ax"] ?: -1
                val ayIndex = index["ay"] ?: -1
                val azIndex = index["az"] ?: -1

                val startWindow = if (startElapsedNs != null) {
                    startElapsedNs - IMU_MARGIN_NS
                } else {
                    Long.MIN_VALUE
                }
                val endWindow = if (startElapsedNs != null && durationNs > 0L) {
                    startElapsedNs + durationNs + IMU_MARGIN_NS
                } else {
                    Long.MAX_VALUE
                }

                BufferedWriter(OutputStreamWriter(target.outputStream(), Charsets.UTF_8)).use { writer ->
                    writer.write(
                        "timestamp_s,timestamp_ns,elapsed_ns,wx,wy,wz,ax,ay,az,qx,qy,qz,qw\n"
                    )
                    var line: String? = reader.readLine()
                    while (line != null && rowCount < MAX_IMU_ROWS) {
                        val parts = line.split(',')
                        val tNs = parts.getOrNull(tIndex)?.trim()?.toLongOrNull()
                        if (tNs != null && tNs in startWindow..endWindow) {
                            val gx = parts.valueAt(gxIndex)
                            val gy = parts.valueAt(gyIndex)
                            val gz = parts.valueAt(gzIndex)
                            val ax = parts.valueAt(axIndex)
                            val ay = parts.valueAt(ayIndex)
                            val az = parts.valueAt(azIndex)
                            val qx = parts.valueAt(qxIndex)
                            val qy = parts.valueAt(qyIndex)
                            val qz = parts.valueAt(qzIndex)
                            val qw = parts.valueAt(qwIndex)
                            if (tNs > 0L && gx != null && gy != null && gz != null) {
                                if (originNs <= 0L) originNs = tNs
                                if (firstNs <= 0L) firstNs = tNs
                                lastNs = tNs
                                val relativeNs = tNs - originNs
                                writer.write(
                                    "${formatSeconds(relativeNs / 1_000_000_000.0)}," +
                                        "$relativeNs,$tNs," +
                                        "$gx,$gy,$gz," +
                                        "${ax ?: "0"},${ay ?: "0"},${az ?: "0"}," +
                                        "${qx ?: "0"},${qy ?: "0"},${qz ?: "0"},${qw ?: "1"}\n"
                                )
                                rowCount++
                            }
                        }
                        line = reader.readLine()
                    }
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "转换 IMU CSV 失败", e)
            target.delete()
            return null
        }
        if (rowCount < 2 || firstNs <= 0L || lastNs <= firstNs) {
            target.delete()
            return null
        }
        val spanSec = (lastNs - firstNs) / 1_000_000_000.0
        val rateHz = if (spanSec > 0.0) (rowCount - 1) / spanSec else 0.0
        return ImuInfo(rowCount, rateHz, originNs)
    }

    private fun writeCameraSensorYaml(
        target: File,
        meta: JSONObject?,
        width: Int,
        height: Int,
        durationNs: Long,
        frameCount: Int,
        videoName: String
    ) {
        val fx = meta?.optDouble("focalLengthPxX", 0.0)?.takeIf { it > 0.0 } ?: 0.0
        val fy = meta?.optDouble("focalLengthPxY", 0.0)?.takeIf { it > 0.0 } ?: 0.0
        val cx = meta?.optDouble("principalPointX", -1.0)?.takeIf { it > 0.0 }
            ?: (width / 2.0)
        val cy = meta?.optDouble("principalPointY", -1.0)?.takeIf { it > 0.0 }
            ?: (height / 2.0)
        val fps = if (durationNs > 0L) {
            frameCount / (durationNs / 1_000_000_000.0)
        } else {
            0.0
        }
        val distortion = meta?.optJSONArray("distortion")
        val distortionText = if (distortion != null && distortion.length() >= 5) {
            // 相机侧约定 [k1,k2,k3,p1,p2]，OpenCV radtan 期望 [k1,k2,p1,p2,k3]。
            "[${distortion.optDouble(0)},${distortion.optDouble(1)}," +
                "${distortion.optDouble(3)},${distortion.optDouble(4)}," +
                "${distortion.optDouble(2)}]"
        } else {
            "[]"
        }
        target.writeText(
            buildString {
                appendLine("camera_model: pinhole")
                appendLine("width: $width")
                appendLine("height: $height")
                appendLine("fps: ${formatNumber(fps)}")
                appendLine("intrinsics: [${formatNumber(fx)}, ${formatNumber(fy)}, " +
                    "${formatNumber(cx)}, ${formatNumber(cy)}]")
                appendLine("distortion_model: radtan")
                appendLine("distortion_coefficients: $distortionText")
                appendLine("video: ../$videoName")
                appendLine("frames_csv: frames.csv")
                appendLine("timestamp_source: mp4_pts")
                appendLine("# frames.csv 的 timestamp_ns 以视频首帧为 0；")
                appendLine("# elapsed_ns 为 elapsedRealtimeNanos 绝对值；")
                appendLine("# timestamp_wall_ns 为 Unix 墙钟纳秒（若录像旁车可用）。")
            },
            Charsets.UTF_8
        )
    }

    private fun writeImuSensorYaml(target: File, imu: ImuInfo) {
        target.writeText(
            buildString {
                appendLine("sensor_type: imu")
                appendLine("platform: Android SensorManager")
                appendLine("rate_hz: ${formatNumber(imu.rateHz)}")
                appendLine("csv: data.csv")
                appendLine("columns: [timestamp_s, timestamp_ns, elapsed_ns, wx, wy, wz, ax, ay, az, qx, qy, qz, qw]")
                appendLine("gyro_unit: rad/s")
                appendLine("accel_unit: m/s^2")
                appendLine("quaternion_order: [x, y, z, w]")
                appendLine("timebase: elapsedRealtimeNanos")
                appendLine("t0_elapsed_ns: ${imu.startElapsedNs}")
                appendLine("# timestamp_s 以视频首帧为 0；与 cam0/frames.csv 同一时基。")
            },
            Charsets.UTF_8
        )
    }

    private fun writeMetaJson(
        target: File,
        baseName: String,
        videoName: String,
        meta: JSONObject?,
        width: Int,
        height: Int,
        durationNs: Long,
        frameCount: Int,
        imu: ImuInfo?,
        alignedToVideo: Boolean
    ) {
        val json = JSONObject()
            .put("format", "LumaCraft SLAM dataset")
            .put("version", 1)
            .put("source", "LumaCamera Android")
            .put("baseName", baseName)
            .put("video", videoName)
            .put("width", width)
            .put("height", height)
            .put("durationNs", durationNs)
            .put("frameCount", frameCount)
            .put("hasImu", imu != null)
            .put("imuCount", imu?.rowCount ?: 0)
            .put("alignedToVideo", alignedToVideo)
            .put("timebase", "elapsedRealtimeNanos")
            .put("videoStartElapsedNs", meta?.optLong("videoStartElapsedNs", 0L) ?: 0L)
            .put("videoStartWallMs", meta?.optLong("videoStartWallMs", 0L) ?: 0L)
            .put("files", JSONObject()
                .put("frames", "cam0/frames.csv")
                .put("camera", "cam0/sensor.yaml")
                .put("imu", if (imu != null) "imu0/data.csv" else "")
                .put("imuRaw", if (imu != null) "imu0/raw.gyro.csv" else "")
                .put("imuConfig", if (imu != null) "imu0/sensor.yaml" else ""))
        if (meta != null) {
            json.put("device", meta.optString("device", ""))
            json.put("lens", meta.optString("lens", ""))
            json.put("lumaCapturedAtMs", meta.optLong("capturedAt", 0L))
        }
        target.writeText(json.toString(), Charsets.UTF_8)
    }

    private fun writeReadme(
        target: File,
        hasImu: Boolean,
        videoName: String,
        alignedToVideo: Boolean
    ) {
        val imuSection = if (hasImu && alignedToVideo) {
            """
            `imu0/data.csv` 列：
            `timestamp_s,timestamp_ns,elapsed_ns,wx,wy,wz,ax,ay,az,qx,qy,qz,qw`
            陀螺仪单位 rad/s，加速度 m/s²，四元数顺序 x,y,z,w。
            时间戳为 Android `elapsedRealtimeNanos`，已减去录像首帧时刻。
            """.trimIndent()
        } else if (hasImu) {
            """
            已包含 IMU，但缺少相机录像起始时间旁车，无法把 IMU 精确对齐到视频首帧；
            `meta.json.alignedToVideo=false`，`imu0/sensor.yaml` 的 t0 是第一条 IMU 样本。
            """.trimIndent()
        } else {
            """
            本次录像没有可用的陀螺仪 CSV（拍摄时未开启“记录陀螺仪”或相机旁车不可读）。
            数据集只包含视频帧时间戳，不含 `imu0/`。
            """.trimIndent()
        }
        target.writeText(
            """
            # LumaCraft SLAM 数据集

            本目录由 LumaCamera + LumaGallery 自动生成，可直接放入 SLAM 工程作为输入。

            ## 目录

            - `$videoName`：原始视频（未重编码）
            - `cam0/frames.csv`：`frame_index,pts_us,relative_s,timestamp_ns,timestamp_wall_ns,elapsed_ns,keyframe`
            - `cam0/sensor.yaml`：分辨率、针孔内参、radtan 畸变系数
            - `imu0/data.csv`：IMU 数据（如果有）
            - `imu0/raw.gyro.csv`：相机原始陀螺仪/加速度 CSV
            - `imu0/sensor.yaml`：采样率、量纲、时间基准
            - `meta.json`：文件清单与录像起始墙钟/单调钟

            $imuSection

            ## 时间对齐

            `timestamp_ns` 与 `timestamp_s` 均以视频首帧为 0，且与 IMU 的
            `timestamp_s` 使用同一时基，因此可以直接按时间戳插值。
            视频首帧的墙钟时间在 `meta.json.videoStartWallMs`。

            ## 抽取图像帧

            多数视觉 SLAM 需要图像序列；可用 ffmpeg 按 `frames.csv` 的 PTS 抽帧：

            ```bash
            ffmpeg -i $videoName -vsync 0 cam0/data/%06d.png
            ```

            然后按 `frames.csv` 的 `timestamp_ns` 生成对应图像索引即可。
            """.trimIndent(),
            Charsets.UTF_8
        )
    }

    private fun sanitizeFolder(raw: String): String {
        return raw.replace(Regex("[^A-Za-z0-9_\\-]"), "_")
            .trim('_', '-')
            .take(80)
    }

    private fun formatSeconds(value: Double): String =
        String.format(Locale.US, "%.9f", value)

    private fun formatNumber(value: Double): String =
        String.format(Locale.US, "%.6f", value)

    private fun List<String>.valueAt(index: Int): String? =
        if (index in indices) this[index].trim().ifEmpty { null } else null

    private val VIDEO_EXTENSIONS = setOf("mp4", "mov", "m4v", "webm", "mkv", "avi", "3gp")
}
