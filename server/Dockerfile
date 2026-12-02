# syntax=docker/dockerfile:1

# LumaCraft 后端镜像（Node.js 24）
FROM node:24-alpine

ENV NODE_ENV=production \
    PORT=8080

WORKDIR /app

# 先复制依赖清单，最大化利用 Docker 层缓存
COPY --chown=node:node package.json package-lock.json ./
RUN npm ci --omit=dev && npm cache clean --force

COPY --chown=node:node src ./src
COPY --chown=node:node deploy ./deploy

# 本地磁盘目录仅开发使用；生产必须配置 OBS（未配置时上传接口返回 503）
RUN mkdir -p /app/.local-storage && chown node:node /app/.local-storage

USER node
EXPOSE 8080

# 健康检查：MySQL/Redis 不可用（且未允许降级）时 /health 返回 503，容器标记 unhealthy
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
  CMD wget -qO- http://127.0.0.1:8080/health >/dev/null || exit 1

CMD ["node", "src/index.js"]
