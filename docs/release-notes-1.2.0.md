# LumaCraft 1.2.0 发行说明

发布日期：2026-12-03  
版本号：**1.2.0**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.0`

## 本版重点

### 1. CUDA 推理真正可用，并适配不同环境

1.1.4 只做到“缺少 cuDNN 时回退 CPU”；1.2.0 补齐运行库发现与安装路径：

- `CudaRuntimeLocator` 按以下顺序查找 CUDA/cuDNN，并把目录前置到**进程级 PATH**（不修改系统环境变量）：
  1. `LUMACRAFT_CUDA_DIR`（可指向 bin 或安装根目录，分号分隔多个）；
  2. `%LOCALAPPDATA%\LumaCraft\runtime\cuda\bin`（推荐，不随主安装包分发）；
  3. 程序目录旁的 `cuda\bin`（便携版）；
  4. `CUDA_PATH\bin` / `CUDA_PATH\bin\x64`；
  5. `C:\Program Files\NVIDIA\CUDNN\v9*\bin`（含 `bin\13.0\x64`、`bin\12.9\x64`）。
- `windows/scripts/install-cuda-runtime.ps1` 从 PyPI 下载与 ONNX Runtime 1.32 匹配的
  **cuDNN 9（CUDA 13 构建）**，校验 SHA-256 后安装到用户运行库目录；重启 Studio 即生效。
- 创建会话前预检 cuDNN 9 / cuBLAS：不满足就回退 CPU，并给出可操作原因；
  不会等到第一个 Conv 节点才报“模型运行失败”。
- 内嵌 ONNX Runtime 1.32 GPU 版本按 CUDA 13 + cuDNN 9 构建，不承诺任意 CUDA 版本都能用 GPU；
  CUDA 12、无 cuDNN、老显卡或驱动不匹配时统一 CPU 推理，模型仍可运行。
- 本机实测：安装 cuDNN 9 后 HEART / Real-ESRGAN / LaMa 均走 CUDA；不安装时走 CPU。

### 2. P2P / 手机电脑连接

- MQTT 订阅确认改为在超时内循环读取，忽略 PUBLISH/PINGRESP，校验 packetId 与返回码；
- MQTT broker 增加 `broker.emqx.io`、`broker.hivemq.com` 备用；
- STUN 增加 `stun.l.google.com:19302`、`stun.cloudflare.com:3478`、`stun.nextcloud.com:443`；
- 手机端（Android/Harmony）候选地址过滤 `198.18.0.0/15` fake-IP、169.254、组播/0 网段；
- Windows 端不再把 Clash/Meta TUN、WireGuard、Tailscale、VMware/VirtualBox/Hyper-V 等
  虚拟网卡地址作为 P2P 候选广播给手机；VPN 软件可继续运行；
- 保留“广播 → 已保存 endpoint → MQTT 加密 discover/endpoints”的自动发现顺序。

### 3. AI 去水印节点 `watermarkRemoval`

- 使用 **LaMa**（Large Mask inpainting，Samsung Research，Apache-2.0）ONNX 模型；
- 掩膜模式：
  - `corner`（默认）：右下角矩形；
  - `bottom`：底部整条；
  - `rect`：自定义比例矩形；
  - `ocr`：用 OCR 行框定位底部/顶部的小文字；
  - `auto`：OCR 候选 + 右下角兜底；
- 支持 `padding`、`feather`、`maxSide`（默认 2048）、CUDA 优先；
- LaMa 只按掩膜（羽化后）合成回原图，掩膜外像素保持不变；
- 模型可选下载：`lama-inpaint-fp16`（110 MB，SHA-256 已记录，hf-mirror 镜像）；
- 模型缺失/推理失败时回退原图并记录日志，不阻断整条工作流。

### 4. OCR 文字提取 → 独立文档 `ocrDocument`

- 使用 Windows 系统 OCR（Windows.Media.Ocr），离线、无需下载模型；
- 支持系统已安装的 OCR 语言包（中文 `zh-Hans-CN`、英文 `en-US` 等）；
- 输出格式：`md`（默认）/ `txt` / `docx`（内置最小 OOXML 写入，不引入文档库）；
- 文档路径写入 `WorkflowStateKeys.SavedFiles`，与图片 `save` 输出**互相独立**：
  即使图片链路不保存，OCR 文档仍会生成；节点把输入图原样传给下游；
- 参数：语言、格式、输出路径/目录、后缀、覆盖、是否附带坐标；
- 大图按 `OcrEngine.MaxImageDimension` 与 4096px 上限缩放，识别后坐标换算回原图。

### 5. 图片尺寸兼容

- HEART 等模型内部 reflect pad 要求每边至少 17px；超分节点先边缘复制补边，推理后裁回，
  1×1、17×13 等极端尺寸不再失败；
- 其余模型继续使用动态分块/固定尺寸补边，支持任意宽高比；
- 超大图仍受 `maxOutputPixels`（默认 6400 万）保护，超出时给出明确提示。

### 6. 手机人物归类修正

- 人脸匹配阈值适度放宽：dHash 14→16、embedding 0.30→0.34、综合 0.18→0.21；
  自动合并阈值 0.13→0.18，并允许每个人物保留 12 个代表特征，减少同一人被拆成多组；
- 人物扫描新增游戏/录屏过滤：文件名/相册名含 game/游戏/xbox/steam/录屏，
  或“屏幕比例 + 无相机 EXIF”的图片不参与人物归类，避免游戏角色/CG 被收进人物小类；
- 相机 EXIF 明确的 16:9 照片仍会参与人脸检测，不按截图一概排除；
- Android 与 HarmonyOS 使用同一组阈值和过滤规则。

### 7. 手机 AI 滤镜直接出片（参考大疆观感）

- 移除相机拍摄后的“端侧智能建议”卡片与设置项；不再让用户在三张建议卡里选择；
- AI 滤镜在拍摄时直接生成 `_AI` 副本，原图永久保留；
- 风景场景参数向大疆无人机的“干净 HDR”观感调整：
  高光压缩 1.05→1.18、阴影提亮 0.04→0.08、清晰度 0.22→0.30、
  自然饱和度 0.18→0.22、锐化 1.10→1.15；白平衡混合 1.0→0.70，保留天空蓝；
- Android 与 HarmonyOS 的 `AiSceneTuning` 数值保持一致；
- 手动选择 LUT 仍会暂停本次 AI 滤镜，避免自动与手动叠加。

### 8. AI 滤镜按成片直方图自动修正曝光

在原有场景调参基础上，AI 副本新增中位亮度自动曝光修正（限制 ±0.35 EV）：
偏暗提亮、偏亮压暗；人像/夜景目标略低、文档略高。只作用于 `_AI`，不影响 `_AUTO` 与原图。

### 9. Windows 工作流启动与导出

- 启动时不再自动加载任何工作流；只把上次使用的工作流预先选中，
  必须在工作流面板点击“加载”才会进入画布；
- 工作流面板增加“导出”按钮：把当前工作流另存为 JSON，可选择任意文件夹；
- 新增“导出文件夹”设置：可手动输入、选择或打开；留空时回落到
  `%LOCALAPPDATA%\LumaCraft\workflows`；
- “保存”仍写入工作流库，导出不会修改库里的原文件。

### 10. 工作流命名与调色双向同步

- 新建工作流点击“保存”时弹出命名对话框，必须输入名称后才写入工作流库；
  已存在的用户工作流直接保存，不再重复询问；
- 加载工作流后，把 colorWheels/curves/colorAdjust/lut/denoise/sharpen/upscale 参数
  反向同步到调色页，调色页立即显示该工作流的参数；
- 调色页参数变化后自动写回当前工作流；加载过的工作流保留原名称与文件路径，
  不再新建多余副本，也不再提示“点击生成工作流覆盖”；
- 移除工具栏“自动同步工作流”开关，自动同步始终开启，不需要用户点击。

## 构建与验证

- Windows：单元测试 394 项通过；Studio Release 发布 + 安装包构建通过；
- Android：`app-gallery` 46 项、`app-camera` 33 项单元测试通过；release APK 签名；
- HarmonyOS：LumaCamera / LumaGallery release HAP 构建通过；
- 本机 CUDA 验证：安装 cuDNN 9 后 `DescribeModel` 返回 `cuda=True`，
  LaMa 256×128 去水印、HEART 64×64 超分均成功；
- MQTT 真实公共 broker 端到端发现测试通过（`DISCOVERY_OK`）。

## 产物

- `LumaCraft-Studio-Setup-1.2.0.exe`
- `LumaCamera-1.2.0-release.apk`
- `LumaGallery-1.2.0-release.apk`
- `LumaCamera-1.2.0-unsigned.hap`
- `LumaGallery-1.2.0-unsigned.hap`
- `install-cuda-runtime.ps1`（可选，CUDA 运行库安装）
- `SHA256SUMS.txt`

## 已知限制

- LaMa 训练数据 Places365 的商用授权需自行评估；权重不随安装包分发。
- 去水印的“自动”掩膜是启发式（角/底/OCR 小文字），复杂全屏水印需要手动矩形；
  不做生成式换脸/内容重绘。
- OCR 依赖 Windows 语言包，复杂版式、竖排、手写体的准确率取决于系统引擎；
  macOS/Linux/Harmony 宿主未接入该节点。
- CUDA 13 + cuDNN 9 才启用 GPU；其他 CUDA 版本回退 CPU，不崩溃但不加速。
- 真实双网络（家庭宽带 + 手机 5G）P2P 打洞仍需现场验收；对称 NAT 需要中继。
