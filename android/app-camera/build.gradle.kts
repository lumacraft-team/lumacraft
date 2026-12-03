// LumaCamera 相机 App 模块。
// 依赖固定在架构文档约定的版本：CameraX 1.3.1 + Material Components + Kotlin 协程。
// 不引入任何 GMS / ML Kit / Google Play Services 依赖，符合参赛约束。
plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.lumacraft.camera"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.lumacraft.camera"
        minSdk = 26
        targetSdk = 34
        versionCode = 16
        versionName = "1.3.0"
    }

    buildTypes {
        debug {
            // 调试包保留日志与可调试标记，便于真机排查相机兼容性问题。
            isMinifyEnabled = false
        }
        release {
            // 首版不开启混淆：Camera2Interop 与 GL 着色器字符串依赖类名/反射较少，
            // 但为了保证参赛现场构建稳定，先不做代码压缩。
            isMinifyEnabled = false
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        // 不使用 ViewBinding / BuildConfig，减少生成代码与资源冲突风险。
        buildConfig = false
    }

    lint {
        // 相机能力在不同 OEM 上差异较大，lint 的 NewApi 误报不阻断构建；
        // 实际 API 级别判断均在代码中显式完成。
        abortOnError = false
        checkReleaseBuilds = false
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.12.0")
    implementation("androidx.appcompat:appcompat:1.6.1")
    implementation("androidx.activity:activity-ktx:1.8.2")
    implementation("com.google.android.material:material:1.11.0")
    implementation("androidx.constraintlayout:constraintlayout:2.1.4")
    implementation("androidx.recyclerview:recyclerview:1.3.2")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.7.0")
    implementation("androidx.lifecycle:lifecycle-livedata-ktx:2.7.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.7.3")

    // CameraX 1.3.1：core/lifecycle/view 由各模块显式声明，版本保持一致。
    implementation("androidx.camera:camera-core:1.3.1")
    implementation("androidx.camera:camera-camera2:1.3.1")
    implementation("androidx.camera:camera-lifecycle:1.3.1")
    implementation("androidx.camera:camera-view:1.3.1")
    implementation("androidx.camera:camera-video:1.3.1")

    implementation(project(":shared"))

    // 端侧小模型：NIMA 技术/审美质量评估（Apache-2.0，约 6.4MB ×2，离线运行）。
    // 不使用 GMS / ML Kit / Play Services；TFLite 只在本地解释模型。
    implementation("org.tensorflow:tensorflow-lite:2.16.1")

    testImplementation("junit:junit:4.13.2")
}
