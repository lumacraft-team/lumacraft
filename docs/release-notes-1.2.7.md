# LumaCraft 1.2.7 发行说明

发布日期：2026-12-03  
版本号：**1.2.7**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.7`

本版补齐多连接并行、网络恢复续传、平滑进度、电脑相册下载与远程处理独立入口。

## 1. 多连接并行（最多 4 条 broker）

手机端不再只连一个 broker：

- Android / Harmony 同时连接全部可达公共 broker，数据帧轮询发布；
- 电脑本来就在所有 broker 上订阅，收到乱序帧后由 LCT1 按 seq 重组；
- ACK 仍只发手机声明的主 broker（1.2.6 的 broker 定向）；
- 单条连接被限速时，吞吐可以叠加；至少一条成功即可工作。

公共 broker 可能按客户端限流，实际加速幅度取决于网络与 broker；如果 4 条仍慢，
再考虑自建 relay。

## 2. 网络恢复后 1 分钟内续传

上传失败后不再立刻放弃：

- 60 秒窗口内每 3 秒重连一次；
- 重连后重发 `PUT_BEGIN`，电脑按同一个 `transferId` 从 `.part` 断点续传；
- 超过 60 秒才判定失败。

## 3. 平滑进度

- 上传进度从每 8 个分片更新一次改为**每个分片**更新；
- 进度条使用动画过渡（`setProgressCompat(..., true)`），不再整段跳跃。

## 4. 手机从电脑相册下载

新增协议：

- `LIST_ALBUM`：列出电脑 `Pictures` 下最近 600 个图片/视频（含子目录）；
- `GET_ALBUM_FILE`：按相对路径下载，限制在 `Pictures` 内，拒绝 `..` 越界；
- 手机同步页新增 **“电脑相册”** 按钮：列出文件，点选即下载到手机相册（当前为 Android；Harmony 下一步对齐）。

只读，不会修改或删除电脑文件。

## 5. 远程处理独立入口

手机同步页顶部增加两个模式：

- **手机同步**：局域网 HTTP 配对与自动同步；
- **远程处理**：隐藏 HTTP 同步相关控件，只保留 P2P 处理、电脑结果与电脑相册。

两个模式共用配对状态与连接；`SyncActivity` 支持 `EXTRA_REMOTE_ONLY` 直接进入远程模式（当前为 Android；Harmony 下一步对齐）。

## 6. 兼容性

- 多连接需要手机 1.2.7；电脑 1.2.6+ 已支持多 broker 订阅；
- 电脑相册需要电脑 1.2.7；
- 旧版手机连接新版电脑仍按单连接工作。

## 构建与验证

- Windows：`dotnet build` 通过；
- Android：`compileDebugKotlin` 通过；
- HarmonyOS：构建通过（未签名 HAP）。

## 产物

- `LumaCraft-Studio-Setup-1.2.7.exe`
- `LumaCamera-1.2.7-release.apk`
- `LumaGallery-1.2.7-release.apk`
- `LumaCamera-1.2.7-unsigned.hap`
- `LumaGallery-1.2.7-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- 结果下载仍不支持断点续传（上传已支持）；
- 电脑相册与远程模式目前仅 Android，Harmony 待对齐；
- 电脑相册按文件名/时间平铺，暂不支持目录浏览与缩略图；
- `.3dl` / `.csp` LUT 仍未支持；
- 公共 broker 无 SLA。
