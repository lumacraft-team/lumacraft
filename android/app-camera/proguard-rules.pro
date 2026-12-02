# LumaCamera 首版未启用代码压缩；保留规则文件以固定 release 构建配置。
# CameraX 自身带有 consumer proguard 规则，无需重复声明。
-keep class androidx.camera.** { *; }
