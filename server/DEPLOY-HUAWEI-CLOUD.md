# LumaCraft 华为云部署指南（ECS + RDS + DCS + OBS + MaaS）

> 适用范围：`server/` 目录（Node.js 24 + Express 后端）。
> 本文档给出在华为云上真实开通并部署的完整步骤，包含 **CodeArts Skills 开通 RDS/Redis** 的操作路径。
>
> **说明**：构建环境没有华为云账号与凭证，以下步骤未在本机实际执行；所有命令与配置均按官方控制台通用流程编写，
> 实际界面文案、规格与计费以华为云控制台为准。文中 `[截图占位]` 处建议在提交参赛材料时补充实际截图。

---

## 0. 资源规划

以华北-北京四（`cn-north-4`）为例，所有资源尽量放在同一 VPC 同一区域，减少跨区流量与时延：

| 资源 | 建议规格 | 用途 | 网络可达性 |
| --- | --- | --- | --- |
| VPC | `10.0.0.0/16`，子网 `10.0.1.0/24` | 统一网络 | - |
| ECS | Ubuntu 24.04，2 vCPU / 4 GiB 起，40 GiB 系统盘 | 运行 Docker 后端 | 绑定 EIP 或挂 ELB |
| RDS for MySQL | MySQL 8.0，单机/主备，2 vCPU / 4 GiB 起 | 项目/素材/用户元数据 | 仅安全组放行 ECS |
| DCS Redis | Redis 7.0，单机/主备，1 GiB 起 | 列表缓存、健康检查 | 仅安全组放行 ECS |
| OBS | 标准存储，私有桶 | 原图/成片对象存储 | ECS/客户端经 HTTPS |
| MaaS / ModelArts | 按模型开通 | 调色建议代理 | 公网 HTTPS（或 VPC 终端节点） |
| ELB / EIP | 可选但建议 | HTTPS 入口与证书 | 公网 443 |
| CodeArts | 代码托管 + 流水线 + 代码智能体 | 构建部署与 Skills 开通资源 | 控制台 |
| SWR | 容器镜像服务（可选） | 存放后端镜像 | ECS 拉取 |

---

## 1. VPC、子网与安全组

1. 控制台 →「虚拟私有云 VPC」→ 创建 VPC：名称 `lumacraft-vpc`，网段 `10.0.0.0/16`；
2. 创建子网 `lumacraft-subnet`：`10.0.1.0/24`；
3. 创建三个安全组，规则如下（最小放行）：

### 1.1 `sg-ecs`（ECS）

| 方向 | 协议/端口 | 源/目的 | 说明 |
| --- | --- | --- | --- |
| 入方向 | TCP 22 | 管理员固定公网 IP/32 | SSH 运维 |
| 入方向 | TCP 80/443 | 0.0.0.0/0（或 CDN/ELB 回源段） | HTTP/HTTPS |
| 入方向 | TCP 8080 | 仅 ELB 子网或本机 IP | 直连后端调试（可选） |
| 出方向 | 全部 | 0.0.0.0/0 | 拉镜像、调用 MaaS、访问 OBS |

### 1.2 `sg-rds`（RDS for MySQL）

| 方向 | 协议/端口 | 源 | 说明 |
| --- | --- | --- | --- |
| 入方向 | TCP 3306 | `sg-ecs` | 只允许后端 ECS 访问 |
| 出方向 | 默认拒绝或按需 | - | 数据库不需主动出网 |

### 1.3 `sg-dcs`（DCS Redis）

| 方向 | 协议/端口 | 源 | 说明 |
| --- | --- | --- | --- |
| 入方向 | TCP 6379 | `sg-ecs` | 只允许后端 ECS 访问 |

> 禁止把 3306/6379 放行到 `0.0.0.0/0`。RDS/DCS 若支持子网/安全组绑定，务必绑定上述安全组。

---

## 2. IAM 与密钥准备

1. 创建 IAM 用户 `lumacraft-deploy`，开启编程访问，加入自定义用户组；
2. 赋予最小权限：RDS/DCS 只读或指定实例管理、OBS 指定桶对象读写、SWR 推送、ECS 只读；
3. 生成 AK/SK 并妥善保存（只显示一次）；
4. 生产运行时不使用 AK/SK 直连 OBS 的长期密钥更佳：优先为 ECS 绑定委托（IAM Agency）并由 SDK 获取临时凭证；
   当前代码使用 `OBS_AK/OBS_SK` 环境变量（TODO：接入临时凭证/委托）；
5. 所有密钥只写入服务器 `/etc/lumacraft/server.env`（权限 600）或部署平台的 Secret 中，**不得提交到代码仓库**。

---

## 3. 用 CodeArts 代码智能体 + Skills 开通 RDS / Redis（大赛要求路径）

> 目标：展示「关联 RDS、Redis 等华为云服务并快速开通创建」的过程。
> 不同版本的 CodeArts 控制台入口可能略有差异，以下为通用路径；无法使用 Skills 时按第 4、5 节手动控制台创建。

### 3.1 创建/进入 CodeArts 项目

1. 控制台 →「CodeArts」→ 新建项目，名称 `LumaCraft`；
2. 选择「代码托管」仓库（Repo），导入或推送本仓库代码（`server/` 目录即可）；
3. 进入项目后打开「代码智能体」（CodeArts 代码智能体 / CodeArts Snap）。

`[截图占位：CodeArts 项目首页与代码智能体入口]`

### 3.2 安装华为云资源 Skills

1. 在代码智能体面板打开 **Skills**（技能/插件市场）；
2. 搜索并安装与 **RDS**、**DCS/Redis**、**ECS** 相关的华为云官方 Skill
   （名称可能是「华为云资源开通」「Cloud Resource Provisioning」等，以实际市场为准）；
3. 按提示完成 IAM 授权/委托绑定（只授予创建 RDS/DCS 所需的最小权限）；
4. 确认当前区域为 `cn-north-4`、VPC 为 `lumacraft-vpc`。

`[截图占位：Skills 市场中 RDS/DCS Skill 的安装页]`
`[截图占位：授权/委托确认页]`

### 3.3 通过对话创建 RDS for MySQL

在代码智能体中输入（按实际规格调整）：

```text
请在 cn-north-4 的 lumacraft-vpc / lumacraft-subnet 中创建 RDS for MySQL 8.0 实例：
名称 lumacraft-mysql，规格 2vCPU/4GiB，存储 40GB，单机或主备均可；
安全组 sg-rds；创建数据库 lumacraft，账号 lumacraft；
创建完成后告诉我内网地址、端口与连接方式。
```

要点：

- 明确区域、VPC、子网、安全组，避免创建到默认网络；
- 创建过程会产生费用，确认规格与计费模式（按需/包年包月）；
- 完成后在 RDS 控制台核对实例状态、内网地址、数据库与账号；
- 若 Skill 不支持创建账号/数据库，转到第 4.2 节用 DAS 手动完成。

`[截图占位：Skill 创建 RDS 的执行过程与结果]`

### 3.4 通过对话创建 DCS Redis

```text
请在 cn-north-4 的 lumacraft-vpc 中创建 DCS Redis 7.0 实例：
名称 lumacraft-redis，规格 1GiB，主备或单机均可；
安全组 sg-dcs；设置访问密码（通过安全方式提供）；
完成后告诉我内网地址、端口与密码获取方式。
```

`[截图占位：Skill 创建 DCS 的执行过程与结果]`

> 注意：代码智能体输出中的密码属于敏感信息，不要粘贴进提交材料；只截图不含密码的部分。
> Skills 仅用于「快速开通」演示，生产变更仍建议走控制台/API 并留审计记录。

---

## 4. 手动创建与配置 RDS for MySQL

### 4.1 购买实例

1. 控制台 →「云数据库 RDS」→ 购买实例；
2. 引擎 MySQL 8.0，规格按预算选择；网络选择 `lumacraft-vpc` / `lumacraft-subnet`；
3. 安全组选 `sg-rds`；
4. 设置管理员密码（或创建后重置），记录内网地址与端口（默认 3306）。

### 4.2 创建数据库与账号

1. 进入实例 →「数据库管理」创建数据库 `lumacraft`，字符集 `utf8mb4`；
2. 「账号管理」创建账号 `lumacraft`，授予 `lumacraft` 库的读写/DDL 权限；
3. 在「连接管理」确认内网地址；ECS 与 RDS 必须同 VPC（或已打通的同区域网络）。

### 4.3 导入表结构

方式一：RDS 控制台 →「数据管理 DAS」→ SQL 窗口执行 `server/deploy/schema.sql` 内容；
方式二：从 ECS 使用 mysql 客户端：

```bash
sudo apt-get install -y mysql-client
mysql -h <RDS内网地址> -P 3306 -u lumacraft -p lumacraft < /opt/lumacraft/server/deploy/schema.sql
mysql -h <RDS内网地址> -u lumacraft -p -e "SHOW TABLES FROM lumacraft;"
```

预期看到 `users`、`projects`、`assets` 三张表。

> 后端启动时也会自动执行同一份幂等建表脚本（`MYSQL_AUTO_MIGRATE=true`，默认）。
> 注意 MySQL 的 `CREATE TABLE IF NOT EXISTS` 仍要求账号具备该库的 CREATE 权限；
> 若 RDS 账号只有 DML 权限，请由 DBA 预建上述三张表，并设置 `MYSQL_AUTO_MIGRATE=false`。

---

## 5. 手动创建与配置 DCS Redis

1. 控制台 →「分布式缓存服务 DCS」→ 购买 Redis 实例；
2. 版本 7.0，规格按预算；VPC/子网与 ECS 相同；安全组 `sg-dcs`；
3. 设置访问密码（DCS 实例密码），记录内网地址与端口（默认 6379）；
4. 若实例要求 SSL/TLS：当前适配器只支持普通 TCP + 密码，请使用同 VPC 内网的非 SSL 访问方式，
   或先补丁 `cache/redis.js` 增加 `tls: {}` 配置（TODO，未实现）；
5. 从 ECS 验证：

```bash
sudo apt-get install -y redis-tools
redis-cli -h <DCS内网地址> -p 6379 -a '<密码>' --no-auth-warning ping
# 预期 PONG
```

---

## 6. 创建 OBS 桶

1. 控制台 →「对象存储服务 OBS」→ 创建桶：
   - 桶名全局唯一，例如 `lumacraft-assets-<企业/团队标识>`；
   - 区域与 ECS 一致（如 `cn-north-4`）；
   - 存储类别标准存储；**桶策略私有**；开启服务端加密（SSE-KMS/SSE-OBS）可选；
2. 记录 Endpoint，例如 `https://obs.cn-north-4.myhuaweicloud.com`；
   同区域 ECS 访问 OBS 通常走内网链路，具体以控制台显示的 Endpoint 说明为准；
3. 配置 CORS（客户端直传需要；原生 App 不受浏览器 CORS 限制）：
   - 允许来源：你的 Web 管理端/调试域名（避免 `*` 搭配凭据）；
   - 允许方法：`PUT`、`GET`、`HEAD`；
   - 允许头：`Content-Type`、`x-obs-*`；
   - 暴露头：`ETag`；
   - 缓存时间：600 秒；
4. 准备最小权限 AK/SK（只允许该桶 `assets/*` 前缀读写）；
5. 将 `OBS_AK/OBS_SK/OBS_ENDPOINT/OBS_BUCKET` 写入服务器环境变量。

> 代码使用 `esdk-obs-nodejs.createSignedUrlSync('PUT')` 生成预签名 URL；
> 预签名计算已在本地用占位凭证验证格式，**真实 PUT 上传、CORS 与桶策略需在此步骤后实测**。
> TODO：服务端尚未实现上传完成回调/HEAD 校验，OBS 模式素材状态会停留在 `pending`。

---

## 7. 开通 MaaS / ModelArts 推理服务

1. 控制台 →「ModelArts」/「MaaS 模型即服务」，按大赛要求申请模型服务；
2. 记录推理服务的 HTTPS 地址与 API Key；
3. 确认请求协议：本项目按 OpenAI 兼容 `chat/completions` 实现
   （`Authorization: Bearer <KEY>`，请求体含 `model`、`messages`）；
   若华为云实际接口路径/字段不同，需要调整 `src/ai/maas.js`（文件内有 TODO 标注）；
4. 将 `MAAS_API_URL`（完整 endpoint，含路径）、`MAAS_API_KEY`、`MAAS_MODEL` 写入环境变量；
5. 未配置时 `POST /api/v1/ai/grade` 返回 503 `MAAS_NOT_CONFIGURED`，属于预期行为，不是故障。

> 真实 MaaS 调用未在本机构建环境验证；上线前请用最小配额做一次联调并核对计费。

---

## 8. 部署后端到 ECS

### 8.1 准备 ECS

1. 创建 ECS：Ubuntu 24.04，2 vCPU / 4 GiB 起，40 GiB 系统盘，安全组 `sg-ecs`；
2. 绑定 EIP（或通过 ELB 暴露）；记录公网 IP；
3. SSH 登录后安装 Docker：

```bash
sudo apt-get update
sudo apt-get install -y ca-certificates curl gnupg
sudo install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg | sudo gpg --dearmor -o /etc/apt/keyrings/docker.gpg
sudo chmod a+r /etc/apt/keyrings/docker.gpg
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.gpg] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" | sudo tee /etc/apt/sources.list.d/docker.list > /dev/null
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo systemctl enable --now docker
```

> 若 ECS 无公网出网（仅 EIP 入方向），需配置 NAT 网关或使用 SWR 镜像，避免构建时拉不到基础镜像。

### 8.2 获取代码

```bash
sudo mkdir -p /opt/lumacraft
sudo chown $USER:$USER /opt/lumacraft
# 方式一：从 CodeArts Repo 克隆
git clone <CodeArts仓库地址> /opt/lumacraft
# 方式二：本地打包后 scp 上传（在开发机执行）
# scp -r D:/AI/ICT/server <用户>@<ECS公网IP>:/opt/lumacraft/server
```

### 8.3 写入生产环境变量

```bash
sudo mkdir -p /etc/lumacraft
sudo install -m 600 /dev/null /etc/lumacraft/server.env
sudo vi /etc/lumacraft/server.env
```

内容示例（全部替换为真实值；不要提交到仓库）：

```dotenv
NODE_ENV=production
HOST=0.0.0.0
PORT=8080
LOG_LEVEL=info
ALLOW_MEMORY_FALLBACK=false
TRUST_PROXY=true

MYSQL_HOST=<RDS内网地址>
MYSQL_PORT=3306
MYSQL_USER=lumacraft
MYSQL_PASSWORD=<RDS密码>
MYSQL_DATABASE=lumacraft
MYSQL_CONNECTION_LIMIT=10
MYSQL_CONNECT_TIMEOUT_MS=5000
MYSQL_QUERY_TIMEOUT_MS=8000
MYSQL_AUTO_MIGRATE=true

REDIS_HOST=<DCS内网地址>
REDIS_PORT=6379
REDIS_PASSWORD=<DCS密码>
REDIS_DB=0
REDIS_KEY_PREFIX=lumacraft:
REDIS_CONNECT_TIMEOUT_MS=5000
REDIS_COMMAND_TIMEOUT_MS=3000

OBS_AK=<AK>
OBS_SK=<SK>
OBS_ENDPOINT=https://obs.cn-north-4.myhuaweicloud.com
OBS_BUCKET=<桶名>
OBS_PRESIGN_EXPIRES_SECONDS=900

MAAS_API_URL=<MaaS完整Endpoint>
MAAS_API_KEY=<MaaS Key>
MAAS_MODEL=<模型名>
MAAS_TIMEOUT_MS=20000

SHUTDOWN_TIMEOUT_MS=10000
CACHE_TTL_SECONDS=60
```

### 8.4 构建与运行（Docker）

```bash
cd /opt/lumacraft/server
sudo docker build -t lumacraft-server:1.0.0 .

sudo docker run -d \
  --name lumacraft-server \
  --restart unless-stopped \
  --init \
  --env-file /etc/lumacraft/server.env \
  -p 127.0.0.1:8080:8080 \
  lumacraft-server:1.0.0

sudo docker logs -f lumacraft-server
```

说明：

- 端口只绑定 `127.0.0.1`，由 Nginx/ELB 对外提供 HTTPS；
- 容器以非 root 用户 `node` 运行；
- 停止使用 `docker stop`（默认 SIGTERM，应用有 10 秒优雅停机），`docker stop -t 15` 更稳妥；
- 镜像内置 `HEALTHCHECK`，`docker ps` 可看到 `healthy/unhealthy`。

### 8.5 Nginx 反向代理与 HTTPS

1. 在华为云「SSL 证书管理」申请/上传证书，下载 Nginx 格式；
2. 安装 Nginx：

```bash
sudo apt-get install -y nginx
```

3. 配置 `/etc/nginx/sites-available/lumacraft`：

```nginx
server {
    listen 80;
    server_name api.example.com;
    return 301 https://$host$request_uri;
}

server {
    listen 443 ssl http2;
    server_name api.example.com;

    ssl_certificate     /etc/nginx/ssl/api.example.com.pem;
    ssl_certificate_key /etc/nginx/ssl/api.example.com.key;
    ssl_protocols TLSv1.2 TLSv1.3;

    # JSON 接口请求体上限 1MB；本地上传通道仅开发使用，生产不经过此处
    client_max_body_size 1m;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_connect_timeout 5s;
        proxy_read_timeout 60s;
    }
}
```

4. 启用并重载：

```bash
sudo ln -s /etc/nginx/sites-available/lumacraft /etc/nginx/sites-enabled/lumacraft
sudo nginx -t && sudo systemctl reload nginx
```

5. 若使用 ELB：ELB 监听 443（挂证书）→ 后端服务器组目标为 **ECS 私网 IP:8080**。
   此时容器端口需要发布到私网地址（而不是仅 127.0.0.1）：
   `-p <ECS私网IP>:8080:8080` 或 `-p 8080:8080`，并把 ECS 安全组 8080 入方向收紧到 ELB 后端网段。
   使用 Nginx 方案时保持 `-p 127.0.0.1:8080:8080` 即可。

---

## 9. CodeArts 流水线（可选，但建议）

### 9.1 构建并推送 SWR

1. CodeArts →「流水线」→ 新建流水线，代码源选择 Repo；
2. 构建阶段（Docker 构建）：
   - 登录 SWR：`docker login -u <区域>@<AK> -p <SK或临时token> swr.cn-north-4.myhuaweicloud.com`（建议使用临时凭证）；
   - 构建：`docker build -t swr.cn-north-4.myhuaweicloud.com/lumacraft/server:${BUILD_NUMBER} server/`；
   - 推送镜像；
3. 部署阶段：SSH 到 ECS 执行 `docker pull` + `docker stop/rm` + `docker run --env-file ...`；
4. 敏感信息（RDS/Redis 密码、OBS SK、MaaS Key）放入 CodeArts 凭据管理/流水线参数并勾选私密，
   不写入仓库和日志；
5. 建议增加健康检查步骤：部署后轮询 `https://api.example.com/health` 直到 200，失败自动回滚上一镜像。

### 9.2 生产发布顺序

1. 先执行数据库迁移（启动即自动建表；结构变更需手动/DBA 审核）；
2. 再滚动发布应用（当前单实例场景可 `docker stop` 后启动，停机窗口内健康检查会失败）；
3. 发布后验证 `/health`、`POST/GET /api/v1/projects`、OBS 预签名与 AI 接口的预期 503/200 行为。

---

## 10. 上线验证清单

```bash
# 1. 健康检查（应 200 且 status=ok，mysql/redis 均为 up）
curl -s https://api.example.com/health

# 2. 创建与查询项目（应持久化到 RDS）
curl -s -X POST https://api.example.com/api/v1/projects \
  -H 'content-type: application/json' \
  -H 'Idempotency-Key: deploy-smoke-0001' \
  -d '{"name":"deploy-smoke","description":"上线验证"}'
curl -s 'https://api.example.com/api/v1/projects?limit=10'

# 3. 幂等重放（应返回同一项目，HTTP 200，Idempotent-Replayed: true）
curl -si -X POST https://api.example.com/api/v1/projects \
  -H 'content-type: application/json' \
  -H 'Idempotency-Key: deploy-smoke-0001' \
  -d '{"name":"deploy-smoke"}'
```

补充检查：

- [ ] 重启容器后项目仍在（RDS 持久化）；
- [ ] 停掉 Redis：`/health` 返回 503（生产未允许降级），但 `GET /projects` 仍能回源 MySQL；
  恢复 Redis 后健康检查回到 200；
- [ ] 停掉 RDS（或改错密码）：`/health` 503，数据接口 503，进程不崩溃；
- [ ] `docker stop` 日志出现「开始优雅停机 / 优雅停机完成」；
- [ ] OBS 预签名 URL 可真实 PUT 成功（需配置 CORS 与正确 Content-Type）；
- [ ] 未配置 MaaS 时 `/api/v1/ai/grade` 返回 503，配置后返回上游结果（核对格式）；
- [ ] 日志中无密码/AK/SK/API Key；`/health` 与错误响应不泄露内部地址。

---

## 11. 运维与监控

- **日志**：容器日志 → 华为云 LTS（日志服务）或 ELK；应用输出单行 JSON，可按 `requestId` 串联；
- **监控**：CES 配置 ECS CPU/内存、RDS 连接数/慢 SQL、DCS 内存/命中率、ELB 5xx 告警；
- **备份**：RDS 自动备份 + 手动快照；OBS 开启版本控制/生命周期；DCS 主备或持久化；
- **容量**：连接池默认 10，按 `max_connections` 与实例规格调整；
- **安全**：定期轮换 AK/SK 与数据库密码；关闭公网直连 RDS/DCS；开启 WAF 与 API 限流（当前应用无内置限流）；
- **计费**：RDS/DCS/ECS 按需实例长期运行成本较高，演示后可停用或转包周期。

---

## 12. 常见问题排查

| 现象 | 可能原因 | 处理 |
| --- | --- | --- |
| `/health` 503，mysql.status=down | 安全组未放行、VPC 不通、密码错误、库不存在 | 从 ECS 用 mysql 客户端验证；核对 `sg-rds` 与连接参数 |
| `/health` 503，redis.status=down | DCS 密码/地址错误、SSL 要求 | 用 redis-cli 验证；确认非 SSL 端口；密码写入环境变量 |
| 启动日志提示 MySQL 认证失败 | 账号权限/密码错误 | 重置 RDS 账号密码；确认 `MYSQL_USER/MYSQL_DATABASE` |
| 启动迁移失败（ER_TABLEACCESS_DENIED） | 应用账号无 DDL 权限 | 由 DBA 预导入 `schema.sql` 并设置 `MYSQL_AUTO_MIGRATE=false`，或授予该库建表权限 |
| 预签名 PUT 返回 403 | 签名头不匹配、CORS、桶策略 | 确认 PUT 时携带 `Content-Type` 与签名时一致；检查 CORS/桶策略 |
| MaaS 502/504 | Endpoint 路径不对、Key 无权限、超时 | 核对官方接口文档；调整 `MAAS_API_URL/MAAS_MODEL`；增大 `MAAS_TIMEOUT_MS` |
| 容器 unhealthy | 依赖未就绪或 8080 未监听 | `docker logs` 查看初始化日志；等待 RDS/DCS 就绪 |
| Windows 上 `docker compose` 无法连接 | Docker Desktop 未启动/端口占用 | 启动 Docker Desktop；检查 3306/6379/8080 占用 |

---

## 13. 安全清单（上线前逐项确认）

- [ ] `ALLOW_MEMORY_FALLBACK=false`；
- [ ] `NODE_ENV=production`（禁用本地磁盘存储）；
- [ ] RDS/DCS 仅内网，安全组最小放行；
- [ ] OBS 桶私有，AK/SK 最小权限，建议改用 IAM 委托临时凭证；
- [ ] 应用置于 HTTPS（ELB/Nginx）之后，开启 WAF/限流（应用本身未内置鉴权与限流）；
- [ ] 环境变量文件权限 600，密钥不入库不入镜像；
- [ ] 日志脱敏检查通过；
- [ ] 备份与监控告警已配置；
- [ ] 健康检查、幂等重放、优雅停机验证通过。
