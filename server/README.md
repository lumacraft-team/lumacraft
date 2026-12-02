# LumaCraft 云后端（server）

华为云后端服务：Node.js 24 + Express 4，真实对接 **RDS for MySQL** 与 **DCS Redis**，
提供项目/素材元数据 API、OBS 预签名上传、MaaS 调色建议代理，并为桌面端工作流分发预留扩展点。

> 所属项目：华为 ICT 大赛参赛作品 LumaCraft（Android/HarmonyOS 双应用 + Windows CUDA 工作台）。
> 本目录只包含后端；部署到华为云的完整步骤见 [DEPLOY-HUAWEI-CLOUD.md](./DEPLOY-HUAWEI-CLOUD.md)。

---

## 1. 技术栈与依赖

| 组件 | 版本 / 说明 |
| --- | --- |
| Node.js | 24.x（要求 >= 20） |
| Express | **4.21.2**（锁定版本） |
| mysql2 | ^3.11.5（实际安装 3.26.0），`mysql2/promise` 连接池 |
| ioredis | ^5.11.1（实际安装 5.11.1） |
| dotenv | ^16.6.1 |
| OBS SDK | `esdk-obs-nodejs` ^3.26.10（官方 Node.js SDK，Apache-2.0） |

> 架构文档中写的 `@huaweicloud/huaweicloud-sdk-js-obs` 在 npm 上不存在，
> 本项目采用官方实际发布且仍在维护的 `esdk-obs-nodejs`。

---

## 2. 目录结构

```
server/
├── src/
│   ├── index.js            # 进程入口：初始化依赖、监听、优雅停机
│   ├── app.js              # Express 装配（请求 ID、日志、1MB 限制、路由、错误处理）
│   ├── config.js           # 环境变量解析与校验（类型/范围错误启动即失败）
│   ├── db/
│   │   ├── mysql.js        # mysql2 连接池、退避重试、健康检查、迁移、关闭
│   │   ├── memory.js       # 仅开发用的内存降级存储（有容量上限）
│   │   └── migrations.js   # 读取 deploy/schema.sql 并幂等执行
│   ├── cache/redis.js      # ioredis、TTL 缓存、命名空间版本失效、健康检查
│   ├── storage/obs.js      # OBS 预签名 / 开发环境本地磁盘上传
│   ├── ai/maas.js          # MaaS（OpenAI 兼容假设）适配，未配置返回 503
│   ├── routes/             # health / projects / assets / ai
│   ├── middleware/         # requestId / validate / error
│   └── utils/              # retry（超时/取消/退避）、logger（结构化 JSON）
├── deploy/schema.sql       # users / projects / assets 幂等建表
├── scripts/check-syntax.js # 全部 JS 文件语法检查
├── tests/                  # node:test 单元测试（无额外测试依赖）
├── Dockerfile
├── docker-compose.yml      # 本地联调：server + mysql:8 + redis:7
├── .env.example
├── README.md
└── DEPLOY-HUAWEI-CLOUD.md
```

---

## 3. 快速开始

### 3.1 安装与语法检查

```powershell
cd D:/AI/ICT/server
# 依赖缓存放在项目 .buildtools，符合仓库约定
$env:npm_config_cache = "D:/AI/ICT/.buildtools/npm-cache"
npm install
node --check src/index.js
npm run check:all
npm test
```

### 3.2 本地开发（无 MySQL/Redis，内存降级冒烟）

```powershell
# PowerShell
$env:ALLOW_MEMORY_FALLBACK = "true"
$env:PORT = "18080"
node src/index.js
```

另开终端：

```powershell
curl.exe -s http://localhost:18080/health
curl.exe -s -X POST http://localhost:18080/api/v1/projects `
  -H "Content-Type: application/json" `
  -d '{\"name\":\"demo\",\"description\":\"第一个项目\"}'
curl.exe -s http://localhost:18080/api/v1/projects
```

Bash（Git Bash）等价命令：

```bash
ALLOW_MEMORY_FALLBACK=true PORT=18080 node src/index.js
curl -s localhost:18080/health
curl -s -X POST localhost:18080/api/v1/projects -H "content-type: application/json" -d '{"name":"demo"}'
curl -s localhost:18080/api/v1/projects
```

预期：`/health` 返回 200，`status=degraded`，`checks.mysql.status=fallback`、`checks.redis.status=fallback`；
创建接口返回 201 与项目 JSON，列表接口返回刚创建的项目且 `cached=false`。

> 内存降级仅用于本地联调：重启后数据丢失、多实例不共享、容量有上限。
> **生产环境必须 `ALLOW_MEMORY_FALLBACK=false`。**

### 3.3 本地真实 MySQL + Redis（Docker Compose）

需要本机安装 Docker Desktop：

```bash
cd D:/AI/ICT/server
docker compose up --build
curl http://localhost:8080/health
```

Compose 会启动 `mysql:8`、`redis:7` 与 server，并等待数据库/Redis 健康后启动服务；
`server` 以 `NODE_ENV=production`、`ALLOW_MEMORY_FALLBACK=false` 运行，启动时自动建表。

---

## 4. 配置

复制示例配置（`.env.example` 或同内容的 `env.example`）为 `.env`（`.env` 已被仓库忽略），按需填写：

```powershell
Copy-Item env.example .env
```

> 根目录 `.gitignore` 的 `.env.*` 规则会忽略 `.env.example`；
> 为保证示例配置随仓库提交，`server/env.example` 保留了同内容的可跟踪副本，二者任选其一复制为 `.env` 即可。

完整变量清单见 [`env.example`](./env.example)（与 `.env.example` 内容一致），关键项：

| 变量 | 默认值 | 说明 |
| --- | --- | --- |
| `PORT` / `HOST` | `8080` / `0.0.0.0` | 监听地址 |
| `ALLOW_MEMORY_FALLBACK` | `false` | 仅开发可设 true；生产必须 false |
| `MYSQL_HOST/PORT/USER/PASSWORD/DATABASE` | - | RDS for MySQL 连接信息；`MYSQL_HOST` 为空视为未配置 |
| `MYSQL_CONNECTION_LIMIT` | `10` | 连接池上限 |
| `MYSQL_AUTO_MIGRATE` | `true` | 启动时执行幂等建表；账号无 DDL 权限时由 DBA 预建表并设为 false |
| `REDIS_HOST/PORT/PASSWORD/DB` | - | DCS Redis；`REDIS_HOST` 为空视为未配置 |
| `REDIS_KEY_PREFIX` | `lumacraft:` | 缓存键前缀，避免多业务共用实例时冲突 |
| `CACHE_TTL_SECONDS` | `60` | 项目列表缓存 TTL |
| `OBS_AK/SK/ENDPOINT/BUCKET` | - | 四项必须同时配置 |
| `MAAS_API_URL/API_KEY/MODEL` | - | URL 与 KEY 必须同时配置；未配置时 AI 接口 503 |
| `RETRY_MAX_ATTEMPTS` | `5` | 连接重试上限（指数退避 + 抖动） |
| `HTTP_REQUEST_TIMEOUT_MS` | `20000` | Node HTTP 请求接收超时 |
| `SHUTDOWN_TIMEOUT_MS` | `10000` | 优雅停机等待在途请求上限 |
| `LOCAL_UPLOAD_MAX_BYTES` | `52428800` | 本地上传通道上限（仅开发） |

校验规则：整数/布尔/URL 格式错误会在启动时直接报错退出；
依赖缺失不会让进程崩溃，而是由 `/health` 返回 503，便于容器编排与监控告警。

---

## 5. API

所有错误统一为：

```json
{ "code": "VALIDATION_ERROR", "message": "字段 name 必填", "requestId": "..." }
```

请求可携带 `X-Request-Id`（8~128 位安全字符），否则服务端生成 UUID 并回传。
所有 BIGINT 主键与 `sizeBytes` 以字符串返回，避免 JavaScript JSON 精度丢失。

### 5.1 `GET /health`

分项返回 MySQL / Redis / OBS / MaaS 状态：

```json
{
  "status": "ok",
  "checks": {
    "mysql": { "status": "up", "mode": "mysql", "latencyMs": 2 },
    "redis": { "status": "up", "mode": "redis", "latencyMs": 1 },
    "obs": { "status": "not_configured", "mode": "none", "message": "..." },
    "maas": { "status": "not_configured", "message": "..." }
  },
  "fallback": { "enabled": false, "active": false }
}
```

- MySQL、Redis 正常 → 200 `ok`；
- 允许降级且降级生效 → 200 `degraded`；
- 必需依赖不可用或服务停机中 → 503 `error`；
- OBS/MaaS 不在健康检查中发起网络请求（避免费用与抖动），只报告配置状态；
- 响应带 `Cache-Control: no-store`。

### 5.2 项目

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/v1/projects?limit=20&offset=0` | 列表；`limit` 1~100，Redis 缓存 60s |
| POST | `/api/v1/projects` | 创建；请求体 `{ "name": "...", "description": "..." }` |
| GET | `/api/v1/projects/:id` | 详情 |

创建示例（幂等）：

```bash
curl -s -X POST localhost:8080/api/v1/projects \
  -H "content-type: application/json" \
  -H "Idempotency-Key: 3f4a9c2e-7b1d-4c8e-9a10-demo-key" \
  -d '{"name":"demo","description":"海边日落"}'
```

- 不带幂等键：新建返回 201；
- 同一 `Idempotency-Key` 重放：返回首次创建的项目，状态码 200，响应头 `Idempotent-Replayed: true`；
- 幂等键长度 8~128，字符集 `A-Za-z0-9._:-`；
- 写成功后递增缓存命名空间版本号，旧列表缓存自然失效（不会使用 Redis `KEYS`/`SCAN` 全库扫描）。

### 5.3 素材与上传

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/v1/assets/presign` | 申请上传地址，创建 pending 素材记录 |
| PUT | `/api/v1/assets/local-upload/:token` | 本地上传通道（仅开发环境） |
| GET | `/api/v1/assets?projectId=1` | 素材列表 |

请求：

```json
{ "projectId": "1", "fileName": "demo.jpg", "contentType": "image/jpeg", "sizeBytes": 102400 }
```

- 配置了 OBS：返回 OBS 预签名 PUT URL（15 分钟有效，含签名所需响应头）；
- 未配置 OBS 且为开发/测试环境（`NODE_ENV=development/test`）：返回本地磁盘上传 URL（HMAC 令牌 + 过期时间）；
- 未配置 OBS 且为生产环境：**503 `STORAGE_NOT_CONFIGURED`**，绝不伪造上传成功。

本地开发上传示例：

```bash
# 1. 申请上传地址，复制响应中的 upload.url
curl -s -X POST localhost:8080/api/v1/assets/presign \
  -H "content-type: application/json" \
  -d '{"projectId":"1","fileName":"demo.jpg","contentType":"image/jpeg"}'

# 2. 按 upload.url 直接 PUT 文件（Content-Type 与申请时一致）
curl -X PUT --data-binary @demo.jpg \
  -H "content-type: image/jpeg" \
  "http://localhost:8080/api/v1/assets/local-upload/<token>"
```

> 已知限制：OBS 模式下服务端暂未做上传完成确认（素材保持 `pending`），
> 需要后续增加回调或 HEAD 校验，详见第 10 节。

### 5.4 AI

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/v1/ai/grade` | 调色/风格建议；请求体至少含 `prompt`、`imageUrl`、`style` 之一 |
| GET | `/api/v1/ai/status` | 配置状态，不返回密钥 |

```bash
curl -s -X POST localhost:8080/api/v1/ai/grade \
  -H "content-type: application/json" \
  -d '{"prompt":"夕阳海边，胶片质感","style":"film"}'
```

未配置 `MAAS_API_URL/MAAS_API_KEY` → 503 `MAAS_NOT_CONFIGURED`；
上游超时 → 504；上游异常 → 502。响应格式按 OpenAI 兼容假设解析并显式标注，需按华为云实际接口核对。

---

## 6. 数据模型与迁移

`deploy/schema.sql` 包含三张表，全部 `CREATE TABLE IF NOT EXISTS` 幂等：

- `users(id, username UNIQUE, display_name, ...)`；
- `projects(id, user_id FK, name, description, status, request_key UNIQUE, ...)`；
- `assets(id, project_id FK, object_key UNIQUE, file_name, content_type, size_bytes, status, ...)`。

服务启动时自动执行迁移；也可在 RDS 控制台/DAS 手动导入该文件。
迁移按分号切分语句，后续新增表直接追加；**已有表的列变更需要单独迁移文件**（当前未实现自动 ALTER）。

---

## 7. 可靠性与可观测性

- **连接重试**：MySQL 启动探测与 Redis 重连均限制 5 次、指数退避 + 抖动、有上限，不会无限重试；
- **超时**：HTTP 请求接收、MySQL 查询、Redis 命令、MaaS 调用均有独立超时；
- **取消**：AI 请求在客户端断开时通过 `AbortController` 取消；`withTimeout` 提供统一取消信号；
- **幂等**：项目创建支持 `Idempotency-Key`；素材对象键唯一；建表语句可重复执行；
- **缓存降级**：Redis 故障时列表读取回退 MySQL，仅记录警告；写操作不会因缓存失效失败；
- **资源释放**：优雅停机依次停止 HTTP → 关闭连接池/Redis；超时强制断开；
- **统一错误**：`{ code, message, requestId }`，5xx 不泄漏内部堆栈；
- **结构化日志**：单行 JSON，包含 `requestId / method / path / status / durationMs`；
- **内存上限**：请求体 1MB；内存降级存储与内存缓存均有容量上限（超限返回 503 或淘汰最旧键）。

---

## 8. 测试与验收

```powershell
cd D:/AI/ICT/server
npm run check:all   # 全部 JS 语法检查
npm test            # node:test 单元测试
```

覆盖：退避延迟边界、重试次数、超时/取消、输入校验、BIGINT ID 校验、
内存存储幂等与容量上限、SQL 切分与 schema 表数量、本地预签名令牌防篡改与路径穿越防护、
OBS 预签名格式（占位凭证、本地签名）、生产环境禁用本地磁盘与 503 行为，
以及进程级集成测试（真实启动 → `/health` 200 → IPC 触发优雅停机并断言日志与退出码）。

手动验收：

1. `node --check src/index.js` 通过；
2. `ALLOW_MEMORY_FALLBACK=true PORT=18080 node src/index.js` 启动成功；
3. `/health` 返回分项 JSON；
4. `POST /api/v1/projects` 后 `GET /api/v1/projects` 能看到数据；
5. 结束进程时日志出现「开始优雅停机 / 优雅停机完成」。

> 本机构建环境未提供真实 RDS/DCS/OBS/MaaS 凭证，因此云端真实连通性未在本环境验证；
> Docker 引擎若未安装，`docker compose` 步骤未执行。相关状态已在返回结果中如实说明。

---

## 9. 安全说明（部署前必读）

- 当前**没有鉴权/授权与限流**：只能部署在内网或 API 网关（APIG）/WAF 之后，并配置 HTTPS；
- 所有 SQL 使用占位符参数化；错误信息不返回数据库细节；
- 请求体默认 1MB；非 JSON 请求不解析；
- 本地磁盘上传仅开发环境可用，生产强制关闭；
- 日志不打印密码、AK/SK、MaaS Key；OBS 预签名 URL 属于短期凭据，避免写入日志；
- 生产环境请使用 IAM 子账号最小权限，密钥通过华为云 KMS/Secret Manager 或部署平台注入。

---

## 10. 已知限制（如实记录）

1. **OBS 真实上传未验证**：预签名计算已用占位 AK/SK 验证格式，但本机无真实凭证，PUT 上传、CORS、桶策略需按部署文档在云端联调；OBS 模式素材状态停留在 `pending`，尚无上传完成回调/HEAD 校验（TODO）；预签名失败时可能留下 `pending` 素材记录，需要后续清理任务。
2. **MaaS 接口格式为假设**：按 OpenAI 兼容 `chat/completions` 实现，华为云 MaaS 实际 endpoint/参数需核对后再启用（TODO）。
3. **无鉴权/限流/多租户隔离**：`users` 表已建但未开放注册登录，接口默认所有调用者可见同一批项目。
4. **缓存一致性**：列表缓存 TTL 60s + 版本号失效；若 Redis 在写入后不可用，列表最多 60s 内可能读到旧数据（已记录警告日志）。
5. **内存降级**：仅开发；降级决定一旦做出在进程内固定，即使依赖恢复也不会切回 MySQL（避免同进程数据分叉）；重启数据丢失。
6. **本地上传令牌**：未配置 `LOCAL_STORAGE_SECRET` 时使用进程级随机密钥，重启后旧 URL 失效；上传上限默认 50MB（仅开发）。
7. **迁移**：只支持幂等建表，不支持自动 ALTER/回滚。
8. **Redis SSL / MySQL TLS**：当前适配器使用普通 TCP + 密码；若 DCS 实例强制 SSL 或 RDS 强制 TLS，需要补充 `tls`/`ssl` 配置（TODO），建议同 VPC 内网使用非加密端口。
9. **多实例**：幂等键与数据在 MySQL 中共享；内存降级与本地磁盘模式不适用于多实例部署。
10. **依赖审计公告（2026-12-01）**：`npm audit --omit=dev` 报告 express@4.21.2 锁定的 path-to-regexp/qs，以及 esdk-obs-nodejs 依赖的 fast-xml-parser 存在上游安全公告。本项目使用 simple 查询解析器、仅单参数路由，OBS 仅使用本地签名分支，不触发上述代码路径；Express 版本按任务要求锁定 4.21.2，后续评审通过后应升级到修复版本。
