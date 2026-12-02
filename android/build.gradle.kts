// 根构建脚本只锁定插件版本，不在此处应用任何 Android/Kotlin 插件。
// 各模块按需应用，避免根工程对 :shared 之外的模块产生隐性配置。
plugins {
    id("com.android.application") version "8.2.2" apply false
    id("com.android.library") version "8.2.2" apply false
    id("org.jetbrains.kotlin.android") version "1.9.22" apply false
}
