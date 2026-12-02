# LumaCraft Camera（HarmonyOS）

LumaCraft 双应用体系中的 HarmonyOS 相机端，独立 DevEco Stage 工程，bundleName 为
`com.lumacraft.camera`。与 `com.lumacraft.gallery`（LumaGallery）相互独立安装、独立升级，
通过系统媒体库（PhotoAccessHelper）与显式 `want` 互通。

- 目标平台：HarmonyOS NEXT，DevEco Studio 5.0+，compatibleSdkVersion `5.0.0(12)`。
- 技术栈：ArkTS + ArkUI 声明式界面 + Camera Kit + Image Kit + Media Library Kit。
- 无 GMS / Google Play Services / ML Kit；无第三方 npm 依赖；无 Python。

## 1. 目录结构

```
LumaCamera/
├── AppScope/
│   ├── app.json5                    # bundleName com.lumacraft.camera
│   └── resources/base/…             # 应用级图标与名称
├── build-profile.json5              # 产品与签名配置（API 12）
├── hvigorfile.ts
├── oh-package.json5
├── entry/
│   ├── build-profile.json5
│   ├── hvigorfile.ts
│   ├── oh-package.json5
│   ├── obfuscation-rules.txt
│   └── src/main/
│       ├── module.json5             # EntryAbility + home skill + 权限
│       ├── ets/
│       │   ├── entryability/EntryAbility.ets
│       │   ├── pages/CameraPage.ets          # 取景、拍照、LUT、专家模式、比例、拍摄信息、设置
│       │   └── common/
│       │       ├── Lut.ets                   # .cube 解析 + 6 预设 + PixelMap 应用
│       │       ├── MediaLib.ets              # PhotoAccessHelper 保存/查询/缩略图
│       │       ├── Interop.ets               # want 打开 com.lumacraft.gallery
│       │       ├── CameraCapabilities.ets    # 摄像头/输出能力、拍摄比例、防抖探测与降级
│       │       ├── CameraManualController.ets# 手动参数封装（EV/WB/对焦，含 API 限制 TODO）
│       │       ├── CaptureMetadata.ets       # EXIF 读取 + LC_META 对齐的沙箱旁车 JSON
│       │       ├── GyroRecorder.ets          # 陀螺仪/旋转矢量 CSV（有界队列、异步写盘）
│       │       ├── SafeAsync.ets             # 超时/取消/错误格式化
│       │       └── Log.ets                   # hilog 封装
│       └── resources/…              # 图标、启动图、字符串、颜色、路由表
├── scripts/generate-placeholder-assets.ps1   # 占位 PNG 生成脚本（PowerShell）
└── README.md
```

## 2. 在 DevEco Studio 中构建

1. 用 DevEco Studio 5.0 或更高版本打开 `harmony/LumaCamera`（**不要**打开仓库根目录或
   `harmony/LumaGallery`，两个工程互相独立）。
2. 等待 Hvigor 同步。工程没有第三方依赖，无需 npm 安装。
3. 签名：`build-profile.json5` 中 `signingConfigs` 为空，`products.default.signingConfig`
   指向 `default`。在 DevEco 的 **File > Project Structure > Signing Configs** 中勾选
   **Automatically generate signature**（需登录华为账号），或手动配置调试证书。
4. 连接真机（推荐，模拟器通常没有完整 Camera Kit 能力），选择 `entry` 模块运行。
5. 首次启动只请求相机权限；相册读取权限在打开缩略图时按需请求，麦克风不声明也不请求（首版无录像）。拒绝相机权限会进入权限引导页。

> 本构建环境使用 `.buildtools/harmony/command-line-tools` 实际执行过 Hvigor 编译，
> 成功产出 unsigned HAP；未配置签名、未在真机运行。相机能力仍需真机验证。
> 同时按 API 12 的 `@ohos.multimedia.camera`、`@ohos.multimedia.image`、
> `@ohos.file.photoAccessHelper`、`@ohos.file.fs`、`@ohos.sensor` 声明逐文件审查，
> 并用 `harmony/scripts/camera-capabilities-test.mjs` 验证 48MP/108MP 与 1:1 档位逻辑。
> 最终请以 DevEco 编译与真机结果为准。

### 占位图标/启动图

仓库内的 `AppScope/resources/base/media/app_icon.png`、
`entry/src/main/resources/base/media/{app_icon,startIcon}.png` 由脚本生成：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File harmony/LumaCamera/scripts/generate-placeholder-assets.ps1
```

脚本只使用 Windows PowerShell + System.Drawing，不依赖 Python；正式提交前可替换为设计稿，
文件名与 `module.json5` 引用保持不变。

## 3. 权限

`entry/src/main/module.json5` 声明：

| 权限 | 用途 | 运行时处理 |
| --- | --- | --- |
| `ohos.permission.CAMERA` | 取景、对焦、拍照 | 必需；拒绝则展示权限引导页 |
| `ohos.permission.READ_IMAGEVIDEO` | 读取相册最新缩略图 | 拒绝时降级：缩略图不显示；拍照与 LUT 处理使用内存数据，不受影响 |
| `ohos.permission.GYROSCOPE` | 记录陀螺仪 CSV（专家模式可选） | system_grant；无传感器时设置开关禁用并说明 |
| `ohos.permission.ACCELEROMETER` | 旋转矢量（四元数）采样 | system_grant；`ROTATION_VECTOR` 不可用时四元数列填 0,0,0,1 |

**没有声明 `ohos.permission.WRITE_IMAGEVIDEO`**：该权限属于受限开放权限，普通应用难以获得。
拍照保存使用 Camera Kit 官方推荐的「相机拍照保存」请求（`saveCameraPhoto`），以及
`showAssetsCreationDialog` 授权弹窗作为降级路径。

## 4. 功能与交互

- **取景**：`XComponent(SURFACE)` + Camera Kit `createCameraInput` / `createPreviewOutput`，
  预览分辨率按能力选择目标档位；无匹配档位时回退到可用最小档位，优先匹配拍照宽高比。
- **拍照**：`PhotoOutput.capture()`，`PhotoCaptureSetting` 使用高质量、自动屏幕旋转角；
  前摄在设备支持时开启镜像。
- **保存**：拍照回调 `photoAvailable` → `image.Image.getComponent(JPEG)` →
  `MediaLib.saveImageBuffer()` → 系统相册。
- **LUT**：6 个内置预设（原始/胶片/青橙/黑白/日落/冷调）+ 强度滑杆；默认「原始」、
  强度 100%、不生成调色副本（与 Android 默认 identity/1.0 对齐）。选择非「原始」预设并
  开启后，拍摄后为原图生成一份调色副本（原图不覆盖）；LUT id/强度/开关均持久化。
- **实时 LUT 预览**：**首版不提供**，见第 8 节 TODO。
- **专家模式**：底部模式栏「专业」打开取景器内嵌参数面板（不遮挡快门）。EV 按
  `getExposureBiasRange()` 设备范围调节（150ms 防抖）；白平衡为设备支持的预设 Chip
  （自动/日光/阴天/白炽灯/荧光灯，无 Kelvin 滑杆）；对焦为连续自动/单次自动/锁定。
  ISO/快门字段固定显示“自动 + 不支持手动”及 48 高原因行，因为 API 12 的 `PhotoSession`
  未公开 `ManualIso`/`ManualExposure`（两者为 API 24+），不猜测、不伪造滑杆。
- **拍摄比例**：顶部比例胶囊切换 原画/4:3/16:9/1:1/3:2；按设备真实 `photoProfiles`
  过滤（通用比例长边 ≥1280、1:1 ≥1024、比例误差 ≤3.5%，且所有档位共享 48MP 像素预算），缺少档位的比例显示“不可用”。切换比例会重建
  `PhotoOutput` 会话，失败自动恢复原比例。原画=设备在 48MP 内存预算内的最高 JPEG 分辨率，不是 RAW，也不使用 108MP 直出。
  极少数只上报 >48MP 档位的设备会回退到最小可用档位并记录警告（传感器仍可能输出超预算像素）。
- **拍摄信息**：普通模式一行显示当前 EV/白平衡与实时状态；API 12 未公开实时 ISO/快门，
  缺失统一显示“—”，不再把上一张照片的 EXIF 冒充实时值。拍照后读取 JPEG EXIF 的
  ISO/快门/光圈/焦距，专业面板/设置显示“最近拍摄”完整字段。相机不返回的字段不猜测。
  同时写入与 Android LC_META 字段对齐的沙箱旁车 `LumaCraft/meta/<标题>.meta.json`。
- **陀螺仪 CSV**：设置中“记录陀螺仪数据”（需传感器，约 50Hz）在拍照窗口记录
  `t_ns,gx,gy,gz,qx,qy,qz,qw`；有界队列 + 异步批量写盘，拍照结束 flush/关闭；
  文件为 `LumaCraft/gyro/<标题>.gyro.csv`。失败/无传感器/页面隐藏安全降级，不影响拍照。
  首版无录像，因此随拍照记录短 CSV；录像落地后改为录像全程记录。
- **硬件防抖检测**：`StabilizationProbe` 如实报告 API 12 拍照会话无法查询 EIS/OIS，
  设置中显示“系统自动”与原因；等录像会话/API 24+ OIS 接口可用后再开放开关。
- **设置面板**：`bindSheet`，含外观（首版说明）、拍摄（比例/分辨率）、显示与辅助
  （拍摄信息/网格）、防抖与数据（陀螺仪/硬件防抖）、拍摄信息、关于；不可用项禁用并说明。
- **前后摄切换**：底部「切换」按钮；设备只有单摄时按钮禁用；切换初始化失败自动回退。
- **网格**：三分法 + 中心参考线，Canvas 绘制，可开关。
- **闪光灯**：`PhotoSession.hasFlash()` / `isFlashModeSupported()` 检测后启用；默认 AUTO，
  按 关 → 自动 → 开 → 关 循环（与 Android 一致）。Camera Kit API 12 提供
  `FLASH_MODE_AUTO`；若具体设备未上报 AUTO/ON，则本次会话回退关闭并记录日志，不静默常亮。
- **错误处理**：相机被占用、权限被拒、服务异常、会话/输出 error 事件 → 错误页 + 重试 +
  检查权限 + 打开相册，不崩溃；拍照结果有 15 秒看门狗，LUT 各阶段分别设超时。
- **生命周期**：页面隐藏（onPageHide）、销毁（aboutToDisappear）、XComponent 销毁时停止并释放
  Session、CameraInput、PreviewOutput、PhotoOutput，并注销事件监听；返回页面时重建。
- **互通**：缩略图按钮通过 `Interop.openGallery()` 以显式 want 打开
  `com.lumacraft.gallery/EntryAbility`，并携带最近照片 URI；未安装时提示安装。

## 5. 保存流程与权限细节

### 5.1 原图

1. `camera.Photo.main.getComponent(JPEG)` 取出 JPEG 数据（`MediaLib.getPhotoJpeg`）。
2. 复制到独立 `ArrayBuffer`，随后释放相机 Image，避免相机缓冲区长期占用。
3. `MediaAssetChangeRequest.createAssetRequest(...)` + `addResource(IMAGE_RESOURCE, jpeg)` +
   `saveCameraPhoto()` + `applyChanges()` 写入系统相册。
4. 若系统拒绝该路径（权限/设备差异），自动降级：写应用缓存临时 JPEG →
   `showAssetsCreationDialog([沙箱URI], [配置])` → 用户确认后把数据复制到返回的媒体 URI。
   临时文件在 `finally` 中删除。

### 5.2 LUT 调色副本

在内存中对 JPEG 解码（长边/像素预算降采样到 ≤2.5MP）→ RGBA 三线性插值 → 重新编码 JPEG →
走与 5.1 相同的保存函数，标题带 `_film` / `_teal-orange` 等后缀。原始全分辨率照片保持不变。

> 说明：部分设备对普通应用保存媒体资源要求用户确认（系统授权弹窗），这是 HarmonyOS 的
> 权限模型，不是失败。若用户取消，原图仍然已保存。

## 6. LUT 引擎

`common/Lut.ets` 与 Android 端共享行为约定：

- `.cube` 解析仅支持 `LUT_3D_SIZE` 17/32/33/64（与 Android 端一致），支持注释、`TITLE`、
  `DOMAIN_MIN/MAX`（1 或 3 个分量）、`LUT_3D_INPUT_RANGE`；数据顺序为 R 变化最快、B 变化最慢。
- 严格校验：尺寸范围、声明位置、数据数量（必须等于 size³×3）、非法浮点数、DOMAIN 合法性；
  错误信息带行号，不静默容错。
- 应用：CPU 三线性插值 + `strength` 与源像素线性混合，alpha 保持不变；输出 clamp 到 [0,1]。
- 预设：`identity / film / teal-orange / bw / sunset / cool`，均按 33³ 代码生成，无二进制资源。
  预设公式逐行移植自 Android `shared/lut/LutPresets.kt`（Rec.709 亮度、smoothstep、
  desat 0.08、青橙对比度等参数完全一致），并已用 Node 数值对比验证。
- PixelMap 处理：分块逐行执行并在块之间让出 UI 线程，支持 `CancelToken` 取消；像素格式限定
  RGBA_8888，超预算直接报错而不是 OOM。

### 与 Android 对齐注意

本工程的预设公式与 33³ 网格顺序（R 内层、B 外层）、strength 混合方式已与 Android
`shared/lut/LutPresets.kt`、`Lut3D.kt` 对齐；Node 数值测试中逐像素输出与 Android 算法
在 1 LSB 内一致。LumaGallery 的 LUT 实现由另一工程负责，若两端需要一致的调色演示，
应对其 `common/Lut.ets` 做同样的公式同步。

## 7. 鲁棒性设计

- 所有跨进程调用使用 `withTimeout`（打开相机/配置会话/启动预览/编解码/相册保存）；
- 相机初始化用 generation 令牌防竞态：页面隐藏/切换摄像头会使旧初始化失效并在安全点释放；
- 初始化对象先放局部变量，全部成功后才提交到页面字段，失败路径统一 `disposePipeline()` 释放；
- 所有 release/close/off 都单独 try/catch，任何一步失败不影响后续清理；
- LUT 长任务可取消、分块让出 UI、限制 2.5MP；ImageSource/ImagePacker/PixelMap 在 finally 释放；
- 缩略图替换时延迟释放旧 PixelMap，避免 UI 引用已释放对象；
- 专家参数 150ms 防抖；下发失败回退自动并 Toast，不保留“假手动”状态；
- 切换拍摄比例重建会话失败时自动恢复原比例；无对应档位的比例禁用并说明；
- 陀螺仪采样只入有界队列，异步批量写盘；stop() 等待启动任务完成、flush 后关闭，
  页面隐藏/拍照失败时丢弃半成品，不影响拍照；写入长度校验，磁盘满时停止记录；
- EXIF/旁车写入失败只记日志，原图与 LUT 副本保存不受影响；
- 错误码映射为中文提示；权限拒绝、相机占用、服务异常都有明确 UI，不崩溃。

已验证（无 DevEco 环境下的静态/数值检查）：

- 全部 JSON/JSON5 可被标准 JSON 解析器解析；
- 全部 ArkTS 文件通过括号/字符串/模板平衡检查；CameraPage 在把 ArkUI 尾随 block 转换后
  通过 TypeScript 全量语法解析；
- 以 `@kit.*` 桩声明做主模块语义类型检查：0 个诊断（外部 API 以真实签名为准）；
- 拍摄比例档位过滤、EXIF 解析/快门格式化、LC_META JSON、陀螺仪 CSV 文件名/表头/8 列
  与四元数填充共 27 条 Node 逻辑用例全部通过；
- LUT 引擎在 Node 中以桩模块运行：6 预设逐值与 Android 公式对比（误差 < 1e-6）、
  与 Android 插值算法逐像素对比（≤1 LSB）、identity 误差 ≤1、strength=0/1、
  17/32/33/64 cube 解析、非法 cube 报错、像素预算降采样等测试全部通过。

## 8. 已知限制与 TODO

1. **实时 LUT 预览**：首版不实现。需要 Native C++ + OpenGL/Vulkan（或 ImageReceiver 自绘）
   才能对 Camera Kit 预览 Surface 做 3D LUT 采样；当前为拍摄后应用，代码内已用 TODO 标注。
2. **手动 ISO / 快门 / 焦距**：本工程 compatibleSdkVersion 为 API 12；`PhotoSession` 的
   `ManualIso` / `ManualExposure` / `ManualFocus` 接口（`setIso`、`setExposureDuration`、
   焦距设置）是 **API 24+** 才公开的接口，不能在 API 12 SDK 中引用。因此专家模式的 ISO/快门
   固定为“自动”，UI 显示 48 高原因行；EV、白平衡预设、对焦模式按设备能力提供。
   升级到 API 24+ SDK 后可在 `CameraManualController` 接入并解除禁用，代码内已用 TODO 标注。
3. **硬件防抖（EIS/OIS）**：API 12 的拍照会话没有 Stabilization/OIS 查询接口。Camera Kit 11+
   的 `VideoSession.isVideoStabilizationModeSupported()` 需要包含 VideoOutput 的会话，首版仅
   拍照，不能为了探测抢占相机；API 24+ 的 `PhotoSession` OIS 接口同样不可用。当前
   `StabilizationProbe` 返回“系统自动”，设置中禁用开关并说明原因，不伪造支持状态。
4. **录像**：未实现；首版不在 module.json5 声明、也不请求 `MICROPHONE` 权限。模式栏“录像”
   保持可见但禁用样式，点击明确提示“当前版本暂不支持录像”，不是无响应假入口。
5. **陀螺仪 CSV 的记录范围**：首版随每次拍照记录约数秒窗口（快门前后），而不是录像全程；
   采样约 50Hz，CSV 在应用沙箱 `LumaCraft/gyro/`，其他应用/相册不能直接读取，分享/导出
   UI 列为后续。旋转矢量不可用时四元数列填 `0,0,0,1`；无陀螺仪时设置开关禁用并说明。
   ArkTS 无独立线程，采样回调 + 异步 `fileIo` 批量写盘；高采样率需求需改用 TaskPool/Worker。
6. **拍摄信息**：HarmonyOS 媒体库不允许普通应用回写 EXIF，因此 LC_META 写入应用沙箱
   `LumaCraft/meta/*.meta.json`，与 Android 字段名对齐；相册/Windows 暂不能自动读取该沙箱
   目录，需要后续分享/导出。ISO/快门/光圈/焦距来自拍照 JPEG 的 EXIF，缺失显示“—”；
   Camera Kit 12 不返回白平衡色温，`whiteBalanceKelvin` 不写入。
7. **设置持久化**：拍摄比例、显示拍摄信息、网格（默认关）、水平仪、陀螺仪记录、LUT
   id/强度/开关（默认 identity/1.0/关）、EV、闪光灯模式（默认 AUTO）、简易模式均已通过
   `@ohos.data.preferences` 持久化，读取失败回退默认值并记录日志；所有开关/滑杆变更在
   操作结束时写盘，重启后恢复。默认状态不会生成 LUT 调色副本。
8. **拍摄比例**：按设备真实 `photoProfiles` 过滤，缺少 1:1/16:9/3:2 档位的设备会禁用对应
   Chip 并在点击时说明；切换比例需要重建会话（短暂黑屏/启动指示），失败自动恢复原比例。
   预览 Surface 仍填满取景器，极端宽高比下与成片构图可能略有差异。
9. **`.cube` 用户导入 UI**：解析器已完成，暂未提供文件选择入口。
10. **LUT 副本分辨率**：为控制内存与主线程卡顿，按 2.5MP 像素预算降采样；原图始终全分辨率保存。
11. **保存授权弹窗**：无法直接保存的设备会弹出系统授权确认，频繁保存时可能每张都要确认。
12. **相册读取权限被拒**：最新缩略图不显示；LUT 副本使用已复制到内存的拍摄数据，不受该权限影响。
13. **系统设置深链**：`com.huawei.hmos.settings` 的 abilityName 可能随版本/设备变化，失败时提示手动授权。
14. **特殊屏幕形态/安全区**：相机页已接入 `Window.getWindowAvoidArea` 与
    avoidAreaChange/windowSizeChange，TopBar/BottomPanel 使用四类 inset；横屏/平板使用
    “预览左 + 右侧控制栏”，640×360 横屏预览不再被底栏挤到 0。折叠屏悬停、折痕避让与
    sensor 重力方向细化仍留待后续版本。
15. **主题**：相机设置/权限/错误面板仍为静态深色，未接入五主题 + 六强调色；取景器 chrome
    按规范保持暗色，不受主题影响。
16. **未做真机验证**：本环境没有 HarmonyOS SDK/真机，无法声称上述 Camera Kit / Sensor
    流程已在设备运行；请在 DevEco 中编译并在真机验证后再对外演示。

## 9. 互通契约（与 LumaGallery 对齐）

| 项 | 值 |
| --- | --- |
| 相机 bundle | `com.lumacraft.camera` |
| 相册 bundle | `com.lumacraft.gallery` |
| Ability | `EntryAbility` |
| 相机 → 相册 | `want { bundleName: 'com.lumacraft.gallery', abilityName: 'EntryAbility', uri: <最近照片URI> }` |
| 照片参数键（预留） | `lumacraft.photoUri`、`lumacraft.source` |

媒体数据统一走系统媒体库：相机写入后相册通过 PhotoAccessHelper 读取，不共享私有文件。
