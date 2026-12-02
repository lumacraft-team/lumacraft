'use strict';

/**
 * 进程入口：依赖初始化 → HTTP 监听 → 优雅停机。
 *
 * 停机顺序：
 * 1. /health 标记为停机中（负载均衡应停止转发）；
 * 2. server.close() 停止接受新连接，等待在途请求完成（超时后强制断开）；
 * 3. 关闭 MySQL 连接池与 Redis 连接；
 * 4. 退出进程。
 */

const http = require('node:http');
const config = require('./config');
const logger = require('./utils/logger');
const db = require('./db/mysql');
const cache = require('./cache/redis');
const storage = require('./storage/obs');
const maas = require('./ai/maas');

let httpServer = null;
let appRef = null;
let shuttingDown = false;
let shutdownPromise = null;

/**
 * 优雅停机。重复调用返回同一个 Promise；第二次收到信号可强制退出。
 * @param {string} reason
 * @param {number} exitCode
 */
function shutdown(reason, exitCode = 0) {
  if (shutdownPromise) return shutdownPromise;
  shuttingDown = true;
  if (appRef) appRef.locals.shuttingDown = true;

  shutdownPromise = (async () => {
    logger.info('开始优雅停机', { reason, exitCode });

    if (httpServer) {
      await new Promise((resolve) => {
        let finished = false;
        const done = () => {
          if (finished) return;
          finished = true;
          clearTimeout(timer);
          resolve();
        };
        const timer = setTimeout(() => {
          logger.warn('等待在途 HTTP 请求超时，强制断开剩余连接', {
            timeoutMs: config.shutdownTimeoutMs,
          });
          try {
            httpServer.closeAllConnections?.();
          } catch (err) {
            logger.warn('强制断开连接失败', { error: err });
          }
          done();
        }, config.shutdownTimeoutMs);

        try {
          httpServer.close(() => done());
          httpServer.closeIdleConnections?.();
        } catch (err) {
          logger.warn('关闭 HTTP 服务失败', { error: err });
          done();
        }
      });
    }

    const results = await Promise.allSettled([db.close(), cache.close()]);
    results.forEach((result, index) => {
      if (result.status === 'rejected') {
        logger.warn('关闭依赖失败', {
          dependency: index === 0 ? 'mysql' : 'redis',
          error: result.reason,
        });
      }
    });

    logger.info('优雅停机完成', { reason });
    // 给 stdout/stderr 一点时间刷新，再退出。
    await new Promise((resolve) => setTimeout(resolve, 20));
    process.exit(exitCode);
  })().catch((err) => {
    logger.error('优雅停机过程中发生未预期错误，强制退出', { error: err });
    process.exit(exitCode || 1);
  });

  return shutdownPromise;
}

async function main() {
  logger.info('LumaCraft 后端启动中', {
    version: config.version,
    env: config.env,
    node: process.version,
    host: config.host,
    port: config.port,
    allowMemoryFallback: config.allowMemoryFallback,
  });

  if (config.allowMemoryFallback) {
    logger.warn('ALLOW_MEMORY_FALLBACK=true：允许内存降级，仅限本地开发，生产环境必须关闭');
  }
  if (config.storage.generatedLocalSecret && config.storage.localEnabled) {
    logger.warn(
      '未配置 LOCAL_STORAGE_SECRET，已生成进程级随机密钥；服务重启后旧的本地上传地址将失效（仅开发可接受）',
    );
  }

  await Promise.all([db.init(), cache.init()]);

  logger.info('依赖初始化完成', {
    mysql: db.getState(),
    redis: cache.getState(),
    obsStatus: storage.status().status,
    maasStatus: maas.status().status,
  });

  // 在依赖初始化之后再加载 app，保证请求处理时各模块状态已确定。
  const createApp = require('./app');
  appRef = createApp();

  httpServer = http.createServer(appRef);
  httpServer.requestTimeout = config.http.requestTimeoutMs;
  httpServer.headersTimeout = config.http.headersTimeoutMs;
  httpServer.keepAliveTimeout = config.http.keepAliveTimeoutMs;

  httpServer.on('clientError', (err, socket) => {
    if (socket.writable) {
      socket.end('HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n');
    }
    logger.warn('HTTP 客户端错误', { error: err });
  });
  httpServer.on('error', (err) => {
    logger.error('HTTP 服务器错误', { error: err });
  });

  await new Promise((resolve, reject) => {
    const onError = (err) => {
      httpServer.removeListener('listening', onListening);
      reject(err);
    };
    const onListening = () => {
      httpServer.removeListener('error', onError);
      resolve();
    };
    httpServer.once('error', onError);
    httpServer.once('listening', onListening);
    httpServer.listen(config.port, config.host);
  });

  logger.info('HTTP 服务已启动', {
    url: `http://${config.host}:${config.port}`,
    pid: process.pid,
  });

  process.on('SIGINT', () => {
    if (shuttingDown) {
      logger.warn('收到重复 SIGINT，强制退出');
      process.exit(1);
    }
    void shutdown('SIGINT', 0);
  });
  process.on('SIGTERM', () => {
    if (shuttingDown) {
      logger.warn('收到重复 SIGTERM，强制退出');
      process.exit(1);
    }
    void shutdown('SIGTERM', 0);
  });

  // 进程级集成测试专用：通过父进程 IPC 触发优雅停机（Windows 上无法投递 SIGTERM）。
  // 默认关闭，仅当显式设置 ENABLE_IPC_SHUTDOWN=true 且存在 IPC 通道时启用。
  if (process.env.ENABLE_IPC_SHUTDOWN === 'true' && typeof process.send === 'function') {
    process.on('message', (message) => {
      if (message && message.type === 'shutdown') {
        void shutdown('ipc', 0);
      }
    });
  }
}

// 请求级异常由 Express 统一处理；这里的兜底监听保证进程不因遗漏的 Promise 直接崩溃。
process.on('unhandledRejection', (reason) => {
  logger.error('未处理的 Promise 拒绝（进程保持运行）', { error: reason });
});
process.on('uncaughtException', (err) => {
  logger.error('未捕获异常，开始优雅停机', { error: err });
  void shutdown('uncaughtException', 1);
});

main().catch((err) => {
  logger.error('启动失败', { error: err });
  void shutdown('startup-error', 1);
});
