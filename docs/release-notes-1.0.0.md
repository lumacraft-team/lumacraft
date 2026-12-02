# LumaCraft 1.0.0 发行说明

> 状态：1.0.0 Release。严格对照中的 Critical 项已修复；剩余为已登记的平台限制/待真机验证项。
> 日期：2026-12-02

## 版本

| 平台 | 版本 | 产物 |
| --- | --- | --- |
| Windows Studio | 1.0.0 | `LumaCraft-Studio-Setup-1.0.0.exe` |
| Android LumaCamera | 1.0.0 | `LumaCamera-1.0.0-release.apk`（本地 release key 签名） |
| Android LumaGallery | 1.0.0 | `LumaGallery-1.0.0-release.apk`（本地 release key 签名） |
| HarmonyOS LumaCamera | 1.0.0 | `LumaCamera-1.0.0-unsigned.hap` |
| HarmonyOS LumaGallery | 1.0.0 | `LumaGallery-1.0.0-unsigned.hap` |

## 重点

- Windows：ComfyUI 风格工作流、RIFE 视频补帧、SOTA 模型目录（HEART 4x、NAFNet 降噪/去模糊、RestoreFormer++、BiRefNet-lite）、主题自定义背景图（覆盖全部窗口/组件）、手机同步。
- Android：专业相机（EV/隐藏模式/锁焦/比例/滤镜折叠/双指与快门变焦）、相册智能整理（快速/深度/增量、人物小类、手动改派、外部照片）、手机↔电脑同步。
- HarmonyOS：相机/相册主要功能对齐（含 EV、隐藏模式、锁焦、比例、滤镜折叠、水平仪、双指/快门变焦、默认原图/设置持久化、日期头/自适应网格、查看器分享/收藏、人物小类与增量扫描、手机同步），提供未签名 HAP。

## 已知限制

- HarmonyOS HAP 未配置签名，真机安装需要 DevEco Studio 或自有签名证书。
- HarmonyOS 相机取景比例裁剪受 Camera Kit 系统 Surface 限制；不支持的 1:1/3:2 仍以拍照后裁剪/后续 Native 渲染处理。
- 人脸聚类为端侧实验性能力（系统 FaceDetector/CoreVisionKit + 外观特征），不是身份识别；侧脸、遮挡、低光可能漏检或分组不稳定。
- Windows CUDA 需要本机 CUDA/cuDNN；缺失时自动回退 CPU。
- 模型权重不随安装包/仓库分发，首次使用需在模型管理器中下载并校验。
- Android release APK 使用本地 release key 签名，与 debug 包签名不同；从 debug 版本升级需先卸载旧包（会清除应用数据，请先备份）。
- 部分新模型（RestoreFormer++）训练数据 FFHQ 为 CC BY-NC-SA，目录中已标注许可证/数据风险；商用前请自行确认。
- 旧工作流若引用已移除的 `gfpgan-v1.4`、`gpen-bfr-512`、`u2net`，需要改用 `restoreformerpp-512` / `birefnet-lite-fp16`；新安装默认已切到新 ID。
- HarmonyOS 人物成员以 URI 标识（无 MediaStore `_ID`），增量水位依赖 added/modified 时间 + 已分析 URI；部分设备的 `DATE_MODIFIED` 排序能力有限，完整重扫可校正。
- HarmonyOS 手机↔电脑同步已移植配对码绑定、UDP 发现/手动 IP、手动选图上传与实验性自动同步；自动同步受 HarmonyOS 后台挂起限制，应用退出/挂起期间不会上传，需重新打开后补传；冷启动未进入“我的/同步”页前不会自动开始。
- HarmonyOS 5.x 公开 SDK 无系统收藏写入 API，查看器“收藏”会降级为应用内收藏并明确提示；系统收藏相册不会更新。
- HarmonyOS 相机旁车元数据在相机沙箱内，跨应用默认不可读；查看器能读 EXIF/LC_META/同目录旁车，但相机自有的 zoomRatio/EV/LUT 仅在同目录旁车可访问时显示。
- HarmonyOS 照片时间线当前用 dateAdded 分组（MediaLib 未取 DATE_TAKEN），导入旧照片可能按导入日而非拍摄日分组。
- 手机端最终真机验收因设备锁屏/无线调试断开；本次新增的 Harmony 同步、日期头/自适应、分享/收藏与相机持久化均未做设备验证。

## 验证

- Windows：`dotnet build` 0 警告 / 0 错误；`dotnet test` 312 通过、0 失败。
- Windows 模型真实推理 smoke（CPU）：HEART 32→128 4×、RestoreFormer++ 多输出张量 0、NAFNet 降噪、NAFNet 去模糊 512 补边、BiRefNet logits→sigmoid 掩膜、旧 U²-Net 兼容路径均成功。
- Android：debug/release 构建成功；shared/app-gallery/app-camera 单元测试通过；release APK 已签名（本地 release key）。
- HarmonyOS：`build-harmony.ps1` 双端 BUILD SUCCESSFUL；仅有 persistPermission/OperationMode 等设备能力警告；HAP 未签名。相机默认/持久化、日期头/自适应、查看器分享收藏、整理上限/场景、手机同步均已编译通过。
- 手机↔电脑：配对、免配对重连、手动同步、自动同步已实测；跨网段时需手动输入电脑 IP。
