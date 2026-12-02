# DLSS 类技术移植到视频/图像处理：调研与决策

> 结论先行：**DLSS 本身不是开源的，也不是为静态图像/普通视频设计的**。它需要游戏引擎提供运动向量、深度、抖动矩阵，并通过 NVIDIA NGX 运行专有模型。开源圈有两条现实路线：
> 1. **开源模型替代**（Real-ESRGAN + RIFE + 光流）——许可干净、可移植、我们采用；
> 2. **NVIDIA RTX VFX/VSR SDK**（专有但免费）——效果更接近 RTX 视频超分，需 C++ 原生集成与 NVIDIA 许可，列为可选适配；
> 3. **非官方 DLSS 5 重实现**（OpenDLSS-NR / video2dlssnr）——依赖 NGX 专有库、模型权重或 Vulkan，稳定性和合规性不适合参赛作品，不采用。

---

## 1. DLSS 到底需要什么

DLSS（含 DLSS 5 Neural Rendering）是**时序神经渲染/超分**：

- 输入：低分辨率渲染帧、**运动向量（motion vectors）**、深度、相机抖动（jitter）、曝光等；
- 网络在 Tensor Core 上做时序累积与重建；
- 游戏引擎在渲染管线中直接提供上述数据，因此 DLSS 是"引擎插件"，不是通用图像滤镜。

普通视频/照片**没有运动向量、深度、抖动矩阵**。要做"DLSS 类"处理，必须先估计光流（optical flow）来替代运动向量，这会带来遮挡/快速运动/视差伪影。这是所有开源移植路线的共同难点。

---

## 2. 开源/社区路线盘点

| 项目 | 性质 | 是否开源 | 适用 | 关键限制 |
| --- | --- | --- | --- | --- |
| **OpenDLSS-NR** | Vulkan 重实现 DLSS 5 Neural Rendering | 代码开源，模型权重需自备 | 离线视频/图像（有 video2dlssnr 类管线） | 需 Ada+ GPU、Vulkan、模型权重；非官方；不提供可嵌入 SDK |
| **video2dlssnr** | FFmpeg → DLSS SR → 光流 → DLSS NR → 编码 | 管线 MIT，但依赖 **NVIDIA NGX 专有库** | 视频超分/降噪 | 需 RTX、NGX、模型；非纯开源；工程复杂 |
| **NVIDIA RTX VFX / Video Effects SDK** | 官方 VSR + VideoFrameGeneration + TrueHDR | 模型/运行时专有，示例代码开源 | 视频超分、补帧 | 需 Tensor Core（RTX 20/30/40/50）、Windows x64；NVIDIA 许可；无 Python 需 C++ 集成 |
| **Video2X** | Real-ESRGAN/Real-CUGAN/Anime4K/RIFE | AGPL-3.0 | 视频超分/补帧 | AGPL 传染；ncnn/Vulkan；非 DLSS |
| **Video2X / RIFE / Real-ESRGAN** | 开源模型 | RIFE MIT、Real-ESRGAN BSD-3 | 帧插值 + 超分 | 无时序运动向量；逐帧处理可能闪烁 |
| **OptiScaler** | 游戏内 DLSS/FSR/XeSS 桥接 | 开源 | 游戏 | 不适用于普通视频/图像 |
| **ComfyUI-DLSS5 / DLSS5RAFTFlow** | ComfyUI 节点，RAFT 光流喂给 DLSS | 节点开源，DLSS 仍需 NGX | 视频/图像实验 | RAFT 光流在遮挡/快速运动下失效；依赖专有 DLSS |
| **Magpie（实验分支）** | 桌面/视频捕获 + 光流 + DLSS | 开源 | 实时窗口放大 | 面向游戏/桌面捕获，非离线视频工具 |

**关键事实：**

- 所有使用 DLSS 的管线最终都调用 NVIDIA NGX/专有模型，**没有完全开源的 DLSS 模型实现**；
- "OpenDLSS-NR" 是社区重实现，不是 NVIDIA 官方 SDK，且需要自备权重、限定 Ada+；
- RTX VSR/VFX 是官方免费但**专有**的 SDK，最接近"RTX 视频超分"的合法路径；
- 开源模型路线（Real-ESRGAN + RIFE）虽然不叫 DLSS，但许可干净、跨平台、可离线、可解释，适合比赛与落地。

---

## 3. LumaCraft 的决策

### 3.1 立即采用（开源、可交付）

- **超分**：Real-ESRGAN x4plus（BSD-3），CUDA/ONNX，30 系+ 启用；
- **补帧**：RIFE 4.25 lite（MIT），40 系+ 启用；
- **时序一致性（后续）**：RAFT/光流 + 前后帧融合，减少逐帧超分闪烁；先做研究接口，不承诺首版；
- UI 文案：**"RTX 增强 / 开源模型超分"**，绝不标注为 DLSS。

### 3.2 可选适配（不随仓库分发）

- 预留 `IRtxVideoAdapter` 接口：
  - `NvidiaVfxAdapter`：调用 NVIDIA Video Effects SDK 的 VSR / VideoFrameGeneration（需用户自行安装 SDK、接受 NVIDIA 许可）；
  - 仅在检测到 RTX 20 系+、SDK 可用时启用；失败回退开源模型；
  - 不打包 NVIDIA 二进制/模型，避免许可与体积问题。

### 3.3 实验性外部滤镜（用户要求尝试）

**video2dlssnr** 是目前最可用的外部 CLI：

- MIT 封装，核心 `video2dlssnr.exe` 为纯 C++17 + D3D12，图片模式**不需要 Python**：
  ```
  video2dlssnr.exe --nr-run --in photo.png --out out_dir [--nr-scale 2]
  ```
  输出 `<name>_nr.png`，可加 `--nr-orig`/`--nr-diff`；内部调用 NVIDIA DLSS SR + Neural Rendering（NGX feature 18），NVIDIA 组件受 NVIDIA 条款约束；
- 要求 RTX 显卡 + 驱动 616.56+（本机 RTX 5070 / 621.01 满足）；
- 发布包约 247 MB，包含运行时；**不进入 Git 仓库、不随 LumaCraft 分发**；
- LumaCraft 只做**外部工具适配器**：
  - 用户在设置中选择 `video2dlssnr.exe` 路径，默认关闭；
  - 图片滤镜：调用 CLI，读取 `_nr.png`，显示前后对比；
  - 视频：官方推荐 `nr_video.py`（Python）——违反我们“Windows 无 Python”的约束，因此首版只做图片滤镜；视频可后续用 `--nr-video` 原始帧管道实现；
  - 失败/驱动不支持/未安装 → 明确提示并回退开源模型；
  - UI 标注“实验性、非官方、NVIDIA 组件受其条款约束”。
- **OpenDLSS-NR**：MIT 代码，但需要自备 141 MiB 权重、Vulkan/C++ 构建、无图片文件 CLI；不适合直接嵌入，仅作研究参考。
- **不把 Real-ESRGAN 叫作 DLSS**；DLSS 5 开关只在实验性外部工具可用时出现，并注明来源。

### 3.4 明确不采用

- **OpenDLSS-NR 直接集成**：需自备权重、Vulkan/C++ 构建、无文件 CLI，工程与合规成本过高；
- **把 Real-ESRGAN 叫作 DLSS**：虚假宣传，答辩会被追问穿帮；
- **50 系专属 DLSS 5 开关**：DLSS 5 需要游戏/NGX 集成，本应用不提供官方实现；实验性外部工具单独标注。

### 3.4 分档功能（与 GPU 能力绑定）

| 档位 | 开源超分 | RIFE 补帧 | NVIDIA VFX 适配（可选） | DLSS 5 |
| --- | --- | --- | --- | --- |
| 50 系 | ✅ 最高质量 | ✅ | ✅（若安装 SDK） | ❌ 不提供 |
| 40 系 | ✅ | ✅ | ✅（若安装 SDK） | ❌ |
| 30 系 | ✅ | ❌（可手动尝试） | ✅（若安装 SDK） | ❌ |
| 20 系及以下/无 N 卡 | CPU 回退 | ❌ | ❌ | ❌ |

---

## 4. 视频处理管线（我们已实现/规划）

```
视频 → FFmpeg 抽帧 → RIFE 补帧（40系+）→ Real-ESRGAN 超分（30系+）→ FFmpeg 编码
                     ↑ 可选：RAFT 光流 → 时序融合（后续，减少闪烁）
```

- 逐帧超分 + 补帧是**非时序**方案，可能出现闪烁；后续用光流融合提升稳定性；
- 所有模型按需下载、SHA256 校验、许可证展示；
- 失败回退原视频并保留日志。

---

## 5. 参考来源

- [OpenDLSS-NR 报道（Vulkan DLSS 5 重实现）](https://gigazine.net/gsc_news/en/20261002-opendlss-nr)
- [video2dlssnr（MIT 管线 + NGX）](https://cdn.jsdelivr.net/gh/DaniilSokolyuk/video2dlssnr@main/README.md)
- [NVIDIA Video Effects SDK（VSR/Frame Generation）](https://docs.nvidia.com/maxine/vfx/1.3.0/nvidia-vfx-sdk-user-guide.pdf)
- [NVIDIA RTX VSR ComfyUI 长视频节点](https://github.com/tritant/ComfyUI_NVIDIA_RTX_VSR_Long_Video)
- [fast-rtxvsr（RTX VSR CLI）](https://github.com/glarsson/fast-rtxvsr)
- [Video2X（Real-ESRGAN + RIFE）](https://github.com/gmh5225/video2x)
- [OptiScaler（游戏 DLSS/FSR 桥接）](https://relatedrepos.com/gh/NIGos/dlss5-bridge)
- [DLSS5RAFTFlow（RAFT 光流）](https://comfy.icu/node/DLSS5RAFTFlow)
- [RIFE 4.25 lite ONNX（MIT）](https://huggingface.co/t9749/rife-4.25-lite-onnx)
- [NVIDIA DLSS 官方](https://www.nvidia.com/en-us/geforce/technologies/dlss/)
