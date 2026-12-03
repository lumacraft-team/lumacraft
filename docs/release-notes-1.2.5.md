# LumaCraft 1.2.5 发行说明

发布日期：2026-12-03  
版本号：**1.2.5**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.5`

本版补上“电脑 → 手机”的结果回取与体积压缩：处理结果在电脑上持久保存，
手机回传失败后可稍后重新下载；工作流与调色页都能控制输出体积。

## 1. 电脑处理结果持久化（电脑 → 手机）

处理完成后，电脑除了回传，还会在同步目录下保存一份：

```
Pictures\LumaCraft Sync\电脑处理结果\
  <原文件名>_<工作流>_<jobId8>.jpg
  <jobId>.json   （名称、大小、SHA-256、工作流、时间）
```

手机同步页新增 **“电脑结果”** 按钮：

- 列出电脑上最近 200 条处理结果；
- 选择任意一条即可重新下载到相册；
- 不再依赖“处理完成时手机恰好在线”。

这也补齐了反向同步的第一种场景：电脑上生成/处理好的图片可以回到手机。
任意电脑相册文件的浏览与批量拉取仍未实现。

## 2. 压缩导出节点（Windows 工作流）

新增 `compress` 节点：

| 参数 | 说明 |
| --- | --- |
| format | jpeg / webp / png |
| quality | 1–100，默认 88 |
| lossless | 勾选后强制 PNG（JPEG 无法无损重编码） |

- 适用于“超分后体积过大”的链路：超分 → compress → save；
- 节点会重新编码并解码一次，降低像素熵；
- 后续 save 节点仍按自己的 format/quality 保存，建议保持一致，避免二次有损；
- PNG 为真无损；JPEG/WebP 为有损重编码。

## 3. 调色页导出压缩

调色页新增 **“导出压缩”** 区块：

- 格式：jpeg / webp / png；
- 质量：1–100；
- 无损：强制 PNG。

这些选项会写入自动生成工作流的 save 节点；修改后自动同步工作流。
调色页此前的 save 默认是 PNG，超分后体积很大；现在默认改为 **JPEG 90**，
需要无损时勾选“无损”。

## 4. 兼容性

- 手机端需要 1.2.5 才能看到“电脑结果”按钮；
- 旧版电脑没有 `LIST_RESULTS/GET_RESULT`，新版手机会收到明确的“不支持”错误；
- 工作流新增 `compress` 节点，旧版 Windows 无法加载含该节点的工作流；
- 已配对设备无需重新配对。

## 构建与验证

- Windows：`dotnet build` 通过，LCT1 单元测试 6 项通过；
- Android：`:app-gallery:compileDebugKotlin` 通过；
- HarmonyOS：构建通过（未签名 HAP）。

## 产物

- `LumaCraft-Studio-Setup-1.2.5.exe`
- `LumaCamera-1.2.5-release.apk`
- `LumaGallery-1.2.5-release.apk`
- `LumaCamera-1.2.5-unsigned.hap`
- `LumaGallery-1.2.5-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- 多连接并行分片传输尚未实现：需要在 LCT1 之上做条带拆分与重组，
  并受公共 broker 速率限制；当前先保证单隧道可靠与可续传；
- 结果下载不支持断点续传，失败会从头开始；
- 压缩节点的“无损”仅对 PNG 成立；JPEG/WebP 为有损。
