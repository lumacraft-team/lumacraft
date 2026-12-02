# LumaCraft 1.1.2 发行说明

发布日期：2026-12-02  
版本号：**1.1.2**（Windows / Android / HarmonyOS 统一）  
Tag：`v1.1.2`

## 本版重点

### 1. 手机 AI 自动滤镜升级为完整增强链

此前 AI 滤镜只做“分析场景 → 选一个 LUT”。1.1.2 起，拍照后直接生成 `_AI` 增强副本：

1. 读取全部可用相机参数与 EXIF：ISO、快门、光圈、焦距、曝光补偿、白平衡、闪光、场景模式、对焦距离、传感器/镜头内参、拍摄横滚角；
2. 对成片重新做场景分类（人像 / 美食 / 风光 / 日落 / 夜景 / 文档 / 其他），按场景调整强度；
3. 执行自动修补：
   - 噪声模型驱动的边缘感知降噪（夜景增强、文档/低 ISO 保细节）；
   - 高光保护色调映射 + 阴影提亮；
   - 灰世界白平衡（肤色约束、日落/美食保留暖色、文档更中性）；
   - 光圈/ISO/场景自适应锐化，过冲限幅；
   - 输出端 S 曲线：黑/白点拉伸、阴影提亮、高光收束、按直方图跨度自动增减对比；
   - 自然饱和度：只提升低饱和像素，肤色保护；
   - AI 清晰度：4px 网格低通亮度回中频细节，极亮/极暗与肤色收敛；
4. 场景 LUT 作为最后一步（可在设置中关闭或保留原图）；
5. 原图、EXIF、GPS 永不被改写；失败/取消只影响副本。

Android 与 HarmonyOS 使用同一组场景调参数值和处理顺序。HarmonyOS 因 Camera Kit 无公开内参/畸变系数，
镜头畸变阶段继续跳过并在旁车记录；其余阶段对齐。

开启“AI 增强写入照片”后，本次拍摄不再重复生成 `_AUTO` / `_LUT` 副本（`_AI` 已包含自动优化链与场景 LUT）。

### 2. 拍照也记录陀螺仪 CSV（Android）

陀螺仪记录不再只限录像：拍照时从快门到照片落盘记录 `t_ns, gx, gy, gz, qx, qy, qz, qw`，
CSV 与照片同名；保存失败会删除 CSV。硬件视频防抖仍仅录像可用，照片由 OIS 自动处理。

### 3. 水平仪横线真正贯穿取景器

此前横线长度等于取景器宽度，旋转后两端各自缩进 `width/2 × (1 - cosθ)`，看起来没有贯穿，
左右留白还会随手机角度变化。现在按取景器半对角线长度绘制再由边界裁剪，任意角度下横线都完整贯穿。
Android 与 HarmonyOS 同步修正。

### 4. P2P 就近直连（第一阶段）

电脑端 IPv4/IPv6 双栈监听，配对响应下发 `p2pHosts`；手机按“局域网 IPv4 → 全局 IPv6 → 中继”顺序连接。
公共 STUN / MQTT 信令 / UDP 打洞的完整第二阶段仍按 `docs/p2p-v3.md` 规划推进，本版不宣称已完成。

## 构建与验证

- Android：`app-camera` 单元测试 33 项通过（新增 `AiEnhanceProfileTest` 7 项）；`_AI` 与 `_AUTO` 共用
  可取消的逐行处理管线，最长边 4096；`versionCode=4`、`versionName=1.1.2`。
- HarmonyOS：LumaCamera / LumaGallery debug 构建通过；`versionCode=1100002`、`versionName=1.1.2`；
  未配置签名时为 unsigned HAP。
- Windows：`LumaCraft-Studio-Setup-1.1.2.exe`，ProductVersion 1.1.2。

## 产物

- `LumaCraft-Studio-Setup-1.1.2.exe`
- `LumaCamera-1.1.2-release.apk`
- `LumaGallery-1.1.2-release.apk`
- `LumaCamera-1.1.2-unsigned.hap`
- `LumaGallery-1.1.2-unsigned.hap`
- `SHA256SUMS.txt`

## 已知限制

- AI 场景分类是端侧统计规则（肤色/色相/亮度/对比度），不是大模型；极端构图可能归类为“其他”，
  此时仍执行完整自动修补，只是不套 LUT。
- HarmonyOS 无法读取 Camera2 内参与畸变系数，镜头畸变校正固定跳过；无法回写 EXIF，参数写入沙箱旁车。
- `_AI` 副本受 4096 最长边与 2.5MP（Harmony）预算限制，不放大原图。
- 硬件视频防抖只在录像模式且设备上报支持时可用。
- 公共 STUN/MQTT/UDP 打洞尚未实现，详见 `docs/p2p-v3.md`。

## 升级说明

- 覆盖安装即可；配对凭证按设备保存，升级不会清除。
- 旧版本生成的 `_AUTO` / `_LUT` 副本保留；新版本在 AI 增强开启时输出 `_AI`。
