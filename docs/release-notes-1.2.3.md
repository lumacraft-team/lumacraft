# LumaCraft 1.2.3 发行说明

发布日期：2026-12-03  
版本号：**1.2.3**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.2.3`

本版把跨网络 P2P 改成“完全公共节点、无需自建服务器”的架构：
公共 MQTT 中继从最后兜底升级为主通道，并与直连并行建链（参考 Iroh 的 relay-first 思路），
同时把隧道吞吐提升一个数量级。

## 1. 公共 MQTT 中继成为主通道（无自建服务器）

- 直连与公共 MQTT 中继同时开始，先成功者胜出；两路都失败后继续尝试 UDP 打洞、自建中继与重新发现；
- 直连只给 **2.5 秒**窗口，跨网络时不再等完 TCP/UDP 的全部超时；
- 不依赖任何自有 VPS：公共 broker（EMQX 等）+ 公共 STUN 即可工作；
- 端到端仍是 LCP2/LCT1 加密，broker 只能看到密文。

这等价于 DashBeam 使用 n0 公共 relay 的模式：中继是别人提供的公共基础设施，
区别只是我们复用公共 MQTT broker，而不是自建 relay 集群。

## 2. LCT1 隧道吞吐提升（向后兼容）

| 参数 | 旧版 | 新版 |
| --- | --- | --- |
| 分片 | 4 KiB 固定 | OPEN 协商，默认提议 32 KiB，最大 64 KiB |
| 窗口 | 8 帧 | 协商，最大 32 帧 |
| 单会话上限 | 8 MiB | 64 MiB |

- 新客户端在 OPEN 帧携带能力字段（分片 KiB + 窗口），电脑在 OPEN_ACK 中回显；
- 旧客户端不携带能力字段，双方自动回落到 4 KiB / 8 帧，**不需要同时升级**；
- 电脑日志会显示协商结果，例如
  `MQTT 小文件中继：手机 … 已建立隧道（32 KiB × 16 帧）`。

## 3. Android

- P2P 建链改为“直连 + 公共中继”并行，状态栏显示
  “正在并行尝试直连与公共中继…”；
- 修复加密帧 nonce 解析：只取 payload 前 12 字节，
  不再出现“nonce 必须 12 字节”/“P2P 读取失败”；
- 保留 1.2.2 的 SUBACK 符号扩展修复与 TLS 8883/并行 broker。

## 4. HarmonyOS

- 与 Android/Windows 同步 LCT1 能力协商（32 KiB × 16 帧起，最大 64 KiB × 32 帧）；
- `P2pSession.open` 同样改为公共中继先行、直连并行；
- 中继失败后仍按 UDP → 自建中继 → 重新发现 → 中继重试的顺序兜底。

## 5. 兼容性

- Windows 1.2.3 与 Android/HarmonyOS 1.2.3 互通；
- 新版客户端连接旧版电脑时自动使用 4 KiB/8 帧；
- 旧版客户端连接新版电脑不受影响；
- 已配对设备无需重新配对（配对密钥与 deviceId 未变）。

## 6. 修复“电脑拒绝建立 MQTT 中继”

并行建链时，直连可能抢先成功，手机来不及发 FIN，电脑侧会残留一个旧会话。
旧逻辑对“不同 session 的新 OPEN”直接回 RESET，手机显示
“电脑拒绝建立 MQTT 中继会话”，后续重连也会一直被拒。

现在改为**新会话优先**：不同 session 的 OPEN 先原子移除旧会话再建立新隧道；
旧会话收尾时只移除自己，不会误删刚替换上来的新会话。

## 构建与验证

- Windows：`dotnet build` 通过，LCT1 单元测试（帧编解码、协商、双向流、重传）通过；
- Android：`:app-gallery:compileDebugKotlin`、`:app-gallery:testDebugUnitTest` 通过；
- HarmonyOS：LumaCamera / LumaGallery `assembleHap` 构建通过（未签名 HAP）。

## 产物

- `LumaCraft-Studio-Setup-1.2.3.exe`
- `LumaCamera-1.2.3-release.apk`
- `LumaGallery-1.2.3-release.apk`
- `LumaCamera-1.2.3-unsigned.hap`
- `LumaGallery-1.2.3-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- 公共 broker 是共享设施，速度和稳定性没有 SLA；大图仍建议同一局域网直连；
- LCT1 单会话上限 64 MiB，超过会中止；
- 对称 NAT / CGNAT 下直连仍可能失败，此时完全依赖公共中继；
- 公共 broker 上所有消息对他人可见（内容已端到端加密），请勿在主题中放置明文元数据。
