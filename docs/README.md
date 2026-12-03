# 文档索引

| 文档 | 内容 | 建议读者 |
| --- | --- | --- |
| [market-research.md](market-research.md) | 市场需求、竞品、规模、机会点、MoSCoW 优先级 | 产品/答辩 |
| [architecture.md](architecture.md) | 系统架构、双端双应用互通、硬件自适应、Windows 模型链、云后端 | 开发 |
| [implementation-plan.md](implementation-plan.md) | 组件级实施要求、高鲁棒性规范、构建与验收标准 | 开发/测试 |
| [gpt-report-analysis.md](gpt-report-analysis.md) | 对 GPT 研究报告的逐条研读、采纳/调整/延后结论、硬件自适应与飓风相机对标 | 产品/答辩 |
| [camera-feature-benchmark.md](camera-feature-benchmark.md) | 飓风相机 v2.x 功能清单、双端对标矩阵、实现要点 | 相机开发/答辩 |
| [competition-requirements.md](competition-requirements.md) | 华为 ICT 大赛赛题 1 要求、评分权重、Demo 脚本、材料清单 | 队长/答辩 |
| [open-source-models.md](open-source-models.md) | 专用美化模型（HEART/Real-ESRGAN/NAFNet/RestoreFormer++/BiRefNet-lite/RIFE）、许可证与接入策略 | 算法/答辩 |
| [dlss-research.md](dlss-research.md) | DLSS/RTX VSR/开源替代（Real-ESRGAN、RIFE、光流）移植调研与决策 | 算法/答辩 |
| [mobile-gap-analysis.md](mobile-gap-analysis.md) | 手机端三轮功能缺失检查（相机/相册/系统）与 P0/P1 建议 | 移动端/答辩 |
| [ui-layout-spec.md](ui-layout-spec.md) | Windows Studio 前端布局总设计：壳层、页面地图、12 主题、组件、画布缩放、性能与验收清单（工作流设计子代理产出） | 前端/答辩 |
| [mobile-ui-layout-spec.md](mobile-ui-layout-spec.md) | 手机端（Android + HarmonyOS）相机/相册布局总设计：跨端设计语言、页面结构、组件、安全区、性能与验收清单（并行设计子代理产出） | 移动端/答辩 |
| [mobile-ui-acceptance-checklist.md](mobile-ui-acceptance-checklist.md) | 手机端 UI 可测量验收清单：主题、安全区、页面状态、手势、性能、无障碍与 Android/HarmonyOS 对齐项 | 移动端/测试/答辩 |
| [local-toolchain.md](local-toolchain.md) | 全部构建工具的项目内位置（JDK/Gradle/Inno Setup/Harmony CLT/数据库） | 开发/部署 |
| [windows-inline-ux-plan.md](windows-inline-ux-plan.md) | Windows 内联选项优化清单：批量/导入/设置/导出/模型，保留对话框与验收标准 | 前端/测试 |
| [mobile-inline-ux-plan.md](mobile-inline-ux-plan.md) | Android/HarmonyOS 内联选项优化清单：相机分辨率、编辑器建议/配方/保存进度、批量结果 | 移动端/测试 |
| [p2p-v2.md](p2p-v2.md) | 加密 P2P v2：配对密钥、LCP2 帧、分片续传、BLE 免码配对、远程中继、电脑处理回传 | 三端开发/测试/答辩 |
| [p2p-v3.md](p2p-v3.md) | P2P v3：就近直连（LAN IPv4 → IPv6 → UDP 打洞）、无自建服务器、公共 STUN/信令与限制 | 三端开发/测试 |
| [p2p-v3-phase2.md](p2p-v3-phase2.md) | P2P v3 第二阶段：公共 STUN、MQTT 信令、UDP 打洞、LCU2 可靠字节流、安全与降级 | 三端开发/测试 |
| [mqtt-tunnel.md](mqtt-tunnel.md) | LCT1 公共 MQTT 小文件中继：主题、帧、ACK/重传、8 MiB 上限与三端实现 | 三端开发/测试 |
| [manual-grading.md](manual-grading.md) | Windows 手动调色：色轮/曲线/LUT/细节/AI 增强、撤销历史、手动步骤→工作流节点 | 前端/算法/测试 |
| [cinematic-look.md](cinematic-look.md) | 电影质感调教：色彩管线、拍摄参数、现场配方、与飓风相机差距及 P0/P1 顺序 | 相机/算法/答辩 |
| [photo-auto-optimize.md](photo-auto-optimize.md) | 手机拍照本地自动优化：内参/EXIF 来源、畸变/噪声/色调/WB/锐化/水平校正链、降级与验证 | 相机/算法/测试 |
| [ai-photo-enhance.md](ai-photo-enhance.md) | 手机 AI 自动滤镜：场景调参、降噪/高光/WB/锐化/清晰度/输出曲线、场景 LUT 与 `_AI` 副本 | 相机/算法/测试 |
| [new-feature-parity-checklist.md](new-feature-parity-checklist.md) | 本轮 P2P/电脑处理/扫描/人脸/AI 滤镜的 Android↔HarmonyOS 对齐验收表 | 移动端/测试 |
| [requirements-audit-v1.1.0.md](requirements-audit-v1.1.0.md) | 历史需求逐条核对（已实现/部分/未实现）、缺口原因与 v1.1.0 发布范围 | 全员/答辩 |
| [release-notes-1.1.0.md](release-notes-1.1.0.md) | v1.1.0 发行说明、产物、验证结果与已知限制 | 全员/发布 |
| [release-notes-1.1.1.md](release-notes-1.1.1.md) | v1.1.1 发行说明：本地自动优化、水平仪连续横线、P2P 中继评估、配对密钥隐私、产物与验证 | 全员/发布 |
| [release-notes-1.1.2.md](release-notes-1.1.2.md) | v1.1.2 发行说明：AI 自动滤镜完整增强链、拍照陀螺仪 CSV、水平仪贯穿、P2P 就近直连 | 全员/发布 |
| [release-notes-1.1.3.md](release-notes-1.1.3.md) | v1.1.3 发行说明：P2P v3 第二阶段（STUN/MQTT/UDP 打洞/LCU2 可靠流）与降级 | 全员/发布 |
| [release-notes-1.1.4.md](release-notes-1.1.4.md) | v1.1.4 发行说明：fake-IP 排除、真实 HTTP IP、MQTT 跨网段发现、对比视图与色轮交互修复 | 全员/发布 |
| [release-notes-1.2.0.md](release-notes-1.2.0.md) | v1.2.0 发行说明：CUDA 运行库自适应、P2P 候选过滤、LaMa 去水印、OCR→文档独立输出 | 全员/发布 |
| [release-notes-1.2.1.md](release-notes-1.2.1.md) | v1.2.1 发行说明：工作流↔调色双向同步、AI 预览、保存命名与导出、手机 AI 滤镜直接出片 | 全员/发布 |
| [release-notes-1.2.2.md](release-notes-1.2.2.md) | v1.2.2 发行说明：Android SUBACK 修复、LCT1 公共 MQTT 中继、TLS/并行 broker、默认工作流、去水印 CPU 限制 | 全员/发布 |
| [release-notes-1.2.3.md](release-notes-1.2.3.md) | v1.2.3 发行说明：公共 MQTT 中继主通道化、直连/中继并行建链、LCT1 32 KiB×16 帧协商、三端对齐 | 全员/发布 |
| [release-notes-1.2.4.md](release-notes-1.2.4.md) | v1.2.4 发行说明：MQTT 中继传图稳定性、30 秒假死检测与断点续传、Android PINGREQ、LUT 可编辑下拉与 .look | 全员/发布 |
| [release-notes-1.2.5.md](release-notes-1.2.5.md) | v1.2.5 发行说明：电脑结果持久化与手机重新下载、compress 节点、调色页导出压缩 | 全员/发布 |
| [release-notes-1.2.6.md](release-notes-1.2.6.md) | v1.2.6 发行说明：ACK/结果只发手机所在 broker、回传失败与处理失败分离、相册相机可见性 | 全员/发布 |
| [release-notes-1.2.7.md](release-notes-1.2.7.md) | v1.2.7 发行说明：多连接并行、60 秒恢复续传、平滑进度、电脑相册下载、远程处理入口 | 全员/发布 |
| [release-notes-1.3.0.md](release-notes-1.3.0.md) | v1.3.0 发行说明：AI 智能 LUT 动态风格、多路传输换路、十字水平仪平滑、Windows 去光晕/过曝节点 | 全员/发布 |
| [known-issues.md](known-issues.md) | 已知限制与后续路线（诚实披露） | 全员 |
| [testing.md](testing.md) | 测试分层（单元/构建/集成/真实端到端/模拟器/华为云）与当前状态 | 开发/测试 |

## 推荐阅读顺序

1. `market-research.md` —— 为什么做；
2. `gpt-report-analysis.md` —— 如何取舍；
3. `architecture.md` —— 做成什么样；
4. `implementation-plan.md` —— 怎么验收；
5. `competition-requirements.md` —— 如何参赛与答辩；
6. `known-issues.md` —— 哪些还没做。
