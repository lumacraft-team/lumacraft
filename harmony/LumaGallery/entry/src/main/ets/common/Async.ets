import { BusinessError } from '@kit.BasicServicesKit';

/** 用户主动取消（扫描/渲染）时使用的受控异常，不属于错误。 */
export class OperationCancelledError extends Error {
  constructor(message?: string) {
    super(message ?? '操作已取消');
    this.name = 'OperationCancelledError';
  }
}

/**
 * 轻量取消令牌。
 * 为什么不用 AbortController：HarmonyOS 的文件/媒体 API 大多不接收 signal，
 * 用轮询式令牌可以让长循环（扫描、逐行 LUT 渲染）在下一个检查点尽快退出。
 */
export class CancelToken {
  private cancelled: boolean = false;

  cancel(): void {
    this.cancelled = true;
  }

  isCancelled(): boolean {
    return this.cancelled;
  }

  throwIfCancelled(): void {
    if (this.cancelled) {
      throw new OperationCancelledError();
    }
  }
}

/** 异步让出主线程，给 UI 刷新和取消操作留出机会。 */
export function delay(ms: number): Promise<void> {
  return new Promise<void>((resolve) => {
    setTimeout(() => {
      resolve();
    }, Math.max(0, ms));
  });
}

/**
 * 给没有取消参数的系统 Promise 增加超时看门狗。
 * 注意：超时只保证调用方不再无限等待，底层系统调用可能仍会完成；
 * 因此 finally 中仍需释放资源，并给原 Promise 挂接拒绝处理避免未捕获异常。
 */
export function withTimeout<T>(task: Promise<T>, timeoutMs: number, message: string): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    let settled: boolean = false;
    const timer: number = setTimeout(() => {
      if (settled) {
        return;
      }
      settled = true;
      reject(new Error(message));
    }, Math.max(1, timeoutMs));
    task.then((value: T) => {
      if (settled) {
        return;
      }
      settled = true;
      clearTimeout(timer);
      resolve(value);
    }, (reason: Error) => {
      if (settled) {
        return;
      }
      settled = true;
      clearTimeout(timer);
      reject(reason);
    });
  });
}

/** 把系统异常转成可读文案；保留错误码便于排查。 */
export function describeError(err: Error): string {
  const be = err as BusinessError;
  if (be && be.message && be.message.length > 0) {
    if (be.code > 0) {
      return `${be.message}（错误码 ${be.code}）`;
    }
    return be.message;
  }
  return '发生未知错误，请重试';
}

/** 是否为用户取消。 */
export function isCancelledError(err: Error): boolean {
  return err instanceof OperationCancelledError;
}

/** 数值收敛到 [min, max]，非法值返回 fallback。 */
export function clamp(value: number, min: number, max: number, fallback: number): number {
  if (!Number.isFinite(value)) {
    return fallback;
  }
  return Math.min(max, Math.max(min, value));
}
