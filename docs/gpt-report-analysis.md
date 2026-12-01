# GPT 研究报告研读与融合方案

> 对象：`private/deep-research-report.md`（跨平台影像创作生态应用可行性研究）
> 目的：逐条吸收其建议，结合「相机 + 相册双应用 + Windows CUDA 模型链 + 硬件自适应」的新目标，形成可执行结论。

---

## 1. 报告核心结论回顾

| 报告章节 | 核心建议 | 评价 |
| --- | --- | --- |
| 产品定位 | 面向移动创作者，"专业滤镜 + 一键传输"差异化 | ✅ 方向正确，但"一键传输"可后置，先做拍摄与整理闭环 |
| MVP | 拍照/录像、实时调色/滤镜、蓝牙/局域网传输、剪映集成 | ✅ 拍摄/滤镜纳入首版；传输首版改为"导出/导入"，蓝牙局域网列入二期 |
| Android 技术 | Camera2/CameraX；RAW、手动参数；Log 能力需硬件支持 | ✅ 采用 CameraX + Camera2Interop；RAW/Log 做能力检测，不承诺全机型 |
| HarmonyOS 技术 | CameraKit/Camera Engine 高层 API；@ohos.bluetooth | ✅ 采用 Camera Kit；蓝牙/局域网二期 |
| Windows 技术 | Win32/.NET、Electron、Qt 对比 | ✅ 选择 .NET + WPF（性能、原生、免 Python），否决 Electron（体积/性能） |
| LUT | PyLUT（MIT）、非破坏性调色、3D LUT 文件独立管理 | ✅ 自研 `.cube` 解析与 GPU/CPU 应用；旁车结构预留非破坏性编辑 |
| AI 调色 | 场景识别 + 风格迁移（AdaIN 等），ModelArts/MaaS | ✅ 首版规则 + LUT 预设；风格迁移列为云端扩展 |
| 传输 | BLE 发现 + 经典蓝牙大文件 + mDNS/HTTP/SMB + 断点续传 | ⏳ 首版不做，架构预留；避免首版范围爆炸 |
| 剪映 | 官方无 API；CapCutAPI 可用但有反作弊/合规风险 | ⚠️ 不采用第三方注入方案；改为导出目录 + 唤起 + 剪贴板路径 |
| 华为云 | ECS/RDS/Redis/OBS/ModelArts/MaaS/CodeArts/IAM/CDN | ✅ 后端真实接入 RDS/Redis；OBS/MaaS 适配；CodeArts 部署文档化 |
| 合规 | 宽松许可证（MIT/BSD/Apache）、慎用 GPL、避免 fork 整包参赛 | ✅ 核心自研；Real-ESRGAN（BSD-3）；CodeFormer（非商用）不内置 |
| 风险 | 性能、权限、色彩一致性、AI 幻觉、隐私、稳定性 | ✅ 已转化为「高鲁棒性通用要求」与硬件自适应策略 |
| 排期 | 12 周、7 角色团队 | ⚠️ 与实际初赛截止（2026-12-15）冲突，需压缩为 2 周冲刺 + 赛后迭代 |

---

## 2. 采纳 / 调整 / 延后清单

### 2.1 立即采纳（首版必须有）

1. **CameraX + Camera2Interop**：手动 ISO/快门/对焦/白平衡；
2. **实时 LUT 预览**：GLES 3.0 + 3D LUT 纹理（对标飓风相机核心卖点）；
3. **LUT 独立文件管理**：`.cube` 导入、预设、强度混合；
4. **能力检测**：不支持的硬件上自动降级并禁用对应 UI；
5. **HarmonyOS Camera Kit**：预览、拍照、保存到系统媒体库；
6. **华为云 RDS/Redis 真实接入**：连接池、缓存、迁移、健康检查；
7. **CodeArts 部署文档**：Skills 开通 RDS/Redis + ECS 部署步骤；
8. **开源合规**：许可证清单与第三方模型说明；
9. **稳定性设计**：断点、重试、超时、取消、降级、资源释放。

### 2.2 调整后采纳

| 报告建议 | 调整 |
| --- | --- |
| 蓝牙 + 局域网传输 | 首版不做协议栈，改为"Windows 导入目录 + 后续局域网"；架构保留 `transfer` 扩展点 |
| 剪映 CapCutAPI | 改为文件系统级衔接（导出目录/唤起/剪贴板），降低版本与合规风险 |
| AI 风格迁移（AdaIN） | 首版用 LUT + 规则推荐；云端风格迁移作为二期，接口占位 |
| RAW / Log | 仅做能力检测与说明，不在首版实现完整 RAW/Log 管线 |
| 跨端色彩管理 | 首版统一 sRGB，导出带色彩配置说明；P3/HDR 二期 |

### 2.3 明确不做（首版）

- 蓝牙/局域网实时互传、断点续传；
- 多机位同步、云端实时协作；
- 完整 RAW/Log 视频工作流；
- 人脸识别/语义搜索神经网络（预留接口）；
- 剪映进程注入/自动化 API。

---

## 3. 硬件自适应方案（重点）

目标：**同一套相机能力，在旗舰机达到飓风相机体验，在中低端机稳定可用不崩溃**。

### 3.1 能力探测（Android）

新增 `shared/camera/DeviceCapabilities.kt`，启动时从 `CameraCharacteristics` 读取：

| 能力 | 来源 | 用途 |
| --- | --- | --- |
| 硬件级别 | `INFO_SUPPORTED_HARDWARE_LEVEL`（LEGACY/LIMITED/FULL/LEVEL_3） | 决定 Pro 面板可用项 |
| ISO 范围 | `SENSOR_INFO_SENSITIVITY_RANGE` | 滑杆范围与实际可用性 |
| 快门范围 | `SENSOR_INFO_EXPOSURE_TIME_RANGE` | 滑杆范围（ns） |
| 对焦模式 | `CONTROL_AF_AVAILABLE_MODES` | 自动/手动对焦开关 |
| 手动对焦 | `LENS_INFO_MINIMUM_FOCUS_DISTANCE > 0` | 是否显示对焦滑杆 |
| 白平衡模式 | `CONTROL_AWB_AVAILABLE_MODES` | 手动 WB 是否可用 |
| 预览尺寸 | `SCALER_STREAM_CONFIGURATION_MAP` | 自适应 720p/1080p |
| 视频能力 | `CONTROL_AVAILABLE_VIDEO_MODES` / CamcorderProfile | 1080p/4K 选项 |
| RAW | `REQUEST_AVAILABLE_CAPABILITIES` 含 RAW | RAW 标记（首版仅展示） |
| HDR/夜景 | CameraX Extensions 可用性 | 可选模式入口 |
| GPU | `ActivityManager.deviceConfigurationInfo.glEsVersion` | LUT 实时预览可用性 |
| 内存等级 | `ActivityManager.memoryClass` | 缩略图缓存与预览分辨率 |

### 3.2 自适应策略

| 设备档位 | 判定 | 预览 | LUT | 拍照 | 其他 |
| --- | --- | --- | --- | --- | --- |
| A（旗舰） | LEVEL_3/FULL + GLES 3.x + 大内存 | 1080p/设备最佳 | GPU 实时 LUT，33³/64³ | 最高分辨率 + LUT 烘焙 | Pro 全开、4K 录像 |
| B（主流） | FULL/LIMITED + GLES 3.0 | 720p/1080p | GPU 实时 LUT，33³ | 常规分辨率 + LUT 烘焙 | Pro 部分项 |
| C（低端/老设备） | LEGACY 或 GL 不支持 | 720p | 关闭实时 LUT → 拍摄后套用 | 标准分辨率 | 隐藏不支持项、降低缓存 |

**实现要点：**

- `CameraEngine` 根据能力选择用例组合与分辨率，失败时逐级回退（1080p→720p→默认）；
- Pro 面板每项控件 `enabled = capability.xxxSupported`，并显示"该设备不支持"；
- LUT 强度与预览帧率做预算：连续掉帧 2 秒自动降预览分辨率并提示（不崩溃）；
- 相机打开失败（被占用/无权限/硬件错误）→ 明确错误页 + 重试；
- 旋转、分屏、后台切换：释放/重建用例，Surface 生命周期安全；
- 多摄像头（广角/长焦/前摄）按 `CameraSelector` 能力过滤，切换失败回退主摄。

### 3.3 能力探测（HarmonyOS）

- `camera.getSupportedCameras()` + `getSupportedOutputCapability()` 判断预览/拍照/视频尺寸；
- 手动参数 API 按 API 版本与设备能力封装，不支持时退回自动；
- 实时 LUT 首版不承诺，拍摄后套用；后续用 Native/GL 实现。

---

## 4. 对标飓风相机的功能拆解

| 飓风相机能力 | 我们的首版 | 达成路径 |
| --- | --- | --- |
| 实时 LUT 预览 | ✅ Android | GLES 3.0 + 3D LUT 纹理；低端机降级 |
| 手动 ISO/快门/WB/对焦 | ✅ Android（按能力） | Camera2Interop + 能力检测 |
| Log 视频 | ❌ 首版 | 依赖厂商 Log 能力，二期评估 |
| 48MP 拍照 | ⚠️ 设备支持时 | ImageCapture 最高分辨率 + 能力检测 |
| 4K30 录像 | ⚠️ 设备支持时 | CameraX Recorder + CamcorderProfile 检测 |
| 内置 LUT 库 | ✅ | 6 个代码生成预设 + `.cube` 导入 |
| 拍摄后编辑 | ✅ | 相册一键 LUT |
| 低延迟预览 | ✅ 目标 | 掉帧保护、分辨率分级 |
| iOS 独占 | — | 我们主打 Android + HarmonyOS 空档 |

> 结论：首版在 Android 上可达到"实时 LUT + 手动参数 + 拍摄闭环"的飓风相机核心体验；Log/RAW/多机位明确列为后续。

---

## 5. 排期修正（面向 2026-12-15 初赛截止）

报告中的 12 周排期不适用于当前截止日期，压缩为：

| 阶段 | 时间 | 交付 |
| --- | --- | --- |
| P0 骨架 | 第 1-3 天 | 双端工程、共享 LUT/整理库、Windows 解决方案、后端骨架 |
| P1 核心 | 第 4-8 天 | 实时 LUT 相机、相册整理、Windows 模型链、RDS/Redis 接入 |
| P2 打磨 | 第 9-12 天 | 构建修复、鲁棒性、性能、演示数据 |
| P3 材料 | 第 13-14 天 | 作品信息表、演示视频、README/部署文档、彩排 |

> 若实际截止时间不同，以大赛页面为准；本表仅作冲刺参考。

---

## 6. 对报告"未指定假设"的回应

| 报告假设 | 我们的处理 |
| --- | --- |
| 可用华为云 GPU ECS | 首版 Windows 本地 CUDA；云端 GPU 作为二期 |
| 最新 Android/HarmonyOS 设备 | 通过能力检测兼容中低端；不假设旗舰 |
| 支持 ARM/x86 编译 | Android 双 ABI；Windows x64 |
| 使用华为云资源 | 后端真实接 RDS/Redis；CodeArts 部署文档 |

---

## 7. 结论

GPT 报告的产品方向与技术选型总体成立，但其"12 周 + 蓝牙/剪映自动化"的范围不适合两周冲刺。融合后的首版聚焦：

**Android 实时 LUT 专业相机（硬件自适应）+ 智能相册（自动整理）+ Windows CUDA 动态工作流 + 华为云 RDS/Redis 后端。**

传输、Log/RAW、语义 AI、蓝牙局域网作为已验证的后续路线保留在架构中。
