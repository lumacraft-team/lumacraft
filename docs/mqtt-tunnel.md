# MQTT 小文件中继（LCT1）

> 状态：Windows / Android / HarmonyOS 已实现并通过构建；Windows、Android 有内存链路单元测试。
> 定位：**最后兜底**，不是常规传输路径。

## 1. 解决什么问题

P2P v3 的直连顺序是：

```
局域网 IPv4 → 公网 IPv6 → 公共 STUN + MQTT 信令 + UDP 打洞 → 自建中继
```

当双方都是对称 NAT/CGNAT、没有公网 IPv6、又没有部署 `LumaCraft.Relay` 时，
以上路径全部失败。LCT1 复用已经能连通的**公共 MQTT broker** 转发字节，
让现有 LCP2 会话（握手、上传、处理、回传）照常跑完。

## 2. 协议

### 2.1 主题

```text
手机 → 电脑：lumacraft/p2p/v3/{deviceId}/lct1/up
电脑 → 手机：lumacraft/p2p/v3/{deviceId}/lct1/down
```

`deviceId` 是配对时保存的安装级 32 位十六进制设备 ID，不是密钥。
两个方向分开，避免订阅者收到自己发布的消息。

### 2.2 帧

```text
magic "LCT1"(4) | version(1) | nonce(12) | AES-256-GCM 密文 | tag(16)

明文 = type(1) | session(4) | seq(4) | ack(4) | payloadLen(2) | payload
```

- 加密密钥：`HMAC-SHA256(p2pKey, "LumaCraft-P2P-Mqtt-Tunnel-Key-v1")`；
- AAD：`"{topic}|1"`，防止跨主题重放；
- 会话：手机生成 4 字节随机 `session`，电脑在 `OPEN_ACK` 中回显；
- 类型：`OPEN=1`、`OPEN_ACK=2`、`DATA=3`、`ACK=4`、`FIN=5`、`RESET=6`。

### 2.3 可靠性

公共 broker 使用 QoS0，不保证送达，因此由 LCT1 自己做：

- 分片与窗口在 `OPEN` 中协商：新客户端提议 32 KiB × 16 帧，
  电脑在 `OPEN_ACK` 回显（最大 64 KiB × 32 帧）；旧客户端空 payload 回落 4 KiB × 8 帧；
- 接收方每收到一帧回累计 ACK（`ack = 下一个期望字节偏移`）；
- 发送方 1.2 秒未收到 ACK 重传，最多 8 次；
- 接收方按字节偏移排序、去重，乱序缓存上限 64 帧；
- `FIN` 标明发送结束，接收方交付完所有字节后返回 EOF；
- 单会话上限 **64 MiB**，超限直接中止。

### 2.4 建链

0. 两端使用同一组接入点：TLS 8883 优先，全部失败再退回明文 1883；
   - 电脑侧 `MqttBrokerPool` **同时连接全部可达接入点**，发布时向所有连接发送；
   - 手机侧 `MqttBrokerRacer` 在同一组内**并行连接+订阅**，第一个 SUBACK 胜出；
   - 这样手机落在哪个 broker，电脑都能收到；失败等待从几分钟降到约 20 秒。
1. 手机连上后订阅 `down`，创建隧道，向 `up` 每 1.2 秒发 `OPEN`；
2. 电脑的 `MqttTunnelServer` 订阅所有已配对设备的 `up`，收到 `OPEN` 后：
   - 同一设备已有活动会话：回 `RESET`；
   - 重复 `OPEN`：重发 `OPEN_ACK`；
   - 新会话：建立隧道，回 `OPEN_ACK`，把流交给现有 LCP2 处理函数；
4. 手机收到 `OPEN_ACK` 后开始 LCP2 握手。

电脑侧只连接一个 broker（第一个可用的）；手机逐个 broker 发 `OPEN`，
因此在哪个 broker 上会合都能建立。

## 3. 安全

- 端到端双层加密：LCT1 帧加密 + LCP2 会话加密；
- TLS 8883 先于明文 1883 尝试；HarmonyOS TLSSocket 没有独立 SNI 参数，
  以解析后的 IP 连接时会跳过传输层证书主机名校验，内容仍由 LCT1/LCP2 端到端加密保护；
- 公共 broker 只能看到主题、帧长度和时间，看不到照片、密钥或文件名；
- 主题按 `deviceId` 隔离，缺少 `p2pKey` 无法构造可解密帧；
- 配对密钥、token、proof 不写日志。

## 4. 限制

- 速度受公共 broker 限制，实测通常几十 KB/s，**只适合小图**；
- 部分运营商/校园网会同时封 8883 与 1883，此时只能自建 443/TLS 中继；
- 单会话 64 MiB 上限，超过会中止；
- 公共 broker 可能限流、断线、拒绝大包；两端会自动重连/重试；
- 电脑必须在线且已配对，手机必须持有同一 `p2pKey`；
- 不是匿名网络：broker 能看到连接时间与流量大小。

## 5. 平台实现

| 平台 | 文件 | 接入点 |
| --- | --- | --- |
| Windows | `windows/LumaCraft.Core/PhoneSync/MqttTunnel.cs` | `PhoneSyncServer.P2P.cs` 启动/停止/重配对时管理 `MqttTunnelServer` |
| Android | `android/app-gallery/.../sync/MqttTunnel.kt` | `SecureP2pClient.connectMqttTunnel`；`SyncActivity` 直连/UDP/中继之后调用 |
| HarmonyOS | `harmony/LumaGallery/.../common/MqttTunnel.ets` | `P2pMqttSocket`；`P2pSession.open` 最后兜底 |

三端协议一致；Android 与 Windows 各自有帧编解码、双向传输、丢包重传测试。

## 5.1 多路健壮性（1.3.0）

- **任意一路可用即在线**：手机同时保持最多 4 条 broker 连接，单条断开不会让隧道 fault；
- **发送失败立即换路**：轮询命中死连接时，发布器关闭该连接并立即改走下一条健康连接；
  只有全部连接都不可用时才抛错，交给上层按 `.part` 续传重建；
- **电脑按来源回发**：Windows 记录每帧到达的 broker，ACK/结果优先从同一条回发；
  该 broker 掉线后选路器自动切换到其他健康连接（轮询起点错开），不再死守手机声明的单一路径；
- **重传可换路**：未确认帧的重传走当前健康连接，不绑定首次发送的 broker；
- **状态语义**：`connected` 只在所有路径失效（fault）时变为离线，单条 broker 断开不改变 UI 状态；
- Windows 连接池每 5 秒自动重连死链路；Android / Harmony 在隧道整体失效后由上层重连全部 broker。

协议不变：LCT1 帧的 `seq` 是流级偏移，接收端本就能按 `seq` 重组乱序/跨 broker 到达的帧。

## 6. 验证

- Windows：`dotnet test --filter FullyQualifiedName~MqttTunnel`（4 项）；
- Android：`gradlew :app-gallery:testDebugUnitTest --tests "*MqttTunnelTest*"`（4 项）；
- HarmonyOS：`harmony/scripts/build-harmony.ps1 -BuildMode debug` 构建通过；
- 真实公共 broker：Windows 侧 `MqttTunnelServer` + `MqttTunnelConnector` 经
  `mqtts://broker.emqx.io:8883` / `mqtts://broker-cn.emqx.io:8883` 完成
  OPEN/OPEN_ACK、`PING`/`PONG` 往返；修复多 broker 同时到达 OPEN 的建链竞态后，
  连续 10 次运行全部成功（2026-12-03）；
- 手机↔电脑跨运营商网络的真实端到端仍需现场验收（取决于网络对 1883 的放行情况）。

## 7. 与自建中继的选择

| | 公共 MQTT 中继 | 自建 `LumaCraft.Relay` |
| --- | --- | --- |
| 部署 | 无需部署 | 需要公网 ECS/VPS |
| 速度 | 几十 KB/s | 取决于带宽，通常 MB/s |
| 适用 | 小图、应急 | 常规跨网络、批量 |
| 成本 | 免费但受限 | 几十元/月起 |
| 稳定性 | 依赖公共 broker | 自己可控 |

优先使用自建中继；LCT1 只在所有路径失败后启用。
