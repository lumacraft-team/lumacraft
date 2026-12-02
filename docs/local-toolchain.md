# 本地工具链（全部在项目目录）

> 原则：不把构建工具装到 C 盘/系统目录；`.buildtools/` 已被 `.gitignore` 排除，不进入仓库。

| 工具 | 项目内位置 | 用途 |
| --- | --- | --- |
| Temurin JDK 17 | `.buildtools/jdk17/` | Android Gradle / Harmony hvigor |
| Gradle 8.2 | `.buildtools/gradle-8.2/` | Android 构建 |
| Android Gradle 缓存 | `.buildtools/gradle-home/` | Gradle 缓存 |
| NuGet 缓存 | `.buildtools/nuget-packages/` | Windows .NET 构建 |
| Inno Setup 7 | `.buildtools/inno-setup/ISCC.exe` | Windows setup.exe 安装包 |
| HarmonyOS Command Line Tools | `.buildtools/harmony/command-line-tools/` | hvigorw / ohpm / SDK / hdc / 内置 Node |
| Node.js 18 LTS（备用） | `.buildtools/node/` | CLT 内置 Node 异常时回退 |
| 便携 MySQL / Redis | `.buildtools/db/` | 后端真实 E2E |
| 下载缓存 | `.buildtools/downloads/` | 安装包/工具归档 |

## HarmonyOS Command Line Tools

官方包需要华为开发者账号登录后下载：

- 下载中心：`https://developer.huawei.com/consumer/cn/download/command-line-tools-for-hmos`
- 本项目使用的是社区镜像归档的 **Windows x64 5.0.5.200**：
  `https://huggingface.co/csukuangfj/harmonyos-commandline-tools`
  （对应项目 `compatibleSdkVersion 5.0.0(12)`；仅作构建工具，不随仓库分发）
- 下载归档 SHA256：`C8AAB2915E72F1E9DC43DF4851323720E20DB2FC560B5F12FEE9442037EFA5BA`

解压后目录应类似：

```
.buildtools/harmony/command-line-tools/
├── bin/                 # hvigorw / ohpm / codelinter
├── sdk/                 # HarmonyOS SDK
└── ...
```

构建前设置：

```powershell
$env:JAVA_HOME = "D:/AI/ICT/.buildtools/jdk17"
$env:DEVECO_SDK_HOME = "D:/AI/ICT/.buildtools/harmony/command-line-tools/sdk"
$env:PATH = "D:/AI/ICT/.buildtools/harmony/command-line-tools/bin;" +
            "D:/AI/ICT/.buildtools/harmony/command-line-tools/sdk/default/openharmony/toolchains;" +
            $env:PATH
```

随后可直接运行项目脚本构建两个工程：

```powershell
powershell -ExecutionPolicy Bypass -File harmony/scripts/build-harmony.ps1 -BuildMode debug
```

已实际验证：LumaCamera、LumaGallery 均 `BUILD SUCCESSFUL`（unsigned HAP）。
签名配置仍需 DevEco Studio 或自有证书；未配置时输出未签名 HAP。

## Inno Setup

- 安装位置：`.buildtools/inno-setup/`
- `windows/scripts/build-installer.ps1` 会优先检测该路径；
- 生成多 DLL 的 `setup.exe`，不要求单文件 exe。
