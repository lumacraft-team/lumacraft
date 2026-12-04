// LumaGallery 相册应用模块。
// 依赖 :shared 的媒体库/整理/LUT 能力；shared 未覆盖的专业调色、曲线、Log 还原、
// 配方、批量导出与自动调色建议在本模块内实现（见 editor/、batch/）。
plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.lumacraft.gallery"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.lumacraft.gallery"
        minSdk = 26
        targetSdk = 34
        versionCode = 17
        versionName = "1.4.0"
    }

    buildFeatures {
        viewBinding = true
        buildConfig = false
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    lint {
        // 相册涉及大量 OEM MediaStore 差异，lint 的 NewApi 提示不影响编译；
        // 不阻断构建，但仍会在报告中输出。
        abortOnError = false
    }

    testOptions {
        // 同步协议的纯逻辑单测不触碰 Android 框架；返回默认值让偶发的桩方法
        // 调用不会因 "not mocked" 失败。
        unitTests.isReturnDefaultValues = true
    }

    packaging {
        resources {
            excludes += "/META-INF/{AL2.0,LGPL2.1}"
        }
    }
}

dependencies {
    implementation(project(":shared"))

    implementation("androidx.core:core-ktx:1.12.0")
    implementation("androidx.appcompat:appcompat:1.6.1")
    implementation("com.google.android.material:material:1.11.0")
    implementation("androidx.constraintlayout:constraintlayout:2.1.4")
    implementation("androidx.coordinatorlayout:coordinatorlayout:1.2.0")
    implementation("androidx.recyclerview:recyclerview:1.3.2")
    implementation("androidx.viewpager2:viewpager2:1.0.0")
    implementation("androidx.swiperefreshlayout:swiperefreshlayout:1.1.0")
    implementation("androidx.activity:activity-ktx:1.8.2")
    implementation("androidx.fragment:fragment-ktx:1.6.2")
    implementation("androidx.lifecycle:lifecycle-viewmodel-ktx:2.6.2")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.6.2")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.7.3")

    // Coil：网格缩略图与查看器加载，避免手写图片缓存。
    // coil-video 提供视频首帧解码（无 GMS 依赖）。
    implementation("io.coil-kt:coil:2.5.0")
    implementation("io.coil-kt:coil-video:2.5.0")

    // 同步协议纯逻辑单测。org.json 仅用于 JVM 测试（Android 运行时由系统提供）。
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20231013")
}
