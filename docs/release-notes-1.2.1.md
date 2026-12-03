# LumaCraft 1.2.1 发行说明

发布日期：2026-12-03  
版本号：**1.2.1**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.1`

本版是 1.2.0 的交互与预览补丁，重点解决工作流与调色双向同步、AI 预览、手机 AI 滤镜直接出片。

## 1. 工作流 ↔ 调色双向同步

- 加载工作流后，`colorWheels / curves / colorAdjust / lut / denoise / sharpen / upscale`
  参数会反向同步到调色页；
- 调色页参数变化后自动写回当前工作流并自动保存；
- 在工作流画布上修改节点参数，也会实时同步回调色页；
- 加载过的工作流保留原名称与文件路径，不再生成重复副本；
- 移除“自动同步工作流”开关，自动同步始终开启。

## 2. 保存命名与导出

- 新建工作流点击“保存”时弹出命名对话框，必须输入名称后才写入工作流库；
- 已存在的用户工作流直接保存，不重复询问；
- 工作流面板增加“导出”：另存为 JSON，可选择任意文件夹；
- 新增“导出文件夹”设置，可输入、选择或打开；留空回落到
  `%LOCALAPPDATA%\LumaCraft\workflows`。

## 3. Windows 启动行为

- 启动时不再自动加载任何工作流；只把上次使用的工作流预先选中，
  必须在工作流面板点击“加载”才会进入画布。

## 4. 调色页 AI 预览

- 工具栏新增“AI 预览”开关，默认开启；
- 勾选 AI 降噪/超分后，调色对比效果会运行 AI 阶段（512px 低分辨率预览）；
- 关闭“AI 预览”则恢复纯颜色管线，拖动更轻量；
- AI 模型缺失/显存不足时自动保留纯调色结果，不阻塞拖动；
- 预览与“应用/导出”的全分辨率结果可能略有差异，最终以应用结果为准。

## 5. 手机 AI 滤镜直接出片（1.2.0 起）

- 移除相机拍摄后的建议卡片与设置项，AI 滤镜直接生成 `_AI` 副本，原图永久保留；
- 风景调参参考大疆无人机“干净 HDR”观感：高光压缩 1.18、阴影提亮 0.08、
  清晰度 0.30、自然饱和度 0.22、锐化 1.15、白平衡混合 0.70 保留天空蓝；
- 新增按成片中位亮度自动曝光修正（±0.35 EV），Android/HarmonyOS 对齐。

## 6. 其他

- 手机人物归类阈值放宽、代表特征增加到 12、过滤游戏/录屏截图（1.2.0 修复延续）；
- CUDA 运行库自动发现与 `install-cuda-runtime.ps1` 继续可用；
- 去水印 `watermarkRemoval` 与 OCR→文档 `ocrDocument` 节点保留。

## 构建与验证

- Windows：单元测试 394 项通过；Studio Release + 安装包构建通过；
- Android：`app-gallery` 46 项、`app-camera` 33 项通过；release APK 签名；
- HarmonyOS：LumaCamera / LumaGallery release HAP 构建通过；
- 三端版本：Android `versionCode=8`、Harmony `versionCode=1200001`、Windows 1.2.1。

## 产物

- `LumaCraft-Studio-Setup-1.2.1.exe`
- `LumaCamera-1.2.1-release.apk`
- `LumaGallery-1.2.1-release.apk`
- `LumaCamera-1.2.1-unsigned.hap`
- `LumaGallery-1.2.1-unsigned.hap`
- `install-cuda-runtime.ps1`
- `SHA256SUMS.txt`

## 已知限制

- AI 预览是 512px 低分辨率近似，和最终全分辨率结果不完全一致；
- CPU 下 AI 预览可能明显变慢，可关闭“AI 预览”；
- 工作流自动同步会覆盖当前工作流的调色阶段；非调色节点（去水印/OCR 等）保持不变；
- 真实双网络 P2P 打洞仍需现场验收，对称 NAT 需要中继。
