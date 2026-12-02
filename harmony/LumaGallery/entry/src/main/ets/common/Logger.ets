import { hilog } from '@kit.PerformanceAnalysisKit';

/** 日志域：0x4C47 取 "LG"（LumaGallery），需落在 hilog 允许范围内。 */
const DOMAIN: number = 0x4C47;
const TAG: string = 'LumaGallery';

/**
 * 统一日志封装：任何日志异常都不得影响业务（hilog 在某些异常状态下可能抛错）。
 * 所有对外提示文案不包含用户隐私（只记录 URI 是否有效、数量、错误码等）。
 */
export class Logger {
  static info(message: string): void {
    try {
      hilog.info(DOMAIN, TAG, '%{public}s', message);
    } catch (err) {
      // 日志失败时静默，避免日志本身导致崩溃
    }
  }

  static warn(message: string): void {
    try {
      hilog.warn(DOMAIN, TAG, '%{public}s', message);
    } catch (err) {
      // 同上
    }
  }

  static error(message: string): void {
    try {
      hilog.error(DOMAIN, TAG, '%{public}s', message);
    } catch (err) {
      // 同上
    }
  }
}
