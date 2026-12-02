'use strict';

/**
 * 进程级集成测试：
 * 启动真实服务（内存降级模式）→ 轮询 /health → 通过 IPC 触发优雅停机 → 断言日志与退出码。
 *
 * 为什么不用 SIGTERM：Windows 上 Node 无法接收其他进程投递的 SIGTERM，
 * IPC 触发方式可在 Windows 与 Linux 上稳定验证停机流程本身。
 */

const test = require('node:test');
const assert = require('node:assert/strict');
const net = require('node:net');
const path = require('node:path');
const { spawn } = require('node:child_process');

function getFreePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.unref();
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => resolve(port));
    });
  });
}

test('进程级：启动 → /health 200 → IPC 优雅停机', { timeout: 30000 }, async (t) => {
  const port = await getFreePort();
  const serverDir = path.resolve(__dirname, '..');
  const child = spawn(process.execPath, ['src/index.js'], {
    cwd: serverDir,
    env: {
      ...process.env,
      NODE_ENV: 'development',
      ALLOW_MEMORY_FALLBACK: 'true',
      HOST: '127.0.0.1',
      PORT: String(port),
      LOG_LEVEL: 'info',
      ENABLE_IPC_SHUTDOWN: 'true',
      // 显式清空依赖地址，避免测试机 .env 中残留配置导致连接尝试拖慢启动
      MYSQL_HOST: '',
      REDIS_HOST: '',
    },
    stdio: ['ignore', 'pipe', 'pipe', 'ipc'],
  });

  let output = '';
  child.stdout.setEncoding('utf8');
  child.stderr.setEncoding('utf8');
  child.stdout.on('data', (chunk) => {
    output += chunk;
  });
  child.stderr.on('data', (chunk) => {
    output += chunk;
  });

  let exited = false;
  const exitPromise = new Promise((resolve) => {
    child.once('exit', (code, signal) => {
      exited = true;
      resolve({ code, signal });
    });
  });
  t.after(() => {
    if (!exited) {
      try {
        child.kill('SIGKILL');
      } catch (ignored) {
        // 子进程已退出时忽略。
      }
    }
  });

  let healthy = false;
  for (let i = 0; i < 100; i += 1) {
    if (exited) break;
    try {
      const res = await fetch(`http://127.0.0.1:${port}/health`);
      await res.arrayBuffer();
      if (res.status === 200) {
        healthy = true;
        break;
      }
    } catch (err) {
      // 尚未监听，继续等待。
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  assert.ok(healthy, `服务未在 10 秒内就绪，日志：\n${output}`);

  child.send({ type: 'shutdown' });

  let timer = null;
  const timeoutPromise = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new Error('优雅停机超时（15s）')), 15000);
  });
  let result;
  try {
    result = await Promise.race([exitPromise, timeoutPromise]);
  } finally {
    clearTimeout(timer);
  }

  assert.equal(result.code, 0, `退出码异常：${JSON.stringify(result)}\n日志：\n${output}`);
  assert.match(output, /开始优雅停机/);
  assert.match(output, /优雅停机完成/);
});
