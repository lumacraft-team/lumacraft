# 测试与验证说明

> 目的：区分「单元测试通过」与「真实端到端可用」，避免把自动化单测当成完整验收。

---

## 1. 测试分层

| 层级 | 内容 | 依赖 | 能证明什么 | 不能证明什么 |
| --- | --- | --- | --- | --- |
| L1 单元测试 | 算法/解析/校验/工作流引擎/重试 | 无 | 纯逻辑正确、边界与异常路径 | 真实 IO、真实数据库、UI |
| L2 构建验证 | Gradle/AGP 编译、APK、dotnet build、Node 语法 | SDK/依赖 | 代码可编译、资源/依赖完整 | 运行时行为 |
| L3 集成测试 | HTTP 启动、路由、降级、缓存/迁移逻辑 | Node/内存 | 服务可启动、接口契约 | 真实 MySQL/Redis/云 |
| L4 真实端到端 | 真实 MySQL + Redis + HTTP + 数据落库/缓存 | 本地 MySQL/Redis | 数据持久化、缓存命中、全链路 | 华为云真实网络/权限 |
| L5 UI/模拟器 | 安装 APK、启动页面、点击、截图、logcat | Android 模拟器 | 页面不崩溃、基本交互 | 真机硬件/相机能力 |
| L6 华为云验证 | RDS/DCS/OBS/MaaS 真实实例 | 华为云凭证 | 云上真实可用 | — |

---

## 2. 当前验证状态（诚实标注）

| 组件 | 已验证 | 未验证 |
| --- | --- | --- |
| Android shared | 57 个单元测试通过；离线编译 | 完整 Gradle 构建（随主流程） |
| Android 相机/相册 | app-camera/app-gallery debug 构建通过；app-camera 专家模式/原画比例改动后重新构建与单测通过 | 模拟器/真机点击、相机硬件 |
| Windows Core | 构建成功；91 个测试通过 | 真实 CUDA 推理、真实模型下载 |
| Windows Studio | Release 构建通过；工作流画布滚轮/Ctrl+滚轮、「−」「+」、百分比复位、适应与 Ctrl+=/Ctrl+-/Ctrl+0 已实现；文件夹批量入口（递归默认关闭、格式过滤/去重/后台扫描，当前工作流）与单张/多张路由已实现 | 实际 UI 点击/主题切换/批量、从本地工作流库选择工作流、手动阶段模式、未保存退出对话框 |
| 后端 | 36 个测试通过；内存降级 HTTP 启动 | **真实 MySQL/Redis**、华为云 RDS/DCS/OBS/MaaS |
| 鸿蒙 | 项目内 CLT 5.0.5.200 实际构建 LumaCamera / LumaGallery 通过（unsigned HAP） | 签名/真机安装、DevEco Studio 调试 |

> 结论：后端的「36 测试通过」只覆盖 L1–L3；**L4 已于 2026-12-01 使用项目内便携 MySQL 8.4 + Redis 5 实测通过**（health=ok、MySQL/Redis=up、POST 201、落库、缓存命中）；脚本见 `server/scripts/e2e-local.cjs`。L6 需要你们在华为云开通资源后执行。

### L4 实测记录（2026-12-01）

```
/health           200 ok, mysql=up, redis=up, fallback.active=false
POST /projects    201, projectId=1
GET  /projects    200, 含新项目
MySQL             projects 表存在该行，schema 多表
Redis             keys: lumacraft:projects:list:v1:100:0, lumacraft:nsver:projects:list
第二次 GET         cached=true（命中缓存）
E2E PASS
```

---

## 3. 本地真实端到端（L4）步骤

工具全部放在项目目录，不装 C 盘：

```
.buildtools/db/mysql/        # 便携 MySQL 8.4
.buildtools/db/mysql-data/   # 数据目录
.buildtools/db/redis/        # 便携 Redis
```

1. 初始化 MySQL（无密码，仅本地测试）：
   ```
   .buildtools/db/mysql/bin/mysqld --initialize-insecure --datadir=D:/AI/ICT/.buildtools/db/mysql-data
   .buildtools/db/mysql/bin/mysqld --datadir=D:/AI/ICT/.buildtools/db/mysql-data --port=3307 --console
   ```
2. 创建库：
   ```
   .buildtools/db/mysql/bin/mysql -h 127.0.0.1 -P 3307 -u root -e "CREATE DATABASE IF NOT EXISTS lumacraft CHARACTER SET utf8mb4;"
   ```
3. 启动 Redis：
   ```
   .buildtools/db/redis/redis-server.exe --port 6380 --save ""
   ```
4. 启动后端（真实依赖，禁止降级）：
   ```
   MYSQL_HOST=127.0.0.1 MYSQL_PORT=3307 MYSQL_USER=root MYSQL_PASSWORD= MYSQL_DATABASE=lumacraft \
   REDIS_HOST=127.0.0.1 REDIS_PORT=6380 ALLOW_MEMORY_FALLBACK=false PORT=18081 \
   node server/src/index.js
   ```
5. 验证：
   ```
   curl /health                      # mysql/redis 均 ok
   POST /api/v1/projects             # 创建
   GET  /api/v1/projects             # 读出
   mysql -e "SELECT * FROM projects" # 数据库中确有记录
   redis-cli -p 6380 KEYS 'lumacraft:*'  # 缓存键存在
   ```
6. 关闭并确认无残留进程。

> 华为云 RDS/DCS 与本步骤协议兼容；真实云验证需在 CodeArts/ECS 中填入云上地址与凭证。

---

## 4. UI 模拟器测试（L5）

- AVD 目录：`.buildtools/avd`（通过 `ANDROID_AVD_HOME` 指定，不写 C 盘用户目录）；
- 无头启动：`emulator -no-window -no-audio -gpu swiftshader_indirect`；
- `adb install` 两个 APK，授予权限，推送示例图片；
- `uiautomator dump` 定位控件，`adb shell input tap` 点击，`adb logcat` 抓崩溃，`adb exec-out screencap` 截图；
- 相机硬件能力与真机差异大，模拟器只验证页面/列表/编辑流程，不替代真机拍摄测试。

---

## 5. 比赛答辩口径

- 可以说：单元测试数量、构建通过、真实 MySQL/Redis 端到端结果；
- 不能说：未连接的华为云 RDS/DCS 已验证、模拟器/真机未做的相机能力已验证；
- 材料中附测试命令、输出摘要与截图，支持组委会复现。
