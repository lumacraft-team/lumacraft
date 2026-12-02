// LumaCraft Android 多模块工程入口。
// 仓库顺序刻意把阿里云镜像放在最前：国内参赛网络访问 Google Maven 不稳定，
// 镜像不可用时才回落到官方仓库，避免一次构建卡在下载阶段。
pluginManagement {
    repositories {
        maven("https://maven.aliyun.com/repository/google")
        maven("https://maven.aliyun.com/repository/central")
        maven("https://maven.aliyun.com/repository/gradle-plugin")
        google()
        mavenCentral()
    }
}

dependencyResolutionManagement {
    // 统一在 settings 中声明仓库，模块内不再各自添加，防止版本解析漂移。
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        maven("https://maven.aliyun.com/repository/google")
        maven("https://maven.aliyun.com/repository/central")
        maven("https://maven.aliyun.com/repository/gradle-plugin")
        google()
        mavenCentral()
    }
}

rootProject.name = "LumaCraft"

// 三个模块由不同负责人实现；本工程只负责根配置与 :shared。
include(":shared")
include(":app-camera")
include(":app-gallery")
