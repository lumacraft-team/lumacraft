# P2P v3 第二阶段：公共 STUN + 公共 MQTT 信令 + UDP 打洞

本文件定义 LumaCraft 1.1.3 的跨网络 P2P。目标：不依赖自建服务器，优先局域网直连，
跨网络时使用公共 STUN 发现公网映射，公共 MQTT 交换候选地址，UDP 打洞后跑一条可靠的
UDP 字节流，最后在字节流上复用现有 LCP2 加密协议。

## 1. 组件与国内可用公共服务

| 组件 | 服务 | 说明 |
| --- | --- | --- |
| STUN | `stun.miwifi.com:3478`、`stun.qq.com:3478`、`stun.chat.bilibili.com:3478` | 依次尝试，取第一个有效 XOR-MAPPED-ADDRESS |
| MQTT | `broker-cn.emqx.io:8883` TLS（备用 `broker.emqx.io:8883`、`broker-cn.emqx.io:1883`、`broker.codenow.cn:1883`） | QoS0、clean session；电脑同时连接全部可达 broker，手机并行竞速；只传密文 |
| 传输 | UDP，默认端口与 TCP P2P 相同（47823） | 打洞失败回退现有 LAN TCP / 中继 |
| 加密 | AES-256-GCM（信令）+ 现有 LCP2 AES-GCM（数据） | 信令密钥由配对 p2pKey 派生 |

不包含：TURN。对称 NAT/运营商级 NAT 下打洞可能失败，此时回退中继；这是 UDP 打洞的固有限制，
不用“一定成功”掩盖。

## 2. 信令

### 2.1 主题与身份

- 手机安装级 `deviceId`（32 位小写十六进制）已在配对请求中提交给电脑。
- MQTT 主题：`lumacraft/p2p/v3/<deviceId>`。
- 电脑只为“有 deviceId 的已配对设备”订阅对应主题；手机发布/订阅自己的主题。
- 主题不含密钥；第三方订阅只能看到密文，无法伪造（AES-GCM 认证失败即丢弃）。

### 2.2 密钥与载荷

```text
signalKey = HMAC-SHA256(p2pKeyBytes, "LumaCraft-P2P-Signal-Key-v3")
aad       = UTF8("lumacraft/p2p/v3/" + deviceId + "|3")
nonce     = 12 字节随机
payload   = version(1 byte, =3) || nonce || ciphertext || tag(16)
mqtt body = base64(payload)
```

明文 JSON：

```json
{
  "v": 3,
  "role": "pc|phone",
  "deviceId": "<32 hex>",
  "session": "<16 hex 随机>",
  "ts": 1799999999999,
  "candidates": [
    {"ip": "1.2.3.4", "port": 54321, "kind": "stun"},
    {"ip": "192.168.1.5", "port": 47823, "kind": "lan"}
  ]
}
```

- 接收方只接受 `ts` 在 120 秒内、`deviceId` 匹配、AES-GCM 校验通过的消息；
  同一 `session` 的候选合并；不同 `session` 以最新 `ts` 为准。
- 每次发起连接生成新的 `session`，避免旧候选干扰。
- 信令每 5 秒最多发送一次；收到对方候选后本端也补发一次，保证双方都有候选。

### 2.3 报文大小

候选最多 8 个（去重后），JSON 明文 < 1 KiB，MQTT body < 2 KiB。

## 3. STUN

- 绑定请求：type `0x0001`，magic cookie `0x2112A442`，12 字节随机 transaction id，无属性。
- 响应：type `0x0101`；解析 `XOR-MAPPED-ADDRESS (0x0020)`，缺失时回退 `MAPPED-ADDRESS (0x0001)`。
- IPv4 的 port 与 address 与 magic cookie 异或；IPv6 与 `magic cookie || transaction id` 异或。
- 在“将用于打洞的同一个 UDP socket”上发送，保证映射端口一致。
- 每个服务器超时 800 ms，总超时 2.5 s；失败时仍保留本机 LAN 候选。

## 4. UDP 打洞

- 本端候选：STUN 映射地址（kind=stun）+ 本机非回环 IPv4 地址（kind=lan）。
- 收到对方候选后，向每个候选发送 `PROBE`，每 250 ms 一次，最多 12 秒。
- `PROBE`/`PROBE_ACK` payload 为 16 字节随机 session；只处理 session 匹配的包。
- 收到 `PROBE` 立即回 `PROBE_ACK` 并标记该远端地址可达；
  收到 `PROBE_ACK` 也标记可达。
- 两端都打洞；手机（role=phone）在出现可达地址后发起可靠 UDP 连接（SYN）；
  电脑（role=pc）只接受 SYN。
- 12 秒内没有可达地址：关闭 UDP 通道，回退现有 TCP 直连/中继。

## 5. 可靠 UDP 字节流（LCU2）

LCU2 在 UDP 上提供“有序、可靠、字节流”，上层直接复用 LCP2 帧（LCF2），
因此不需要改动 LCP2 的握手、分片、AES-GCM 与断点续传逻辑。

### 5.1 包头（20 字节，大端）

| 偏移 | 长度 | 字段 |
| ---: | ---: | --- |
| 0 | 4 | 魔数 `"LCU2"` |
| 4 | 1 | type：1 SYN、2 SYNACK、3 DATA、4 ACK、5 FIN、6 RST、7 PROBE、8 PROBEACK |
| 5 | 1 | flags，必须为 0 |
| 6 | 2 | connection id（发起方随机 uint16） |
| 8 | 4 | seq：DATA/FIN 为字节偏移；其他为 0 |
| 12 | 4 | ack：发送方期望的下一个字节偏移 |
| 16 | 2 | 保留，必须为 0 |
| 18 | 2 | payload 长度（≤ 1180） |

- 单个 UDP 数据报 ≤ 1200 字节，避免常见 MTU 分片。
- DATA 的 `seq` 是 payload 首字节在字节流中的偏移；初始为 0。
- ACK 的 `ack` 是累计确认：所有 `< ack` 的字节已收到。
- SYN/SYNACK 的 seq/ack 均为 0；SYNACK 回显 cid。
- FIN 的 seq 为发送方最终字节偏移；接收方交付完数据后回 ACK 并进入 EOF。
- RST 立即终止双方。

### 5.2 发送端

- 维护 `nextSeq`、按 seq 排序的未确认段表、每段首次发送时间/重试次数。
- 窗口：最多 128 个未确认段或 256 KiB；窗口满时 Write 等待 ACK。
- 收到 ACK：删除 `end <= ack` 的段，唤醒写等待。
- 重传：每 50 ms 扫描；RTO 初始 300 ms，按段指数退避到 2 s，最多 10 次；超限抛错。
- 空闲 10 s 发送一次 ACK 保活；60 s 无任何包判定断开。

### 5.3 接收端

- `nextExpected` 从 0 开始；`seq == nextExpected` 时追加到读队列并前进，
  然后连续交付乱序表中衔接的段。
- `seq < nextExpected`：重复包，只回 ACK。
- `seq > nextExpected`：放入乱序表（上限 1024 段/2 MiB），回 ACK，等待缺口。
- 每个 DATA（包括重复/乱序）都回 ACK，降低丢 ACK 的影响。
- 读队列超过 4 MiB 时暂停 ACK 中的窗口（本实现简化为丢弃新乱序包，靠重传恢复）。

### 5.4 连接建立

```text
phone                         pc
  SYN(cid)            ->
                      <-      SYNACK(cid)
  DATA(seq=0,...)     ->
                      <-      ACK
  ...                          ...
  FIN(seq=total)      ->
                      <-      ACK
```

- SYN 重发 5 次（300 ms 起，指数退避），无 SYNACK 则失败。
- 连接建立后 5 秒内没有收到任何包则 RST。

## 6. 三端集成

### Windows

- `PhoneSyncServer` 在启用 P2P 时同时启动 TCP 47823 与 UDP 47823。
- `P2PUdpTransport` 负责 STUN、MQTT、打洞与 UDP 监听；收到 SYN 后创建
  `ReliableUdpStream`，交给现有 `HandleP2PConnectionAsync(stream, remote, token)`。
- 电脑为每个有 `deviceId` 的已配对设备订阅 MQTT 主题；收到候选后打洞。

### Android

- `SecureP2pClient.connectUdp(deviceId, p2pKey)`：绑定 UDP socket，STUN，MQTT 发布/订阅，
  打洞，SYN，然后把 `ReliableUdpStream` 的输入/输出流交给现有 `performHandshake()/startReader()`。
- `SyncActivity` 的连接顺序：LAN IPv4 → 全局 IPv6（TCP）→ UDP 打洞 → 中继。

### HarmonyOS

- `P2pUdpSocket` 实现与现有 `P2pSocket` 相同的 `sendBytes` / `readFrame` / `close` 语义，
  内部使用 `ReliableUdpStream`；`P2pSession.open` 在直连 TCP 失败后尝试 UDP，再回退中继。
- MQTT 优先使用 `@kit.NetworkKit` 的 TLSSocket（8883），失败再退回 TCP 1883；
  载荷本身已由信令层加密。STUN 使用 UDP socket。

## 7. 安全边界

- 信令密钥与数据密钥都由配对 `p2pKey` 派生；MQTT/STUN 服务看不到明文候选以外的内容
  （候选本身在密文中）。
- 第三方可向主题注入垃圾包：AES-GCM 认证失败即丢弃，不影响已建立连接。
- UDP 层不携带任何身份信任；真正的身份认证仍由 LCP2 HELLO/CHALLENGE/AUTH 完成。
- 重放：信令 120 秒时间窗；LCP2 数据帧沿用 nonce 前缀 + 递增计数器。
- 公共 MQTT 是明文传输，故信令必须加密；不发送 p2pKey、token、文件内容或设备名。

## 8. 降级与诊断

- STUN 全部失败：只用 LAN 候选打洞；跨网络失败后回退中继。
- MQTT 连接失败：跳过 UDP 打洞，直接回退 TCP/中继。
- 对称 NAT：打洞失败，回退中继，UI 显示“已回退中继”。
- 所有阶段记录结构化原因（stun_failed、mqtt_failed、punch_timeout、syn_timeout），
  不把失败伪装成成功。

## 9. 验证

- 纯逻辑单测：STUN 地址解析、MQTT 报文编解码、信令加解密/时间窗、LCU2 段重组与重传。
- 回环测试：两个 `ReliableUdpStream` 在同一进程内通过本地 UDP 端口互传 1 MiB 随机字节，
  校验 SHA-256 一致，并注入丢包/乱序验证重传。
- 三端构建：Windows tests、Android unit tests、Harmony release HAP。
- 真实公网打洞需在两种网络（如家庭宽带 + 手机 5G）下人工验证；未验证前不宣称“全 NAT 可用”。
