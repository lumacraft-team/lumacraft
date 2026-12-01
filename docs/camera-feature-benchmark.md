# 相机功能对标：飓风相机（StormCam）

> 依据：App Store 官方介绍、v1.4.x / v1.8.x / v2.0.x 更新记录、实测文章（2026-12）。
> 目标：Android / HarmonyOS 首版尽量对齐「拍摄类」核心能力，设备相关能力诚实标注。

---

## 1. 飓风相机功能清单（v2.x）

### 色彩与曝光
- Apple Log / Log 视频录制 + **实时 LUT 预览**（11+ 内置 LUT，含 Kodak 2383）；
- 标准色彩空间影调（非 Log 机型可用）；
- HDR LUT / P3 色域；
- 手动 ISO、快门、白平衡（含色调 tint）、曝光补偿；
- ISO/快门单独锁定（半自动曝光）；
- **曝光参考**：直方图 + 波形图；
- 抗闪烁（50Hz/60Hz）；
- 可变光圈（新机型）。

### 对焦与构图
- 手动对焦；
- **峰值对焦**（v1.4.2+）；
- 人脸识别追踪对焦；
- 水平仪、网格；
- OpenGate（全传感器比例）；
- 前后摄、前置镜像、沉浸式背景。

### 视频与防抖
- 4K（含 4K120，设备相关）、防抖档位（电影级/极致）；
- 时间码；
- 音频电平表、麦克风输入按钮；
- 动态照片 / Log Live Photo；
- 一键分享、批量导出。

### 拍照与媒体
- 48MP sRGB 照片、ProRAW / ProRes（Apple 设备）；
- 拍照模块与 Log 实况分离；
- 可调照片分辨率；
- 相册回收站、倒计时、照片库预览/导出标准 LUT。

### 其他
- 简单模式、二维码扫描器、iPad/iPhone Duo 双屏预览。

---

## 2. 我们的对标矩阵（Android / HarmonyOS）

图例：✅ 首版实现　🟡 部分/设备相关　⏳ 后续　❌ 不适用

| 能力 | 飓风相机 | Android 首版 | HarmonyOS 首版 | 实现路径 |
| --- | --- | --- | --- | --- |
| 实时 LUT 预览 | ✅ | ✅ | ⏳（拍摄后套用） | GLES3 sampler3D；鸿蒙 Native 后续 |
| 手动 ISO/快门/WB/对焦 | ✅ | ✅（按设备） | 🟡（能力相关） | Camera2Interop / Camera Kit |
| 曝光补偿 / 半自动锁定 | ✅ | ✅ | 🟡 | CameraX ExposureState / 锁定 |
| 峰值对焦 | ✅ | ✅（补充实现） | ⏳ | GL 边缘检测叠加（Sobel/Laplacian） |
| 直方图 | ✅ | ✅（补充实现） | ⏳ | 预览帧降采样统计 + 叠加视图 |
| 波形图 | ✅ | ⏳ | ⏳ | 亮度列波形，性能优化后 |
| 斑马纹 | 未确认 | ✅（可选） | ⏳ | 高亮阈值叠加 |
| 水平仪 / 网格 | ✅ | ✅ | ✅/🟡 | 传感器方向 / 简单 UI |
| 抗闪烁 50/60Hz | ✅ | ✅（补充实现） | 🟡 | CONTROL_AE_ANTIBANDING_MODE |
| 防抖档位 | ✅ | ✅（硬件防抖 + 陀螺仪记录） | 🟡（硬件能力） | Camera2 视频防抖 / 能力检测 |
| 陀螺仪数据记录 | —（未见） | ✅（差异化） | ✅（补充） | SensorManager / @ohos.sensor → CSV |
| 时间码 | ✅ | ✅（补充实现） | 🟡 | 录制计时 + 元数据 |
| 简单模式 | ✅ | ✅（补充实现） | 🟡 | 隐藏 Pro/高级 UI |
| 48MP | ✅ | 🟡（设备支持时） | 🟡 | ImageCapture 最大分辨率 |
| 可调照片分辨率 | ✅ | ✅（补充实现） | 🟡 | 从支持尺寸中选择 |
| 4K 视频 | ✅ | 🟡（设备支持时） | 🟡 | Recorder / VideoOutput |
| OpenGate | ✅ | ⏳ | ⏳ | 全传感器流配置，设备差异大 |
| Log 视频 | ✅（Apple Log） | ⏳ | ⏳ | 依赖厂商 Log 能力，Android 无统一 API |
| ProRAW/ProRes | ✅ | ❌ | ❌ | Apple 专有；Android 可做 RAW/DNG 后续 |
| 动态照片 | ✅ | ⏳ | 🟡 | Motion Photo 格式，后续 |
| 音频电平表 | ✅ | ⏳ | ⏳ | AudioRecord 与录制用例冲突，后续 |
| 人脸追踪对焦 | ✅ | ⏳ | ⏳ | 无 GMS，需端侧模型/系统能力 |
| 二维码扫描 | ✅ | ⏳ | ⏳ | 非核心拍摄能力 |
| P3 / HDR | ✅ | 🟡 | 🟡 | 首版 sRGB，后续色彩管理 |
| 相册回收站 | ✅ | ✅ | 🟡 | MediaStore trash / 系统媒体库 |
| 批量导出 | ✅ | ⏳ | ⏳ | 相册批量操作后续 |

---

## 3. 首版取舍结论

**首版必须对齐（拍摄核心）：** 实时 LUT、手动参数、峰值对焦、直方图、水平仪、网格、抗闪烁、硬件防抖、陀螺仪记录、时间码、简单模式。

**明确后续：** Log/RAW、波形图、音频表、人脸追踪、OpenGate、动态照片、P3/HDR、二维码。

**差异化（飓风相机没有的）：**
- 陀螺仪数据 CSV 导出，服务计算机视觉项目；
- 双端（Android + HarmonyOS）覆盖；
- 与智能相册、Windows CUDA 工作流、华为云打通。

---

## 4. 实现要点

### 峰值对焦
- 在 LUT 着色器后追加边缘检测 pass（对亮度做 Sobel/Laplacian），阈值可调，洋红/白色高亮；
- 仅预览叠加，不影响成片；可开关；低端机降低检测分辨率。

### 直方图 / 斑马纹
- 每 N 帧对预览做降采样（如 128×128）`glReadPixels`，统计亮度/RGB 分布；
- 直方图用自定义 View 绘制；斑马纹在着色器中按亮度阈值叠加斜线/高亮；
- 统计与绘制在独立线程/低频率，避免掉帧。

### 抗闪烁
- `CaptureRequest.CONTROL_AE_ANTIBANDING_MODE`：AUTO / 50HZ / 60HZ，通过 Camera2Interop 写入；设备不支持时隐藏选项。

### 防抖与陀螺仪
- 硬件视频防抖：`CONTROL_VIDEO_STABILIZATION_MODE` 能力检测；
- 陀螺仪：`SensorManager` 采样 TYPE_GYROSCOPE + TYPE_ROTATION_VECTOR，写 CSV（t_ns, gx, gy, gz, qx, qy, qz, qw）；
- 高频采样在 API 31+ 声明 `HIGH_SAMPLING_RATE_SENSORS`；无传感器/权限拒绝时隐藏并降级；
- CSV 与媒体文件同名映射，保存在应用外部目录，提供分享/导出。

### 简单模式
- 一键隐藏 Pro 面板、LUT 高级参数、峰值/直方图，只保留快门、模式、相册入口。

### 时间码
- 录制开始计时，叠加显示；写入视频旁车元数据（后续封装）。

---

## 5. 参考来源

- [App Store：飓风相机 - 实时电影感拍摄](https://apps.apple.com/hk/app/%E9%A3%93%E9%A3%8E%E7%9B%B8%E6%9C%BA-%E5%AE%9E%E6%97%B6%E7%94%B5%E5%BD%B1%E6%84%9F%E6%8B%8D%E6%91%84/id6749835845)
- [App Store：StormCam - Cinematic Log Video](https://apps.apple.com/eg/app/stormcam-cinematic-log-video/id6749835845)
- [搜狐：飓风相机半年后再体验（Log+ProRAW+防抖）](https://m.sohu.com/a/1003980739_121491170/)
- [少数派派评](https://ios.sspai.com/post/103717)
- [爱范儿：飓风相机上线公测](https://www.ifanr.com/digest/1642424)
