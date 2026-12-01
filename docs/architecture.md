# LumaCraft 系统架构设计

> 版本：v1.0 · 2026-12-01
> 目标：Android + HarmonyOS 双端「相机 + 相册」互通双应用，Windows 本地 CUDA 模型链工作台，华为云后端
> 约束：Windows 端**不使用 Python**；移动端**不依赖 GMS**；工具与依赖尽量放在项目目录

---

## 1. 产品全景

```
┌──────────────────────────── 手机端 ────────────────────────────┐
│  LumaCamera（相机 App）            LumaGallery（相册 App）        │
│  · 实时 LUT 预览                   · 时间线 / 相册 / 智能整理      │
│  · 手动 ISO/快门/白平衡/对焦        · 一键 LUT 滤镜 / 编辑         │
│  · 拍照 / 录像                     · 清理建议 / 重复检测           │
│          │  拍摄写入系统媒体库（MediaStore / PhotoAccessHelper）   │
│          └────────────── 互通：媒体库 + 显式跳转 ─────────────────┘
└───────────────────────────────┬────────────────────────────────┘
                                │ 局域网 / 手动导入（后续）
┌───────────────────────────────▼────────────────────────────────┐
│  LumaCraft Studio（Windows · C# WPF · 免 Python）                │
│  · 模型管理器：开源 ONNX 模型自动下载 / 校验 / 本地导入            │
│  · 推理引擎：ONNX Runtime GPU（CUDA 优先，CPU 回退）              │
│  · 动态工作流：JSON DAG（加载→分块→超分→LUT→锐化→导出）          │
│  · 批量处理 / 前后对比 / 剪映目录一键导入                          │
└───────────────────────────────┬────────────────────────────────┘
                                │ HTTPS（可选）
┌───────────────────────────────▼────────────────────────────────┐
│  华为云后端（Node.js · Docker · ECS）                            │
│  · 项目/素材元数据同步 · AI 任务代理（ModelArts / MaaS）          │
│  · OBS 对象存储 · RDS MySQL / DCS Redis（可插拔适配层）           │
└────────────────────────────────────────────────────────────────┘
```

---

## 2. 仓库结构

```
lumacraft/
├── android/                   # Gradle 多模块工程（可本机构建）
│   ├── shared/                # 共享库：LUT、整理算法、媒体库访问
│   ├── app-camera/            # 相机 App（com.lumacraft.camera）
│   └── app-gallery/           # 相册 App（com.lumacraft.gallery）
├── harmony/                   # 两个独立 DevEco 工程（不同 bundleName）
│   ├── LumaCamera/            # 相机 App（com.lumacraft.camera）
│   ├── LumaGallery/           # 相册 App（com.lumacraft.gallery）
│   └── README.md              # 构建与共享代码说明
├── windows/                   # .NET 解决方案（免 Python）
│   ├── LumaCraft.Core/        # LUT / 模型管理 / 推理 / 工作流引擎
│   ├── LumaCraft.Studio/      # WPF 桌面客户端
│   ├── LumaCraft.Tests/       # 单元测试
│   ├── workflows/             # 预设工作流 JSON
│   └── models/catalog.json    # 模型目录（URL / 校验 / 许可证）
├── server/                    # 华为云后端（Node.js + Docker）
├── docs/                      # 调研 / 架构 / 部署文档
├── README.md
├── LICENSE
└── .gitignore
```

**明确不上传**：`private/`、`start.bat`、`.buildtools/`。

---

## 3. 移动端双应用互通设计

### 3.1 互通原则

相机与相册是两个**独立安装、独立包名**的应用，不共享进程，通过系统级契约互通：

| 通道 | Android | HarmonyOS |
| --- | --- | --- |
| 媒体数据 | MediaStore（相机写入，相册读取） | PhotoAccessHelper（系统媒体库） |
| 相册 → 相机 | 显式 Intent：`ComponentName("com.lumacraft.camera", "com.lumacraft.camera.CameraActivity")` | `want`：`bundleName: com.lumacraft.camera`, `abilityName: EntryAbility` |
| 相机 → 相册 | `ACTION_VIEW` + 最新照片 `content://` URI | `want` 打开 Gallery + 媒体 URI |
| 新照片通知 | ContentObserver 监听 MediaStore | 媒体库变更监听 / 页面 onPageShow 刷新 |
| 编辑结果 | 保存为新图片（MediaStore，`Pictures/LumaCraft`） | 保存为新资产（PhotoAccessHelper） |

> 不通过私有文件或 AIDL 耦合，保证两应用可独立安装、独立升级。

### 3.2 相机功能（对标飓风相机）

| 能力 | 实现（Android） | 实现（HarmonyOS） |
| --- | --- | --- |
| 预览 | CameraX Preview + 自定义 GLSurfaceView（OES 纹理） | Camera Kit PreviewOutput + XComponent |
| 实时 LUT | GLES 3.0 片段着色器 + 3D LUT 纹理（`sampler3D`），强度混合 | 首版：拍摄后套 LUT；实时预览标记为后续优化（Native/OpenGL） |
| 拍照 | ImageCapture → MediaStore；可后台 CPU 烘焙 LUT 副本 | PhotoOutput → PhotoAccessHelper |
| 录像 | CameraX VideoCapture（Recorder，4K 可选） | Camera Kit VideoOutput（1080p/4K 视设备） |
| 手动曝光 | Camera2Interop：AE OFF + `SENSOR_SENSITIVITY` + `SENSOR_EXPOSURE_TIME` | Camera Kit 会话能力允许时设置；否则自动（TODO 标注） |
| 白平衡 | AWB OFF + `COLOR_CORRECTION_GAINS`（Kelvin 近似换算） | 自动 / 预设 |
| 对焦 | 点击对焦（FocusMetering）+ 手动 `LENS_FOCUS_DISTANCE` | 点击对焦 |
| 防抖 / 陀螺仪（Pro，可选） | Camera2 视频防抖 + SensorManager 陀螺仪/旋转矢量采样，记录 CSV 旁车供 CV 使用 | @ohos.sensor 陀螺仪记录（能力检测）+ 硬件防抖 |
| 曝光辅助 | 直方图（预览降采样统计）、斑马纹（可选）、峰值对焦（边缘检测叠加） | 直方图/峰值后续 |
| 抗闪烁 | `CONTROL_AE_ANTIBANDING_MODE`（AUTO/50Hz/60Hz，能力检测） | 能力检测 |
| Log 模拟/还原 | 平化 profile（降对比/饱和度）预览 + S-Log3/V-Log/LogC 还原 LUT（近似，非真 Log 采集） | 拍摄后还原（与 Android 对齐） |
| 简单模式 / 时间码 | 隐藏 Pro 与高级控件；录制计时叠加 | 部分 |
| 其他 | 网格、水平仪、比例、闪光灯、前后摄、定时、可调照片分辨率 | 网格、前后摄 |

**性能红线**：预览掉帧保护（低端设备降预览分辨率）、GL 线程不阻塞、LUT 纹理复用。

### 3.3 相册功能（自动整理加强）

| 能力 | 实现 |
| --- | --- |
| 时间线 | MediaStore 查询 + 按天分组 + 网格/日期头 |
| 相册页 | 系统相册（bucket）+ 收藏 + 视频 + 回收站 + 智能相册 |
| 智能整理 | 见下方算法清单，结果缓存 JSON，WorkManager 周期 + 手动触发 |
| 一键滤镜 | 3D LUT 预设 + 强度滑杆，保存副本（不覆盖原图） |
| 清理建议 | 重复组、模糊废片、旧截图、大视频，支持批量选择删除 |
| 搜索 | 按日期、类型、收藏、相册名过滤 |
| 查看器 | 手势缩放、滑动切换、分享、收藏、删除、编辑入口 |
| 专业调色 | 曝光/对比度/高光/阴影/白平衡/饱和度/自然饱和度/清晰度/暗角/颗粒 + RGB/亮度曲线 |
| Log 还原 | S-Log3 / V-Log / LogC / HLG → Rec.709 的 LUT 近似还原；支持照片与视频帧 |
| 编辑配方 | 调色 + LUT + Log 配置可保存为 JSON 配方，复用/批量套用 |
| 批量处理 | 多选批量套 LUT/调色/Log 还原，批量导出（尺寸/格式/质量），进度、取消、失败汇总 |
| 批量导出 | JPEG/PNG/WebP，质量与长边限制，输出到 `Pictures/LumaCraft/Batch` |

**自动整理算法（shared 模块，纯 Kotlin，无 GMS）：**

1. **dHash 感知哈希**（9×8 灰度 → 64 bit）检测近重复，Hamming ≤ 5 分组，保留清晰度/分辨率最优。
2. **Laplacian 方差**检测模糊（降采样到 ≤512px，灰度）。
3. **截图识别**：`RELATIVE_PATH` 含 Screenshots / 尺寸与屏幕比例吻合 / 无相机 EXIF。
4. **事件聚类**：相邻照片时间差 ≤ 6h 且 GPS 距离 ≤ 5km 聚为事件；跨天合并为「旅行」候选。
5. **文档/白板识别**：高亮度占比 + 低饱和度启发式。
6. **最佳照片**：同组内清晰度、分辨率、曝光亮度加权。
7. **缓存**：`filesDir/organizer_cache.json`，带版本号与扫描时间。

> 首版不依赖端侧神经网络；接口预留 `MediaClassifier`，后续可接 TFLite/ONNX 模型。

### 3.4 硬件自适应（核心要求）

目标：旗舰机达到飓风相机核心体验，中低端机稳定可用不崩溃。

**能力探测（Android `DeviceCapabilities`）：**

- `INFO_SUPPORTED_HARDWARE_LEVEL`、ISO/快门范围、对焦模式、最小对焦距离、AWB 模式；
- 预览尺寸表、视频能力（1080p/4K）、RAW 能力、HDR/夜景扩展；
- GLES 版本、`memoryClass`、多摄像头列表。

**三档自适应：**

| 档位 | 判定 | 预览 | LUT | 功能 |
| --- | --- | --- | --- | --- |
| A 旗舰 | FULL/LEVEL_3 + GLES 3.x + 大内存 | 1080p/最佳 | GPU 实时 LUT（33³/64³） | Pro 全开、4K、最高像素 |
| B 主流 | FULL/LIMITED + GLES 3.0 | 720p/1080p | GPU 实时 LUT（33³） | Pro 部分项 |
| C 低端 | LEGACY / 无 GLES 3 | 720p | 关闭实时 LUT，拍摄后套用 | 隐藏不支持项 |

**降级与安全：**

- 用例组合失败逐级回退（1080p→720p→默认）；掉帧持续 2s 自动降预览分辨率并提示；
- Pro 控件按能力禁用并说明；相机占用/权限/硬件错误 → 错误页 + 重试；
- Surface/用例在 onPause/旋转/分屏时安全释放重建；
- 多摄切换失败回退主摄；RAW/Log 仅做能力检测，不在首版承诺。

**HarmonyOS：** `getSupportedCameras` + `getSupportedOutputCapability` 判断尺寸与能力；手动参数封装并按 API/设备降级；实时 LUT 首版不承诺。

### 3.5 自动调色 / 美化 / 拍摄信息

**双端定位：**

| 端 | 定位 | 能力 |
| --- | --- | --- |
| 手机 | **建议版** | 分析照片 → 给出 3 个风格建议（含理由/置信度）→ 一键轻度调色；人像柔肤/提亮 |
| Windows | **强化版** | 更多风格、更细参数、元数据感知校正、批量、工作流节点（autograde/beautify） |

**分析特征（端侧，无 GMS）：**

- 直方图分位数（p5/p50/p95）、高光/阴影裁切比例、对比度（标准差）、平均饱和度；
- 色偏（R/G/B 均值 vs 灰）、冷暖倾向、绿/蓝占比；
- 肤色像素占比（YCbCr 阈值）→ 人像场景；
- 读取 EXIF/拍摄元数据：ISO、快门、光圈、焦距、白平衡、EV、闪光灯、机型、镜头、分辨率、方向、GPS、所用 LUT/平化 profile。

**风格库（首版）：** 自然通透、人像柔和、风光鲜艳、美食暖调、夜景增强、电影青橙、胶片、黑白、赛博、复古、暖调、冷调、文档清晰。

**滤镜库（手机重点，电脑强化版）：**

- **24-30 个原创程序化 LUT**，分 8 类：热门、人像、风光、胶片、夜景、美食、黑白、电影、潮流；
- 每款包含：名称、分类、描述、热度（用于"热门"排序）、收藏、缩略图预览；
- 手机相机 LUT 条与相册滤镜页共用同一库；支持收藏与最近使用；
- 支持用户导入 `.cube`（17/32/33/64）；
- **版权策略**：所有内置滤镜由代码生成，不使用 VSCO/醒图等第三方付费预设，不复刻其名称；文档注明"原创近似风格"；电脑版提供 30+ 风格与更细参数。
- 实现：`LutPreset(id, name, category, description, popularity, recipe)`，`recipe` 为色彩变换参数（曲线/通道混合/分离色调/饱和度/对比），启动时生成 33³ LUT 并缓存。

**美化（首版）：** 肤色掩膜 + 平滑（手机轻量盒式模糊混合；电脑用双边/导向滤波）+ 提亮/暖肤；参数可调、可关闭；不改变五官结构，不做换脸。

**局部调色（两端）：** 径向渐变、线性渐变、亮度范围、颜色范围（天空/绿植/肤色）掩膜，带羽化与强度；电脑端可叠加 U²-Net 主体掩膜（可选模型）。编辑时显示掩膜预览，支持**按住对比原图**与**左右分屏对比**；所有参数实时预览（降采样）后全分辨率烘焙。

**专用美化模型（电脑强化版，可选下载，不内置权重）：**

| 模型 | 用途 | 许可证 | 说明 |
| --- | --- | --- | --- |
| Real-ESRGAN x4plus | 超分 | BSD-3-Clause | 已接入 |
| NAFNet Deblur | 去模糊 | MIT | ONNX（SachaDee 转换） |
| GFPGAN v1.4 / GPEN-BFR-512 | 人脸修复/增强 | Apache-2.0（上游含 NVIDIA/DFDNet 组件，注意非商用条款） | 可选，不随仓库分发权重 |
| U²-Net | 主体分割（局部调色掩膜） | Apache-2.0（原始仓库） | 可选 |
| LaMa | 物体消除/修复 | Apache-2.0（原始仓库） | 二期，可选 |

> 所有模型按需下载、SHA256 校验、显示许可证；不内置 CodeFormer（非商用）。手机上不跑重型模型，使用轻量启发式与掩膜，保证流畅。

**拍摄信息记录：**

- 相机拍摄时：把 Camera2/CameraX 的 ISO、快门、WB 增益、焦距、变焦、闪光、对焦距离等写入 **EXIF UserComment 的紧凑 JSON**（`LC_META:{...}`），同时保留标准 EXIF；
- 相册/Windows 读取 EXIF + UserComment，作为自动调色的先验（如高 ISO → 降噪/提亮策略，低快门 → 锐化谨慎）；
- 导出时附带 `.meta.json` 旁车供 CV/复现；鸿蒙端因系统媒体库限制，首版写应用沙箱并支持分享导出。

**手机「小 AI」边界：** 端侧智能分析（直方图/色偏/肤色/EXIF）+ 可选轻量模型接口（TFLite/ONNX，模型可替换、离线运行）；首版不内置神经网络权重，UI 标注"端侧智能分析"，不宣称大模型。电脑强化版可接 ONNX 风格/美学模型（CUDA）并做批量与工作流编排。

> 自动调色为**启发式分析 + 预设参数 + 可选模型**，不是训练好的美学大模型；文案不得宣称"AI 大模型自动调色"。后续可接端侧美学模型/云端 MaaS。

---

## 4. Android 技术方案

| 项 | 选型 |
| --- | --- |
| 语言 | Kotlin 1.9.22 |
| 构建 | Gradle 8.2 + AGP 8.2.2（JDK 17） |
| SDK | compileSdk 34 · minSdk 26 · targetSdk 34 |
| UI | XML + Material Components（不使用 Compose，降低依赖） |
| 相机 | CameraX 1.3.1（core/camera2/lifecycle/view）+ Camera2Interop |
| 传感器 | SensorManager（陀螺仪/旋转矢量，时间戳对齐）；HIGH_SAMPLING_RATE_SENSORS（API 31+） |
| 图片加载 | Coil 2.5.0 |
| 异步 | Kotlin Coroutines |
| 后台 | WorkManager 2.9.0 |
| 测试 | JUnit 4（LUT 解析/插值、dHash、聚类为纯 JVM 逻辑） |
| 无 GMS | 不引入 ML Kit / Google Play Services |

**包结构：**

```
com.lumacraft.shared
├── lut/        Lut3D, CubeParser, LutPresets, LutRepository, LutRenderer(CPU)
├── organize/   PerceptualHash, BlurDetector, MediaClassifier, EventClusterer,
│               DuplicateFinder, AutoOrganizer, OrganizeModels
├── media/      MediaStoreRepository, ExifUtils, MediaPermissions
├── edits/      EditSidecar (JSON)
└── interop/    InteropContract (包名/Activity 常量)

com.lumacraft.camera
├── CameraActivity, CameraEngine, ManualControls
├── gl/ GlLutPreviewView, LutShaderProgram, LutTexture
├── capture/ PhotoCapture, VideoCapture
└── ui/ ProPanel, LutStripAdapter

com.lumacraft.gallery
├── GalleryActivity (BottomNavigation: 照片/相册/整理)
├── photos/ PhotosFragment, TimelineAdapter
├── albums/ AlbumsFragment, AlbumDetailActivity
├── viewer/ PhotoViewerActivity
├── editor/ EditorActivity, LutPreviewAdapter
├── organize/ OrganizerFragment, CleanupAdapter
└── data/ GalleryViewModel, MediaObserver
```

---

## 5. HarmonyOS 技术方案

| 项 | 选型 |
| --- | --- |
| 语言 / UI | ArkTS + ArkUI（声明式） |
| 工程 | 两个独立 DevEco 工程，bundleName 分别为 `com.lumacraft.camera` / `com.lumacraft.gallery` |
| 相机 | Camera Kit（@ohos.multimedia.camera）+ XComponent |
| 媒体库 | PhotoAccessHelper（@ohos.file.photoAccessHelper）+ Media Library Kit |
| 图片处理 | @ohos.multimedia.image（PixelMap） |
| 权限 | `ohos.permission.CAMERA`、`ohos.permission.MICROPHONE`、`ohos.permission.READ_IMAGEVIDEO`、`ohos.permission.GYROSCOPE`、`ohos.permission.ACCELEROMETER`（用户授权） |

**关键约束与已知限制（写进代码注释与 README）：**

- HarmonyOS 同一 bundleName 在桌面只显示一个入口图标，因此必须拆成两个工程才能得到两个 App；
- 相机实时 LUT 预览需 Native/GL 能力，首版在拍摄后烘焙 LUT，实时预览列为后续优化项；
- 手动 ISO/快门 API 随 API 版本与设备能力差异较大，封装 `CameraManualController` 并做能力检测；
- 相册查询统一走 `PhotoAccessHelper.getAssets`，URI 直接交给 `fs.open`，不转沙箱路径。

---

## 6. Windows 技术方案（免 Python）

| 项 | 选型 |
| --- | --- |
| 语言 / 运行时 | C# / .NET（WPF） |
| 图形 | SkiaSharp（MIT）负责解码/编码/缩放/预览 |
| 推理 | Microsoft.ML.OnnxRuntime.Gpu（CUDA EP，CPU 回退） |
| 模型 | Real-ESRGAN x4plus ONNX（BSD-3）为首个内置模型；模型目录可扩展 |
| 工作流 | 自研 JSON DAG 引擎（节点注册表 + 拓扑排序 + 取消/进度） |
| 配置 | `%LOCALAPPDATA%/LumaCraft/` 存模型、日志、设置 |
| 无 Python | 全链路 C#，模型为 ONNX，避免任何 Python 运行时 |

### 6.1 动态工作流模型

```json
{
  "name": "快速增强",
  "description": "2x 超分 + 胶片 LUT + 锐化",
  "nodes": [
    { "id": "load",    "type": "load",    "params": {} },
    { "id": "upscale", "type": "upscale", "params": { "model": "realesrgan-x4plus", "scale": 2, "tileSize": 256, "tileOverlap": 16 } },
    { "id": "lut",     "type": "lut",     "params": { "lut": "film.cube", "strength": 0.8 } },
    { "id": "save",    "type": "save",    "params": { "format": "png", "suffix": "_enhanced" } }
  ],
  "edges": [["load", "upscale"], ["upscale", "lut"], ["lut", "save"]]
}
```

**节点类型（首版）：** `load` · `resize` · `splitTiles`/`mergeTiles`（内部） · `upscale` · `lut` · `sharpen` · `save`。
**扩展点：** `NodeRegistry.Register("denoise", factory)`，后续可接 GFPGAN/NAFNet 等 ONNX 模型。
**动态性：** UI 可增删节点、改参数、调顺序；引擎执行前做 DSL 校验；工作流引用缺失模型时自动触发下载。

### 6.2 模型自动下载

- `models/catalog.json`：`id / displayName / fileName / url / sha256 / sizeBytes / license / description`；
- 下载器：HttpClient + Range 断点续传 + 进度事件 + SHA256 校验 + `.part` 临时文件；
- 目标目录：`%LOCALAPPDATA%/LumaCraft/models`；
- 支持本地导入 ONNX；许可证在 UI 中展示（Real-ESRGAN: BSD-3-Clause）。

### 6.3 桌面 UI（精美可视化）

**布局：** 左侧图片库 / 拖拽导入；中间前后对比预览；右侧工作流画布；底部 CUDA/CPU 状态、模型状态、进度条；菜单：批量处理、导出、剪映目录导入（导出 + 打开目录 + 复制路径，不注入剪映进程）。

**视觉与交互要求（必须实现）：**

- **深色主题**：深灰背景（#0F1115 系）+ 品牌渐变强调色（青→紫），圆角卡片、细边框、柔和阴影；高 DPI 自适应；Segoe MDL2 Assets 系统图标（不引入图标字体依赖）。
- **可视化工作流画布**：节点以卡片形式呈现（图标、名称、参数摘要、状态），支持拖动、选中高亮、缩放/平移、贝塞尔曲线连线；运行中当前节点显示脉冲/进度动画；非法连接即时标红。
- **前后对比**：可拖动分割线滑块，左原图右效果图；缩放/适应窗口；处理前后缩略图切换。
- **模型管理**：卡片式列表（名称、大小、许可证、安装状态），下载时环形进度与速度；已安装显示校验状态。
- **反馈**：操作有过渡动画（150-250ms）、空状态插画（XAML 矢量绘制）、错误用非阻塞横幅 + 可展开详情；日志面板等宽字体、可复制。
- **可访问性**：键盘快捷键（打开/运行/取消/对比）、焦点可见、最小窗口 1100×700 下布局不破。

**实现约束：** 不引入重型 UI 框架；用 WPF 原生 Style/ControlTemplate 手写主题；画布用 Canvas + `Thumb`/鼠标事件 + `Path` 贝塞尔；动画用 `Storyboard`；图形预览用 SkiaSharp → `WriteableBitmap`。

**主题自定义（电脑强化版）：**

- 预设主题：深色、浅色、跟随系统、青橙、胶片暖、冷夜；
- 自定义强调色（色轮/HEX）、圆角、字体大小；
- **照片背景主题**：可选择任意照片作为窗口背景，调节不透明度（0-100%）、模糊、暗化遮罩，保证控件可读；
- 设置持久化到 `%LOCALAPPDATA%/LumaCraft/settings.json`，启动即时应用；
- 手机端提供深色/浅色/跟随系统 + 强调色（不含照片背景，保证性能）。

### 6.4 FFmpeg 计算机视觉工具箱

面向前沿 CV 项目，把手机素材自动转换成训练/推理常用格式：

| 能力 | 说明 |
| --- | --- |
| 视频 → 帧序列 | 可设 fps、起止时间、输出尺寸、PNG/JPG |
| 视频转码 | MP4 / MKV / AVI / WebM，H.264/H.265 可选 |
| 图片格式转换 | PNG / JPG / WebP / TIFF / BMP，批量缩放 |
| 元数据导出 | 文件名、尺寸、EXIF 拍摄时间/GPS/设备 → CSV |
| 数据集目录 | `images/` + `metadata.csv`，预留 YOLO/COCO 目录骨架 |
| 批量队列 | 多任务排队、进度、取消、失败重试 |

**实现与合规：**

- FFmpeg 以**独立进程**调用（不经 shell 拼接，参数列表白名单），避免 GPL/LGPL 传染；优先 LGPL 构建；
- 自动定位：配置路径 → PATH → `%LOCALAPPDATA%/LumaCraft/tools/ffmpeg/ffmpeg.exe`；缺失时提供下载/选择指引（可选自动下载并校验）；
- 超时、取消、进度解析（`-progress pipe:1`）、日志留存；输入输出路径校验，不覆盖源文件；
- 全部 C#，无 Python 依赖。

### 6.5 自动调色 / 美化（强化版）

- `AutoGrade/Analyzer.cs`：直方图分位、裁切、对比度、饱和度、色偏、肤色占比、绿蓝占比；结合 EXIF（ISO/快门/WB/EV/镜头）给出风格建议与置信度；
- `AutoGrade/StyleLibrary.cs`：13+ 风格预设（JSON 可扩展），每个风格 = 基础调色 + 曲线 + LUT + 强度；
- `Workflow/Nodes/AutoGradeNode.cs`：模式 `auto`（取最高分建议）或指定风格；参数含强度、是否用元数据校正；
- `Workflow/Nodes/BeautifyNode.cs`：肤色掩膜 + 双边/导向滤波平滑 + 提亮/暖肤，参数可调；
- `Imaging/MetadataReader.cs`：MetadataExtractor（Apache-2.0）读取 EXIF/XMP/UserComment；解析 `LC_META` JSON；
- UI：风格卡片（缩略预览 + 置信度 + 理由）、自动调色按钮、批量自动调色、元数据面板；与现有精美主题一致；
- 与手机差异：更多风格与细参数、批量、工作流编排、元数据感知（高 ISO 降噪、低快门防抖提醒）。

---

## 7. 云后端（华为云 · 真实关联 RDS / Redis）

大赛任务明确要求「关联 RDS、Redis 等华为云服务并快速开通创建」。后端必须**真实接入**，不是接口占位：

| 组件 | 用途 | 实现 |
| --- | --- | --- |
| ECS + Docker | 运行 Node.js API | `server/Dockerfile`、docker-compose（本地同时拉起 MySQL/Redis） |
| RDS for MySQL | 项目/素材/用户元数据 | `mysql2/promise` 连接池；`deploy/schema.sql` 建表；启动迁移；连接重试 |
| DCS Redis | 会话、热点缓存、频率限制 | `ioredis`；项目列表缓存、健康探测；TTL 与失效策略 |
| OBS | 原图/成片存储 | `@huaweicloud/huaweicloud-sdk-js-obs` 适配层；未配置时本地磁盘（仅开发） |
| ModelArts / MaaS | 云端 AI 推理 | HTTP 适配层；未配置 Key 时返回明确的 503（不伪造结果） |
| CodeArts | 部署与 Skills | 文档化：用 CodeArts 代码智能体 + Skills 一键开通 RDS/Redis、部署 ECS |

**配置（环境变量）：**

```
PORT=8080
MYSQL_HOST / MYSQL_PORT / MYSQL_USER / MYSQL_PASSWORD / MYSQL_DATABASE
REDIS_HOST / REDIS_PORT / REDIS_PASSWORD / REDIS_DB
OBS_AK / OBS_SK / OBS_ENDPOINT / OBS_BUCKET
MAAS_API_URL / MAAS_API_KEY
ALLOW_MEMORY_FALLBACK=false   # 仅本地开发允许降级；生产必须为 false
```

**高鲁棒性要求：**

- 数据库/Redis 连接失败：指数退避重试 + 明确日志；`ALLOW_MEMORY_FALLBACK=false` 时健康检查返回 503，不静默吞错；
- 所有查询参数化，杜绝 SQL 注入；请求体大小限制与字段校验；
- 每个下游调用设置超时与取消；失败不拖垮进程；
- 优雅停机：停止接新请求 → 关闭 HTTP → 关闭连接池/Redis；
- 结构化日志（requestId、耗时、状态码）；错误统一 `{ code, message, requestId }`；
- 健康检查分项返回 MySQL / Redis / OBS / MaaS 状态。

**API 草案：**

```
GET    /health                       # 分项依赖状态
GET    /api/v1/projects              # 列表（Redis 缓存）
POST   /api/v1/projects              # 创建（MySQL 持久化）
GET    /api/v1/projects/:id
POST   /api/v1/assets/presign        # OBS 预签名上传
POST   /api/v1/ai/grade              # 风格推荐/调色建议（MaaS 适配）
GET    /api/v1/workflows             # 桌面端工作流分发（后续）
```

**CodeArts 交付物：** `server/DEPLOY-HUAWEI-CLOUD.md` 给出在 CodeArts 中开通 RDS/Redis、配置安全组、部署 ECS 的步骤与截图占位。

---

## 8. 数据与格式约定

### 8.1 LUT `.cube`

- 支持 `LUT_3D_SIZE 17/32/33/64`，`DOMAIN_MIN/MAX` 默认 0/1；
- 解析为 `FloatArray`（RGB 交错），CPU 三线性插值，GPU 绑定 3D 纹理；
- 预设 LUT 由代码生成（Identity、胶片、青橙、黑白、日落、冷调），不依赖二进制资源。

### 8.2 编辑旁车（可选）

```json
{ "version": 1, "lut": "film", "strength": 0.8, "exposure": 0.2, "contrast": 1.05 }
```

首版相册编辑采用「烘焙副本」；旁车结构预留非破坏性编辑。

### 8.3 拍摄元数据（CaptureMetadata / LC_META）

相机拍摄后写入 EXIF UserComment，格式为 `LC_META:{JSON}`；导出时另存 `.meta.json`。

```json
{
  "version": 1,
  "capturedAt": 1764547200000,
  "device": "HUAWEI Mate 80 Pro",
  "lens": "wide",
  "iso": 320,
  "shutterNs": 8333333,
  "aperture": 1.8,
  "focalLengthMm": 5.4,
  "zoomRatio": 1.0,
  "whiteBalanceKelvin": 5200,
  "exposureCompensation": 0.0,
  "flash": false,
  "focusDistance": 2.3,
  "width": 4080,
  "height": 3060,
  "orientation": 90,
  "gps": { "lat": 30.2741, "lon": 120.1551 },
  "lut": "film-kodak-gold",
  "flatProfile": false,
  "gyroCsv": "IMG_20261201_183000.gyro.csv",
  "app": "LumaCamera 1.0"
}
```

- 读取端：相册/Windows 解析 EXIF + `LC_META`，用于自动调色先验与信息展示；
- 容错：JSON 损坏、字段缺失、版本不识别 → 退回标准 EXIF；写入失败不影响成片；
- 鸿蒙：媒体库写入 EXIF 受限时写应用沙箱旁车，支持分享导出。

### 8.4 组织缓存

```json
{
  "version": 1,
  "scannedAt": 1764547200000,
  "smartAlbums": [{ "id": "screenshots", "title": "截图", "mediaIds": [1, 2] }],
  "duplicateGroups": [[3, 4, 5]],
  "cleanup": [{ "mediaId": 9, "reason": "blurry", "score": 12.3 }]
}
```

---

## 9. 安全与隐私

- 所有智能整理默认在端侧完成，不上传原图；
- 云端同步为可选能力，需显式开启；
- 模型下载校验 SHA256，来源为可审计的开源仓库；
- 第三方模型许可证在目录与 UI 中明示；核心代码原创，避免 GPL 传染；
- Windows 应用不注入剪映进程，仅做文件系统级衔接。

---

## 10. 性能与流畅性

**移动端：**

- 列表使用 RecyclerView/Grid + Coil + 分页/分批加载；缩略图按目标尺寸采样解码，禁止主线程做 IO/解码；
- 大图编辑用降采样预览 + 全分辨率后台烘焙；分块处理、可取消；
- 直方图/自动分析低频采样（每 N 帧/仅编辑时），不阻塞预览；
- LUT 纹理复用、GL 资源及时释放；低端机自动降预览分辨率；
- 页面懒加载：相册/整理页首次进入才扫描；WorkManager 后台整理；
- 启动与滚动做 StrictMode/基准测试；内存缓存有上限。

**Windows：**

- 列表虚拟化、缩略图懒加载、异步加载；预览降采样，参数变更防抖（150ms）；
- 模型会话缓存复用；分块推理；取消与进度；日志/队列有界；
- 主题切换即时应用，不重建整个视图树；照片背景只做一次模糊缓存。

**指标与测试：** 相机预览目标 ≥30fps（低端降级 ≥24fps）；相册滚动无明显掉帧；冷启动可感知但不卡死；单元测试 + 模拟器/真机冒烟。

---

## 11. 构建与验证

| 组件 | 命令 | 环境 |
| --- | --- | --- |
| Android | `cd android && ./gradlew :shared:test :app-camera:assembleDebug :app-gallery:assembleDebug` | JDK 17 + Android SDK 34（项目内 `.buildtools/jdk17`） |
| Windows | `cd windows && dotnet build LumaCraft.sln` | .NET 11 SDK |
| 后端 | `cd server && npm install && node --check src/index.js` | Node 24 |
| HarmonyOS | DevEco Studio 打开 `harmony/LumaCamera`、`harmony/LumaGallery` | DevEco Studio 5+ / API 12+ |

---

## 12. 已知限制与后续路线

1. HarmonyOS 实时 LUT 预览需 Native 渲染，首版为拍摄后应用；
2. Android 端手动白平衡为近似 Kelvin→增益换算，需真机标定；
3. 自动整理首版为启发式算法，后续接入端侧模型（场景/人脸/语义）；
4. 模型链首版仅 Real-ESRGAN，后续扩展 GFPGAN/NAFNet（注意许可证）；
5. 桌面端局域网/蓝牙收发为后续版本，首版通过文件导入；
6. 云端 AI 首版为接口占位，需申请华为云资源后接入 ModelArts/MaaS。
