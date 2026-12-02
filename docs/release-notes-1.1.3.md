# LumaCraft 1.1.3 发行说明

发布日期：2026-12-02  
版本号：**1.1.3**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.1.3`

## 本版重点：P2P v3 第二阶段完整落地

不依赖自建服务器，手机与电脑按“就近原则”连接：

1. **局域网 IPv4 / 公网 IPv6 TCP 直连**（v1.1.2 已有）；
2. **公共 STUN 发现公网映射**：
   `stun.miwifi.com:3478`、`stun.qq.com:3478`、`stun.chat.bilibili.com:3478`；
3. **公共 MQTT 信令**：`broker-cn.emqx.io:1883`（备用 `test.mosquitto.org:1883`），
   主题 `lumacraft/p2p/v3/<deviceId>`，载荷用配对 `p2pKey` 派生的 AES-256-GCM 加密；
4. **UDP 打洞**：双方在同一 socket 上完成 STUN，交换加密候选，向对方候选发送
   PROBE/PROBE_ACK，12 秒内打通；
5. **LCU2 可靠字节流**：序号、累计 ACK、滑动窗口 128 段、乱序重组、RTO 300ms 指数退避、
   重传上限、FIN/RST、10s 保活、60s 空闲断开；LCP2 握手、分片续传、AES-GCM 完全复用；
6. **失败降级**：STUN/MQTT/打洞/SYN 任一失败都记录结构化原因，回退 TCP 直连或中继，
   不静默把失败伪装成成功。

三端实现同一套包头、信令格式与密钥派生：

- Windows：`P2PUdp.cs`、`P2PSignal.cs`，`PhoneSyncServer` 同时监听 TCP/UDP 47823；
- Android：`P2PUdpProtocol.kt`、`StunClient.kt`、`ReliableUdpStream.kt`、
  `Mqtt311Client.kt`、`P2PSignalCrypto.kt`、`UdpP2pConnector.kt`；
- HarmonyOS：`P2PUdpProtocol.ets`、`StunClient.ets`、`Mqtt311Client.ets`、
  `P2PSignalCrypto.ets`、`UdpP2pConnector.ets`、`P2pUdpSocket`。

## 安全边界

- 信令只含加密后的候选地址、session、时间戳；不含照片、文件名、设备名、p2pKey/token；
- 建立连接后只接受对方候选端点的 UDP 数据报，拒绝第三方注入；
- 数据身份认证仍由 LCP2 HELLO/CHALLENGE/AUTH + AES-256-GCM 完成；
- 公共 STUN/MQTT 无 SLA；对称 NAT/CGNAT 打洞失败时回退中继。

## 构建与验证

- Windows：单元测试 394 项通过（新增 5 项 LCU2/信令/1 MiB 回环传输）；
- Android：`app-gallery` 单元测试 46 项通过（新增 `P2PUdpTest` 4 项），`assembleRelease` 通过（新增 LCU2/信令/可靠流测试）；
- HarmonyOS：LumaCamera / LumaGallery debug + release 构建通过；
- 版本：Android `versionCode=5`、Harmony `versionCode=1100003`、Windows 1.1.3；
- 真实公网打洞（家庭宽带 + 手机 5G）仍需人工验证，回环测试不等于所有 NAT 可用。

## 产物

- `LumaCraft-Studio-Setup-1.1.3.exe`
- `LumaCamera-1.1.3-release.apk`
- `LumaGallery-1.1.3-release.apk`
- `LumaCamera-1.1.3-unsigned.hap`
- `LumaGallery-1.1.3-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- IPv4 对称 NAT / CGNAT 下 UDP 打洞可能失败；没有 TURN/中继即无法连接。
- 公共 MQTT/STUN 可能被个别网络拦截；此时自动回退 TCP/中继。
- HarmonyOS 仍无法读取 Camera2 内参/畸变系数（与 1.1.2 相同）。
- 未在真实双网络环境完成端到端验收；发布说明不宣称“所有 NAT 可用”。
