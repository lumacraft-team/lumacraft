# LumaCraft · 跨平台影像创作生态应用

> 面向移动影像创作者的多端创作工具：**专业 LUT 滤镜 + AI 调色 + 多设备一键传输 + 剪映无缝衔接**。
> 参赛作品 · 华为 ICT 大赛 创新赛

<p>
  <img alt="platform" src="https://img.shields.io/badge/platform-Android%20%C2%B7%20HarmonyOS%20%C2%B7%20Windows-4B5563">
  <img alt="status" src="https://img.shields.io/badge/status-in%20development-yellow">
  <img alt="license" src="https://img.shields.io/badge/license-MIT-blue">
</p>

---

## 1. 项目简介

LumaCraft 致力于打通「**拍摄 → 调色 → 传输 → 剪辑**」的影像创作全链路，解决创作者在手机、鸿蒙设备与 Windows 工作站之间素材流转割裂、调色繁琐的痛点。

- **拍摄端**：Android / HarmonyOS 双端原生应用，支持实时 LUT 预览与拍摄
- **桌面端**：Windows 客户端负责素材接收、管理与一键导入剪映
- **云端**：基于华为云构建后端服务，提供 AI 调色与项目同步能力

## 2. 核心功能（MVP）

| 模块 | 功能 | 说明 |
| --- | --- | --- |
| 拍摄 | 拍照 / 录像 | 支持手动参数与实时滤镜预览 |
| 调色 | LUT 滤镜 | 非破坏性调色，LUT 以独立文件管理，可导入自定义 `.cube` |
| AI | 智能调色 | 场景识别 + 风格推荐，一键生成调色方案 |
| 传输 | 多设备互传 | 蓝牙（BLE 发现 / 经典蓝牙大文件）与局域网（mDNS + HTTP）双通道，支持断点续传 |
| 剪辑 | 剪映集成 | Windows 端一键将素材导入剪映素材库 |
| 云端 | 项目同步 | 跨端同步项目与素材，云端存储与 AI 推理 |

> 演示重点：实时 LUT 拍摄 · AI 一键调色前后对比 · 手机到 PC 无缝传输 · 一键导入剪映

## 3. 系统架构

```mermaid
flowchart LR
    subgraph 移动端
        A[Android App]
        B[HarmonyOS App]
    end
    subgraph PC端
        C[Windows 客户端]
    end
    subgraph 云端
        D[后端服务 ECS]
        E[(MySQL)]
        F[(Redis)]
        G[(OBS 对象存储)]
        H[AI 推理服务]
    end
    A -- HTTP/REST --> D
    B -- HTTP/REST --> D
    C -- HTTP/REST --> D
    A -- 蓝牙 / 局域网 --> C
    B -- 蓝牙 / 局域网 --> C
    D --> E
    D --> F
    D --> G
    D -- 模型推理 --> H
```

## 4. 技术栈（规划）

| 层 | 选型 |
| --- | --- |
| Android | Kotlin · CameraX / Camera2 |
| HarmonyOS | ArkTS · ArkUI · Camera Kit |
| Windows | 待定（WinUI / Electron / Qt） |
| 后端 | 华为云 ECS · RDS for MySQL · DCS Redis · OBS |
| AI | 华为云 ModelArts / MaaS · 风格迁移与场景识别 |
| 传输 | BLE / 经典蓝牙 · mDNS · HTTP 断点续传 |

## 5. 开发计划

- [ ] 需求细化与原型设计
- [ ] 后端服务与云资源搭建（ECS / RDS / Redis / OBS）
- [ ] Android / HarmonyOS 拍摄与滤镜
- [ ] 蓝牙 / 局域网传输与断点续传
- [ ] Windows 客户端与剪映一键导入
- [ ] AI 自动调色与风格迁移
- [ ] 联调测试与演示准备

## 6. 仓库说明

- 本项目处于**开发初期**，文档与代码会持续更新
- 复现与构建说明将在各端代码就绪后补充
- 使用开源组件时遵循其原始许可证（如 OpenCV、FFmpeg、PyLUT 等），核心功能为团队原创

## 7. 许可证

本项目基于 [MIT License](LICENSE) 开源。

## 8. 团队

华为 ICT 大赛参赛团队 · 成员：@moxiao-duo · @YQT114514-web
