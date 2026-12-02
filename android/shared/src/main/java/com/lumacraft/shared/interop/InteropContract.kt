package com.lumacraft.shared.interop

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri

/**
 * 相机 App 与相册 App 的互通契约。
 *
 * 两个应用独立安装、独立包名，不共享进程与私有文件；所有跨应用交互都通过
 * 显式 ComponentName + Content Uri 完成，避免 AIDL 耦合。
 *
 * 常量一旦用于已发布版本不应随意修改，否则会导致另一应用无法启动。
 */
object InteropContract {

    const val CAMERA_PACKAGE = "com.lumacraft.camera"
    const val GALLERY_PACKAGE = "com.lumacraft.gallery"

    const val CAMERA_ACTIVITY = "com.lumacraft.camera.CameraActivity"
    const val GALLERY_ACTIVITY = "com.lumacraft.gallery.GalleryActivity"

    /** 相机 → 相册：打开指定媒体。 */
    const val EXTRA_MEDIA_URI = "com.lumacraft.extra.MEDIA_URI"

    /** 相册 → 相机：预览时选中的 LUT 预设 id。 */
    const val EXTRA_LUT_ID = "com.lumacraft.extra.LUT_ID"

    /** 相册 → 编辑器：LUT 混合强度 0..1。 */
    const val EXTRA_LUT_STRENGTH = "com.lumacraft.extra.LUT_STRENGTH"

    /** 相册启动模式：打开"最新照片"或"照片主页"。 */
    const val EXTRA_OPEN_MODE = "com.lumacraft.extra.OPEN_MODE"
    const val OPEN_MODE_LATEST = "latest"
    const val OPEN_MODE_HOME = "home"
    const val OPEN_MODE_MEDIA = "media"

    const val ACTION_OPEN_LATEST = "com.lumacraft.action.OPEN_LATEST"
    const val ACTION_EDIT_MEDIA = "com.lumacraft.action.EDIT_MEDIA"

    /** 编辑结果保存目录（相对 MediaStore）。 */
    const val SAVE_RELATIVE_PATH = "Pictures/LumaCraft"

    /** .cube 文件在分享/导入流程中使用的 MIME 类型。 */
    const val MIME_TYPE_CUBE = "application/x-lumacraft-cube"

    const val MIME_TYPE_IMAGE_ANY = "image/*"

    fun cameraComponent(): ComponentName = ComponentName(CAMERA_PACKAGE, CAMERA_ACTIVITY)

    fun galleryComponent(): ComponentName = ComponentName(GALLERY_PACKAGE, GALLERY_ACTIVITY)

    /** 相册 FAB → 相机。不带参数即进入相机默认拍摄界面。 */
    fun openCameraIntent(): Intent = Intent().apply {
        component = cameraComponent()
    }

    /** 相册 → 相机，并携带当前 LUT 预设，便于拍到与编辑一致的风格。 */
    fun openCameraWithLutIntent(lutId: String?): Intent = Intent().apply {
        component = cameraComponent()
        if (!lutId.isNullOrBlank()) putExtra(EXTRA_LUT_ID, lutId)
    }

    /** 相机缩略图 → 相册，打开最新照片。 */
    fun openGalleryLatestIntent(): Intent = Intent().apply {
        component = galleryComponent()
        action = ACTION_OPEN_LATEST
        putExtra(EXTRA_OPEN_MODE, OPEN_MODE_LATEST)
    }

    /**
     * 相机 → 相册：查看刚拍摄/编辑的媒体。
     * 使用 ACTION_VIEW + 显式组件 + 临时读权限，不依赖相册对外暴露私有路径。
     */
    fun viewInGalleryIntent(mediaUri: Uri): Intent = Intent(Intent.ACTION_VIEW).apply {
        component = galleryComponent()
        data = mediaUri
        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        putExtra(EXTRA_MEDIA_URI, mediaUri.toString())
        putExtra(EXTRA_OPEN_MODE, OPEN_MODE_MEDIA)
    }

    /** 是否安装了对端应用。 */
    fun isInstalled(context: Context, packageName: String): Boolean {
        return try {
            context.packageManager.getPackageInfo(packageName, 0)
            true
        } catch (e: PackageManager.NameNotFoundException) {
            false
        } catch (e: Exception) {
            false
        }
    }

    fun isCameraInstalled(context: Context): Boolean = isInstalled(context, CAMERA_PACKAGE)

    fun isGalleryInstalled(context: Context): Boolean = isInstalled(context, GALLERY_PACKAGE)

    /** 显式 Intent 能否被系统解析（应用被禁用/无导出 Activity 时返回 false）。 */
    fun canResolve(context: Context, intent: Intent): Boolean {
        return try {
            context.packageManager.resolveActivity(intent, 0) != null
        } catch (e: Exception) {
            false
        }
    }
}
