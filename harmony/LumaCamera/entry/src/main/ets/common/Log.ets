import { hilog } from '@kit.PerformanceAnalysisKit';

/**
 * 统一日志封装。
 * 为什么统一封装：HarmonyOS 真机日志依赖 hilog 域与 tag，集中管理可避免散落的魔法数字，
 * 也便于后续接入日志落盘或远端采集。
 */
const LOG_DOMAIN: number = 0x4C43; // 'LC' = LumaCraft

export class Logger {
  static info(tag: string, message: string): void {
    try {
      hilog.info(LOG_DOMAIN, tag, '%{public}s', message);
    } catch (error) {
      // 日志本身失败不能影响业务，因此静默忽略
    }
  }

  static warn(tag: string, message: string): void {
    try {
      hilog.warn(LOG_DOMAIN, tag, '%{public}s', message);
    } catch (error) {
    }
  }

  static error(tag: string, message: string): void {
    try {
      hilog.error(LOG_DOMAIN, tag, '%{public}s', message);
    } catch (error) {
    }
  }
}
