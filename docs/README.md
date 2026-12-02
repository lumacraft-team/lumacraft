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
| [known-issues.md](known-issues.md) | 已知限制与后续路线（诚实披露） | 全员 |
| [testing.md](testing.md) | 测试分层（单元/构建/集成/真实端到端/模拟器/华为云）与当前状态 | 开发/测试 |

## 推荐阅读顺序

1. `market-research.md` —— 为什么做；
2. `gpt-report-analysis.md` —— 如何取舍；
3. `architecture.md` —— 做成什么样；
4. `implementation-plan.md` —— 怎么验收；
5. `competition-requirements.md` —— 如何参赛与答辩；
6. `known-issues.md` —— 哪些还没做。
