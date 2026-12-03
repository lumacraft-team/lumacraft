# 手机 ↔ 电脑配对与同步协议

> 局域网直连，不经过云端；配对码只用于首次绑定，绑定后使用长期 token 自动重连。
> HTTP v1 仍保留；新增加密 P2P v2、BLE 免码配对、远程中继与“电脑处理并回传”。
> P2P 帧格式、密钥派生、分片与中继的完整定义见 [p2p-v2.md](p2p-v2.md)。

## 端口

| 用途 | 协议 | 端口 |
| --- | --- | --- |
| 发现 | UDP 广播 | 47822 |
| HTTP API（配对/上传/状态） | TCP | 47821 |
| 加密 P2P（传输/电脑处理） | TCP | 47823 |
| 远程中继（可选） | TCP | 47824 |

## P2P v2 摘要

- 配对响应新增 `p2pKey`、`p2pPort`、`relay`；每次配对重新生成该设备专属 `p2pKey`，手机与电脑各自保存，
  重连直接使用；取消配对删除对应凭证。电脑按安装级 `deviceId` 区分同名设备，界面不显示密钥/票据。
- 手机保存 `p2pKey`，电脑写入已配对设备记录。
- 传输使用 LCP2 帧：12 字节帧头 + AES-256-GCM（4 字节 nonce 前缀 + 8 字节计数器），
  HMAC-SHA256 双向认证，64 KiB 分片、CRC32、SHA-256 整文件校验、`.part` 断点续传。
- 手机可通过 BLE 广播中的一次性票据免 6 位码配对；蓝牙只用于发现/配对，不传照片。
- 远程异地：电脑或手机连接同一中继房间，中继只转发密文。
- 电脑处理：手机选择电脑工作流并上传原图，电脑执行后通过同一 P2P 连接回传结果；
  结果保存到手机相册，原图保留。工作流 id 只允许电脑白名单目录中的文件名。
- 无公网直连时需自建/配置中继；不承诺无服务器 NAT 穿透。

### 远程中继启动

```powershell
dotnet run --project windows/LumaCraft.Relay -- 47824
```

公网服务器需放行 TCP 47824，并在 Studio「手机同步」窗口启用远程中继、填写中继地址/端口；
手机在「电脑处理 → 远程中继」填写相同地址与房间号。中继只转发 LCP2 密文。

没有服务器时，比赛演示可用免注册的 `bore.pub` 公共 TCP 隧道兜底：电脑先运行本地
`LumaCraft.Relay`（47824），Studio 远程中继填 `127.0.0.1:47824` + 房间号，再执行
`bore local 47824 --to bore.pub`；手机远程中继填 `bore.pub`、输出端口与同一房间号。
LCP2 端到端加密仍然生效。首次配对仍需能访问电脑 HTTP 47821（同局域网最稳）。
OpenP2P 公共共享节点需要两端安装客户端/Token，不能作为应用内直接中继；详见 [p2p-v2.md](p2p-v2.md) 4.1–4.2。

## 发现（v1 兼容）

手机向 `255.255.255.255:47822`（以及当前子网广播地址）发送 UTF-8：

```
LUMACRAFT_DISCOVER_V1
```

电脑回复 UTF-8 JSON：

```json
{"service":"lumacraft-sync","version":1,"name":"DESKTOP-XXX","ip":"192.168.1.10","port":47821}
```

手机等待 1.5 秒收集回复，按 IP 去重；也可手动输入 IP。

## HTTP（v1 兼容）

所有响应为 UTF-8 JSON，`Content-Type: application/json; charset=utf-8`。

### GET /api/ping

无需鉴权。用于重连探活。

```json
{"service":"lumacraft-sync","version":1,"name":"DESKTOP-XXX"}
```

### POST /api/pair

```json
{"code":"123456","device":"Xiaomi 24069RA21C","clientKey":"<64 hex，可选>"}
```

`bleTicket` 也可替代 `code`（BLE 免码配对，16 位十六进制，10 分钟一次性）。

成功：

```json
{"token":"<64 hex>","serverName":"DESKTOP-XXX","p2pKey":"<64 hex>","p2pPort":47823,
 "relay":{"host":"","port":0,"room":""}}
```

失败：HTTP 401 `{"error":"invalid_code"}`。配对码 6 位数字，5 分钟轮换；同一 IP 连续失败 5 次后 1 分钟内拒绝。

### POST /api/upload

请求头：

```
X-Luma-Token: <token>
X-Luma-Filename: <percent-encoded UTF-8 filename>
X-Luma-Relative-Path: <可选，percent-encoded 相对文件夹>
Content-Type: application/octet-stream
Content-Length: <bytes>
```

请求体为文件原始字节。成功：

```json
{"saved":"LumaCamera_20261201_221533_355.jpg","bytes":4523974}
```

失败：401 token 无效；400 文件名为空/非法或相对路径非法；413 超过 512 MB。

`X-Luma-Relative-Path` 用于 SLAM 数据集：服务端在同步目录下创建
`<base>/cam0`、`<base>/imu0` 等子目录。分段经过与文件名相同的清理，
拒绝 `..`、绝对路径、超过 4 层；最终路径必须仍位于同步目录内。

### 视频 + 传感器数据集

Android 相册手动选择视频时，会读取 LumaCamera 通过同签名 ContentProvider
导出的陀螺仪/加速度 CSV 和录像起始时间戳，生成：

```
<base>/
  video.mp4
  cam0/frames.csv
  cam0/sensor.yaml
  imu0/data.csv
  imu0/sensor.yaml
  meta.json
  README.md
```

`frames.csv` 与 `imu0/data.csv` 的 `timestamp_ns` 均以视频首帧为 0；
`elapsed_ns` 保留 `elapsedRealtimeNanos` 绝对值，`meta.json` 记录录像起始墙钟。
没有相机旁车的旧视频仍会同步视频，但只包含帧时间戳、不含 IMU。

### GET /api/status

请求头 `X-Luma-Token`。返回：

```json
{"paired":true,"received":12,"folder":"C:\\Users\\me\\Pictures\\LumaCraft Sync"}
```

## 电脑端

- 配对码与已配对 token 持久化到 `%LOCALAPPDATA%/LumaCraft Studio/phone-sync.json`；
- 收到文件保存到 `Pictures/LumaCraft Sync`（可配置），重名追加 `_1`；
- 记录已配对设备名称与最近连接时间；
- 服务默认随 Studio 启动，可在“手机同步”窗口停止。

## 手机端

- 首次：发现电脑 → 输入 6 位配对码 → 保存 token；
- 再次：用已保存的 IP/端口 + token 调 `/api/ping` + `/api/status`，失败则重新发现，不要求再次配对；
- 手动同步：系统照片选择器选照片/视频 → 逐张上传；视频会附带 SLAM 帧/IMU 时间戳文件；
- 自动同步：开关开启时，MediaStore 中新增照片（按 DATE_ADDED 和已同步 id 记录）逐张上传；
- token 失效（电脑重置/取消配对）时提示重新配对。

## 实测记录（2026-12-02）

- 电脑 Studio 启动服务，配对码 `302 683`，地址 `http://192.168.9.119:47821`。
- 手机与电脑不在同一网段（手机 `192.168.10.130`，电脑 `192.168.9.119`），UDP 广播发现失败；手动输入电脑 IP 后 TCP 连接成功。
- 输入 6 位配对码后显示“已连接：GALAXY”，token 持久化成功。
- 手动从系统照片选择器选择 1 张照片，电脑端同步目录收到 `1000029273.jpg`（472,662 字节）。
- 强制停止手机应用后重新打开，自动用已保存 token 重连，无需再次配对；状态显示“电脑已接收 1 张”。
- 开启“自动同步新照片”后用 LumaCamera 拍一张照片，电脑端在数秒内收到 `LumaCamera_20261202_091236_462.jpg`（4,936,938 字节），自动同步通过。
- 结论：配对、免配对重连、手动同步、自动同步均可用；跨网段时需手动输入 IP，或让手机/电脑接入同一 Wi-Fi。
