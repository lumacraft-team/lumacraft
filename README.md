# LumaCraft · 跨平台影像创作生态

> **拍得专业 · 理得智能 · 修得强大**
> Android + HarmonyOS 双端「相机 + 相册」互通双应用，Windows 本地 CUDA 模型链工作台，华为云后端。
> 华为 ICT 大赛创新赛参赛作品 · 初步代码开发中

<p>
  <img alt="platform" src="https://img.shields.io/badge/platform-Android%20%C2%B7%20HarmonyOS%20%C2%B7%20Windows-4B5563">
  <img alt="mobile" src="https://img.shields.io/badge/mobile-2%20apps%20%C3%97%202%20platforms-0EA5E9">
  <img alt="gpu" src="https://img.shields.io/badge/Windows-CUDA%20ONNX%20%C2%B7%20no%20Python-76B900">
  <img alt="cloud" src="https://img.shields.io/badge/Huawei%20Cloud-RDS%20%2B%20Redis-CF0A2C">
  <img alt="license" src="https://img.shields.io/badge/license-MIT-blue">
</p>

---

## 1. 一句话介绍

LumaCraft 打通「**拍摄 → 整理 → 桌面增强 → 剪辑**」的影像创作全链路：

- **手机端**：两个互通的原生应用——专业相机（实时 LUT、手动参数、硬件自适应，对标飓风相机）与智能相册（自动整理、一键滤镜）；
- **桌面端**：免 Python 的 C# WPF 工作台，自动下载开源 ONNX 模型，CUDA 加速，可视化动态工作流；
- **云端**：华为云 RDS for MySQL + DCS Redis 真实接入，OBS / ModelArts / MaaS 适配，CodeArts 部署链路。

## 2. 核心亮点

| 方向 | 能力 |
| --- | --- |
| 专业拍摄 | 实时 3D LUT 预览（GLES 3.0）、手动 ISO / 快门 / 白平衡 / 对焦、拍照 / 录像 |
| 专业扩展 | 可选陀螺仪防抖与陀螺仪数据记录（CSV 旁车），供计算机视觉项目做稳像/位姿分析 |
| 硬件自适应 | 按硬件等级 A/B/C 三档自动调整预览分辨率、LUT 路径与 Pro 功能，低端机也不崩溃 |
| 智能相册 | 时间线、相册、查看器、一键 LUT；重复 / 模糊 / 截图 / 事件聚类自动整理与清理建议 |
| 专业调色 | 曝光/对比/高光/阴影/WB/饱和度/曲线/暗角/颗粒；Log 还原（S-Log3/V-Log/LogC/HLG） |
| 滤镜库 | 24-30 款原创程序化 LUT，分类/热门/收藏，支持 `.cube` 导入；桌面版 30+ 风格 |
| 自动调色 | 手机建议版（3 个风格建议 + 理由/置信度，一键轻度调色）；Windows 强化版（更多风格、批量、工作流） |
| 拍摄信息 | 相机记录 ISO/快门/WB/焦距/EV/闪光/LUT 等，写入 EXIF 供调色与复现使用 |
| 批量处理 | 多选批量套用调色/Log 配方并导出，进度可取消、失败汇总 |
| 局部调色 | 径向/线性/亮度/颜色范围掩膜，局部曝光/对比/饱和度/WB；按住/分屏对比原图 |
| 主题自定义 | 电脑强化：照片背景 + 透明度 + 模糊 + 强调色；手机深/浅/系统 + 强调色 |
| 双应用互通 | 相机与相册独立安装，通过系统媒体库与显式跳转无缝衔接 |
| 鸿蒙原生 | 两个独立 DevEco 工程（不同 bundleName），Camera Kit + PhotoAccessHelper |
| 桌面模型链 | 模型自动下载（断点续传 + SHA256）、CUDA 优先 / CPU 回退、分块超分 |
| 动态工作流 | JSON DAG：加载 → 分块 → 超分 → LUT → 锐化 → 导出，可视化节点画布可编辑 |
| CV 工具箱 | FFmpeg 独立进程：视频转帧序列、转码、图片格式转换、元数据 CSV、数据集目录导出，无 Python |
| 精美界面 | 深色主题、渐变强调、节点动画、前后对比滑块、模型卡片与环形进度 |
| 华为云 | RDS/Redis 连接池与缓存、健康检查、优雅停机、CodeArts 一键部署文档 |
| 高鲁棒性 | 校验、超时、取消、重试、资源释放、内存上限、降级、失败路径测试 |

## 3. 系统架构

```mermaid
flowchart LR
    subgraph 手机端
        A[LumaCamera 相机]
        B[LumaGallery 相册]
        A <-->|媒体库 + 显式跳转| B
    end
    subgraph Windows
        C[LumaCraft Studio]
        C1[模型管理器<br/>自动下载 / 校验]
        C2[ONNX Runtime<br/>CUDA / CPU]
        C3[JSON DAG<br/>动态工作流]
        C --- C1 & C2 & C3
    end
    subgraph 华为云
        D[ECS · Node.js API]
        E[(RDS MySQL)]
        F[(DCS Redis)]
        G[(OBS)]
        H[ModelArts / MaaS]
        D --- E & F & G & H
    end
    A -. 可选同步 .-> D
    B -. 可选同步 .-> D
    C -. 可选同步 .-> D
```

## 4. 仓库结构

```
lumacraft/
├── android/            # Gradle 多模块：shared / app-camera / app-gallery
├── harmony/            # 两个独立 DevEco 工程：LumaCamera / LumaGallery
├── windows/            # .NET：LumaCraft.Core / LumaCraft.Studio / LumaCraft.Tests
├── server/             # Node.js + Express + MySQL + Redis（华为云部署）
├── docs/
│   ├── market-research.md        # 市场需求调研
│   ├── architecture.md           # 系统架构
│   ├── implementation-plan.md    # 实施与验收
│   └── gpt-report-analysis.md    # GPT 研究报告研读与融合
├── README.md
└── LICENSE
```

## 5. 手机端：两个应用，一个闭环

**LumaCamera（相机）**
- Live LUT：GLES 3.0 + 3D LUT 纹理实时预览，强度可调；
- Pro 控制：ISO / 快门 / 白平衡 / 对焦 / 曝光补偿，按设备能力启用；
- 曝光参考：直方图、峰值对焦、斑马纹、抗闪烁、水平仪、网格（对标飓风相机）；
- Log 工作流：平化 profile 模拟预览 + S-Log3/V-Log/LogC 还原 LUT（近似，非真 Log）；
- 拍摄：拍照写入系统媒体库，可选同时保存 LUT 版本；录像按设备支持 1080p/4K；简单模式与时间码；
- 专业扩展（可选）：陀螺仪防抖与陀螺仪数据记录（CSV 旁车，供稳像/位姿等 CV 用途）；
- 自适应：旗舰机全功能，低端机自动降级，错误可恢复。

**LumaGallery（相册）**
- 时间线 / 相册 / 收藏 / 视频 / 回收站 / 搜索；
- 自动整理：感知哈希查重、模糊检测、截图/文档识别、时间 + 地点事件聚类；
- 清理建议：重复组保留最佳、模糊废片、旧截图、大视频；
- 滤镜库：24-30 款原创 LUT（热门/人像/风光/胶片/夜景/美食/黑白/电影/潮流），收藏与 `.cube` 导入；
- 一键 LUT：预设 + 强度；专业调色（曝光/对比/高光/阴影/WB/饱和度/曲线/暗角/颗粒）；
- 自动调色（建议版）：分析直方图/色偏/肤色/EXIF，给出 3 个风格建议与理由，一键应用；
- 人像美化：肤色掩膜 + 柔肤 + 提亮/暖肤（轻量、可调、可关闭）；
- Log 还原：S-Log3 / V-Log / LogC / HLG → Rec.709 近似 LUT；
- 批量处理：多选批量套用调色/Log 并导出（尺寸/格式/质量，进度可取消）；
- 与相机双向跳转，拍摄后自动刷新。

## 6. Windows：本地 CUDA 模型链

- **免 Python**：C# / WPF + SkiaSharp + ONNX Runtime GPU；
- **模型自动下载**：Real-ESRGAN 等开源 ONNX 模型，断点续传、进度、SHA256、许可证展示；
- **CUDA 优先**：CUDA EP 失败自动回退 CPU，并在界面明示；
- **动态工作流**：JSON DAG + 可视化节点画布，节点可增删、连线、调参、保存预设；
- **精美可视化**：深色主题、渐变强调、节点脉冲动画、前后对比分割线、模型卡片；
- **CV 工具箱**：FFmpeg 独立进程完成视频→帧序列、转码、图片格式转换、元数据 CSV 与数据集目录导出；
- **自动调色（强化版）**：13+ 风格分析推荐、EXIF 感知校正、批量自动调色、`autograde`/`beautify` 工作流节点；
- **剪映衔接**：导出目录 + 打开目录 + 复制路径（不注入剪映进程）。

## 7. 华为云后端

- Node.js + Express，真实接入 **RDS for MySQL**（连接池、迁移、持久化）与 **DCS Redis**（会话/项目缓存、TTL）；
- 健康检查分项报告 MySQL / Redis / OBS / MaaS；
- 开发可开启内存降级（默认关闭）；生产依赖不可用返回 503；
- Dockerfile + docker-compose + `server/DEPLOY-HUAWEI-CLOUD.md`（ECS / RDS / Redis / 安全组 / CodeArts Skills 开通与部署）。

## 8. 构建

| 组件 | 命令 | 环境 |
| --- | --- | --- |
| Android | `cd android && ./gradlew :shared:test :app-camera:assembleDebug :app-gallery:assembleDebug` | JDK 17 + Android SDK 34 |
| Windows | `cd windows && dotnet build LumaCraft.sln && dotnet test` | .NET SDK |
| 后端 | `cd server && npm install && npm start` | Node.js 20+ |
| HarmonyOS | DevEco Studio 打开 `harmony/LumaCamera`、`harmony/LumaGallery` | DevEco Studio 5+ / API 12+ |

### 验证状态

- **后端真实端到端已通过**：本地 MySQL 8.4 + Redis + HTTP（health=ok、POST 201、落库、缓存命中），脚本 `server/scripts/e2e-local.cjs`；
- Windows Core：构建成功，91 个单元/集成测试通过；
- Android shared：57 个单元测试通过；
- 后端：36 个单元/集成测试通过；
- 相机/相册/Studio/鸿蒙的构建与 UI 冒烟持续完善中，详见 [测试说明](docs/testing.md)。

## 9. 文档

- [市场需求调研](docs/market-research.md)
- [系统架构设计](docs/architecture.md)
- [实施计划与验收](docs/implementation-plan.md)
- [GPT 研究报告研读](docs/gpt-report-analysis.md)

## 10. 团队与许可

华为 ICT 大赛参赛团队 · 成员：

| 成员 | GitHub | 分工 |
| --- | --- | --- |
| 1656140175 | [@1656140175](https://github.com/1656140175) | 项目统筹 / 架构 / Windows / 云端 |
| 讨厌南歧梦 | [@YQT114514-web](https://github.com/YQT114514-web) | 待填写 |
| moxiao-duo | [@moxiao-duo](https://github.com/moxiao-duo) | 待填写 |

详见 [TEAM.md](TEAM.md)。本项目基于 [MIT License](LICENSE) 开源。第三方组件与模型遵循各自许可证（详见文档）。
