// 共享库模块：LUT、自动整理算法、媒体库访问、互通契约、硬件能力模型。
// 注意：本模块不依赖 GMS / ML Kit，所有算法均为端侧 Kotlin 实现。
plugins {
    id("com.android.library")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.lumacraft.shared"
    compileSdk = 34

    defaultConfig {
        minSdk = 26
        // 库模块也声明 targetSdk，保证 lint 与依赖兼容性分析使用同一 API 级别；
        // 实际上层 App 的 targetSdk 仍以各自模块声明为准。
        targetSdk = 34
    }

    compileOptions {
        // 与根工程约定的 JDK 17 保持一致；minSdk 26 下无额外脱糖需求。
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        // shared 不生成 BuildConfig：库模块无需区分构建类型。
        buildConfig = false
    }

    testOptions {
        // 纯 JVM 单测中只调用不依赖 android.graphics 的算法；
        // 打开该开关可让极少数被间接触发的框架桩方法返回默认值而不是抛异常。
        unitTests.isReturnDefaultValues = true
    }

    lint {
        // 库模块自身的 lint 不阻断构建；各 App 的 lint 仍会执行。
        abortOnError = false
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.12.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.7.3")

    testImplementation("junit:junit:4.13.2")
    // FacePersonStore 的 JSON 读写单测需要真实的 org.json 实现；
    // Android 运行时仍使用系统自带实现，不增加 APK 依赖。
    testImplementation("org.json:json:20231013")
}
