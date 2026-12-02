# 开源专用美化模型调研（非扩散大模型）

> 目标：为 Windows 强化版与手机端选择**轻量、专用、可商用/可控许可**的模型；不使用 Stable Diffusion 类大模型。
> 原则：不内置权重，按需下载、SHA256 校验、UI 展示许可证；无法确认许可的模型默认不接入。

---

## 1. 选型结论

| 模型 | 用途 | 许可证 | 接入状态 | 说明 |
| --- | --- | --- | --- | --- |
| **HEART 4x OTF GAN** | 高质量 4x 超分 | Apache-2.0（训练集 CC0） | ✅ 新增，当前推荐 | 动态 [b,3,H,W]→4x；建议 128/256 分块控制显存 |
| **Real-ESRGAN x4plus** | 通用 4x 超分/回退 | BSD-3-Clause | ✅ 保留 | FP16 / INT8 ONNX，CPU/CUDA 兼容基线 |
| **NAFNet-SIDD width64** | 降噪 | MIT | ✅ 新增 | 同尺寸动态输入；约 446 MB，建议分块 |
| **NAFNet Deblur** | 去模糊 | MIT | ✅ 保留 | 量化 ONNX 仅 512×512 稳定，节点按 512 分块/补边 |
| **RestoreFormer++** | 人脸修复/增强 | Apache-2.0 代码/权重；**训练集 FFHQ 为 CC BY-NC-SA** | ✅ 新增（合规提示） | 固定 512、[-1,1]、多输出取张量 0；不做人脸检测裁切 |
| **BiRefNet-lite** | 主体/前景分割 | MIT | ✅ 新增，替换 U²-Net | 固定 1024、ImageNet 归一化、输出 logits 需 sigmoid |
| **RIFE 4.25 lite** | 视频补帧（40 系+） | MIT | ✅ 保留 | img0/img1/timestep → frame；H/W 需 64 倍数 |
| **LaMa** | 物体消除/修复 | Apache-2.0（原始仓库） | ⏳ 二期 | 先做局部调色与主体分割，消除后续 |
| ~~GFPGAN / GPEN~~ | 人脸修复 | 含 NVIDIA/DFDNet 非商用组件或许可证不明 | ❌ 已移除 | 不满足商用硬约束 |
| ~~U²-Net 当前镜像~~ | 主体分割 | 镜像未标许可证 | ❌ 已移除 | 改用 BiRefNet-lite |
| ~~CodeFormer~~ | 人脸修复 | NTU S-Lab 1.0（**非商用**） | ❌ 不接入 | 许可证不允许商用分发 |
| ~~Zero-DCE~~ | 低照增强 | 学术/非商用 | ❌ 不接入 | 许可风险 |
| ~~MODNet~~ | 人像抠图 | 上游 CC BY-NC-SA（ONNX 镜像标注不一） | ❌ 不接入 | 许可证冲突 |

---

## 2. 具体来源

### HEART 4x OTF GAN（Apache-2.0，训练集 CC0）
- 上游/ONNX：`https://huggingface.co/Phips/HEART`
- 文件：`onnx/heart_4x_otf_gan_fp32_op17.onnx`（74,981,175 字节，SHA-256 `19e8700c…12084a7`）
- 输入 `[b,3,H,W]` RGB 0..1 动态尺寸，输出 4x；建议 128/256 分块，注意 window-32 网格纹。
- 用于高质量 4x 超分；Real-ESRGAN 继续作为通用/CPU 回退。

### Real-ESRGAN（BSD-3-Clause）
- `https://huggingface.co/moonbox-dev/Real-ESRGAN-ONNX`
- 文件：`fp16/model.onnx`（33,748,905 字节）、`int8/model.onnx`（17,166,237 字节），SHA-256 已写入目录。
- 用于超分节点；CUDA 优先 fp16，CPU 回退 int8。

### NAFNet 去噪/去模糊（MIT）
- 去噪：`https://huggingface.co/hugglyberry/upscale-and-refine-models` → `NAFNet-SIDD-width64.onnx`（467,748,365 字节，SHA-256 `9b8d0cf8…a4d40`）
- 去模糊：`https://huggingface.co/SachaDee/nafnetImageDebluring` → `deblurring_nafnet_2025may.onnx`（91,736,251 字节，SHA-256 `07263f41…bc9587`）
- 去模糊量化模型仅 512×512 稳定，节点默认 512 分块/补边；小图也会补边后裁回。

### RestoreFormer++（Apache-2.0，FFHQ 数据集合规提示）
- ONNX：`https://huggingface.co/dnnagy/RestoreFormerPlusPlus`
- 文件：`RestoreFormerPlusPlus.onnx`（298,068,930 字节，SHA-256 `d589614d…da8bd`）
- 固定输入 [1,3,512,512]，RGB 归一化到 [-1,1]；输出 15 个张量，仅张量 0 的恢复图有效。
- 代码/权重标 Apache-2.0，但训练集 FFHQ 为 CC BY-NC-SA，商用前必须自行做法务确认；目录已明示。
- 当前节点不做人脸检测/裁切，而是整图 512 分块，可能修改非人脸区域。

### BiRefNet-lite（MIT）
- ONNX：`https://huggingface.co/moonbox-dev/BiRefNet_lite-ONNX`（FP16 / INT8）
- 许可证：`https://github.com/ZhengPeng7/BiRefNet/blob/main/LICENSE`（MIT）
- 固定输入 [1,3,1024,1024]，RGB 0..1 + ImageNet mean/std；输出 [1,1,1024,1024] 为 logits，必须 sigmoid 后缩放回原图。
- 用于主体/前景分割与局部调色掩膜；1024 输入 CPU 内存/时间开销较高。

### RIFE 4.25 lite（MIT）
- `https://huggingface.co/t9749/rife-4.25-lite-onnx`
- 文件：`rife_v425lite.onnx`（约 22.7 MB，SHA-256 `702802d0862ab78f2d72133c6bc3768e7e89b81756f7cd51d1055a2fe3d06577`）
- 输入：`img0`、`img1`（[1,3,H,W]，RGB 0-1，H/W 为 64 倍数）、`timestep`（[1,1,1,1]）；输出：`frame`
- 用于 40 系+ 视频补帧；上游 Practical-RIFE 为 MIT。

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

- [HEART（Hugging Face）](https://huggingface.co/Phips/HEART)
- [Real-ESRGAN-ONNX（Hugging Face）](https://huggingface.co/moonbox-dev/Real-ESRGAN-ONNX)
- [NAFNet 去噪模型集合（Hugging Face）](https://huggingface.co/hugglyberry/upscale-and-refine-models)
- [NAFNet Deblur（Hugging Face）](https://huggingface.co/SachaDee/nafnetImageDebluring)
- [RestoreFormer++（GitHub）](https://github.com/wzhouxiff/RestoreFormerPlusPlus)
- [BiRefNet（GitHub）](https://github.com/ZhengPeng7/BiRefNet)
- [BiRefNet-lite ONNX（Hugging Face）](https://huggingface.co/moonbox-dev/BiRefNet_lite-ONNX)
- [RIFE 4.25 lite ONNX（Hugging Face）](https://huggingface.co/t9749/rife-4.25-lite-onnx)
- [LaMa 上游（GitHub）](https://github.com/advimman/lama)
- [CodeFormer（非商用许可证）](https://github.com/sczhou/CodeFormer)
