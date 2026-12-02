# LumaCraft 1.1.0 发行说明

发布日期：2026-12-02  
版本号：**1.1.0**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.1.0`  
Release：https://github.com/lumacraft-team/lumacraft/releases/tag/v1.1.0

## 亮点

### 手机 ↔ 电脑：安全 P2P 与电脑处理
- 新增 LCP2 P2P v2：AES-256-GCM 认证加密、HMAC-SHA256 双向认证、64 KiB 分片、CRC32、SHA-256 整文件校验、`.part` 断点续传。
- 配对时双方生成密钥材料并保存派生 `p2pKey`；旧配对按兼容公式升级，无需重新配对。
- BLE 一次性票据免 6 位码配对；蓝牙只用于发现/配对，不传照片。
- 远程中继 `LumaCraft.Relay`：跨网络时只转发密文，需要自建/配置公网中继。
- 手机可选择电脑工作流、单张/批量上传原图；电脑执行后通过同一 P2P 连接回传结果，手机保存到相册（Android `Pictures/LumaCraft`；Harmony 系统默认相册），原图保留。

### Windows 手动调色与自动工作流
- 调色页重做：主调色、四向色轮、Luma/R/G/B 曲线、LUT 导入/强度、细节、NAFNet 降噪、HEART/Real-ESRGAN 超分、全局强度、撤销/重做/历史。
- 新增 `colorAdjust`、`curves` 工作流节点；降噪/超分新增真实强度参数；高光/阴影/自然饱和/清晰度/暗角/颗粒现在会写入工作流并在导出时执行。
- 手动调整自动生成 `load → colorWheels → curves → colorAdjust → lut → denoise → sharpen → upscale → save`；撤销/反复调整同步更新；工作流名称可自定义并保留。
- 调色页移除椭圆功能说明徽标，说明文字改为可换行小号灰字。

### 手机相册与相机
- 扫描只保留“快速扫描 / 深度扫描”；完成深度扫描后自动变为“深度续扫”，不再暴露增量/全量文案与全量确认弹窗。
- 同脸自动归类增强，并自动合并重复人物组；手动改派/移出/外部照片不被覆盖。
- 照片页/整理页滚动时悬浮当前日期/分区标题；扫描进度留在整理卡片内。
- Android 相机 AI 自动滤镜：实时预览采样场景并自动选 LUT，可选写入调色副本。
- HarmonyOS 相机 AI 自动滤镜：拍摄后分析成片并生成 AI 调色副本；因 Camera Kit 预览为系统 Surface，不做实时读帧。
- 水平/倾斜指示改为一条连续横线，贯穿取景框、倾斜时整体旋转、无竖线/刻度；水平青色，≥5° 琥珀色。

### Windows Studio 其他
- 保留单“打开图片”入口、无标签关闭 ×、工具栏行、ComfyUI 工作流、RIFE 补帧、SOTA 模型、自定义背景、深浅色主题、圆角、自适应缩放。
- 新增手机同步窗口的 P2P/BLE/中继/工作流状态。

## 构建与验证

- Windows：Release 构建 0 警告 0 错误；388 个单元/集成测试通过（含 P2P 帧/密钥/续传/中继/电脑处理与调色工作流）。
- Android：shared/gallery/camera 单元测试通过；两 App release APK 构建并签名；`versionCode=2`、`versionName=1.1.0`。
- HarmonyOS：LumaCamera / LumaGallery release HAP 构建成功；`versionCode=1100000`、`versionName=1.1.0`；未签名。
- Windows 安装包：`LumaCraft-Studio-Setup-1.1.0.exe`。

## 已知限制

- HarmonyOS 实时 LUT/AI 预览不可用：Camera Kit 预览是系统 Surface，ArkTS 无法实时读帧；当前为拍摄后套用。
- HarmonyOS 电脑处理结果保存到系统默认相册，无法指定 `Pictures/LumaCraft` 子目录（PhotoAccessHelper 无公开 API）。
- RAW/Log/10-bit/HDR 采集未实现；当前仅能力检测与近似 Log 还原。
- 24p/180° 快门、波形图/伪色、filmic tone mapping + halation/bloom 未实现；方案见 `docs/cinematic-look.md`。
- P2P/BLE/电脑处理已通过单元/集成测试，但手机无线调试已断开，未做最终真机复验；公网中继需自建服务器。
- HarmonyOS HAP 未签名，真机安装需 DevEco Studio 或自有证书。
- 华为云 RDS/Redis/OBS/MaaS 实际开通需自行配置凭证；仓库不含云凭证。

## 需求核对

完整历史需求逐条状态见 [requirements-audit-v1.1.0.md](requirements-audit-v1.1.0.md)。

## 产物

- `LumaCraft-Studio-Setup-1.1.0.exe`
- `LumaCamera-1.1.0-release.apk`
- `LumaGallery-1.1.0-release.apk`
- `LumaCamera-1.1.0-unsigned.hap`
- `LumaGallery-1.1.0-unsigned.hap`
- `SHA256SUMS.txt`
