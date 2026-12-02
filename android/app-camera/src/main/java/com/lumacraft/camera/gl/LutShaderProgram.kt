package com.lumacraft.camera.gl

import android.opengl.GLES20
import android.opengl.GLES30
import android.util.Log
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer

/**
 * 实时预览着色器程序。
 *
 * 处理顺序：OES 外部纹理 →（旋转/镜像/宽高比裁切）→ 平化预览（Log 模拟，
 * 优先使用 3D 平化 LUT）→ 峰值对焦叠加 → 3D LUT（sampler3D，强度混合）→ 斑马纹 → 输出。
 *
 * 说明：峰值对焦与斑马纹是“辅助显示”，不会写入成片；LUT 强度混合与 CPU 烘焙算法一致。
 * 所有 GL 资源在 GL 线程创建与释放。
 */
class LutShaderProgram {

    private var programId = 0
    private var vertexBufferId = 0
    private val vertexBuffer: FloatBuffer

    private var aPosition = -1
    private var aTexCoord = -1
    private var uTexMatrix = -1
    private var uCropScale = -1
    private var uOesTexture = -1
    private var uLutTexture = -1
    private var uLutStrength = -1
    private var uLutEnabled = -1
    private var uMirror = -1
    private var uFlatten = -1
    private var uFlattenTexture = -1
    private var uFlattenLutEnabled = -1
    private var uPeakingEnabled = -1
    private var uPeakingThreshold = -1
    private var uZebraEnabled = -1
    private var uZebraThreshold = -1
    private var uTexelStep = -1

    init {
        val vertexShader = compileShader(GLES30.GL_VERTEX_SHADER, VERTEX_SHADER)
        val fragmentShader = compileShader(GLES30.GL_FRAGMENT_SHADER, FRAGMENT_SHADER)
        programId = GLES30.glCreateProgram()
        if (programId == 0) {
            GLES30.glDeleteShader(vertexShader)
            GLES30.glDeleteShader(fragmentShader)
            throw IllegalStateException("创建 GL 程序失败")
        }
        try {
            GLES30.glAttachShader(programId, vertexShader)
            GLES30.glAttachShader(programId, fragmentShader)
            GLES30.glLinkProgram(programId)
            val status = IntArray(1)
            GLES30.glGetProgramiv(programId, GLES30.GL_LINK_STATUS, status, 0)
            if (status[0] == 0) {
                val log = GLES30.glGetProgramInfoLog(programId)
                throw IllegalStateException("GL 程序链接失败：$log")
            }
        } catch (t: Throwable) {
            GLES30.glDeleteProgram(programId)
            programId = 0
            throw t
        } finally {
            GLES30.glDeleteShader(vertexShader)
            GLES30.glDeleteShader(fragmentShader)
        }

        aPosition = GLES30.glGetAttribLocation(programId, "aPosition")
        aTexCoord = GLES30.glGetAttribLocation(programId, "aTexCoord")
        if (aPosition < 0 || aTexCoord < 0) {
            release()
            throw IllegalStateException("GL 程序缺少顶点属性")
        }
        uTexMatrix = GLES30.glGetUniformLocation(programId, "uTexMatrix")
        uCropScale = GLES30.glGetUniformLocation(programId, "uCropScale")
        uOesTexture = GLES30.glGetUniformLocation(programId, "uOesTexture")
        uLutTexture = GLES30.glGetUniformLocation(programId, "uLutTexture")
        uLutStrength = GLES30.glGetUniformLocation(programId, "uLutStrength")
        uLutEnabled = GLES30.glGetUniformLocation(programId, "uLutEnabled")
        uMirror = GLES30.glGetUniformLocation(programId, "uMirror")
        uFlatten = GLES30.glGetUniformLocation(programId, "uFlatten")
        uFlattenTexture = GLES30.glGetUniformLocation(programId, "uFlattenTexture")
        uFlattenLutEnabled = GLES30.glGetUniformLocation(programId, "uFlattenLutEnabled")
        uPeakingEnabled = GLES30.glGetUniformLocation(programId, "uPeakingEnabled")
        uPeakingThreshold = GLES30.glGetUniformLocation(programId, "uPeakingThreshold")
        uZebraEnabled = GLES30.glGetUniformLocation(programId, "uZebraEnabled")
        uZebraThreshold = GLES30.glGetUniformLocation(programId, "uZebraThreshold")
        uTexelStep = GLES30.glGetUniformLocation(programId, "uTexelStep")

        // 两个三角形组成全屏四边形（TRIANGLE_STRIP），位置与纹理坐标交错。
        vertexBuffer = ByteBuffer.allocateDirect(VERTEX_DATA.size * 4)
            .order(ByteOrder.nativeOrder())
            .asFloatBuffer()
            .apply {
                put(VERTEX_DATA)
                position(0)
            }
        val buffers = IntArray(1)
        GLES30.glGenBuffers(1, buffers, 0)
        vertexBufferId = buffers[0]
        if (vertexBufferId == 0) {
            release()
            throw IllegalStateException("创建顶点缓冲失败")
        }
        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, vertexBufferId)
        GLES30.glBufferData(
            GLES30.GL_ARRAY_BUFFER,
            VERTEX_DATA.size * 4,
            vertexBuffer,
            GLES30.GL_STATIC_DRAW
        )
        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, 0)
        checkGlError("初始化")
    }

    /**
     * 绘制一帧。调用前调用方需绑定 OES 纹理到 TEXTURE0、3D LUT 到 TEXTURE1。
     *
     * @param textureMatrix SurfaceTexture.getTransformMatrix 得到的 buffer→纹理坐标矩阵
     * @param cropX/cropY 中心裁切比例（<1 表示裁掉一部分，保证填满视图）
     */
    fun draw(
        textureMatrix: FloatArray,
        cropX: Float,
        cropY: Float,
        lutEnabled: Boolean,
        lutStrength: Float,
        mirror: Boolean,
        flattenStrength: Float,
        flattenLutEnabled: Boolean,
        peakingEnabled: Boolean,
        peakingThreshold: Float,
        zebraEnabled: Boolean,
        zebraThreshold: Float,
        texelStepX: Float,
        texelStepY: Float
    ) {
        if (programId == 0) return
        GLES30.glUseProgram(programId)

        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, vertexBufferId)
        GLES30.glEnableVertexAttribArray(aPosition)
        GLES30.glVertexAttribPointer(
            aPosition, 2, GLES30.GL_FLOAT, false, VERTEX_STRIDE_BYTES, 0
        )
        GLES30.glEnableVertexAttribArray(aTexCoord)
        GLES30.glVertexAttribPointer(
            aTexCoord, 2, GLES30.GL_FLOAT, false, VERTEX_STRIDE_BYTES, 8
        )

        GLES30.glUniformMatrix4fv(uTexMatrix, 1, false, textureMatrix, 0)
        GLES30.glUniform2f(uCropScale, cropX, cropY)
        GLES30.glUniform1i(uOesTexture, TEXTURE_UNIT_OES)
        GLES30.glUniform1i(uLutTexture, TEXTURE_UNIT_LUT)
        GLES30.glUniform1i(uLutEnabled, if (lutEnabled) 1 else 0)
        GLES30.glUniform1f(uLutStrength, lutStrength.coerceIn(0f, 1f))
        GLES30.glUniform1i(uMirror, if (mirror) 1 else 0)
        GLES30.glUniform1f(uFlatten, flattenStrength.coerceIn(0f, 1f))
        GLES30.glUniform1i(uFlattenTexture, TEXTURE_UNIT_FLATTEN)
        GLES30.glUniform1i(uFlattenLutEnabled, if (flattenLutEnabled) 1 else 0)
        GLES30.glUniform1i(uPeakingEnabled, if (peakingEnabled) 1 else 0)
        GLES30.glUniform1f(uPeakingThreshold, peakingThreshold.coerceIn(0.01f, 0.8f))
        GLES30.glUniform1i(uZebraEnabled, if (zebraEnabled) 1 else 0)
        GLES30.glUniform1f(uZebraThreshold, zebraThreshold.coerceIn(0.5f, 0.99f))
        GLES30.glUniform2f(uTexelStep, texelStepX, texelStepY)

        GLES30.glDrawArrays(GLES30.GL_TRIANGLE_STRIP, 0, 4)

        GLES30.glDisableVertexAttribArray(aPosition)
        GLES30.glDisableVertexAttribArray(aTexCoord)
        GLES30.glBindBuffer(GLES30.GL_ARRAY_BUFFER, 0)
        GLES30.glUseProgram(0)
    }

    fun release() {
        if (programId != 0) {
            GLES30.glDeleteProgram(programId)
            programId = 0
        }
        if (vertexBufferId != 0) {
            GLES30.glDeleteBuffers(1, intArrayOf(vertexBufferId), 0)
            vertexBufferId = 0
        }
    }

    private fun compileShader(type: Int, source: String): Int {
        val shader = GLES30.glCreateShader(type)
        if (shader == 0) throw IllegalStateException("创建着色器失败（type=$type）")
        GLES30.glShaderSource(shader, source)
        GLES30.glCompileShader(shader)
        val status = IntArray(1)
        GLES30.glGetShaderiv(shader, GLES30.GL_COMPILE_STATUS, status, 0)
        if (status[0] == 0) {
            val log = GLES30.glGetShaderInfoLog(shader)
            GLES30.glDeleteShader(shader)
            throw IllegalStateException("着色器编译失败：$log")
        }
        return shader
    }

    private fun checkGlError(stage: String) {
        val error = GLES30.glGetError()
        if (error != GLES30.GL_NO_ERROR) {
            Log.w(TAG, "$stage GL 错误：0x${Integer.toHexString(error)}")
        }
    }

    companion object {
        private const val TAG = "LutShaderProgram"
        private const val TEXTURE_UNIT_OES = 0
        private const val TEXTURE_UNIT_LUT = 1
        private const val TEXTURE_UNIT_FLATTEN = 2
        private const val VERTEX_STRIDE_BYTES = 4 * 4

        /**
         * 全屏四边形：位置(x,y) + 纹理坐标(u,v)。SurfaceTexture 的变换矩阵在片元着色器内应用，
         * 因此纹理坐标保持 0..1 的规范空间，便于统一处理裁切与镜像。
         */
        private val VERTEX_DATA = floatArrayOf(
            -1f, -1f, 0f, 0f,
            1f, -1f, 1f, 0f,
            -1f, 1f, 0f, 1f,
            1f, 1f, 1f, 1f
        )

        private val VERTEX_SHADER = """#version 300 es
layout(location = 0) in vec2 aPosition;
layout(location = 1) in vec2 aTexCoord;
out vec2 vTexCoord;
void main() {
    gl_Position = vec4(aPosition, 0.0, 1.0);
    vTexCoord = aTexCoord;
}
"""

        private val FRAGMENT_SHADER = """#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision highp float;
precision highp sampler3D;

uniform samplerExternalOES uOesTexture;
uniform sampler3D uLutTexture;
uniform sampler3D uFlattenTexture;
uniform mat4 uTexMatrix;
uniform vec2 uCropScale;
uniform float uLutStrength;
uniform bool uLutEnabled;
uniform bool uMirror;
uniform float uFlatten;
uniform bool uFlattenLutEnabled;
uniform bool uPeakingEnabled;
uniform float uPeakingThreshold;
uniform bool uZebraEnabled;
uniform float uZebraThreshold;
uniform vec2 uTexelStep;

in vec2 vTexCoord;
out vec4 fragColor;

vec3 sampleOes(vec2 uv) {
    return texture(uOesTexture, uv).rgb;
}

float lumaAt(vec2 uv) {
    vec3 c = sampleOes(uv);
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

void main() {
    // 裁切与镜像必须在“显示空间”完成，再交给 SurfaceTexture 变换矩阵映射到相机缓冲。
    // 若在 uTexMatrix 之后裁切，90° 旋转设备上裁切轴会被交换，导致预览被拉伸变形。
    vec2 displayUv = (vTexCoord - 0.5) * uCropScale + 0.5;
    if (uMirror) {
        displayUv.x = 1.0 - displayUv.x;
    }
    vec4 transformed = uTexMatrix * vec4(displayUv, 0.0, 1.0);
    vec2 uv = transformed.xy;
    vec3 color = sampleOes(uv);

    // 平化 Log 预览（模拟，非真 Log 采集）：
    // 优先采样 CPU 生成的逐通道 Log 编码 LUT；纹理尚未上传时退化为通用降对比/降饱和，
    // 保证冷启动首帧也有可感知的平化效果，不阻塞预览。
    if (uFlatten > 0.001) {
        vec3 flatColor;
        if (uFlattenLutEnabled) {
            flatColor = texture(uFlattenTexture, clamp(color, 0.0, 1.0)).rgb;
        } else {
            float luma = dot(color, vec3(0.2126, 0.7152, 0.0722));
            flatColor = vec3(luma) + (color - vec3(luma)) * (1.0 - 0.45 * uFlatten);
            flatColor = (flatColor - 0.5) * (1.0 - 0.35 * uFlatten) + 0.5;
        }
        color = mix(color, flatColor, uFlatten);
    }

    // 峰值对焦：四邻域亮度梯度，洋红色高亮边缘（仅预览辅助）。
    if (uPeakingEnabled) {
        float center = dot(color, vec3(0.2126, 0.7152, 0.0722));
        float left = lumaAt(uv - vec2(uTexelStep.x, 0.0));
        float right = lumaAt(uv + vec2(uTexelStep.x, 0.0));
        float top = lumaAt(uv + vec2(0.0, uTexelStep.y));
        float bottom = lumaAt(uv - vec2(0.0, uTexelStep.y));
        float gradient = abs(left - center) + abs(right - center) +
                         abs(top - center) + abs(bottom - center);
        if (gradient > uPeakingThreshold) {
            color = mix(color, vec3(1.0, 0.15, 0.95), 0.85);
        }
    }

    // 3D LUT：sampler3D + 强度混合。
    if (uLutEnabled) {
        vec3 lutted = texture(uLutTexture, clamp(color, 0.0, 1.0)).rgb;
        color = mix(color, lutted, clamp(uLutStrength, 0.0, 1.0));
    }

    // 斑马纹：亮度超过阈值的区域叠加斜纹（仅预览辅助）。
    if (uZebraEnabled) {
        float luma = dot(color, vec3(0.2126, 0.7152, 0.0722));
        float stripe = step(0.5, fract((gl_FragCoord.x + gl_FragCoord.y) * 0.16));
        if (luma > uZebraThreshold && stripe > 0.5) {
            color = mix(color, vec3(1.0), 0.7);
        }
    }

    fragColor = vec4(clamp(color, 0.0, 1.0), 1.0);
}
"""
    }
}
