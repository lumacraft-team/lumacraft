package com.lumacraft.camera.capture

import android.content.Context
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.os.Environment
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import java.io.BufferedWriter
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStreamWriter
import java.util.concurrent.atomic.AtomicBoolean

/**
 * 陀螺仪/旋转矢量 CSV 记录器（专业功能，可选）。
 *
 * 输出列：`t_ns,gx,gy,gz,qx,qy,qz,qw,ax,ay,az`
 * - 陀螺仪事件驱动写入，旋转矢量提供最近的四元数，加速度计提供最近一帧加速度，
 *   保证每行完整；前三列之外新增列向后兼容旧读取端（按表头取列）；
 * - 时间戳为 `SensorEvent.timestamp`（elapsedRealtimeNanos 时钟），可与视频开始时间对齐；
 * - 传感器回调在独立 HandlerThread，文件写入串行化；有界采样数，防止长时间录像撑爆存储；
 * - 无陀螺仪、权限拒绝、IO 异常均安全降级：返回 null，不影响录像；
 * - 采样率使用 SENSOR_DELAY_GAME（约 50Hz），足以作为 CV 防抖旁车；未使用 API 31 的
 *   HIGH_SAMPLING_RATE_SENSORS 高频路径（TODO：需要时另行开启并验证 OEM 行为）。
 *
 * 文件保存在应用外部文件目录 Movies/LumaCraft/gyro（无需存储权限），
 * 与视频文件按时间戳对应；其他应用（相册）无法直接读取该目录，这是已知限制。
 */
class GyroRecorder(context: Context) {

    private val appContext = context.applicationContext
    private val sensorManager =
        appContext.getSystemService(Context.SENSOR_SERVICE) as? SensorManager
    private val gyroscope = sensorManager?.getDefaultSensor(Sensor.TYPE_GYROSCOPE)
    private val rotationVector = sensorManager?.getDefaultSensor(Sensor.TYPE_ROTATION_VECTOR)
    private val accelerometer = sensorManager?.getDefaultSensor(Sensor.TYPE_ACCELEROMETER)

    private val lock = Any()
    private val recording = AtomicBoolean(false)

    private var handlerThread: HandlerThread? = null
    private var handler: Handler? = null
    private var writer: BufferedWriter? = null
    private var targetFile: File? = null
    private var sampleCount = 0L

    @Volatile
    private var latestQuaternion: FloatArray = floatArrayOf(0f, 0f, 0f, 1f)

    @Volatile
    private var latestAccel: FloatArray = floatArrayOf(0f, 0f, 0f)

    val isSupported: Boolean get() = sensorManager != null && gyroscope != null

    val currentFile: File? get() = synchronized(lock) { targetFile }

    private val listener = object : SensorEventListener {
        override fun onSensorChanged(event: SensorEvent) {
            if (!recording.get()) return
            when (event.sensor.type) {
                Sensor.TYPE_ROTATION_VECTOR -> updateQuaternion(event.values)
                Sensor.TYPE_ACCELEROMETER -> updateAccel(event.values)
                Sensor.TYPE_GYROSCOPE -> writeGyroSample(event.timestamp, event.values)
            }
        }

        override fun onAccuracyChanged(sensor: Sensor?, accuracy: Int) {
            // 精度变化无需记录。
        }
    }

    /** 开始记录。失败返回 false（无传感器/IO 错误），调用方应继续正常录像。 */
    fun start(baseName: String): Boolean {
        if (!isSupported || !recording.compareAndSet(false, true)) return false
        return try {
            val directory = File(
                appContext.getExternalFilesDir(Environment.DIRECTORY_MOVIES) ?: appContext.filesDir,
                "LumaCraft/gyro"
            )
            if (!directory.exists() && !directory.mkdirs()) {
                throw IllegalStateException("无法创建陀螺仪目录")
            }
            val safeName = sanitizeBaseName(baseName)
            val file = File(directory, "$safeName.gyro.csv")
            val output = BufferedWriter(
                OutputStreamWriter(FileOutputStream(file, false), Charsets.UTF_8)
            )
            output.write("t_ns,gx,gy,gz,qx,qy,qz,qw,ax,ay,az\n")
            output.flush()

            synchronized(lock) {
                writer = output
                targetFile = file
                sampleCount = 0L
            }
            val thread = HandlerThread("LumaCraft-Gyro", android.os.Process.THREAD_PRIORITY_BACKGROUND)
            thread.start()
            val handler = Handler(thread.looper)
            handlerThread = thread
            this.handler = handler

            val gyroRegistered = sensorManager?.registerListener(
                listener, gyroscope, SensorManager.SENSOR_DELAY_GAME, handler
            ) == true
            if (!gyroRegistered) throw IllegalStateException("陀螺仪注册失败")
            rotationVector?.let {
                // 旋转矢量是可选增强；注册失败不影响 CSV 的陀螺仪列。
                runCatching {
                    sensorManager?.registerListener(
                        listener, it, SensorManager.SENSOR_DELAY_GAME, handler
                    )
                }
            }
            accelerometer?.let {
                // 加速度计为 SLAM 导出增强列；注册失败时 ax/ay/az 保持 0。
                runCatching {
                    sensorManager?.registerListener(
                        listener, it, SensorManager.SENSOR_DELAY_GAME, handler
                    )
                }
            }
            true
        } catch (t: Throwable) {
            Log.w(TAG, "启动陀螺仪记录失败", t)
            stop()
            false
        }
    }

    /**
     * 停止并返回 CSV 文件；没有任何样本时删除空文件并返回 null。
     * 无论 recording 标志是否已因写失败被置 false，都执行完整清理，防止传感器/线程/文件句柄泄漏。
     */
    fun stop(): File? {
        recording.set(false)
        try {
            sensorManager?.unregisterListener(listener)
        } catch (t: Throwable) {
            Log.w(TAG, "注销传感器失败", t)
        }
        val file: File? = synchronized(lock) {
            try {
                writer?.flush()
            } catch (t: Throwable) {
                Log.w(TAG, "flush 陀螺仪 CSV 失败", t)
            }
            try {
                writer?.close()
            } catch (t: Throwable) {
                Log.w(TAG, "关闭陀螺仪 CSV 失败", t)
            }
            writer = null
            val current = targetFile
            targetFile = null
            current
        }
        handlerThread?.quitSafely()
        handlerThread = null
        handler = null
        val count = synchronized(lock) {
            val value = sampleCount
            sampleCount = 0L
            value
        }
        if (count <= 0L) {
            try {
                file?.delete()
            } catch (t: Throwable) {
                // 忽略删除失败。
            }
            return null
        }
        return file
    }

    fun release() {
        stop()
    }

    private fun updateQuaternion(values: FloatArray) {
        if (values.size < 4) return
        latestQuaternion = floatArrayOf(values[0], values[1], values[2], values[3])
    }

    private fun updateAccel(values: FloatArray) {
        if (values.size < 3) return
        latestAccel = floatArrayOf(values[0], values[1], values[2])
    }

    private fun writeGyroSample(timestampNs: Long, values: FloatArray) {
        if (values.size < 3) return
        synchronized(lock) {
            if (!recording.get()) return
            if (sampleCount >= MAX_SAMPLES) return
            val output = writer ?: return
            val q = latestQuaternion
            val a = latestAccel
            try {
                output.write(
                    "$timestampNs,${values[0]},${values[1]},${values[2]}," +
                        "${q[0]},${q[1]},${q[2]},${q[3]}," +
                        "${a[0]},${a[1]},${a[2]}\n"
                )
                sampleCount++
                if (sampleCount % 200L == 0L) output.flush()
            } catch (t: Throwable) {
                // 磁盘满/IO 错误：停止记录，但不影响录像；保留已写入部分。
                Log.w(TAG, "写入陀螺仪 CSV 失败，停止记录", t)
                recording.set(false)
            }
        }
    }

    private fun sanitizeBaseName(raw: String): String {
        val cleaned = raw.substringBeforeLast('.', raw)
            .replace(Regex("[^A-Za-z0-9_\\-]"), "_")
            .trim('_')
            .take(80)
        return if (cleaned.isBlank()) "video_${System.currentTimeMillis()}" else cleaned
    }

    companion object {
        private const val TAG = "GyroRecorder"

        /** 约 300k 行 ≈ 20MB，超出后停止采样，避免长时间录像写满存储。 */
        private const val MAX_SAMPLES = 300_000L
    }
}
