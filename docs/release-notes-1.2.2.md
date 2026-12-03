# LumaCraft 1.2.2 发行说明

发布日期：2026-12-03  
版本号：**1.2.2**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.2`

本版是跨网络 P2P 的稳定性与可用性更新，重点修复 Android MQTT 订阅确认解析错误，
并把公共 MQTT 小文件中继（LCT1）正式接入三端。

## 1. 修复 Android 收不到 SUBACK（关键）

Android 端 `Mqtt311Client` 使用 `packet[0].toInt() ushr 4` 判断报文类型。
Kotlin 的 `Byte.toInt()` 会符号扩展，SUBACK 固定头 `0x90` 变成负数，
右移后永远不等于 9，导致客户端**忽略所有 SUBACK**，最终报
“未收到订阅确认”。

修复为 `(packet[0].toInt() and 0xFF) ushr 4`。CONNACK/PUBLISH 因最高位为 0
不受影响，所以此前只表现为订阅失败。

同时修复 Android 加密帧解析：`nonceCounter` 只接受 12 字节 nonce，
但调用方传入了完整 payload，导致 P2P 处理时报“nonce 必须 12 字节”/
“P2P 读取失败”。现在只取 payload 前 12 字节。

## 2. 公共 MQTT 小文件中继（LCT1）

三端新增最后兜底通道：当局域网、IPv6、UDP 打洞、自建中继都不可用时，
通过公共 MQTT broker 转发 LCP2 字节流。

- 方向主题：`lumacraft/p2p/v3/{deviceId}/lct1/up` / `down`；
- 整帧 AES-256-GCM，密钥由 `p2pKey` 派生；
- 4 KiB 分片、8 帧窗口、累计 ACK、1.2 秒重传；
- 单会话上限 8 MiB，只适合小图；
- 详情见 `docs/mqtt-tunnel.md`。

## 3. TLS 8883 与并行 broker

- 接入点顺序：`mqtts://broker-cn.emqx.io:8883`、`mqtts://broker.emqx.io:8883`，
  失败后回退 `mqtt://broker-cn.emqx.io:1883`、`mqtt://broker.codenow.cn:1883`；
- Windows：`SslStream`；Android：`SSLSocket`；HarmonyOS：`TLSSocket`；
- 手机端 `MqttBrokerRacer` 同组并行连接+订阅，第一个 SUBACK 胜出；
- 电脑端 `MqttBrokerPool` 同时连接全部可达 broker，发布向所有连接发送，
  手机落在哪个 broker 都能会合；
- 失败等待从原来的数分钟压到约 20 秒。

## 4. 连接阶段提示

Android / HarmonyOS 手机同步页会显示当前阶段：

- 正在尝试局域网/直连…
- 正在尝试 UDP 打洞…
- 正在尝试自建中继…
- 正在重新发现电脑…
- 正在尝试公共 MQTT 中继…

## 5. 默认工作流

仓库内置 4 个预设，安装后在“工作流”面板直接加载：

| 工作流 | 链路 |
| --- | --- |
| 人像自动增强 | 去水印 → 降噪 → 2x 超分 → 色轮 → 高光/阴影 → 轻锐化 → `_portrait.jpg` |
| 风景 HDR 增强 | 轻降噪 → 色轮 → 高光压缩/阴影提亮 → S 曲线 → 轻锐化 → `_hdr.jpg` |
| 文档 OCR 提取 | OCR → 独立 `_ocr.docx`，图片另存 `_ocr.jpg` |
| 去水印 · 2x 超分 | LaMa 去水印 → 2x 超分 → 轻锐化 → `_clean2x.jpg` |

模型缺失或 CUDA 不可用时，对应节点自动回退，不阻断整条工作流。

## 6. AI 去水印不再“假死”

- 推理前日志输出 `LaMa 设备：CUDA/CPU`、最长边、工作尺寸；
- CPU 回退时最长边自动限制为 **1024px**，默认设置从 2048 降到 **1280**；
- 推理开始/完成分别记录日志，便于判断是在计算还是已卡住；
- CUDA 可用时保持用户设置的最长边。

## 7. 稳定性修复

- `HandleOpen` 加锁原子检查+创建：多个 broker 同时投递 OPEN 时，
  不再出现“两个会话、失败方发 FIN 掐断有效会话”的竞态；
- `MqttBrokerPool` 发布改为并行并加 5 秒超时，单条死连接不再拖住 ACK；
- Android `MqttBrokerRacer` 使用非空哨兵，修复 `LinkedBlockingQueue.put(null)`
  导致的进程崩溃；
- MQTT 客户端发送改为异步可取消，并设置 `SendTimeout`；
- Android P2P 读循环结束时立即清空 `authenticated`/socket，修复“P2P 读取失败”后仍复用死连接的问题。

## 构建与验证

- Windows：单元测试 398 项通过；Studio Release + 安装包构建通过；
- Android：`app-gallery` 单测通过；release APK 使用原 keystore 签名；
- HarmonyOS：LumaCamera / LumaGallery release HAP 构建通过；
- 公共 broker 冒烟：Windows 侧经 TLS 8883 完成 OPEN/OPEN_ACK 与 PING/PONG，
  修复多 broker 建链竞态后连续 10/10 成功；
- 真实跨网络：手机 192.168.10.130（CampusPi Wi-Fi）↔ 电脑 192.168.9.119（以太网），
  LCP2 握手完成，自动同步成功 2/2，电脑累计接收 26 张；
- 同一网络下另一次测试中，电脑日志出现
  “MQTT 小文件中继：手机 … 已建立隧道”，确认中继兜底可用。

## 产物

- `LumaCraft-Studio-Setup-1.2.2.exe`
- `LumaCamera-1.2.2-release.apk`
- `LumaGallery-1.2.2-release.apk`
- `LumaCamera-1.2.2-unsigned.hap`
- `LumaGallery-1.2.2-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- LCT1 速度受公共 broker 限制，通常几十 KB/s，只适合小图；
- 部分网络可能同时封 8883/1883，此时仍需要自建 443/TLS 中继；
- HarmonyOS TLSSocket 以 IP 连接时跳过传输层证书主机名校验，
  内容仍由 LCT1/LCP2 端到端加密保护；
- 对称 NAT 下 UDP 打洞仍可能失败，优先使用自建中继。
