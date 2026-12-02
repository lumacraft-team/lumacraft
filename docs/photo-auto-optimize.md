# 手机拍照本地自动优化（算法设计与改动清单）

> 目标：拍照后在本机生成一张优化副本，原图永久保留。优化不是“堆滤镜”，而是按相机内参、拍摄参数和 EXIF 做一条可解释的处理链。
> 版本：v1.1.x 设计稿；Android 先实现，HarmonyOS 按可得参数降级对齐。

## 1. 原则

1. **原图只读**：所有优化写入 `_AUTO` 副本；原图、EXIF、GPS 不被改写。
2. **参数缺失可降级**：任何内参/EXIF 缺失都跳过对应阶段并记录原因，不能崩溃/黑屏。
3. **不做虚假承诺**：手机无 RAW/Log 时不做“恢复真实动态范围”；只在 8-bit 素材上做高光保护与色调映射。
4. **可验证**：每个阶段有独立单元测试 + 前后对比样例；文档记录数据来源。
5. **性能预算**：默认最长边 ≤ 4096 px；可取消；失败保留原图。

## 2. 参数来源

| 参数 | Android 来源 | HarmonyOS 来源 | 缺失回退 |
| --- | --- | --- | --- |
| 焦距（物理） | Camera2 `LENS_INFO_AVAILABLE_FOCAL_LENGTHS` / `LENS_INTRINSIC_CALIBRATION` | EXIF `FocalLength` | 用 EXIF；仍缺失则跳过畸变 |
| 35mm 等效焦距 | `focalLength / sensorDiagonal * 43.27` | EXIF `FocalLengthIn35mmFilm` | 用物理焦距与传感器尺寸估算 |
| 传感器尺寸 | `SENSOR_INFO_PHYSICAL_SIZE` | EXIF `FocalPlaneX/YResolution` + 尺寸（部分机型） | 跳过 MTF/等效焦距精算 |
| 主点/焦距像素 | `LENS_INTRINSIC_CALIBRATION` (fx,fy,cx,cy,skew) | 无公开 API | 跳过畸变校正 |
| 畸变系数 | `LENS_DISTORTION` (k1,k2,k3,p1,p2) | 无公开 API | 跳过畸变校正 |
| 光圈 | `LENS_INFO_AVAILABLE_APERTURES` / EXIF `FNumber` | EXIF `FNumber` | 用 f/1.8 默认，降低锐化强度 |
| 最近对焦距离 | `LENS_INFO_MINIMUM_FOCUS_DISTANCE` | 无公开 API | 跳过景深相关调整 |
| ISO | `SENSOR_SENSITIVITY` / EXIF `ISOSpeedRatings` | EXIF `ISOSpeedRatings` | 用 100，按低噪声处理 |
| 快门 | `SENSOR_EXPOSURE_TIME` / EXIF `ExposureTime` | EXIF `ExposureTime` | 用 1/60s |
| 曝光补偿 | `CONTROL_AE_EXPOSURE_COMPENSATION` / EXIF `ExposureBiasValue` | EXIF `ExposureBiasValue` | 0 EV |
| 白平衡色温/色调 | 手动 WB Kelvin；`COLOR_CORRECTION_GAINS`（若可用） | EXIF `WhiteBalance`/厂商白平衡标签 | 灰世界 + 肤色约束 |
| 闪光 | `FLASH_STATE` / EXIF `Flash` | EXIF `Flash` | false |
| 场景模式 | `CONTROL_SCENE_MODE` / EXIF `SceneCaptureType` | EXIF `SceneCaptureType` | 标准 |
| 对焦距离 | `LENS_FOCUS_DISTANCE` / EXIF `SubjectDistance` | EXIF `SubjectDistance` | 跳过 |
| 横滚角 | 拍摄瞬间加速度计重力方向（`CameraOverlayView`，自动优化开启即采样，与水平仪显示解耦） | 拍摄窗口 `CaptureRollProbe`（加速度计） | 跳过透视校正 |
| 全部 EXIF | `android.media.ExifInterface` 全标签读取 | `image.ImageSource.getImageProperty` | 只使用可用字段；未知/厂商私有标签保留在元数据，不强行解释 |

> 说明：“读取全部 EXIF”指读取系统 API 暴露的全部标签并保存在元数据/副本中；像素算法只使用其中可解释、可信的字段（ISO/快门/光圈/WB/闪光/场景/焦距等）。厂商私有标签不会被猜测为物理参数。

## 3. 算法链（固定顺序）

### 3.1 镜头畸变校正（按内参）

对每个输出像素 `(u,v)`：
1. 用内参把像素归一化：`x=(u-cx)/fx`，`y=(v-cy)/fy`；
2. 径向：`r²=x²+y²`，`radial = 1 + k1 r² + k2 r⁴ + k3 r⁶`；
3. 切向：`x' = x*radial + 2 p1 x y + p2(r²+2x²)`，`y' = y*radial + p1(r²+2y²) + 2 p2 x y`；
4. 反投影回像素：`u'=fx*x'+cx`，`v'=fy*y'+cy`；
5. 双线性采样；边界外返回黑/镜像边缘（默认黑色，避免拉丝）。
- 只有 `|k1|+|k2|+|p1|+|p2| > 1e-4` 且内参与图像尺寸可信时执行。
- 校正后按有效区域裁剪/缩放，避免黑边；裁剪比例记录到元数据。

### 3.2 噪声模型 → 自适应降噪

- 噪声标准差近似：`sigma = sqrt(max(0, a * ISO/100 * (shutter/ (1/60)) + b))`，a/b 由机型标定，默认 `a=1.2, b=0.8`（8-bit 归一化）。
- 降噪强度：`strength = clamp(0.15 + 0.55 * normalizedSigma, 0, 0.9)`；ISO ≤ 200 且快门 ≤ 1/30s 时降低强度，保护细节。
- 使用 3×3/5×5 边缘感知双边滤波（或引导滤波）：只对低梯度区域平滑，肤色/文字边缘保护。
- 不在预览/缩略图上执行；全尺寸副本按最长边 4096 限制。

### 3.3 色调映射（按曝光/DR，保留高光）

- 在线性化空间（sRGB 去 gamma）计算亮度；
- 曝光补偿：`ev = exposureCompensation + 0.15 * log2(max(1, ISO/100))`（高 ISO 轻微提亮，限 ±1 EV）；
- 高光保护：估计 98% 分位亮度 `p98`，若接近 1 则先压缩高光：`x' = x / (1 + highlightCompression * x)`；
- 胶片肩部：`y = x / (1 + x)` 归一化或 Hable/Uncharted 2 曲线；保留中间调对比，不硬切；
- 不做“HDR 合成”，不声称恢复已裁切的高光。

### 3.4 白平衡校正（色温/色调，肤色约束）

- 优先使用 `COLOR_CORRECTION_GAINS`（若可得）转换到 RGB 增益；
- 否则用 Kelvin→RGB 近似 + 灰世界估计：`gainR/gainB` 限制在 0.75–1.35，避免过校正；
- 肤色保护：YCbCr 肤色掩膜内把增益向 1 收缩 50%，防止“橙脸/灰脸”；
- 闪光场景降低暖色增益；水下/极端色偏只做轻度校正。

### 3.5 锐化（按镜头 MTF/光圈，避免过冲）

> 手机厂商通常不公开逐镜头 MTF 曲线；这里用“光圈 + ISO 的 MTF 启发式”，不是实测 MTF 反卷积。缺失光圈/ISO 时用保守默认值。

- 基础半径 `r = 0.8 + 0.2 * max(0, f/2.8 - 1)` px（小光圈略大）；
- 强度 `amount = clamp(0.35 + 0.25*(f/1.8 - 1) - 0.15*log2(ISO/100), 0.1, 0.9)`；
- 3×3 反锐化 + 过冲限幅（clamp 到邻域 min/max 的 ±8%）；高 ISO 降低强度，避免放大噪声；
- 不对已压缩的强边缘重复锐化。

### 3.6 透视/水平校正（陀螺仪）

- 取拍摄瞬间的加速度计重力方向（Android 与水平仪共用同一传感器快照，但自动优化开启即采样，不要求显示水平仪；Harmony 在拍摄窗口内单独采样）；
- 仅当 `|roll| ≤ 5°` 时旋转校正；超过 5° 提示“建议重拍”，不强行拉直；
- 旋转后按最大内接矩形裁剪，避免黑角；
- 不做消失点/梯形校正（没有建筑双 vanishing point 检测），避免虚假宣传。

### 3.7 输出与元数据

- 生成 `原名_AUTO.jpg`（或 `_OPT`），质量 95，原图不变；
- 在副本 EXIF UserComment/旁车写入：`autoOptimized=true`、使用的参数快照、跳过的阶段与原因、处理耗时；
- 失败/取消：保留原图，Toast/状态说明，不产生半成品。

## 4. Android 改动清单

| 文件 | 改动 |
| --- | --- |
| `android/app-camera/.../capture/CaptureMetadata.kt` | 增加内参/畸变/传感器/35mm/主点/WB 增益/场景模式/对焦距离/优化标记字段；JSON 保持向后兼容 |
| `android/app-camera/.../capture/ExifUtils`（shared） | 扩展 `ExifMetadata`：全部可用 EXIF 标签、白平衡、闪光、场景、曝光补偿、35mm、镜头型号 |
| `android/app-camera/.../CameraEngine.kt` | 从 `Camera2CameraInfo.from(camera.cameraInfo)` 读取 `LENS_INTRINSIC_CALIBRATION`/`LENS_DISTORTION`/`SENSOR_INFO_PHYSICAL_SIZE`/`LENS_INFO_*`；写入 CaptureMetadata；拍后调用 AutoOptimizer |
| `android/app-camera/.../capture/AutoOptimizer.kt`（新） | 实现 3.1–3.7；纯 Bitmap/IntArray 处理；可取消/进度 |
| `android/app-camera/.../capture/AutoOptimizerProfile.kt`（新） | 纯 Kotlin 参数/噪声/曲线/增益计算，便于 JVM 单测 |
| `android/app-camera/.../CameraSettingsStore.kt` | 新增“本地自动优化”开关（默认开），持久化 |
| `android/app-camera/.../CameraActivity.kt` / layout / strings | 设置开关、拍后状态提示；失败不影响原图 |
| `android/app-camera/src/test/.../AutoOptimizerProfileTest.kt` | 噪声模型、色调曲线、WB 增益、锐化强度、畸变映射单测 |

## 5. HarmonyOS 改动清单

| 文件 | 改动 |
| --- | --- |
| `harmony/LumaCamera/.../common/PhotoOptimizer.ets`（新） | PixelMap 版 3.2–3.6；无内参/畸变时跳过 3.1 并标注 |
| `harmony/LumaCamera/.../common/SceneAnalyzer.ets` | 复用现有场景统计；公开 `isSkinPixel` 供降噪/白平衡/锐化肤色保护 |
| `harmony/LumaCamera/.../pages/CameraPage.ets` | 拍后调用优化副本；开关/非阻塞提示；拍摄窗口加速度计横滚采样；原图保留 |
| `harmony/LumaCamera/.../common/CameraSettings.ets` | 持久化自动优化开关（`KEY_AUTO_OPTIMIZE`，默认开） |
| `harmony/LumaCamera/.../common/CaptureMetadata.ets` | 新增可选 `autoOptimizeApplied`/`autoOptimizeNotes`/`autoOptimizeParameters`（来源标签、跳过阶段、参数快照），旁车 JSON 向后兼容 |
| `harmony/LumaCamera/.../common/MediaLib.ets` | 保存 `_AUTO` 副本（已有保存路径） |

Harmony 限制：
- Camera Kit 无公开内参/畸变 API → 跳过镜头畸变校正；
- 无 `COLOR_CORRECTION_GAINS` → 用 EXIF 白平衡/灰世界 + 肤色约束；
- 陀螺仪/加速度计可读 → 小角度水平校正可用；
- 无 Harmony 单测框架 → 以双 HAP 构建 + 真机前后对比验收。

### 5.1 HarmonyOS 实现状态（2026-12-02）

**已实现（`common/PhotoOptimizer.ets` + `pages/CameraPage.ets`）**

| 阶段 | Harmony 实现 | 数据来源 | 说明 |
| --- | --- | --- | --- |
| 3.1 镜头畸变 | **跳过** | 无公开内参/畸变系数 | 不猜测；`skippedStages` 明确记录 |
| 3.2 降噪 | 已实现 | EXIF ISO/ExposureTime | `sigma=sqrt(1.2·ISO/100·shutter/(1/60)+0.8)`（8-bit 码值）；3×3 边缘感知双边，肤色区域强度减半；强度 `clamp(0.15+0.55·sigma/16, 0, 0.9)`，ISO≤200 且快门≤1/30s 时再降 25% |
| 3.3 色调映射 | 已实现 | EXIF ExposureBias/ISO + 场景 | 线性光估计 98% 分位；膝点 0.90/0.80/0.72（p98 越高越强），只做肩部压缩，不声称恢复已裁切高光 |
| 3.4 白平衡 | 已实现 | EXIF WhiteBalance/LightSource、可选手动 Kelvin、灰世界 | 无 `COLOR_CORRECTION_GAINS`；增益限幅 0.75–1.35；EXIF 手动 WB 只做 25% 轻度灰世界；闪光降暖；肤色掩膜内增益向 1 收缩 50% |
| 3.5 锐化 | 已实现 | EXIF FNumber/ISO | `amount=clamp(0.35+0.25·(f/1.8−1)−0.15·log2(ISO/100),0.1,0.9)`；3×3 亮度反锐化，输出夹在邻域 min/max ±8%；强边缘/肤色降强度；缺光圈时强度 ×0.85 |
| 3.6 横滚校正 | 已实现（小角度） | 拍摄窗口加速度计（优先）/ EXIF `HwMnoteRollAngle` | 仅 0.3°–5° 旋转 + 最大内接裁剪（1.15 安全系数）；>5° 只记录“建议重拍”，不做梯形/消失点校正 |
| 3.7 输出 | 已实现 | MediaLib | `${原名}_AUTO.jpg`，JPEG 95，最长边 ≤4096 且 ≤2.5MP；原图字节不变 |

**元数据**：HarmonyOS 媒体库不允许普通应用回写任意 EXIF，因此优化参数/来源/跳过阶段写入应用沙箱旁车
`${filesDir}/LumaCraft/meta/<baseName>.meta.json` 的 `autoOptimizeApplied`、`autoOptimizeNotes`、
`autoOptimizeParameters`（可选字段，旧版本旁车兼容）。不写 EXIF UserComment。
`_AUTO` JPEG 由 ImagePacker 重新编码，不保证保留原图全部 EXIF；完整参数/来源/跳过阶段以旁车为准。

**性能与取消**：与 LUT 副本一致使用 2.5MP 像素预算（取“最长边 4096”与“2.5MP”更严格者），
逐行分块处理并让出 UI 线程；支持取消令牌，取消/失败保留原图且不产生半成品。
`_AUTO` 与现有 `_LUT`/`_AI` 副本互不覆盖（标题分别带 `_AUTO`、`_<preset>`、`_ai_<preset>`）；
LUT 与 AI 副本仍按原逻辑二选一，`_AUTO` 不受影响。

**明确未实现/跳过**：镜头畸变校正、`COLOR_CORRECTION_GAINS`、镜头 MTF/传感器尺寸精算、
最近对焦距离/景深调整、梯形/消失点校正。原因均为 Harmony 无公开 API，已写入 `skippedStages`。


## 6. 验证

### 单元测试（Android shared/camera）
- 噪声模型：ISO 100/800/3200 + 快门 1/30/1/120 → 强度单调、边界；
- 色调映射：高光输入不越界，中间调对比保留；
- WB：色温偏暖/偏冷输入 → 增益方向正确，极端输入被钳制；
- 锐化：光圈/ISO 变化 → 强度单调，过冲限幅；
- 畸变：给定 k1/p1 的合成网格 → 校正后网格更直（RMS 误差下降）。

### 真机/样例
- 同一场景拍 3 张：默认、强逆光、高 ISO 夜景；导出原图 + `_AUTO` 对比；
- 记录：内参是否可得、畸变是否执行、噪声强度、WB 增益、锐化量、校正角度；
- 检查：原图字节不变、副本 EXIF 含优化参数、失败时原图可打开。

### 验收标准
- 不崩溃、不黑屏、不覆盖原图；
- 强逆光高光不过曝、暗部可读；
- 高 ISO 噪点下降但文字/发丝不过度涂抹；
- 肤色不偏橙/偏灰；
- 畸变校正后直线更直（有内参机型）；
- Harmony 与 Android 在相同可得参数下方向一致，缺失项明确标注。

## 7. 风险与取舍

- 手机内参/畸变并非所有机型提供；没有时不能“猜”畸变，直接跳过。
- 全分辨率 CPU 处理耗时/内存高：默认 4096 px，后台线程，可取消；失败保留原图。
- 噪声模型是近似，不追求 DxO 级标定；按 ISO/快门自适应即可。
- 透视只做小角度水平校正，不做梯形/消失点校正，避免虚假宣传。
- 与 AI 滤镜/LUT 副本的关系：`_AUTO` 与 `_LUT`/`_AI` 各自独立生成；不覆盖原图，不重复套用。
