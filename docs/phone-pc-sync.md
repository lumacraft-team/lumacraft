# 手机 ↔ 电脑配对与同步协议（v1）

> 局域网直连，不经过云端；配对码只用于首次绑定，绑定后使用长期 token 自动重连。
> 不做 TLS（局域网内使用），生产环境建议仅在可信 Wi-Fi 下开启；电脑端需允许防火墙入站。

## 端口

| 用途 | 协议 | 端口 |
| --- | --- | --- |
| 发现 | UDP 广播 | 47822 |
| HTTP API | TCP | 47821 |

## 发现

手机向 `255.255.255.255:47822`（以及当前子网广播地址）发送 UTF-8：

```
LUMACRAFT_DISCOVER_V1
```

电脑回复 UTF-8 JSON：

```json
{"service":"lumacraft-sync","version":1,"name":"DESKTOP-XXX","ip":"192.168.1.10","port":47821}
```

手机等待 1.5 秒收集回复，按 IP 去重；也可手动输入 IP。

## HTTP

所有响应为 UTF-8 JSON，`Content-Type: application/json; charset=utf-8`。

### GET /api/ping

无需鉴权。用于重连探活。

```json
{"service":"lumacraft-sync","version":1,"name":"DESKTOP-XXX"}
```

### POST /api/pair

```json
{"code":"123456","device":"Xiaomi 24069RA21C"}
```

成功：

```json
{"token":"<64 hex>","serverName":"DESKTOP-XXX"}
```

失败：HTTP 401 `{"error":"invalid_code"}`。配对码 6 位数字，5 分钟轮换；同一 IP 连续失败 5 次后 1 分钟内拒绝。

### POST /api/upload

请求头：

```
X-Luma-Token: <token>
X-Luma-Filename: <percent-encoded UTF-8 filename>
Content-Type: application/octet-stream
Content-Length: <bytes>
```

请求体为文件原始字节。成功：

```json
{"saved":"LumaCamera_20261201_221533_355.jpg","bytes":4523974}
```

失败：401 token 无效；400 文件名为空/非法；413 超过 512 MB。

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
- 手动同步：系统照片选择器选多张 → 逐张上传；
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
