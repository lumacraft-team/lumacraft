# LumaCraft 1.2.4 发行说明

发布日期：2026-12-03  
版本号：**1.2.4**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.4`

本版重点是跨网络图片传输的稳定性：修复 MQTT 中继“能连上、能看到工作流、传图失败”，
并补上 LUT 的可编辑下拉与 `.look` 支持。

## 1. 修复 MQTT 中继传图中断

跨网络实测中，工作流列表（小帧）正常，但上传大图时只传了 3–4 个分片（约 200 KB）就停住。
原因是隧道在有未确认数据时**没有超时检测**：broker 半开或对端掉线后，发送方会一直等 ACK，
上层看到的就是“传输失败”或无限等待。

现在：

- LCT1 增加 30 秒活性检测：有未确认数据且 30 秒收不到任何帧，主动判定隧道假死；
- 手机端捕获该失败后**自动重连并重发 PUT_BEGIN**，电脑按同一个 `transferId`
  从 `.lumacraft-part` 的断点继续接收；
- 修复并行建链残留会话导致的“电脑拒绝建立 MQTT 中继会话”：不同 session 的新 OPEN
  会原子替换旧会话，旧会话收尾只移除自己。

## 2. MQTT keepalive

Android 端补齐 PINGREQ：CONNECT 声明 keepalive 60 秒，但此前只有 Windows/Harmony 会发心跳。
电脑处理 AI 工作流时可能几分钟没有数据，broker 会断开连接，导致结果回传失败。
现在三端都会在空闲时每 30 秒发 PINGREQ。

## 3. LUT

- 工作流 LUT 参数改成**可编辑下拉框**：可以直接选内置预设
  （`identity / film / teal-orange / bw / sunset / cool`），也可以手输 `.cube` 文件名或绝对路径；
- 新增 `.look`（SpeedGrade）支持：调色页“导入 .cube / .look”会校验并复制到
  `%LOCALAPPDATA%\LumaCraft\luts`，工作流里填文件名即可；
- `.look` 需包含 `LUT_3D_SIZE` 与 0..1 浮点数据，格式不符会给出明确错误；
- `.3dl` / `.csp` 暂未支持。

## 4. 兼容性

- 新版客户端连接旧版电脑时仍然回落到 4 KiB × 8 帧；
- 旧版客户端连接新版电脑不受影响；
- 已配对设备无需重新配对。

## 构建与验证

- Windows：`dotnet build` 通过，LCT1 单元测试 6 项通过；
- Android：`:app-gallery:compileDebugKotlin` 通过；
- HarmonyOS：LumaCamera / LumaGallery `assembleHap` 构建通过（未签名 HAP）。

## 产物

- `LumaCraft-Studio-Setup-1.2.4.exe`
- `LumaCamera-1.2.4-release.apk`
- `LumaGallery-1.2.4-release.apk`
- `LumaCamera-1.2.4-unsigned.hap`
- `LumaGallery-1.2.4-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- 公共 broker 是共享设施，速度与稳定性没有 SLA；
- LCT1 单会话上限 64 MiB；断点续传只覆盖上传，结果下载仍会从头开始；
- 对称 NAT / CGNAT 下直连可能失败，此时依赖公共中继。
