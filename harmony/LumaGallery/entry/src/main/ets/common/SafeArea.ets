import { common } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from './Logger';

/**
 * 安全区（状态栏 / 挖孔 / 手势条 / 横向刘海）读取。
 *
 * 规范要求：内容背景可延伸到状态栏下，但标题、搜索、多选栏、底部导航必须加 inset，
 * 不允许硬编码 padding top:44。这里统一写入 AppStorage，页面通过 @StorageProp 读取。
 * 同时监听 avoidAreaChange 与 windowSizeChange：旋转、折叠、分屏后重新计算四类 inset，
 * 避免横屏继续沿用竖屏的 top/bottom。
 */
export class SafeArea {
  private static initialized: boolean = false;
  private static mainWindow: window.Window | undefined = undefined;
  private static sizeHandler: ((size: window.Size) => void) | undefined = undefined;
  private static avoidHandler: ((options: window.AvoidAreaOptions) => void) | undefined = undefined;

  static async init(context: common.UIAbilityContext): Promise<void> {
    try {
      if (SafeArea.mainWindow === undefined) {
        const win: window.Window = await window.getLastWindow(context);
        SafeArea.mainWindow = win;
        SafeArea.sizeHandler = (size: window.Size) => {
          SafeArea.applyFromWindow(win);
        };
        SafeArea.avoidHandler = (options: window.AvoidAreaOptions) => {
          SafeArea.applyFromWindow(win);
        };
        try {
          win.on('windowSizeChange', SafeArea.sizeHandler);
          win.on('avoidAreaChange', SafeArea.avoidHandler);
        } catch (err) {
          Logger.warn('注册安全区监听失败，仅使用启动时快照');
        }
      }
      SafeArea.applyFromWindow(SafeArea.mainWindow);
      SafeArea.initialized = true;
    } catch (err) {
      Logger.warn('读取安全区失败，使用 0 兜底');
      SafeArea.write(0, 0, 0, 0);
    }
  }

  /** 页面销毁时解绑监听，避免窗口持有已销毁页面的回调。 */
  static dispose(): void {
    const win: window.Window | undefined = SafeArea.mainWindow;
    if (win === undefined) {
      return;
    }
    try {
      if (SafeArea.sizeHandler !== undefined) {
        win.off('windowSizeChange', SafeArea.sizeHandler);
      }
      if (SafeArea.avoidHandler !== undefined) {
        win.off('avoidAreaChange', SafeArea.avoidHandler);
      }
    } catch (err) {
      // 窗口已销毁时解绑失败可忽略
    }
    SafeArea.sizeHandler = undefined;
    SafeArea.avoidHandler = undefined;
    SafeArea.mainWindow = undefined;
    SafeArea.initialized = false;
  }

  private static applyFromWindow(win: window.Window): void {
    try {
      const system = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_SYSTEM);
      const nav = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR);
      const cutout = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_CUTOUT);

      let topPx = 0;
      let bottomPx = 0;
      let leftPx = 0;
      let rightPx = 0;
      if (system !== undefined && system !== null) {
        topPx = Math.max(topPx, SafeArea.rectHeight(system.topRect));
        bottomPx = Math.max(bottomPx, SafeArea.rectHeight(system.bottomRect));
        leftPx = Math.max(leftPx, SafeArea.rectWidth(system.leftRect));
        rightPx = Math.max(rightPx, SafeArea.rectWidth(system.rightRect));
      }
      if (nav !== undefined && nav !== null) {
        bottomPx = Math.max(bottomPx, SafeArea.rectHeight(nav.bottomRect));
      }
      if (cutout !== undefined && cutout !== null) {
        topPx = Math.max(topPx, SafeArea.rectHeight(cutout.topRect));
        bottomPx = Math.max(bottomPx, SafeArea.rectHeight(cutout.bottomRect));
        leftPx = Math.max(leftPx, SafeArea.rectWidth(cutout.leftRect));
        rightPx = Math.max(rightPx, SafeArea.rectWidth(cutout.rightRect));
      }
      const top = SafeArea.toVp(topPx);
      const bottom = SafeArea.toVp(bottomPx);
      const left = SafeArea.toVp(leftPx);
      const right = SafeArea.toVp(rightPx);
      SafeArea.write(top, bottom, left, right);
      Logger.info(`安全区 top=${top} bottom=${bottom} left=${left} right=${right}`);
    } catch (err) {
      const error = err as BusinessError;
      Logger.warn('安全区计算异常，使用 0 兜底');
      SafeArea.write(0, 0, 0, 0);
    }
  }

  private static rectHeight(rect: window.Rect | undefined): number {
    if (rect === undefined || rect === null) {
      return 0;
    }
    return Number.isFinite(rect.height) && rect.height > 0 ? rect.height : 0;
  }

  private static rectWidth(rect: window.Rect | undefined): number {
    if (rect === undefined || rect === null) {
      return 0;
    }
    return Number.isFinite(rect.width) && rect.width > 0 ? rect.width : 0;
  }

  private static toVp(px: number): number {
    if (!Number.isFinite(px) || px <= 0) {
      return 0;
    }
    try {
      const vp = px2vp(px);
      return Number.isFinite(vp) && vp > 0 ? Math.round(vp * 10) / 10 : 0;
    } catch (err) {
      return 0;
    }
  }

  private static write(top: number, bottom: number, left: number, right: number): void {
    try {
      AppStorage.setOrCreate<number>('safeTop', top);
      AppStorage.setOrCreate<number>('safeBottom', bottom);
      AppStorage.setOrCreate<number>('safeLeft', left);
      AppStorage.setOrCreate<number>('safeRight', right);
    } catch (err) {
      // AppStorage 不可用时页面使用 0 兜底
    }
  }

  static isReady(): boolean {
    return SafeArea.initialized;
  }
}
