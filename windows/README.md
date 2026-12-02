# LumaCraft Windows（Core 层 · 免 Python）

本目录是 LumaCraft 的 Windows 桌面端解决方案，当前交付 **Core 层与单元测试**。
WPF 客户端（LumaCraft.Studio，含深色主题、工作流画布、前后对比等精美可视化）
是独立组件，将直接复用本层 API；本目录不包含、也不依赖 Python 运行时。

## 目录结构

```
windows/
├── LumaCraft.sln
├── Directory.Build.props              # 统一语言版本 / 可空注解 / 版本号
├── LumaCraft.Core/                    # net11.0 核心库
│   ├── Lut/                           # .cube 解析、三线性插值、6 个代码生成预设
│   ├── Imaging/                       # SkiaSharp 编解码 / EXIF 方向 / 张量转换
│   ├── Models/                        # 模型目录、下载器（Range 续传 / SHA256）、本地导入
│   ├── Inference/                     # ONNX Runtime GPU（CUDA 优先、CPU 回退）、分块推理
│   └── Workflow/                      # JSON DAG 校验、拓扑执行引擎、节点注册表与内置节点
├── LumaCraft.Tests/                   # xunit 单元测试（net11.0）
├── models/catalog.json                # 模型目录（Hugging Face 来源 + 许可证）
└── workflows/                         # 预设工作流：快速增强 / 胶片风格 / 印刷 4K
```

固定依赖：`Microsoft.ML.OnnxRuntime.Gpu 1.32.0`、`SkiaSharp 4.158.0`；
测试使用 `xunit 2.9.3` + `Microsoft.NET.Test.Sdk` + `xunit.runner.visualstudio`。

## 构建与测试

```powershell
$env:NUGET_PACKAGES = "D:/AI/ICT/.buildtools/nuget-packages"
cd D:/AI/ICT/windows
dotnet build LumaCraft.sln -c Release
dotnet test LumaCraft.Tests/LumaCraft.Tests.csproj -c Release
```

## 发布与安装包（多文件 / setup.exe）

Windows 端不要求单文件 exe。推荐发布为**多文件程序目录**（exe + 多个 DLL + ONNX Runtime/SkiaSharp 原生库），再用 Inno Setup 生成 `setup.exe`：

```powershell
cd D:/AI/ICT/windows
powershell -ExecutionPolicy Bypass -File scripts/publish-windows.ps1
# 安装 Inno Setup 6 后：
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1
# 没有 Inno Setup 时可生成便携 ZIP：
powershell -ExecutionPolicy Bypass -File scripts/build-installer.ps1 -PortableZipFallback
```

- 输出目录：`windows/dist/LumaCraft-Studio/`、`windows/dist/installer/LumaCraft-Studio-Setup.exe`；
- 默认 `win-x64` 自包含（目标机器无需预装 .NET），`-FrameworkDependent` 可生成轻量版；
- 安装包按用户安装到 `%LOCALAPPDATA%\Programs\LumaCraft Studio`，无需管理员；
- 不打包 ONNX 权重/NVIDIA 专有二进制；CUDA/cuDNN 缺失时回退 CPU；
- 用户设置/模型/工作流/导出默认保留，不随卸载删除；
- 构建过程不使用 Python。详见 `installer/README.md`。

## 模型

`models/catalog.json` 内置 9 个可选下载模型（不随仓库分发权重）：

| id | 用途 | 许可证 |
| --- | --- | --- |
| `heart-4x-otf-gan-fp32` | 高质量 4x 超分（当前推荐） | Apache-2.0 |
| `realesrgan-x4plus-fp16` | 通用 4x 超分（CUDA） | BSD-3-Clause |
| `realesrgan-x4plus-int8` | 通用 4x 超分（CPU 回退） | BSD-3-Clause |
| `nafnet-denoise-sidd-w64` | NAFNet-SIDD 降噪 | MIT |
| `nafnet-deblur` | NAFNet 去模糊（固定 512 分块补边） | MIT |
| `restoreformerpp-512` | RestoreFormer++ 人脸修复 | Apache-2.0；FFHQ 为 CC BY-NC-SA |
| `birefnet-lite-fp16` | BiRefNet-lite 主体分割（当前推荐） | MIT |
| `birefnet-lite-int8` | BiRefNet-lite 主体分割（轻量） | MIT |
| `rife-v425-lite` | RIFE 4.25 Lite 视频补帧 | MIT |

- 每个内置条目都记录明确的 `sha256` 与 `sizeBytes`；下载后由模型管理器校验。
- RestoreFormer++ 代码/权重为 Apache-2.0，但训练数据 FFHQ 为 CC BY-NC-SA
  （非商用/相同方式共享），商用前请自行评估；节点当前不做人脸检测裁切。
- 下载写入 `*.part`，校验通过后才原子替换目标文件；支持取消、断点续传、
  指数退避重试、磁盘空间预检查与本地 `.onnx` 导入。

## 工作流

工作流为 JSON DAG，节点类型：`load` / `resize` / `upscale` / `lut` / `sharpen` / `save` /
`autoGrade` / `beautify` / `denoise` / `deblur` / `faceRestore` / `segmentSubject` /
`localAdjust` / `colorWheels` / `qualifier` / `dlssNr`。
引擎执行前校验：唯一 id、边端点存在、禁止自环与重复边、无环、节点类型已注册；
首版每个节点最多一条输入边（无合并节点）。

```json
{
  "name": "快速增强",
  "nodes": [
    { "id": "load",    "type": "load",    "params": {} },
    { "id": "upscale", "type": "upscale", "params": { "model": "realesrgan-x4plus-fp16", "scale": 4, "tileSize": 256, "tileOverlap": 16 } },
    { "id": "save",    "type": "save",    "params": { "format": "png", "suffix": "_enhanced" } }
  ],
  "edges": [["load", "upscale"], ["upscale", "save"]]
}
```

预设工作流中的 `load.path` 留空，由调用方（Studio / 批处理）填入实际图片路径后执行。
`WorkflowEngine` 提供节点级进度、整体进度、日志流、取消与超时；位图采用引用计数管理，
直通节点（save 返回输入）与多分支共享同一位图时不会提前释放。

## 已知限制

- CUDA 执行提供程序在**会话创建**失败时会自动回退 CPU；运行期 CUDA 错误不会自动重建
  CPU 会话（TODO：后续按需实现运行期回退），错误消息会提示改用 int8 CPU 模型。
- ONNX Runtime 的会话创建是同步且不可取消的（运行时暂未提供加载取消 API）。
- 固定输入尺寸的模型通过黑边 padding 适配，分块尺寸需小于等于模型输入尺寸。
- 工作流暂不支持多输入合并节点（如“混合两张图”），可在注册表中扩展新节点类型。
- 大图受像素上限保护：默认输入 40 MP、输出 64 MP、单边 32768；超限会给出明确提示。
