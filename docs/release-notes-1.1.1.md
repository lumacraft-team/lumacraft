# LumaCraft 1.1.1 发行说明

发布日期：2026-12-02  
版本号：**1.1.1**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.1.1`

## 本轮新增/修复

### 手机拍照本地自动优化（`_AUTO` 副本）
- 新增拍照后本地优化链：读取可用手机内参/EXIF/拍摄参数，生成独立 `_AUTO` JPEG 副本，原图永久保留。
- Android：读取 Camera2 `LENS_INTRINSIC_CALIBRATION`、`LENS_DISTORTION`、传感器物理尺寸/像素阵列、光圈/焦距/最近对焦等；有可信内参时执行径向+切向畸变校正；HAL 已做几何校正时跳过，避免二次畸变。
- 算法链：镜头畸变校正 → ISO/快门自适应降噪 → 高光保留色调映射 → 色温/色调白平衡（肤色约束）→ 光圈/ISO 的 MTF 启发式锐化（过冲限幅）→ 加速度计重力方向的小角度横滚校正。
- Android 横滚采样与水平仪显示解耦：自动优化开启即采样，不需要用户显示水平仪；两端简易模式下均不应用自动优化。
- HarmonyOS：读取 EXIF/拍摄参数，执行噪声模型、色调映射、白平衡、锐化、小角度横滚校正；Camera Kit 无公开内参/畸变 API，明确跳过畸变校正并在元数据记录。
- 参数缺失/不可信时逐阶段跳过并记录原因，不崩溃、不覆盖原图；处理在后台线程、可取消，最长边 4096（Harmony 2.5MP 预算）。

### P2P 中继评估与文档
- 新增第三方公共中继评估：OpenP2P、Cloudflare/Twilio TURN、bore.pub、自建 Relay。
- 结论：OpenP2P 公共节点不能作为唯一/内置中继；推荐“局域网直连 → 自建 LumaCraft.Relay → 免注册 bore.pub 演示兜底”。
- 补充中继威胁模型：中继可见 IP/端口/流量/时序/握手元数据；不可见 `p2pKey`、加密帧内容、文件名/照片/工作流；第三方路径无明文回退。
- 更新 `docs/p2p-v2.md`、`docs/phone-pc-sync.md`。

### 配对密钥隐私与按设备隔离
- 每次与新设备配对都重新生成 `clientKey`/`serverKey`，派生该设备专属 `p2pKey`；双方各自保存，重连直接使用，不重复生成。
- 电脑按安装级 `deviceId` 区分同名手机，各自保存 token/p2pKey；同一设备重配对只更新自身记录，取消配对删除该设备凭证。
- 手机重新配对会覆盖旧电脑凭证，取消配对清空本机 token/p2pKey、地址、中继与同步记录（安装级 deviceId 保留）。
- 配对界面只显示设备名、配对状态与连接状态；不再显示密钥、蓝牙票据、内部持久化路径或权限信息（同步文件夹路径仍作为用户可更改的功能设置保留）。
- 日志仅保留 `p2pKeyId`（前 8 位）用于排障，不输出完整密钥/token/proof。

### Windows 界面修复
- 为 `LumaCraft.Studio.exe`、主窗口与安装包加入品牌相机图标（16–256px 多尺寸 ICO），任务栏不再显示 .NET 默认图标。
- 调色页顶部撤销/重做工具条改为左右分列，窄窗口或局部停靠时由横向滚动兜底，不再遮挡标题或小面板。
- 电脑端“启用远程中继”时自动生成 8 位房间号并填入；地址/端口有效时自动保存并连接，无需手输房间号或再点保存。
- 调色预览改为 50 ms 节流（拖动过程中持续出帧）并把预览帧降到 1280px 长边，滑杆/色轮更跟手；应用与导出仍走全分辨率。
- 前后对比分割线按图像实际内容矩形定位与裁剪，修正窗口比例/黑边导致的“线偏了”。
- 移除对比、补帧、批量、CV、GPU、模型页顶部的“页面骨架/真实目录”等椭圆说明徽标，页面只保留标题与功能入口。

### 相机水平仪
- Android/HarmonyOS 水平/倾斜指示改为一条连续横线：贯穿取景框、倾斜时整体旋转、无竖线/刻度/中心点；水平青色，≥5° 琥珀色。
- Android 按拍摄比例的 letterbox 取景框裁剪；Harmony 横贯预览 Canvas。

### 文档
- 新增 `docs/photo-auto-optimize.md`（算法链、参数来源、降级、验证）。
- 更新历史需求核对表与移动端对齐矩阵。

## 构建与验证

- Windows：Release 构建 0 警告 0 错误；单元/集成测试 389 通过、0 失败（含同名设备按 deviceId 隔离、重配对换钥、取消配对删除凭证）。
- Android：shared/camera/gallery 单元测试通过（新增 `AutoOptimizerProfileTest` 7 项、配对 deviceId 测试）；两个 release APK 构建并用 v2/v3 签名；`versionCode=3`、`versionName=1.1.1`。
- HarmonyOS：LumaCamera / LumaGallery release HAP 构建成功；`versionCode=1100001`、`versionName=1.1.1`；未签名。
- Windows 安装包：`LumaCraft-Studio-Setup-1.1.1.exe`（ProductVersion 1.1.1）。

## 已知限制

- HarmonyOS 无公开内参/畸变 API → 不执行镜头畸变校正；无 `COLOR_CORRECTION_GAINS` → 用 EXIF/灰世界 + 肤色约束。
- HarmonyOS 实时 LUT/AI 预览仍受 Camera Kit Surface 限制；AI/自动优化为拍摄后套用。
- HarmonyOS 电脑处理结果保存到系统默认相册，无法指定 `Pictures/LumaCraft`。
- RAW/Log/10-bit/HDR、24p/180°/波形/伪色/filmic halation 仍未实现。
- P2P/BLE/电脑处理/本地自动优化已通过单元/集成/构建验证，但手机无线调试断开，未做最终真机复验；公网中继需自建或使用演示兜底。
- HarmonyOS HAP 未签名。

## 产物

- `LumaCraft-Studio-Setup-1.1.1.exe`
- `LumaCamera-1.1.1-release.apk`
- `LumaGallery-1.1.1-release.apk`
- `LumaCamera-1.1.1-unsigned.hap`
- `LumaGallery-1.1.1-unsigned.hap`
- `SHA256SUMS.txt`
