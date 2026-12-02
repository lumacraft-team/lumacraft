import { common } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from './Log';

/**
 * 相机页安全区（状态栏 / 挖孔 / 手势条 / 横向刘海）。
 *
 * 规范 7.1/3.2：预览背景可延伸到系统栏下，但控件必须按 safeTop/Bottom/Left/Right
 * 加边距，禁止硬编码 top:44。这里监听 avoidAreaChange 与 windowSizeChange，
 * 旋转、折叠、分屏后重新计算并写入 AppStorage，页面通过 @StorageProp 自动重绘。
 */
const TAG: string = 'CameraSafeArea';

export class SafeArea {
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
          Logger.warn(TAG, '注册安全区监听失败，仅使用启动时快照');
        }
      }
      SafeArea.applyFromWindow(SafeArea.mainWindow);
    } catch (err) {
      Logger.warn(TAG, '读取安全区失败，使用 0 兜底');
      SafeArea.write(0, 0, 0, 0);
    }
  }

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
  }

  private static applyFromWindow(win: window.Window): void {
    try {
      const system: window.AvoidArea = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_SYSTEM);
      const nav: window.AvoidArea = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR);
      const cutout: window.AvoidArea = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_CUTOUT);
      let topPx: number = 0;
      let bottomPx: number = 0;
      let leftPx: number = 0;
      let rightPx: number = 0;
      if (system !== undefined && system !== null) {
        topPx = Math.max(topPx, system.topRect.height);
        bottomPx = Math.max(bottomPx, system.bottomRect.height);
        leftPx = Math.max(leftPx, system.leftRect.width);
        rightPx = Math.max(rightPx, system.rightRect.width);
      }
      if (nav !== undefined && nav !== null) {
        bottomPx = Math.max(bottomPx, nav.bottomRect.height);
        leftPx = Math.max(leftPx, nav.leftRect.width);
        rightPx = Math.max(rightPx, nav.rightRect.width);
      }
      if (cutout !== undefined && cutout !== null) {
        topPx = Math.max(topPx, cutout.topRect.height);
        bottomPx = Math.max(bottomPx, cutout.bottomRect.height);
        leftPx = Math.max(leftPx, cutout.leftRect.width);
        rightPx = Math.max(rightPx, cutout.rightRect.width);
      }
      SafeArea.write(SafeArea.toVp(topPx), SafeArea.toVp(bottomPx),
        SafeArea.toVp(leftPx), SafeArea.toVp(rightPx));
    } catch (err) {
      Logger.warn(TAG, '安全区计算异常，使用 0 兜底');
      SafeArea.write(0, 0, 0, 0);
    }
  }

  private static toVp(px: number): number {
    if (!Number.isFinite(px) || px <= 0) {
      return 0;
    }
    try {
      const vp: number = px2vp(px);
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
}
