import { AbilityConstant, UIAbility, Want } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from '../common/Log';

const TAG: string = 'EntryAbility';

/**
 * 相机应用入口 Ability。
 * 生命周期很薄：真正的相机资源在 CameraPage 的 onPageShow/onPageHide 与 XComponent 回调中管理，
 * 这样页面切换（应用后台、分屏、旋转）都会走同一个释放/重建路径。
 */
export default class EntryAbility extends UIAbility {
  onCreate(want: Want, launchParam: AbilityConstant.LaunchParam): void {
    Logger.info(TAG, `EntryAbility onCreate bundle=${want.bundleName} reason=${launchParam.launchReason}`);
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    // 相机是沉浸式界面：铺满窗口；失败时保留系统默认布局，不影响功能。
    try {
      const mainWindow: window.Window = windowStage.getMainWindowSync();
      mainWindow.setWindowBackgroundColor('#0F1115');
      mainWindow.setWindowLayoutFullScreen(true).catch((error: BusinessError) => {
        Logger.warn(TAG, `设置全屏布局失败：${error.code}`);
      });
      // 相机页固定竖屏：与 module.json5 的 orientation=portrait 双保险，
      // 部分设备/分屏形态下仅靠清单字段不会立即生效。
      mainWindow.setPreferredOrientation(window.Orientation.PORTRAIT).catch((error: BusinessError) => {
        Logger.warn(TAG, `设置竖屏失败：${error.code}`);
      });
    } catch (error) {
      Logger.warn(TAG, '获取主窗口失败，使用默认窗口布局');
    }

    windowStage.loadContent('pages/CameraPage', (err: BusinessError) => {
      if (err !== undefined && err.code !== 0) {
        Logger.error(TAG, `加载相机页失败：${err.code} ${err.message}`);
        return;
      }
      Logger.info(TAG, '相机页加载完成');
    });
  }

  onWindowStageDestroy(): void {
    Logger.info(TAG, 'onWindowStageDestroy');
  }

  onForeground(): void {
    Logger.info(TAG, 'onForeground');
  }

  onBackground(): void {
    Logger.info(TAG, 'onBackground');
  }

  onDestroy(): void {
    Logger.info(TAG, 'onDestroy');
  }
}
