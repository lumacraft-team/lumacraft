import { BusinessError } from '@kit.BasicServicesKit';

/**
 * 通用超时 / 取消 / 错误格式化工具。
 *
 * 设计目标：
 * 1. 所有跨进程 IO（相机打开、会话配置、相册写入、图片编解码）都必须有上限时间，
 *    避免系统服务卡住导致相机页面永久处于“处理中”。
 * 2. 长任务（LUT 逐行处理）支持协作式取消，取消后尽快释放 PixelMap/ImageSource。
 * 3. 错误信息统一转换，UI 不直接展示底层英文错误或 undefined。
 */

export const ERR_TIMEOUT: number = -1001;
export const ERR_CANCELLED: number = -1002;
export const ERR_INVALID_STATE: number = -1003;

/**
 * 业务错误：在原始 message 之外携带稳定错误码，便于 UI 判断取消与超时。
 * 不直接依赖 BusinessError 的 code，因为相机/相册/文件系统错误码空间不同。
 */
export class LumacraftError extends Error {
  readonly code: number;

  constructor(message: string, code: number = ERR_INVALID_STATE) {
    super(message);
    this.name = 'LumacraftError';
    this.code = code;
  }
}

/**
 * 协作式取消令牌。调用 cancel() 后，长循环在下一个检查点退出并抛出 ERR_CANCELLED。
 * 不使用 AbortController：ArkTS 下将取消状态与进度回调一起传递更直接。
 */
export class CancelToken {
  private cancelled: boolean = false;

  cancel(): void {
    this.cancelled = true;
  }

  isCancelled(): boolean {
    return this.cancelled;
  }
}

/**
 * 为 Promise 增加超时。超时后 reject LumacraftError(ERR_TIMEOUT)。
 * 注意：超时只代表调用方不再等待，底层 native 操作仍可能继续完成；
 * 调用方需在 catch/finally 中继续负责资源释放（例如 session.stop）。
 */
export function withTimeout<T>(promise: Promise<T>, timeoutMs: number, label: string): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    let settled: boolean = false;
    const timer = setTimeout(() => {
      if (settled) {
        return;
      }
      settled = true;
      reject(new LumacraftError(`${label}超时（${timeoutMs}ms）`, ERR_TIMEOUT));
    }, timeoutMs);

    promise.then((value: T) => {
      if (settled) {
        return;
      }
      settled = true;
      clearTimeout(timer);
      resolve(value);
    }).catch((error: BusinessError) => {
      if (settled) {
        return;
      }
      settled = true;
      clearTimeout(timer);
      reject(error);
    });
  });
}

/**
 * 将业务错误码或 BusinessError 转成用户可读中文。
 * 不假设 error 一定有 code/message，防止错误处理本身再次抛异常。
 */
export function formatError(error: Object): string {
  if (error === undefined) {
    return '未知错误';
  }
  const business = error as BusinessError;
  if (business !== undefined && business.code !== undefined) {
    if (business.message !== undefined && business.message.length > 0) {
      return `${business.message}（错误码 ${business.code}）`;
    }
    return `错误码 ${business.code}`;
  }
  const plain = error as Error;
  if (plain !== undefined && plain.message !== undefined && plain.message.length > 0) {
    return plain.message;
  }
  return '未知错误';
}

/**
 * 判断是否为带指定业务错误码的异常。
 * 使用 duck typing 而非 instanceof，避免自定义 Error 子类在跨模块时原型链差异。
 */
export function hasErrorCode(error: Object, code: number): boolean {
  const typed = error as LumacraftError;
  return typed !== undefined && typed.code === code;
}
