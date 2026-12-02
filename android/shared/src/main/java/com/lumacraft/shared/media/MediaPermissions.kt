package com.lumacraft.shared.media

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.util.Log
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat

/**
 * 媒体读取权限适配。
 *
 * - Android 14（API 34）：支持"仅选择部分照片"——选中后只授予
 *   READ_MEDIA_VISUAL_USER_SELECTED，此时应用只能访问用户选择的媒体；
 * - Android 13（API 33）：READ_MEDIA_IMAGES / READ_MEDIA_VIDEO；
 * - Android 12L 及以下：READ_EXTERNAL_STORAGE。
 *
 * 权限被拒时相册应展示引导页，而不是退出或崩溃。
 */
object MediaPermissions {

    private const val TAG = "MediaPermissions"

    enum class MediaAccessState {
        /** 拥有完整媒体读取权限。 */
        FULL,

        /** Android 14 部分照片授权（只能读用户选择的照片）。 */
        PARTIAL,

        /** 无媒体读取权限。 */
        DENIED
    }

    /** 当前系统版本下应请求的读媒体权限。 */
    fun requiredMediaPermissions(apiLevel: Int = Build.VERSION.SDK_INT): Array<String> = when {
        apiLevel >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE -> arrayOf(
            Manifest.permission.READ_MEDIA_IMAGES,
            Manifest.permission.READ_MEDIA_VIDEO,
            Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED
        )
        apiLevel >= Build.VERSION_CODES.TIRAMISU -> arrayOf(
            Manifest.permission.READ_MEDIA_IMAGES,
            Manifest.permission.READ_MEDIA_VIDEO
        )
        else -> arrayOf(Manifest.permission.READ_EXTERNAL_STORAGE)
    }

    /** Android 9 及以下保存/删除媒体还需要写权限。 */
    fun requiredWritePermissions(apiLevel: Int = Build.VERSION.SDK_INT): Array<String> = when {
        apiLevel <= Build.VERSION_CODES.P -> arrayOf(Manifest.permission.WRITE_EXTERNAL_STORAGE)
        else -> emptyArray()
    }

    fun state(context: Context): MediaAccessState {
        val apiLevel = Build.VERSION.SDK_INT
        return when {
            apiLevel >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE -> {
                val images = granted(context, Manifest.permission.READ_MEDIA_IMAGES)
                val video = granted(context, Manifest.permission.READ_MEDIA_VIDEO)
                when {
                    images || video -> MediaAccessState.FULL
                    granted(context, Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED) ->
                        MediaAccessState.PARTIAL
                    else -> MediaAccessState.DENIED
                }
            }
            apiLevel >= Build.VERSION_CODES.TIRAMISU -> {
                val images = granted(context, Manifest.permission.READ_MEDIA_IMAGES)
                val video = granted(context, Manifest.permission.READ_MEDIA_VIDEO)
                if (images || video) MediaAccessState.FULL else MediaAccessState.DENIED
            }
            apiLevel >= Build.VERSION_CODES.M -> {
                if (granted(context, Manifest.permission.READ_EXTERNAL_STORAGE)) {
                    MediaAccessState.FULL
                } else {
                    MediaAccessState.DENIED
                }
            }
            else -> MediaAccessState.FULL
        }
    }

    fun hasFullAccess(context: Context): Boolean = state(context) == MediaAccessState.FULL

    fun hasAnyAccess(context: Context): Boolean = state(context) != MediaAccessState.DENIED

    fun isPartialAccess(context: Context): Boolean = state(context) == MediaAccessState.PARTIAL

    /** 是否应该向用户解释权限用途（供引导页/弹窗使用）。 */
    fun shouldShowRationale(activity: Activity): Boolean {
        return requiredMediaPermissions().any { permission ->
            try {
                ActivityCompat.shouldShowRequestPermissionRationale(activity, permission)
            } catch (e: Exception) {
                false
            }
        }
    }

    /** 跳转到应用设置页，权限被永久拒绝时的兜底入口。 */
    fun openAppSettings(context: Context): Boolean {
        return try {
            val intent = Intent(
                Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.fromParts("package", context.packageName, null)
            ).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            context.startActivity(intent)
            true
        } catch (e: Exception) {
            Log.w(TAG, "打开应用设置失败", e)
            false
        }
    }

    private fun granted(context: Context, permission: String): Boolean {
        return try {
            ContextCompat.checkSelfPermission(context, permission) ==
                PackageManager.PERMISSION_GRANTED
        } catch (e: Exception) {
            false
        }
    }
}
