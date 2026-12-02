package com.lumacraft.camera.gl

import android.opengl.GLES30
import android.util.Log
import com.lumacraft.shared.lut.Lut3D
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * 3D LUT 纹理（GLES 3.0）。
 *
 * - 数据布局沿用 shared Lut3D：红通道变化最快，对应 3D 纹理 x 轴；
 * - 使用 GL_RGB8 归一化纹理，保证所有 GLES 3.0 设备都支持线性过滤
 *   （32F 纹理的线性过滤需要 OES_texture_float_linear，不能假设存在）；
 * - 内置预设的 DOMAIN_MIN/MAX 均为 0/1，因此着色器直接按 0..1 采样；
 *   若未来引入非默认 DOMAIN 的用户 LUT，需要额外传入 domain uniform（TODO）。
 *
 * 线程约束：所有方法必须在 GL 线程调用。
 */
class LutTexture {

    private var textureId = 0
    private var uploadedSize = 0
    private var byteBuffer: ByteBuffer? = null

    val id: Int get() = textureId

    fun upload(lut: Lut3D) {
        val size = lut.size
        val floats = lut.copyData()
        val byteCount = floats.size
        val buffer = ensureBuffer(byteCount)
        buffer.clear()
        for (value in floats) {
            val byte = (value.coerceIn(0f, 1f) * 255f + 0.5f).toInt()
            buffer.put(byte.toByte())
        }
        buffer.position(0)

        if (textureId == 0) {
            val ids = IntArray(1)
            GLES30.glGenTextures(1, ids, 0)
            textureId = ids[0]
            if (textureId == 0) throw IllegalStateException("创建 3D LUT 纹理失败")
            uploadedSize = 0
        }
        // 清掉之前的 GL 错误，避免把其他操作的错误误判为本次上传失败。
        var stale = 0
        while (GLES30.glGetError() != GLES30.GL_NO_ERROR && stale < 16) stale++
        GLES30.glBindTexture(GLES30.GL_TEXTURE_3D, textureId)
        GLES30.glPixelStorei(GLES30.GL_UNPACK_ALIGNMENT, 1)
        try {
            if (uploadedSize == size) {
                GLES30.glTexSubImage3D(
                    GLES30.GL_TEXTURE_3D, 0, 0, 0, 0,
                    size, size, size, GLES30.GL_RGB, GLES30.GL_UNSIGNED_BYTE, buffer
                )
            } else {
                GLES30.glTexImage3D(
                    GLES30.GL_TEXTURE_3D, 0, GLES30.GL_RGB8,
                    size, size, size, 0, GLES30.GL_RGB, GLES30.GL_UNSIGNED_BYTE, buffer
                )
            }
            GLES30.glTexParameteri(
                GLES30.GL_TEXTURE_3D, GLES30.GL_TEXTURE_MIN_FILTER, GLES30.GL_LINEAR
            )
            GLES30.glTexParameteri(
                GLES30.GL_TEXTURE_3D, GLES30.GL_TEXTURE_MAG_FILTER, GLES30.GL_LINEAR
            )
            GLES30.glTexParameteri(
                GLES30.GL_TEXTURE_3D, GLES30.GL_TEXTURE_WRAP_S, GLES30.GL_CLAMP_TO_EDGE
            )
            GLES30.glTexParameteri(
                GLES30.GL_TEXTURE_3D, GLES30.GL_TEXTURE_WRAP_T, GLES30.GL_CLAMP_TO_EDGE
            )
            GLES30.glTexParameteri(
                GLES30.GL_TEXTURE_3D, GLES30.GL_TEXTURE_WRAP_R, GLES30.GL_CLAMP_TO_EDGE
            )
        } finally {
            GLES30.glBindTexture(GLES30.GL_TEXTURE_3D, 0)
        }
        val error = GLES30.glGetError()
        if (error != GLES30.GL_NO_ERROR) {
            Log.w(TAG, "上传 3D LUT 纹理出现 GL 错误：0x${Integer.toHexString(error)}")
            throw IllegalStateException("上传 3D LUT 纹理失败：0x${Integer.toHexString(error)}")
        }
        uploadedSize = size
    }

    fun release() {
        if (textureId != 0) {
            GLES30.glDeleteTextures(1, intArrayOf(textureId), 0)
            textureId = 0
        }
        uploadedSize = 0
        byteBuffer = null
    }

    private fun ensureBuffer(byteCount: Int): ByteBuffer {
        val existing = byteBuffer
        if (existing != null && existing.capacity() >= byteCount) return existing
        val created = ByteBuffer.allocateDirect(byteCount).order(ByteOrder.nativeOrder())
        byteBuffer = created
        return created
    }

    companion object {
        private const val TAG = "LutTexture"
    }
}
