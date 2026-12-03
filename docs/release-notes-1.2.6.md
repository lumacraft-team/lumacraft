# LumaCraft 1.2.6 发行说明

发布日期：2026-12-03  
版本号：**1.2.6**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.6`

本版解决跨网络传图“上传成功但处理/回传失败”和“仍然很慢”的两个直接原因。

## 1. 下行只发手机所在的 broker（关键）

此前电脑不知道手机连的是哪个公共 broker，ACK/处理结果会**同时发布到全部 4 条连接**：

- 每帧都要等最慢的一条连接（单条发布超时 5 秒）；
- 4 倍上行流量，容易触发公共 broker 限流；
- 手机窗口很快被未确认帧占满，表现为“传了 200 KB 就不动”。

现在手机在 `OPEN` 帧里附带自己所在 broker 的 `host:port`；
电脑的 `MqttBrokerPool.PublishToAsync` 只向该连接发布 ACK、进度与结果。
找不到匹配时才回退到全部连接。

旧版手机不带该字段，新版电脑自动回退到原行为，不需要同时升级；
但要获得提速，电脑与手机都需要 1.2.6。

## 2. 处理成功但回传失败不再误报“处理失败”

以前结果回传抛异常会被归到 `P2P 处理任务失败`，手机显示“处理失败”。
现在分开记录：

- 工作流本身失败 → `P2P 处理任务失败`；
- 工作流完成、结果已写入“电脑处理结果”，仅回传失败 → 日志提示
  “结果已保存，但回传失败，可在手机‘电脑结果’里重新下载”。

配合 1.2.5 的结果持久化，手机重连后可以直接从“电脑结果”取回。

## 3. 相册识别不到 LumaCamera

Android 11+ 包可见性漏了相册 → 相机方向：

```xml
<queries>
    <package android:name="com.lumacraft.camera" />
</queries>
```

已补上，相册的“打开相机”可以正常解析并启动相机。

## 4. 兼容性

- 1.2.5 手机连接 1.2.6 电脑：可用，但没有 broker 定向，速度仍受限；
- 1.2.6 手机连接 1.2.5 电脑：可用，旧电脑忽略 OPEN 里的 broker 字段；
- 已配对设备无需重新配对。

## 构建与验证

- Windows：`dotnet build` 通过，LCT1 单元测试 6 项通过；
- Android：`compileDebugKotlin` 通过；
- HarmonyOS：构建通过（未签名 HAP）。

## 产物

- `LumaCraft-Studio-Setup-1.2.6.exe`
- `LumaCamera-1.2.6-release.apk`
- `LumaGallery-1.2.6-release.apk`
- `LumaCamera-1.2.6-unsigned.hap`
- `LumaGallery-1.2.6-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- 多连接并行分片仍未实现；当前先通过 broker 定向与单隧道续传改善；
- 结果下载不支持断点续传；
- 公共 broker 的带宽与稳定性没有 SLA。
