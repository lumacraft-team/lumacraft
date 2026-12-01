# LumaCraft 初步代码实施计划（工作流执行依据）

> 本文是构建工作流的验收依据。所有参与构建的 Agent 必须同时阅读 `docs/architecture.md`。

---

## 0. 全局规则

1. 仓库根目录：`D:\AI\ICT`。只在自己负责的目录内写文件，禁止修改其他组件的文件。
2. **禁止上传 / 修改**：`private/`、`start.bat`、`.buildtools/`。
3. **Windows 端禁止 Python**：不得调用 python、不得引入 Python 运行时或 .pth 模型。
4. 移动端**不得依赖 GMS / Google Play Services / ML Kit**。
5. 所有工具与依赖缓存放在项目目录：`.buildtools/`（已加入 .gitignore）。
6. Agent 不执行 `git commit` / `git push`（由主流程统一提交）。
7. 代码注释与文档使用中文，标识符用英文；注释解释"为什么"，不写废话。
8. 不得声称未验证的功能可用；未知 API 用 `TODO` 标注并说明限制。

### 高鲁棒性通用要求（所有组件必须满足）

1. **不崩溃**：任何外部输入（损坏图片/损坏模型/非法 JSON/网络中断/权限拒绝/磁盘满）都不得导致崩溃；捕获后可恢复并给出用户可读提示。
2. **资源释放**：Cursor、Stream、Bitmap、PixelMap、GL 纹理、Surface、ONNX Session、HttpClient Response 必须 `try/finally`/`use` 释放；避免泄漏与 OOM。
3. **超时与取消**：所有 IO（网络、数据库、Redis、模型推理、媒体扫描）设置超时；长任务支持取消（协程/`CancellationToken`）。
4. **重试策略**：仅对幂等操作重试；指数退避 + 抖动 + 上限；不无限重试。
5. **内存上限**：大图必须降采样/分块处理（桌面端 tile + overlap；移动端采样解码）；列表分页/分批加载，避免一次性加载整个相册。
6. **并发与线程**：UI 主线程不做 IO/编解码；共享可变状态加锁或用单线程队列；相机/GL 生命周期（onPause/onResume/旋转）正确释放与重建。
7. **降级路径**：GPU/CUDA 不可用 → CPU；GPU 模型失败 → 提示并允许换模型；偏好设置缺失 → 默认值；权限被拒 → 引导页而非闪退。
8. **数据校验**：解析 `.cube`/工作流 JSON/模型目录时校验版本、范围、必需字段；失败给出精确错误。
9. **可观测性**：关键路径有日志/错误码；桌面端日志写入 `%LOCALAPPDATA%/LumaCraft/logs`；服务端带 requestId。
10. **测试**：关键算法与失败路径必须有单元测试（非法输入、空值、超时/取消、损坏文件）。

### 构建环境（已由主流程准备）

| 工具 | 路径 / 设置 |
| --- | --- |
| JDK 17 | `D:/AI/ICT/.buildtools/jdk17`（`JAVA_HOME`） |
| Gradle 8.2 | `D:/AI/ICT/.buildtools/gradle-8.2`（用 `bin/gradle.bat`） |
| Gradle 缓存 | `GRADLE_USER_HOME=D:/AI/ICT/.buildtools/gradle-home` |
| Android SDK | `C:/Users/16561/AppData/Local/Android/Sdk`（platform 34 / build-tools 34.0.0） |
| .NET SDK | 11.0.100（系统已装，无需下载） |
| NuGet 缓存 | `NUGET_PACKAGES=D:/AI/ICT/.buildtools/nuget-packages` |
| Node.js | 24.19（系统已装） |

> 若主流程准备的路径与上表略有出入，以实际存在的路径为准，并记录到返回结果中。

---

## 1. Android（`android/`）

### 1.1 构建配置（共享模块负责人负责）

- Gradle 8.2 + AGP 8.2.2 + Kotlin 1.9.22；compileSdk 34 / minSdk 26 / targetSdk 34；JDK 17 编译目标。
- `settings.gradle.kts` 包含 `:shared`、`:app-camera`、`:app-gallery`；仓库 `google()` + `mavenCentral()`。
- 根 `build.gradle.kts` 用 `plugins { id(...) version ... apply false }`。
- `gradle.properties`：`android.useAndroidX=true`、`org.gradle.jvmargs=-Xmx2g`、`android.nonTransitiveRClass=true`。
- `local.properties`：`sdk.dir=C\:\\Users\\16561\\AppData\\Local\\Android\\Sdk`（已被 .gitignore 忽略）。
- `gradlew` / `gradlew.bat` / `gradle/wrapper/*` 需生成入库。

### 1.2 共享模块 `shared`（包 `com.lumacraft.shared`）

| 文件 | 要求 |
| --- | --- |
| `lut/Lut3D.kt` | 3D LUT 数据（size + FloatArray），`parseCube(text)` 支持 `LUT_3D_SIZE 17/32/33/64`、注释、`DOMAIN_MIN/MAX`；`applyToPixels(IntArray, strength)` 三线性插值；`applyToBitmap` |
| `lut/LutPresets.kt` | 代码生成 **24-30 个原创预设**（热门/人像/风光/胶片/夜景/美食/黑白/电影/潮流），含名称/分类/描述/热度；每个 33³；不得复制第三方付费滤镜或名称 |
| `lut/LutCatalog.kt` | 滤镜目录：分类、热门排序、收藏、最近使用、搜索；缩略图渲染接口 |
| `lut/LutRepository.kt` | 从 assets/`luts/` 读取 `.cube` + 内置预设；用户导入目录支持 |
| `organize/PerceptualHash.kt` | dHash 64-bit，输入灰度像素数组；Hamming 距离 |
| `organize/BlurDetector.kt` | 灰度图上 Laplacian 方差评分 |
| `organize/MediaClassifier.kt` | 截图 / 文档白板 / 视频 / 普通照片启发式 |
| `organize/EventClusterer.kt` | 时间间隔 + GPS 距离聚类事件；输出分组 |
| `organize/DuplicateFinder.kt` | 并查集按 Hamming ≤ 5 分组，选最佳（清晰度优先） |
| `organize/AutoOrganizer.kt` | 扫描 MediaStore（分批、可取消）→ 智能相册、重复组、清理建议；JSON 缓存 |
| `organize/OrganizeModels.kt` | `MediaItem`、`SmartAlbum`、`DuplicateGroup`、`CleanupSuggestion`、`OrganizeResult` |
| `media/MediaStoreRepository.kt` | 查询图片/视频、按相册、保存 Bitmap、收藏、删除请求、回收站 |
| `media/ExifUtils.kt` | 读取拍摄时间/GPS/方向；EXIF 旋转校正 |
| `media/MediaPermissions.kt` | API 33+/34 部分授权、≤32 旧权限判断 |
| `interop/InteropContract.kt` | 两个包名 + Activity 类名 + extra key 常量 |
| `camera/DeviceCapabilities.kt` | 探测硬件级别、ISO/快门范围、对焦/AWB 能力、预览尺寸、视频能力、RAW、GLES 版本、内存档位；输出 A/B/C 档位与 `isXxxSupported` 标志 |
| `color/ColorAdjustments.kt` | 曝光/对比度/高光/阴影/白平衡/饱和度/自然饱和度/清晰度/暗角/颗粒，纯像素实现，分块可取消 |
| `color/Curves.kt` | RGB/亮度曲线（控制点 → 256 查找表），与调色叠加 |
| `color/LogProfiles.kt` | S-Log3/V-Log/LogC/HLG 近似还原曲线，生成 33³ LUT；强度混合 |
| `color/Recipe.kt` | 编辑配方（LUT + 调色 + Log + 强度）JSON 序列化/校验 |
| `batch/BatchProcessor.kt` | 批量套用配方并导出（尺寸/格式/质量），进度、取消、失败汇总，输出到 Pictures/LumaCraft/Batch |
| `local/LocalAdjustment.kt` | 局部调色：径向/线性/亮度范围/颜色范围（天空/绿植/肤色）掩膜 + 羽化 + 局部参数；掩膜预览与全分辨率烘焙 |
| `smart/AutoGradeEngine.kt` | 端侧「小 AI」分析：直方图分位/裁切/对比度/饱和度/色偏/肤色占比/绿蓝占比 + EXIF 先验；输出 3 个风格建议（分数/理由）与 ColorAdjustments 配方 |
| `smart/Beautify.kt` | 肤色掩膜（YCbCr）+ 盒式模糊混合 + 提亮/暖肤；强度/开关；分块可取消 |
| `smart/StyleModel.kt` | 可选轻量模型接口（TFLite/ONNX），默认空实现；模型缺失自动回退启发式 |
| `metadata/CaptureMetadata.kt` | 拍摄信息模型：机型/镜头/ISO/快门/光圈/焦距/变焦/WB/EV/闪光/对焦距离/分辨率/方向/GPS/LUT/平化 profile/时间戳；JSON 编解码与版本校验 |
| `metadata/ExifMetaStore.kt` | 写入/读取 EXIF UserComment 的 `LC_META:{...}`；兼容标准 EXIF；异常容错 |
| `camera/CameraCapabilitySource.kt` | 从 `CameraCharacteristics` 读取并容错（字段缺失返回 null） |
| `edits/EditSidecar.kt` | 旁车 JSON 序列化（预留） |

**单元测试（必须通过）：**

- `Lut3DTest`：解析 17³ / 33³ cube；identity LUT 不改变像素（±1）；strength=0/1 行为；非法文件报错。
- `PerceptualHashTest`：相同图距离 0；轻微亮度变化距离小；不同图距离大。
- `EventClustererTest`：时间近/远、GPS 近/远分组正确。

### 1.3 相机 App `app-camera`（`com.lumacraft.camera`）

- CameraX 1.3.1（core/camera2/lifecycle/view）+ 自定义 `GLSurfaceView` 实现 `Preview.SurfaceProvider`：
  - OES 外部纹理 + `SurfaceTexture` + `Surface` 提供给 CameraX；
  - GLES 3.0 着色器采样 3D LUT（`sampler3D`），`strength` 混合；
  - `RENDERMODE_WHEN_DIRTY`，`onFrameAvailable` 只 `requestRender()`；
  - 处理预览旋转/镜像与宽高比。
- 手动控制（`Camera2Interop.Extender`）：
  - ISO 范围来自 `CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE`；
  - 快门范围来自 `SENSOR_INFO_EXPOSURE_TIME_RANGE`（ns）；
  - `CONTROL_AE_MODE_OFF` 时才写 ISO/快门；恢复自动时清除；
  - 白平衡：`CONTROL_AWB_MODE_OFF` + 近似 Kelvin→RGB 增益（注释说明未标定）；
  - 对焦：点击 `FocusMeteringAction`；手动 `LENS_FOCUS_DISTANCE`。
- 拍照：`ImageCapture` 存 MediaStore；「同时保存 LUT 版本」开关（后台协程 CPU 烘焙，进度 Toast）。
- 录像：`VideoCapture` + `Recorder`（1080p/4K 由设备能力决定）。
- UI：全屏预览、顶部（设置/闪光/定时）、底部（模式切换/快门/分类 LUT 横向条/相册缩略图入口）、Pro 面板（ISO/快门/WB/对焦/曝光补偿）、网格、水平仪（简单实现）；LUT 条展示热门/人像/风光/胶片/夜景/美食/黑白/电影/潮流分类与收藏。
- 互通：缩略图按钮打开相册最新照片（`ACTION_VIEW` + content URI）；相册返回后刷新。
- 权限：CAMERA、RECORD_AUDIO；API 33+ 读媒体权限仅用于缩略图。
- **Log 模拟/还原（近似，非真 Log 采集）**：GL 着色器提供「平化 profile」预览（降对比/饱和），配合 S-Log3/V-Log/LogC 还原 LUT 实现「先平后调」工作流；UI 明确标注为模拟，不承诺厂商 Log。
- **拍摄信息记录（必须）**：拍照/录像后把机型、镜头、ISO、快门、光圈、焦距、变焦、WB、EV、闪光、对焦距离、分辨率、方向、GPS、LUT/平化 profile、时间戳写入 `CaptureMetadata`，再以 `LC_META:{...}` 写入 EXIF UserComment；保留标准 EXIF；失败仅记录日志，不影响成片。
- **曝光与对焦辅助（对标飓风相机，补充实现）**：
  - 直方图：预览降采样（如 128×128）统计亮度/RGB，独立 View 绘制，低频更新（如每 6 帧）；
  - 峰值对焦：LUT 后追加边缘检测 pass（Sobel/Laplacian），洋红色高亮，可开关、阈值可调；
  - 斑马纹（可选）：亮度阈值叠加斜纹，阈值可调；
  - 抗闪烁：Camera2Interop 写入 `CONTROL_AE_ANTIBANDING_MODE`（AUTO/50Hz/60Hz），设备不支持则隐藏；
  - 简单模式：隐藏 Pro 面板/高级控件；
  - 时间码：录制计时叠加；
  - 可调照片分辨率：从 ImageCapture 支持尺寸中选择，默认最高。
- **专业功能（可选）· 陀螺仪防抖与数据记录**：
  - 检测 `SensorManager` 是否有陀螺仪/旋转矢量；无传感器时隐藏开关；
  - Pro 面板增加「防抖（硬件/陀螺仪）」与「记录陀螺仪数据」开关；
  - 录像前请求所需权限（API 31+ 高频采样时声明 `HIGH_SAMPLING_RATE_SENSORS`），用户拒绝则降级为默认防抖；
  - 录像/拍照时按时间戳采样陀螺仪与旋转矢量，写入 CSV（t_ns, gx, gy, gz, qx, qy, qz, qw），保存到应用外部目录并与媒体文件名对应；
  - 硬件防抖通过 Camera2 `CONTROL_VIDEO_STABILIZATION_MODE` 能力检测启用，不支持则提示；
  - 采样线程独立、有界队列、异常不崩溃；停止录制时可靠关闭传感器并 flush 文件。
- 主题：深色、Material 3 风格色板（XML，不引入 Compose）。
- **硬件自适应（必须）**：
  - 用 `DeviceCapabilities` 探测硬件级别、ISO/快门范围、对焦/AWB 能力、预览尺寸、视频能力、GLES/内存；
  - 按 A/B/C 三档选择预览分辨率与 LUT 路径（GPU 实时 / 拍摄后 CPU）；
  - 不支持的控件禁用并显示原因；用例创建失败逐级回退；
  - 持续掉帧 2 秒自动降预览分辨率并提示；
  - 相机被占用、权限拒绝、硬件错误 → 错误页 + 重试，不崩溃；
  - 旋转/分屏/后台切换安全释放重建 Surface 与用例；多摄切换失败回退主摄。

### 1.4 相册 App `app-gallery`（`com.lumacraft.gallery`）

- 主界面：底部导航「照片 / 相册 / 整理」+ 顶部搜索/筛选。
- 照片：按天分组的网格（RecyclerView + 日期头），Coil 缩略图，长按多选，下拉刷新。
- 相册：系统相册（bucket）+ 收藏 + 视频 + 回收站（API 30+）+ 智能相册（截图/文档/事件/旅行）。
- 整理页：扫描按钮 + 进度；重复组（最佳照片标记）、模糊废片、旧截图、大视频；批量删除（`MediaStore.createDeleteRequest`）与「保留最佳」。
- 查看器：手势缩放（自定义 ScaleGestureDetector + GestureDetector）、左右滑动、分享、收藏、删除、编辑、信息（EXIF）。
- 编辑（专业调色）：加载原图（采样防 OOM）→ 标签页「滤镜 / 调色 / Log 还原 / 曲线」：
  - 滤镜：分类标签（热门/人像/风光/胶片/夜景/美食/黑白/电影/潮流）+ 缩略图网格 + 强度、收藏、最近使用；支持 `.cube` 导入；至少 24 款内置；
  - 调色：曝光、对比度、高光、阴影、白平衡（色温/色调）、饱和度、自然饱和度、清晰度、暗角、颗粒；
  - Log 还原：S-Log3/V-Log/LogC/HLG → Rec.709（LUT 近似）+ 强度；
  - 曲线：RGB/亮度控制点编辑；
  - 预览降采样实时显示，保存时全分辨率烘焙；保存副本到 `Pictures/LumaCraft`（`IS_PENDING`，异常回滚），不覆盖原图。
- 编辑配方：保存/加载 JSON 配方（LUT + 调色 + Log + 强度），用于复用与批量。
- 批量处理：多选照片 → 选择配方/预设 → 批量套用并导出（长边/质量/JPEG/PNG/WebP），显示进度、可取消、失败项汇总；输出到 `Pictures/LumaCraft/Batch`。
- 批量导出：支持仅转码/缩放/格式转换，不改动原图。
- 自动调色（小 AI 建议版）：分析降采样图 + EXIF，展示 3 个风格建议（名称/理由/置信度/缩略预览），一键套用；可批量对选中照片自动调色（逐张分析）。
- 美化：柔肤/提亮/暖肤滑杆，肤色掩膜 + 轻量模糊混合，可关闭；保存副本。
- 拍摄信息查看：查看器信息页展示 EXIF 与 `LC_META` 字段；自动调色使用这些先验。
- 局部调色：径向/线性/亮度/颜色范围（天空/绿植/肤色）掩膜，掩膜可视化、羽化、局部曝光/对比/饱和度/WB；与全局调色叠加；全分辨率烘焙。
- 前后对比：编辑页支持**按住看原图**与**左右分屏滑块**；所有参数实时预览（降采样）。
- 主题：深色/浅色/跟随系统 + 强调色（手机端轻量，不含照片背景）。
- 互通：FAB 打开相机（显式 ComponentName）；ContentObserver 自动刷新；接收相机 `ACTION_VIEW` 的 URI。
- 权限：READ_MEDIA_IMAGES / READ_MEDIA_VIDEO（33+）、READ_MEDIA_VISUAL_USER_SELECTED（34）、READ_EXTERNAL_STORAGE（≤32）；拒绝时展示引导页。

### 1.5 Android 验收

```bash
export JAVA_HOME=D:/AI/ICT/.buildtools/jdk17
export GRADLE_USER_HOME=D:/AI/ICT/.buildtools/gradle-home
cd D:/AI/ICT/android
D:/AI/ICT/.buildtools/gradle-8.2/bin/gradle.bat --no-daemon :shared:test :app-camera:assembleDebug :app-gallery:assembleDebug
```

- 三个任务全部成功，单元测试全绿；
- `app-camera/build/outputs/apk/debug/app-camera-debug.apk` 与 `app-gallery/.../app-gallery-debug.apk` 存在；
- `shared` 单元测试覆盖 LUT 解析/插值、dHash、事件聚类、能力档位判定；
- 构建报告（成功/失败原因、警告）写入返回结果。

---

## 2. HarmonyOS（`harmony/`）

**两个独立 DevEco 工程**（不同 bundleName，满足"两个应用"）：

### 2.1 `harmony/LumaCamera`（`com.lumacraft.camera`）

- 标准 Stage 模型工程文件：`AppScope/app.json5`、`build-profile.json5`、`hvigorfile.ts`、`oh-package.json5`、`entry/`（`module.json5`、`EntryAbility.ets`、页面与资源）。
- 相机页：`XComponent` + Camera Kit（`camera.getCameraManager` → `createCameraInput` → `createPreviewOutput` → `PhotoOutput`），拍照保存到 `PhotoAccessHelper`。
- LUT：`common/Lut.ets`（cube 解析 + PixelMap 像素应用 + 20+ 原创预设，分类/热度与 Android 对齐），拍摄后套用；实时预览作为 TODO（Native/GL 后续）。
- 手动参数：封装 `CameraManualController`，能力检测 + TODO（设备/API 差异）。
- 专业功能（可选）：`@ohos.sensor` 陀螺仪采样与 CSV 记录（与媒体文件对应）+ 硬件防抖能力检测；module.json5 声明 `ohos.permission.GYROSCOPE`、`ohos.permission.ACCELEROMETER`；权限拒绝或无传感器时隐藏/降级，不崩溃。
- 相册入口：`want` 打开 `com.lumacraft.gallery`。
- 资源：图标用脚本生成的占位 PNG（不得引用缺失资源）。

### 2.2 `harmony/LumaGallery`（`com.lumacraft.gallery`）

- Tabs：照片 / 相册 / 整理；`LazyForEach` + `Grid`。
- `common/MediaLib.ets`：`PhotoAccessHelper` 查询、相册、删除、保存。
- 整理：dHash / 模糊 / 截图启发式 / 事件聚类（ArkTS 移植，逻辑与 Android 对齐）。
- 编辑页：LUT 预设 + 强度 + 专业调色滑杆 + Log 还原（S-Log3/V-Log/LogC/HLG 近似）+ 保存副本（不覆盖原图）。
- 批量处理：多选批量套 LUT/调色/Log 并导出（进度/取消/失败汇总）。
- 自动调色建议：分析 + EXIF 先验 → 3 个风格建议（理由/置信度）→ 一键应用；可选轻量模型接口（默认启发式）。
- 局部调色：径向/线性/亮度/颜色范围掩膜 + 前后对比（按住看原图/分屏）。
- 拍摄信息：相机写入 EXIF/旁车（受系统媒体库限制时写应用沙箱并支持分享导出）；相册信息页展示。
- 主题：深色/浅色/跟随系统 + 强调色。
- 相机入口：`want` 打开 `com.lumacraft.camera`。
- `module.json5` 权限：`ohos.permission.READ_IMAGEVIDEO`、`ohos.permission.CAMERA`（相机）、`ohos.permission.MICROPHONE`。

### 2.3 验收

- 目录结构、`module.json5`、`app.json5`、`oh-package.json5` 完整且 JSON5 语法正确；
- 页面代码与 API 使用一致（无法在本机编译，需人工审查）；
- `harmony/README.md` 说明 DevEco 打开方式、两个应用安装、共享代码同步方式、已知限制。

---

## 3. Windows（`windows/`）

### 3.1 解决方案结构

```
windows/
├── LumaCraft.sln
├── Directory.Build.props            # 统一 LANG / 版本
├── LumaCraft.Core/                  # net11.0
├── LumaCraft.Studio/                # net11.0-windows, UseWPF
├── LumaCraft.Tests/                 # net11.0, xunit
├── models/catalog.json
├── workflows/*.json
└── README.md
```

### 3.2 Core

- `Lut/Lut3D.cs`：`.cube` 解析 + 三线性插值（与 Android 行为一致）；预设生成。
- `Imaging/SkiaImageCodec.cs`：SkiaSharp 加载/保存/缩放/像素转换；EXIF 方向处理。
- `Imaging/TensorUtils.cs`：SKBitmap ↔ `DenseTensor<float>`（NCHW, 0-1）。
- `Models/ModelCatalog.cs` / `ModelDescriptor.cs`：读取 `catalog.json`（内置 + 用户目录覆盖）。
- `Models/ModelManager.cs`：下载（HttpClient + Range 断点续传）、`.part`、SHA256、进度事件、取消、本地导入、删除。
- `Inference/OnnxRunner.cs`：`Microsoft.ML.OnnxRuntime.Gpu`；优先 `AppendExecutionProvider_CUDA(0)`，异常回退 CPU；会话缓存；输入/输出名自动发现；分块（tile + overlap）推理。
- `Workflow/WorkflowGraph.cs`：JSON 反序列化 + 校验（唯一 id、边合法、无环）。
- `Workflow/WorkflowEngine.cs`：拓扑执行、进度回调、取消、日志。
- `Workflow/NodeRegistry.cs` + `Nodes/`：`load`、`resize`、`upscale`、`lut`、`sharpen`、`save`。
- 固定版本：`Microsoft.ML.OnnxRuntime.Gpu 1.32.0`、`SkiaSharp 4.158.0`。

### 3.3 Studio（WPF）

- 主窗口三栏：左图片库/导入；中前后对比（SkiaSharp→BitmapSource）；右工作流面板（预设、节点列表、参数、运行/取消、日志）。
- 顶部：打开图片、打开文件夹、批量处理、设置；底部：CUDA/CPU 状态、模型状态、进度。
- 模型管理窗口：目录列表、安装/取消/删除、许可证展示。
- 工作流编辑：从预设加载 JSON、增删节点、调整参数、保存自定义工作流到 `%LOCALAPPDATA%/LumaCraft/workflows`。
- 剪映：导出目录设置 + 打开目录 + 复制路径 + 尝试启动剪映（可配置 exe 路径），不注入进程。
- **精美可视化（必须）**：
  - 深色主题（#0F1115 系）+ 青→紫渐变强调色、圆角卡片、柔和阴影、高 DPI；
  - 可视化工作流画布：节点卡片可拖动、贝塞尔连线、缩放/平移、选中高亮、运行中脉冲动画、非法连线标红；
  - 前后对比分割线滑块（可拖动）、缩放/适应窗口；
  - 模型卡片（大小/许可证/状态）+ 下载环形进度与速度；
  - 150-250ms 过渡动画、XAML 矢量空状态插画、非阻塞错误横幅、等宽日志面板；
  - 键盘快捷键（打开/运行/取消/对比），最小窗口 1100×700 布局不破；
  - 图标用 Segoe MDL2 Assets，不引入图标字体或重型 UI 框架。
- MVVM：手写 `ObservableObject` / `RelayCommand`，不引入额外 MVVM 框架。
- 无 Python、无外部运行时。

### 3.4 模型目录（`models/catalog.json`）

首版至少包含：

| id | 文件 | 来源 | 许可证 |
| --- | --- | --- | --- |
| `realesrgan-x4plus-fp16` | `fp16/model.onnx` | `https://huggingface.co/moonbox-dev/Real-ESRGAN-ONNX/resolve/main/fp16/model.onnx` | BSD-3-Clause |
| `realesrgan-x4plus-int8` | `int8/model.onnx` | `https://huggingface.co/moonbox-dev/Real-ESRGAN-ONNX/resolve/main/int8/model.onnx` | BSD-3-Clause |

- 下载器优先 CUDA 用 fp16；CPU 回退 int8（若 int8 不可用则提示）。
- SHA256 可留空表示跳过校验，但字段必须存在并在下载后计算显示。

### 3.5 预设工作流（`workflows/`）

- `quick-enhance.json`：load → upscale(4x) → sharpen → save
- `film-look.json`：load → lut(film, 0.85) → save
- `print-4k.json`：load → upscale(4x) → lut(teal-orange, 0.4) → save

### 3.6 验收

```powershell
$env:NUGET_PACKAGES="D:/AI/ICT/.buildtools/nuget-packages"
cd D:/AI/ICT/windows
dotnet build LumaCraft.sln -c Release
dotnet test LumaCraft.Tests/LumaCraft.Tests.csproj -c Release
```

- 构建成功、测试通过；
- 无 Python 依赖；
- 工作流引擎单元测试：拓扑排序、非法图报错、节点参数校验。

### 3.7 FFmpeg 计算机视觉工具箱

- `Core/Ffmpeg/FfmpegLocator.cs`：查找顺序为设置路径 → PATH → `%LOCALAPPDATA%/LumaCraft/tools/ffmpeg/ffmpeg.exe`；可选自动下载（校验 SHA256，失败给出指引）；说明 FFmpeg LGPL 许可与外部进程调用方式。
- `Core/Ffmpeg/FfmpegService.cs`：用 `ProcessStartInfo.ArgumentList`（禁止字符串拼接/shell）；超时、取消、`-progress pipe:1` 进度解析、stderr 日志、退出码处理；输出路径校验，不覆盖源文件。
- 能力：视频→帧序列（fps/起止/尺寸/PNG/JPG）、视频转码（MP4/MKV/AVI/WebM）、图片批量转换与缩放（PNG/JPG/WebP/TIFF/BMP）、元数据 CSV（尺寸/EXIF 时间/GPS/设备）、数据集目录（images/ + metadata.csv，预留 YOLO/COCO 骨架）。
- Studio 增加「CV 工具箱」页面：任务类型、输入/输出、参数表单、队列、进度、取消、日志；FFmpeg 缺失时显示安装/下载引导。
- 单测：参数构建（含中文/空格路径）、进度解析、路径校验；不实际调用 ffmpeg。
- 无 Python 依赖。

### 3.8 自动调色 / 美化（强化版）

- `Core/AutoGrade/Analyzer.cs`：直方图分位、裁切、对比度、饱和度、色偏、肤色占比、绿蓝占比；读取 EXIF/`LC_META`（ISO/快门/WB/EV/镜头）作为先验；输出风格建议（分数 + 理由）。
- `Core/AutoGrade/StyleLibrary.cs`：30+ 风格（与手机 24-30 款对齐并扩充），JSON 可扩展；每个风格 = 调色 + 曲线 + LUT + 强度。
- `Core/Workflow/Nodes/AutoGradeNode.cs`：`auto` 或指定风格；`useMetadata` 参数；可作为批处理节点。
- `Core/Workflow/Nodes/BeautifyNode.cs`：肤色掩膜 + 双边/导向滤波平滑 + 提亮/暖肤，参数可调。
- `Core/Imaging/MetadataReader.cs`：MetadataExtractor（Apache-2.0）读取 EXIF/XMP/UserComment，解析 `LC_META`；缺失时降级为标准 EXIF。
- Studio：自动调色面板（风格卡片 + 置信度 + 理由 + 前后对比）、批量自动调色、元数据面板；与精美主题一致。
- 单测：分析器统计/建议、风格库数量与唯一性、autograde 节点参数、元数据解析（含损坏/缺失）。
- 构建测试：`dotnet build LumaCraft.sln -c Release && dotnet test ...` 通过；无 Python。

### 3.9 局部调色 / 主题 / 性能 / 专用模型（电脑强化版）

- **局部调色**：径向/线性/亮度范围/颜色范围掩膜 + 可选 U²-Net 主体掩膜（模型安装后）；掩膜可视化、羽化、局部参数；作为工作流节点 `localAdjust`。
- **前后对比**：分屏滑块、按住看原图、参数实时预览（降采样）、防抖。
- **主题自定义**：预设深色/浅色/跟随系统/青橙/胶片暖/冷夜；自定义强调色、圆角、字体大小；**照片背景 + 不透明度 + 模糊 + 暗化**；持久化到 `%LOCALAPPDATA%/LumaCraft/settings.json`。
- **模型目录扩充**（全部可选下载、SHA256、许可证展示）：
  - `nafnet-deblur`（MIT，SachaDee HF）；
  - `gfpgan-v1.4` / `gpen-bfr-512`（Apache-2.0 上游，注意 NVIDIA/DFDNet 非商用条款）；
  - `u2net`（Apache-2.0 原始仓库，主体分割）；
  - 继续保持 `realesrgan-x4plus-fp16/int8`（BSD-3-Clause）。
- **工作流节点**：`deblur`、`faceRestore`、`segmentSubject`、`localAdjust`；缺失模型时提示下载，失败回退原图并记录。
- **性能**：缩略图虚拟化/懒加载、预览降采样、参数防抖、会话缓存、取消；主题切换不重建视图树。
- **自动化测试**：新增节点/掩膜/主题设置/元数据测试；构建+测试通过。

---

## 4. 云后端（`server/`）——真实关联 RDS / Redis

大赛任务要求关联 RDS、Redis 等华为云服务，因此**禁止只做内存假实现**：

### 4.1 结构

```
server/
├── src/
│   ├── index.js              # 启动、优雅停机、请求日志
│   ├── app.js                # Express 装配
│   ├── config.js             # 环境变量校验（缺失即 fail fast）
│   ├── db/mysql.js           # mysql2/promise 连接池 + 重试 + 健康检查
│   ├── db/migrations.js      # 启动执行 deploy/schema.sql
│   ├── cache/redis.js        # ioredis 客户端 + 缓存封装 + 健康检查
│   ├── storage/obs.js        # 华为云 OBS 适配（未配置→本地磁盘仅限开发）
│   ├── ai/maas.js            # MaaS 适配（未配置→503，不伪造）
│   ├── routes/health.js, projects.js, assets.js, ai.js
│   ├── middleware/validate.js, error.js, requestId.js
│   └── utils/retry.js, logger.js
├── deploy/schema.sql         # 建表（projects / assets / users）
├── Dockerfile                # node:24-alpine
├── docker-compose.yml        # server + mysql:8 + redis:7（本地联调）
├── .env.example
└── README.md                 # 华为云 ECS/RDS/DCS 部署 + CodeArts 开通步骤
```

### 4.2 硬性要求

- `mysql2/promise` 连接池读取 RDS 环境变量；`deploy/schema.sql` 幂等建表；启动时执行迁移；
- `ioredis` 读取 DCS 环境变量；项目列表走缓存（TTL 60s），写操作失效缓存；
- 连接失败指数退避重试（最多 5 次，带抖动）；超时/重试可配置；
- `ALLOW_MEMORY_FALLBACK=true` 时允许内存降级（仅开发）；默认 **false**，依赖不可用时 `/health` 返回 503；
- 参数化 SQL；输入校验（长度、类型、分页上限）；请求体 1MB 限制；
- 统一错误格式 `{ code, message, requestId }`；请求日志含耗时与状态码；
- 优雅停机：SIGTERM → 停止监听 → 关闭 MySQL 池 / Redis；
- 所有外部调用有超时与取消，任何异常不得导致进程退出。

### 4.3 验收

```bash
cd server && npm install && node --check src/index.js
# 内存降级模式冒烟：
ALLOW_MEMORY_FALLBACK=true PORT=18080 node src/index.js &
curl -s localhost:18080/health
curl -s -X POST localhost:18080/api/v1/projects -H "content-type: application/json" -d '{"name":"demo"}'
```

- 语法检查通过；健康检查分项返回 MySQL/Redis 状态；
- `docker-compose.yml` 可用（如本机有 Docker）真实连接 MySQL/Redis；
- 不安装 Python 依赖。

---

## 5. 验证与修复阶段

工作流在构建完成后执行独立审查：

1. **需求覆盖审查**：对照本目标（飓风相机级拍摄、相册自动整理、Windows CUDA 模型链、免 Python、双应用互通、RDS/Redis 关联）逐项核对，输出缺口。
2. **一致性审查**：Android 与鸿蒙的 LUT 行为、自动整理逻辑、互通契约是否对齐。
3. **合规审查**：许可证、GMS 依赖、Python 依赖、私有文件是否被跟踪。
4. **可构建审查**：Android / Windows / Server 实际构建与测试；Harmony 结构审查。
5. **鲁棒性审查**：逐条核对「高鲁棒性通用要求」——崩溃路径、资源泄漏、超时/取消、重试、内存、降级、校验、测试覆盖。

审查发现按严重度排序；P0/P1 必须修复并复验，P2 记录到 `docs/known-issues.md`。

---

## 6. 完成定义（Definition of Done）

- [ ] `android/` 三个模块可编译，共享模块单测通过，两个 APK 产物存在；
- [ ] Android 相机具备实时 LUT 预览、手动参数、拍照/录像、相册互跳；
- [ ] Android 相机专业功能支持可选陀螺仪防抖/数据记录（CSV），无传感器或权限拒绝时安全降级；
- [ ] Android 相册具备时间线、相册、智能整理、清理建议、一键 LUT、相机互跳；
- [ ] `harmony/LumaCamera` 与 `harmony/LumaGallery` 结构完整、双 bundleName、互跳与媒体库读写齐全；相机端预留陀螺仪记录能力；
- [ ] `windows/` 可构建，工作流引擎、模型下载、CUDA/CPU 推理、WPF 精美 UI、FFmpeg CV 工具箱完整，单测通过；
- [ ] `server/` 可启动，健康检查与核心 API 可用；
- [ ] 文档：README、market-research、architecture、implementation-plan、harmony/README、windows/README、server/README；
- [ ] 无 `private/`、`start.bat`、`.buildtools/`、Python 运行时进入仓库。
