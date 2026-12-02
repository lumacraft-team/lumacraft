# LumaCraft 1.1.4 发行说明

发布日期：2026-12-02  
版本号：**1.1.4**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.1.4`

## 本版重点：跨网段自动发现与调色交互修复

### 1. 不再把 VPN fake-IP 当作电脑地址

Clash/Meta 等 TUN 会把 `198.18.0.0/15`（RFC 2544 基准测试段）用作 fake-IP。
1.1.3 在部分机器上会把这个地址广播给手机，手机自然连不上。

1.1.4 的 `LanAddress` 会排除：

- 回环、`0.0.0.0`、广播、组播；
- `169.254.0.0/16` 链路本地；
- `198.18.0.0/15` fake-IP。

VPN 软件继续正常运行，只修正选路，不要求关闭或改配置。

### 2. 自动使用真实 HTTP IP

电脑的信令响应现在会带上：

- 所有可用网卡上的真实 IPv4 候选（不再只有单个 `_localAddress`）；
- 实际监听的 HTTP 端口；
- P2P UDP 端口；
- 电脑名称。

手机端同时合并“广播发现 + 已保存 endpoint + 本次选中 endpoint”三类地址，
不再因为广播返回空或首个候选失败就判定“找不到电脑”。

### 3. MQTT 跨网段自动发现

同一局域网仍优先 UDP 广播。手机流量、校园网等广播不可达的网络，
已配对的手机会通过公共 MQTT 自动发现：

1. 手机向 `lumacraft/p2p/v3/<deviceId>` 发送加密的 `discover`；
2. 电脑校验配对密钥后回复加密的 `endpoints`，包含真实 LAN IPv4、HTTP/P2P 端口与名称；
3. 手机逐个 HTTP 探测并校验配对 token，成功后保存 endpoint。

信令载荷仍由 `p2pKey` 派生的 AES-256-GCM 加密，主题与载荷中不含密钥、token、照片或文件名。
公共 broker 使用 `broker-cn.emqx.io:1883`，备用 `test.mosquitto.org:1883`。

同时修正了 `P2PPort` 在 camelCase 序列化下被写成 `p2PPort` 的字段名问题，三端统一为 `p2pPort`。

### 4. Windows 对比视图

- **拖动色轮闪烁**：移除了预览每 50 ms 更新时从 0.4 淡入到 1 的逐帧动画；
- **跳过 Gain 后分割线漂移**：裁剪与分割线改为按图像实际内容矩形和元素原点换算，
  原图/效果图尺寸或布局不一致时像素分界仍与分割线重合。

### 5. 调色面板交互

- 色轮重置按钮从色轮右下角的悬浮按钮改为 **标题行右侧的小号“重置”文字按钮**，
  不再遮挡色轮拖动区域，排版与 Master 滑杆对齐；
- 重置会同时清零该行的 **X/Y 色轮与 Master**（Lift / Gamma / Gain / Offset 各自独立）；
- 双击色轮同样执行整行重置；
- 滑杆命中区域加大：滑块透明命中区 28×24（视觉圆点 18px），
  已填充轨道整段可点，不再只有 4px 高的细线能拖。

### 6. 模型推理的 CUDA 预检与兼容性

ONNX Runtime 创建 CUDA 会话时不会立即加载 cuDNN，直到第一个 Conv 节点才调用；
缺少 `cudnn64_9.dll` 时会出现“会话创建成功、推理时才失败”，日志提示模型运行失败。

1.1.4 在创建会话前检查 cuDNN 9 与 cuBLAS：
缺失时直接回退 CPU，并记录可读原因，不再等到推理中途抛错；
`DescribeModel` 也不会再误报 CUDA 可用。安装与 ONNX Runtime 匹配的 CUDA 13 + cuDNN 9
后仍会自动启用 GPU；CUDA 12/其他版本或没有 cuDNN 的电脑统一回退 CPU，保证模型仍可运行。
内嵌的 ONNX Runtime 1.32 GPU 版本按 NVIDIA 的 CUDA 13 + cuDNN 9 构建，
因此不承诺任意 CUDA 版本都能启用 GPU。

### 7. MQTT 订阅确认容错

此前客户端把“SUBSCRIBE 后的下一个报文”直接当作 SUBACK；公共 broker 若先发
PUBLISH（保留消息）或 PINGRESP，就会误报“SUBACK 失败（未收到订阅确认）”。

1.1.4 改为在超时时间内循环读取，直到收到类型 9 的 SUBACK，并校验 packetId 和每个主题的
返回码；Windows/Android/HarmonyOS 三端一致。超时时间放宽到 10 秒，仍失败则切换备用 broker，
不影响已保存 HTTP endpoint 的 TCP 回退。

### 8. 超分输入尺寸兼容

HEART 4x 模型内部使用 reflect pad，输入任一边小于 17px 时会在 Pad 节点失败。
`upscale` 节点现在会先对过小的图做边缘复制补边（最小 17×17），推理后按原图倍数裁回，
因此 1×1、17×13 等极端尺寸也能输出正确的 4x 结果；常规尺寸走原路径不受影响。
超大图仍受 `maxOutputPixels`（默认 6400 万像素）保护，超出时会给出明确提示而不是崩溃。

## 构建与验证

- Windows：单元测试 394 项通过；`LumaCraft-Studio-Setup-1.1.4.exe` 构建通过；
- Android：`app-gallery` 46 项、`app-camera` 33 项单元测试通过；
  `app-camera` / `app-gallery` release APK 构建并用 `lumacraft-release.jks` 签名；
- HarmonyOS：LumaCamera / LumaGallery release HAP 构建通过；
- 公共 MQTT 发现链路已用真实 broker 做端到端验证：
  电脑启动 P2P UDP/MQTT，测试客户端发送 `discover`，收到 `endpoints`，
  含真实 LAN `192.168.9.119`、HTTP `47821` 与 P2P 端口；
- 版本：Android `versionCode=6`、Harmony `versionCode=1100004`、Windows 1.1.4。

## 产物

- `LumaCraft-Studio-Setup-1.1.4.exe`
- `LumaCamera-1.1.4-release.apk`
- `LumaGallery-1.1.4-release.apk`
- `LumaCamera-1.1.4-unsigned.hap`
- `LumaGallery-1.1.4-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- MQTT 自动发现要求电脑端 Studio 正在运行且设备已完成配对；未配对设备不会响应。
- 个别网络会拦截公共 MQTT/STUN，此时仍回退到 TCP 直连或已配置的中继。
- IPv4 对称 NAT / CGNAT 下 UDP 打洞可能失败；默认未配置中继时无法跨网直连。
- 真实双网络（家庭宽带 + 手机 5G）打洞仍需现场验收。
