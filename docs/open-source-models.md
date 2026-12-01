# 开源专用美化模型调研（非扩散大模型）

> 目标：为 Windows 强化版与手机端选择**轻量、专用、可商用/可控许可**的模型；不使用 Stable Diffusion 类大模型。
> 原则：不内置权重，按需下载、SHA256 校验、UI 展示许可证；无法确认许可的模型默认不接入。

---

## 1. 选型结论

| 模型 | 用途 | 许可证 | 接入状态 | 说明 |
| --- | --- | --- | --- | --- |
| **Real-ESRGAN x4plus** | 超分 | BSD-3-Clause | ✅ 已接入 | FP16 / INT8 ONNX，BSD 干净 |
| **NAFNet Deblur** | 去模糊 | MIT | ✅ 加入目录 | SachaDee ONNX 转换，MIT |
| **GFPGAN v1.4** | 人脸修复/增强 | Apache-2.0（上游含 NVIDIA StyleGAN2、DFDNet 非商用组件） | 🟡 可选 | kp-forks/ReActor ONNX，许可需随附说明；不默认推荐商用 |
| **GPEN-BFR-512** | 人脸修复 | Apache-2.0（上游） | 🟡 可选 | 同上镜像；适合人像增强 |
| **U²-Net / u2netp** | 主体/人像分割（局部调色掩膜） | Apache-2.0（原始仓库） | 🟡 可选 | ONNX 镜像未标许可证，文档注明上游 |
| **LaMa** | 物体消除/修复 | Apache-2.0（原始仓库） | ⏳ 二期 | ONNX 镜像可用；先做局部调色，消除后续 |
| ~~CodeFormer~~ | 人脸修复 | NTU S-Lab 1.0（**非商用**） | ❌ 不接入 | 许可证不允许商用分发 |
| ~~Zero-DCE~~ | 低照增强 | 学术/非商用 | ❌ 不接入 | 许可风险 |
| ~~MODNet~~ | 人像抠图 | 上游 CC BY-NC-SA（ONNX 镜像标注不一） | ❌ 不接入 | 许可证冲突 |

---

## 2. 具体来源

### Real-ESRGAN（BSD-3-Clause）
- `https://huggingface.co/moonbox-dev/Real-ESRGAN-ONNX`
- 文件：`fp16/model.onnx`、`int8/model.onnx`
- 用于超分节点；CUDA 优先 fp16，CPU 回退 int8。

### NAFNet Deblur（MIT）
- `https://huggingface.co/SachaDee/nafnetImageDebluring`
- 文件：`deblurring_nafnet_2025may.onnx`
- 用于去模糊节点；MIT 许可干净。

### GFPGAN / GPEN（Apache-2.0，含第三方条款）
- `https://huggingface.co/kp-forks/ReActor`
- 文件：`models/facerestore_models/GFPGANv1.4.onnx`、`GPEN-BFR-512.onnx`
- 上游 GFPGAN 明确列出 NVIDIA StyleGAN2 与 DFDNet（CC BY-NC-SA）组件；**若用于商业发布需法务复核**。
- 本项目作为可选下载，不随仓库分发权重，并在 UI 展示许可证。

### U²-Net（Apache-2.0）
- 上游：`https://github.com/xuebinqin/U-2-Net`（Apache-2.0）
- ONNX 镜像：`https://huggingface.co/vishnusureshperumbavoor/u2net_onnx`（镜像未标许可证，文档注明上游）
- 用途：电脑端主体掩膜，辅助局部调色；手机端不做重型分割。

### LaMa（Apache-2.0，二期）
- 上游：`https://github.com/advimman/lama`（Apache-2.0）
- ONNX 镜像：`https://huggingface.co/anyisalin/big-lama-onnx`（镜像未标许可证）
- 用途：物体消除/修复；首版不接入，避免范围膨胀。

---

## 3. 不使用扩散模型的原因

- 体积大（数 GB）、显存占用高、推理慢，不适合桌面工具与手机；
- 生成式模型容易改变人物身份/细节，不符合"美化"而非"重绘"的定位；
- 许可证与内容安全风险更高；
- 专用模型（超分/去噪/去模糊/人脸修复/分割）体积小、可解释、速度快，更符合比赛演示与真实落地。

---

## 4. 下载与合规策略

1. 模型不进入 Git 仓库（`.gitignore` 已忽略 `*.onnx`）；
2. 首次使用时按需下载到 `%LOCALAPPDATA%/LumaCraft/models`，支持断点续传、进度、取消；
3. 计算并展示 SHA256；校验失败删除并提示；
4. 每个模型展示许可证、来源 URL、大小；首次使用需确认；
5. 许可证不明或无明确授权的模型不进入默认目录；
6. 手机端不跑上述重型模型；使用启发式分析 + 轻量掩膜，保证流畅。

---

## 5. 参考来源

- [Real-ESRGAN-ONNX（Hugging Face）](https://huggingface.co/moonbox-dev/Real-ESRGAN-ONNX)
- [NAFNet Deblur（Hugging Face）](https://huggingface.co/SachaDee/nafnetImageDebluring)
- [ReActor 人脸修复 ONNX（Hugging Face）](https://huggingface.co/kp-forks/ReActor)
- [U²-Net 上游（GitHub）](https://github.com/xuebinqin/U-2-Net)
- [LaMa 上游（GitHub）](https://github.com/advimman/lama)
- [GFPGAN 许可证说明](https://github.com/TencentARC/GFPGAN)
- [CodeFormer（非商用许可证）](https://github.com/sczhou/CodeFormer)
