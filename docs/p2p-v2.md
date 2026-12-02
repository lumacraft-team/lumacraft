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
  "relay": { "host": "", "port": 0, "room": "" }
}
```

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
