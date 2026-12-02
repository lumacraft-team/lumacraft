# LumaCraft P2P v2 协议（安全分片传输与电脑处理）

本文是 Windows / Android / HarmonyOS 三端实现 P2P 传输、远程中继与“手机选片 → 电脑工作流处理 → 回传手机”的唯一协议来源。实现必须与本文一致；发现不一致时先改本文，再同步三端。

## 1. 目标与范围

- 局域网直连：手机 TCP 连接电脑 `47823`。
- 远程异地：双方连接同一中继（relay），由中继按房间号转发字节；端到端仍由 LCP2 加密。
- 配对：沿用现有 HTTP 配对（6 位码），新增 BLE 一次性票据（ticket）作为免输入码的配对入口。
- 密钥：配对时手机生成 `clientKey`，电脑生成 `serverKey`，双方保存派生后的 256 位 P2P 密钥。
- 文件传输：64 KiB 分片、断点续传、AES-256-GCM 认证加密、SHA-256 整文件校验。
- 电脑处理：手机指定电脑上的工作流 id，上传原图；电脑执行工作流并把结果图分片回传；手机保存到系统相册。
- 不承诺：无服务器 NAT 穿透（不内置 STUN/TURN/OpenP2P），对称 NAT 下需使用中继或同局域网。中继地址由用户配置，公共节点无 SLA。

## 2. 配对与密钥

### 2.1 HTTP 配对扩展（兼容 v1 客户端）

`POST /api/pair` 请求体新增可选字段：

```json
{
  "code": "123456",
  "device": "Pixel 9",
  "clientKey": "<64 位小写十六进制，32 字节随机数>",
  "bleTicket": "<32 位十六进制，可选；使用蓝牙票据时替代 code>"
}
```

- `code` 与 `bleTicket` 至少提供一个。`bleTicket` 只由 BLE 广播产生，10 分钟有效、一次性。
- 电脑生成 `serverKey`（32 字节随机数），计算：

```
p2pKey = SHA256( tokenBytes || clientKeyBytes || serverKeyBytes || UTF8("LumaCraft-P2P-Key-v2") )
```

- 响应新增字段：

```json
{
  "token": "<64 hex>",
  "serverName": "DESKTOP",
  "p2pKey": "<64 hex>",
  "p2pPort": 47823,
  "p2pHosts": ["192.168.1.20", "2408:8207:1234:5678:abcd:ef01:2345:6789"],
  "relay": { "host": "", "port": 0, "room": "" }
}
```

- `p2pHosts` 是就近直连候选（局域网 IPv4 优先，其次全局 IPv6，不含 `fe80::`）；
  手机按顺序尝试直连，全部失败才考虑中继。详见 [p2p-v3.md](p2p-v3.md)。

- 电脑把 `p2pKey` 写入该设备的配对记录；手机把 `p2pKey` 写入本地安全存储（Android SharedPreferences / Harmony Preferences）。
- 旧客户端未提供 `clientKey` 时，电脑直接返回
  `p2pKey = SHA256(tokenBytes || UTF8("LumaCraft-P2P-Key-v1"))`，不再生成 `serverKey`，保证旧客户端可升级。
- 电脑端 `p2pKey` 缺失的旧记录在加载时按同一兼容公式补算，不要求重新配对。

### 2.2 BLE 配对票据

电脑在蓝牙可用时广播 Manufacturer Data（Company ID `0xFFFF`）：

```
字节 0..3   "L2B1"
字节 4..7   IPv4 四段（大端顺序，例如 192.168.1.5 → C0 A8 01 05）
字节 8..9   端口 uint16 BE（47821）
字节 10..17 ticket 8 字节（16 位十六进制展示）
```

- 票据由电脑随机生成，10 分钟有效；配对成功后立即作废。
- 手机 BLE 扫描到该广播后，把 `ip/port/ticket` 作为发现结果；配对时发送 `bleTicket`，无需用户输入 6 位码。
- 蓝牙只用于发现与配对，不传照片。BLE 不可用/无权限时回退 UDP 47822 或手动 IP。
- Windows 使用 `BluetoothLEAdvertisementPublisher`；不支持蓝牙的机器只记录诊断，不影响其他功能。

## 3. TCP 传输与帧格式

默认端口 `47823`。连接超时 15 秒；握手超时 15 秒；空闲 5 分钟关闭。

### 3.1 帧头（12 字节，明文）

| 偏移 | 长度 | 含义 |
| --- | --- | --- |
| 0 | 4 | ASCII `LCF2` |
| 4 | 1 | type |
| 5 | 1 | flags：bit0=1 表示 payload 已加密 |
| 6 | 2 | 保留，必须为 0 |
| 8 | 4 | payload 长度 uint32 BE |

单帧 payload 上限 `1 MiB + 64`。握手帧 `flags=0`；认证成功后的所有帧 `flags=1`。

### 3.2 握手

1. 客户端 → 服务端 `HELLO`（type 1）：

```json
{"v":2,"clientNonce":"<32 hex>","device":"Pixel 9"}
```

2. 服务端 → 客户端 `CHALLENGE`（type 2）：

```json
{"serverNonce":"<32 hex>","serverName":"DESKTOP","p2pKeyId":"<p2pKey 前 8 位>"}
```

3. 双方计算：

```
sessionKey   = SHA256( p2pKeyBytes || clientNonceBytes || serverNonceBytes || UTF8("LumaCraft-P2P-Session-v2") )
transferKey  = SHA256( p2pKeyBytes || clientNonceBytes || serverNonceBytes || UTF8("LumaCraft-P2P-Transfer-v2") )
clientProof  = HMAC-SHA256( sessionKey, UTF8("LCP2-CLIENT|" + clientNonce + "|" + serverNonce) )
serverProof  = HMAC-SHA256( sessionKey, UTF8("LCP2-SERVER|" + clientNonce + "|" + serverNonce) )
```

4. 客户端 → 服务端 `AUTH`（type 3）：`{"proof":"<64 hex>"}`
5. 服务端用每个已配对设备的 `p2pKey` 计算 `clientProof`，定长比较；命中后记录设备。服务端 → 客户端 `AUTH_OK`（type 4）：`{"proof":"<64 hex>","serverName":"..."}`。
6. 任一步失败 → `ERROR`（type 5）：`{"code":"auth_failed|bad_frame|...","message":"..."}`，然后关闭连接。

### 3.3 加密帧

`flags=1` 时 payload 布局：

```
nonce       12 字节 = 4 字节发送方前缀 || 8 字节计数器 BE
ciphertext  AES-256-GCM(transferKey, nonce, plaintext)
tag         16 字节
```

- 客户端发送前缀 = `clientNonce` 前 4 字节；服务端发送前缀 = `serverNonce` 前 4 字节。
- 计数器从 1 开始，每帧 +1；接收方必须拒绝计数器不递增的帧。
- AAD = 12 字节帧头（type/flags/length 必须与解密前一致）。
- 明文为 UTF-8 JSON 或二进制分片。

### 3.4 消息类型

| type | 名称 | 方向 | 说明 |
| --- | --- | --- | --- |
| 1 | HELLO | C→S | 握手 |
| 2 | CHALLENGE | S→C | 握手 |
| 3 | AUTH | C→S | 握手 |
| 4 | AUTH_OK | S→C | 握手 |
| 5 | ERROR | 双向 | 错误，随后关闭 |
| 10 | LIST_WORKFLOWS | C→S | `{}` |
| 11 | WORKFLOWS | S→C | `{"workflows":[{"id","name","description"}]}` |
| 20 | PUT_BEGIN | C→S | 见下 |
| 21 | PUT_CHUNK | C→S | 二进制分片 |
| 22 | PUT_END | C→S | `{"transferId":"..."}` |
| 23 | ACK | S→C | `{"transferId","receivedBytes","nextChunk","complete","saved","jobId"}` |
| 30 | JOB_ACCEPTED | S→C | `{"jobId","transferId"}` |
| 31 | JOB_PROGRESS | S→C | `{"jobId","percent","stage"}` |
| 32 | RESULT_BEGIN | S→C | `{"jobId","fileName","size","sha256","chunkSize"}` |
| 33 | RESULT_CHUNK | S→C | 二进制分片 |
| 34 | RESULT_END | S→C | `{"jobId"}` |
| 35 | JOB_ERROR | S→C | `{"jobId","message"}` |
| 40 | CANCEL | C→S | `{"jobId"}` |

`PUT_BEGIN`：

```json
{
  "transferId": "<32 hex>",
  "fileName": "IMG_0001.jpg",
  "size": 1234567,
  "sha256": "<64 hex>",
  "chunkSize": 65536,
  "workflowId": "portrait-enhance",
  "returnResult": true,
  "lastModifiedMs": 1730000000000
}
```

- `transferId` 由客户端计算：`SHA256(fileName + "|" + size + "|" + lastModifiedMs)` 取前 32 位十六进制。
- `workflowId` 可为 `null`；非空时 `returnResult` 必须为 `true`。
- 服务端在 `ACK` 中返回 `nextChunk`（从 0 开始）。若存在同名同大小的 `.part`，返回已有进度。
- 客户端从 `nextChunk` 开始发送；服务端每 8 个分片回一次 `ACK`，最后一片后必须回 `ACK(complete=false)`；`PUT_END` 后回 `ACK(complete=true)`。
- 分片二进制明文：

```
index      uint32 BE
dataLen    uint32 BE
crc32      uint32 BE（对 data 的 CRC32）
data       dataLen 字节
```

- 服务端校验 index、长度、CRC32、总大小；任何不符 → `ERROR` 并删除/保留 `.part`（保留以便续传）。
- `PUT_END` 后服务端校验 SHA-256；成功后用唯一文件名落到同步目录，并把 `.part` 删除。
- 若 `workflowId != null`，服务端返回 `ACK.complete=true` 后再发 `JOB_ACCEPTED`，处理期间可发 `JOB_PROGRESS`；结果通过 `RESULT_BEGIN/CHUNK/END` 回传。结果分片与上传分片同布局，但方向相反，客户端不需要逐片 ACK。
- 结果文件名由服务端生成（原文件名 + `_pc` + 扩展名），并带 SHA-256。

## 4. 中继协议

中继是独立 TCP 服务（默认端口 `47824`），只转发字节：

1. 双方连接中继后发送一行 ASCII（`\n` 结束，最大 128 字节）：

```
LCP2-RELAY <room> <role>\n
```

`room` 为 8 位十六进制；`role` 为 `pc` 或 `phone`。
2. 中继回复 `LCP2-RELAY WAIT\n`（先到）或 `LCP2-RELAY OK\n`（配对成功），随后原样双向转发。
3. 房间 60 秒内没有第二方则关闭；同一房间最多两个连接。
4. 中继不解析 LCP2 明文，无法看到照片；LCP2 握手与 AES-GCM 端到端加密仍生效。

电脑在“远程中继”模式下主动连接中继并扮演 LCP2 服务端；手机连接同一中继并扮演客户端。房间号由电脑生成并显示，手机输入。

### 4.1 第三方公共中继评估（OpenP2P / TURN / bore）

结论：**OpenP2P 公共节点不能作为 LumaCraft.Relay 的“完全依赖”后端**；推荐“局域网直连 → 自建 LumaCraft.Relay → 免注册公共 TCP 隧道（仅演示兜底）”的组合。

| 方案 | 能否直接承载 LCP2 TCP | 账号/客户端要求 | 现实限制 | 结论 |
| --- | --- | --- | --- | --- |
| **OpenP2P 公共共享节点** | 不能直接 | 两端都要安装 OpenP2P 客户端并注册 Token；PC/Android 支持，但无 Harmony 原生 SDK | MIT 许可；公共共享节点默认共享上限 10Mbps；需要贡献节点才能使用他人节点；无 SLA；数据经第三方；控制面在 openp2p.cn | 不推荐作为产品内置中继；可作为用户自行部署的外部工具 |
| **Cloudflare Realtime TURN** | 不能直接承载裸 TCP | 需要 TURN 客户端与 Cloudflare 凭证 | 免费 1TB/月，但 **不支持 RFC6062 TCP relay**；只能中继 UDP/TCP 的 TURN 分配，LCP2 需改为 WebRTC/UDP；中国网络不在服务范围 | 不兼容当前 LCP2 TCP；改造成本高 |
| **Twilio TURN** | 不能直接承载裸 TCP | 账号 + 试用额度 | 免费额度非永久；同样需要 TURN 客户端 | 不推荐比赛依赖 |
| **bore.pub 公共 TCP 隧道** | 可以（暴露本地 LumaCraft.Relay 47824） | 无需账号；PC 先跑本地 `LumaCraft.Relay`，再 `bore local 47824 --to bore.pub`，手机填 `bore.pub:<port>` + 同一房间号 | 公共共享服务、无 SLA；仅适合演示；中继可见流量元数据但看不到 LCP2 密文 | **推荐的免注册演示兜底** |
| **自建 LumaCraft.Relay** | 可以 | 一台公网 TCP 服务器 | 需服务器/带宽；可控、可限流、可长期运行 | 生产/正式演示首选 |

#### 为什么 OpenP2P 不能直接替换 LumaCraft.Relay

- OpenP2P 的模型是“设备加入同一个 P2P 私有网络，客户端在本地监听转发端口”；文档描述的方向是“另一台设备上的服务 → 本机监听端口”，**没有提供让未加入 OpenP2P 的任意客户端直接连入的公网入站端口**。
- 如果用户愿意在 PC 和手机都安装 OpenP2P 客户端并注册 Token，可把 PC 的 47823 通过 OpenP2P 转发到手机本地端口，然后让 LumaGallery 连接 `127.0.0.1:<本地端口>`；这是一条可行的**手动外部工具组合**，但不是应用内置中继，也不能要求评委/用户额外安装 OpenP2P。`127.0.0.1` 在 LCP2 客户端中按普通 IPv4 直连处理。
- 手机若要作为对端，需要运行 OpenP2P 客户端并登录 Token；Android 可安装，但 HarmonyOS 无原生 SDK，无法把 OpenP2P 嵌入 LumaGallery。
- 即使用户在 PC 上把 47823 转发到本地，手机仍需要 OpenP2P 客户端才能到达该私有网络；这不是 LumaCraft 应用内的“填地址即可”中继。
- 公共节点依赖贡献/共享模型（默认 10Mbps），且 openp2p.cn 控制面/账号是外部依赖；比赛现场不能承诺稳定。
- 若只把 OpenP2P 当“外部隧道工具”给高级用户，PC 端可手动运行；但手机端仍需 OpenP2P 客户端，不能作为产品默认路径。

#### 推荐的免注册演示兜底：bore.pub

`bore` 是 MIT 开源的 TCP 隧道（Rust），公共实例 `bore.pub` 无需账号。**让 bore 暴露本地 LumaCraft.Relay 的 47824，而不是直接暴露 47823**，这样手机继续使用现有的 `LCP2-RELAY <room> <role>` 房间协议，无需改代码：

```powershell
# 电脑 1) 启动本地中继
dotnet run --project windows/LumaCraft.Relay -- 47824
# 电脑 2) Studio「手机同步 → 远程中继」启用，host=127.0.0.1，port=47824，room=<8位hex>
# 电脑 3) 把本地中继端口暴露到公网
bore local 47824 --to bore.pub
# 输出示例：listening at bore.pub:xxxxx
```

手机在「电脑处理 → 远程中继」填写 `bore.pub`、输出端口、与电脑相同的 8 位房间号。手机 → bore → 本地 Relay → PC 中继客户端，LCP2 帧在 bore 之上仍然是 AES-256-GCM + HMAC 端到端加密；**bore 只能看到 TCP 字节与连接元数据，无法解密照片/文件名**。限制：公共共享服务、无 SLA、端口可能变化、国内网络可达性需现场验证、仅建议比赛演示；正式使用请自建公网 `LumaCraft.Relay`。

> 首次配对仍需要手机能访问电脑 HTTP 47821（同一局域网最稳）。远程首次配对可用另一条 bore/隧道暴露 47821，或先在局域网完成配对再异地使用中继。

#### 工作量与比赛演示建议

| 方案 | 代码改动 | 风险 |
| --- | --- | --- |
| 局域网直连（默认） | 0（已实现） | 同网段即可；跨网段失败 |
| 自建 LumaCraft.Relay | 0（已实现） | 需一台公网服务器与带宽 |
| bore.pub 演示兜底 | 0（仅文档/手动地址） | 公共实例无 SLA；端口可能变化 |
| OpenP2P 手动外部工具 | 0（用户自行安装客户端） | 两端装客户端/Token；10Mbps；无 Harmony SDK |
| 把 OpenP2P 嵌入三端 | 高（Go 客户端/协议适配，Harmony 无 SDK） | 不建议在比赛周期内做 |
| WebRTC/TURN（Cloudflare/Twilio） | 高（LCP2 改 WebRTC DataChannel/UDP + TURN 客户端） | 协议重写，工期以周计 |

比赛演示优先：**手机↔电脑同网段直连**（最稳）；需要异地演示时，电脑运行本地 `LumaCraft.Relay` 并用 `bore local 47824 --to bore.pub` 暴露 47824，手机填 `bore.pub:<port>` + 房间号。正式部署用自建公网 `LumaCraft.Relay`。

#### 免费 TURN 的兼容性

Cloudflare Realtime TURN 的免费额度为 1TB/月（2026 文档），但：
- TURN 需要客户端实现（Android/Harmony 无内置 TURN 栈），不是“填 host:port 的 TCP 代理”；
- 不支持 RFC6062 TCP relay，当前 LCP2 的裸 TCP 不能直接跑；
- 若要使用，需要把 LCP2 改为 WebRTC DataChannel/UDP + TURN，属于协议重写，不建议在比赛版本中做。
- 中国网络连接 Cloudflare TURN 会落到境外节点，延迟与合规需评估。

### 4.2 威胁模型与“无明文回退”

使用第三方公共中继时，信任边界如下：

**中继可见**
- 连接双方 IP、端口、连接时间/时长、上下行字节数、帧类型/长度与时序；
- LCP2 握手阶段的明文：`HELLO` 的 device 名、`CHALLENGE` 的 serverName/`p2pKeyId` 前 8 位、client/server nonce；
- 无法看到 `p2pKey`、sessionKey、transferKey、HMAC proof 以外的密钥材料（proof 本身不泄露密钥）。

**中继不可见**
- 认证后的所有帧内容：文件名、照片字节、工作流 id、结果图、ACK/进度语义；
- `p2pKey` 只存在于配对设备本地；配对响应经 HTTP 返回时也不经过中继；
- AES-256-GCM 的 nonce/counter 与 HMAC 双向认证防止篡改/重放，但**不提供前向保密**（PSK 模式）。

**硬性约束**
- 第三方中继路径**只允许 LCP2 加密帧**；不得回退到 HTTP v1 明文上传，也不得把 token/p2pKey 发送给中继。
- 公共节点可用性无 SLA，只用于演示；正式部署使用自建 `LumaCraft.Relay`。
- 中继实现不得记录/解析帧内容；自建中继只做字节转发，不落盘。
- 比赛/现场是否允许第三方节点需按赛题与网络政策确认；如不允许，使用局域网直连或自建中继，不能把公共节点作为唯一演示路径。

参考：
- OpenP2P（MIT）：https://github.com/openp2p-cn/openp2p （公共共享网络、默认 10Mbps、Token/控制台、Android 支持）
- Cloudflare Realtime TURN 文档：https://developers.cloudflare.com/realtime/turn/ （1TB/月免费额度；不支持 RFC6062 TCP relay；中国网络不覆盖）
- bore（MIT）：https://github.com/ekzhang/bore （`bore local 47824 --to bore.pub`，公共实例无账号、无 SLA）

### 4.3 配对密钥与隐私（按设备隔离）

- **每次与新设备配对都重新生成密钥**：手机生成新的 32 字节 `clientKey`，电脑生成新的 32 字节 `serverKey`，双方按
  `p2pKey = SHA256(token || clientKey || serverKey || "LumaCraft-P2P-Key-v2")` 派生该设备专属密钥；不复用、不跨设备共享。
- **双方各自保存**：手机把 token/p2pKey 保存在应用私有 Preferences/SharedPreferences；电脑按设备记录 token/p2pKey。
  重连直接使用已保存的 p2pKey，不重新生成、不在界面显示。
- **按设备隔离**：手机在配对请求中携带安装级随机 `deviceId`（16 字节，仅用于区分同名设备，不是密钥）；电脑优先按
  `deviceId` 更新对应设备记录，同名手机不会互相覆盖 token/p2pKey。手机端为单电脑配对模型，重新配对会覆盖旧电脑凭证。
- **取消配对即删除**：电脑“取消配对”删除该设备的 token/p2pKey；手机“取消配对”清空 token/p2pKey、地址、中继与同步记录
  （安装级 `deviceId` 保留，避免同一设备被当成新设备）。
- **界面隐私**：配对/设置界面只显示设备名、配对状态、连接状态；不显示 p2pKey/token/密钥材料、文件路径或权限内部信息。
  Windows 不再展示蓝牙配对票据（BLE 票据由手机扫描 BLE 广播自动获取，无需人工输入）。
- **兼容旧配对**：没有 `clientKey` 的旧配对按 v1 公式 `SHA256(tokenBytes || "LumaCraft-P2P-Key-v1")` 派生，无需立即重配；
  下次重新配对即升级为每设备唯一密钥。
- **日志**：只允许输出 `p2pKeyId`（完整密钥前 8 位）用于排障；绝不输出完整 p2pKey/token/proof。

## 5. 电脑处理工作流

- 电脑只允许执行工作流目录（`%LOCALAPPDATA%\LumaCraft\workflows` 与安装目录 `workflows`）中的 JSON；`workflowId` 为文件名（不含 `.json`），禁止路径分隔符与 `..`。
- 执行时把工作流 `load` 节点路径替换为收到的原图，`save` 节点目录替换为任务临时输出目录，后缀 `_pc`。
- 同一时间只执行一个 GPU 任务（信号量 1）；排队任务返回 `JOB_ACCEPTED` 后等待。
- 结果图必须是 PNG/JPEG/WebP，单文件 ≤ 512 MB；执行失败返回 `JOB_ERROR`，不删除原图。
- 手机把结果写入 `Pictures/LumaCraft`（Android MediaStore / Harmony PhotoAccessHelper），并保留原图。

## 6. 兼容与降级

- HTTP 上传 `/api/upload` 保持 v1 行为不变；P2P 是新增通道，不替代 HTTP。
- 发现响应与 `/api/ping`、`/api/status` 增加 `"p2pPort":47823`（可选）。
- 无蓝牙：跳过 BLE，使用 UDP/手动 IP + 6 位码。
- 无公网直连：用户配置中继；未配置时提示“同一局域网或配置中继”。
- 旧手机客户端没有 `p2pKey`：电脑按兼容公式派生；新客户端配对时总会得到 `p2pKey`。

## 7. 安全注意事项

- `p2pKey`、`token` 不得写入日志、界面或崩溃报告；日志只显示前 8 位 `p2pKeyId`。
- 所有长度字段先校验上限再分配内存；文件名必须清洗路径分隔符与控制字符。
- AES-GCM nonce 绝不复用；计数器回绕前必须重新握手。
- 中继与公共网络均视为不可信；端到端加密和 HMAC 认证是唯一信任边界。
- 本协议不实现前向保密（PSK 模式）；如需前向保密，后续升级为 ECDH 每次会话协商。
