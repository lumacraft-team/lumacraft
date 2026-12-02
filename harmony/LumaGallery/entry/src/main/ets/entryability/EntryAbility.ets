import { AbilityConstant, Configuration, ConfigurationConstant, UIAbility, Want } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { Interop } from '../common/Interop';
import { Logger } from '../common/Logger';
import { Settings } from '../common/Settings';
import { Theme, ThemeService } from '../common/Theme';

/**
 * 应用入口。
 * 相机 → 相册的互通契约：显式 want 启动 EntryAbility，want.uri 携带媒体库 URI；
 * 冷启动时缓存 URI，由 Index 在获得媒体权限后打开查看器；热启动额外发 eventHub 通知。
 *
 * 主题：加载首页前读取 Preferences 与系统明暗，避免浅色系统出现深色闪屏；
 * 系统深/浅变化通过 onConfigurationUpdate 同步（仅“跟随系统”模式生效）。
 */
export default class EntryAbility extends UIAbility {
  onCreate(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    Logger.info('EntryAbility onCreate');
    Interop.consumeIncomingWant(want);
  }

  onNewWant(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    Logger.info('EntryAbility onNewWant');
    Interop.consumeIncomingWant(want);
    if (Interop.hasPendingMedia()) {
      Interop.emitPendingMedia(this.context);
    }
  }

  private systemDark(): boolean {
    try {
      const config = this.context.resourceManager.getConfigurationSync();
      return Number(config.colorMode) === ConfigurationConstant.ColorMode.COLOR_MODE_DARK;
    } catch (err) {
      return true;
    }
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    let started: boolean = false;
    const start = (): void => {
      if (started) {
        return;
      }
      started = true;
      ThemeService.setSystemDark(this.systemDark());
      ThemeService.apply();
      this.loadContent(windowStage);
    };
    // 设置读取最多等待 3 秒；超时使用默认主题启动，避免首屏空白
    const timer: number = setTimeout(() => {
      Logger.warn('设置读取超时，使用默认主题启动');
      start();
    }, 3000);
    Settings.init(this.context).then(() => {
      clearTimeout(timer);
      start();
    }).catch((err: Error) => {
      clearTimeout(timer);
      start();
    });
  }

  private loadContent(windowStage: window.WindowStage): void {
    try {
      const mainWindow: window.Window = windowStage.getMainWindowSync();
      mainWindow.setWindowBackgroundColor(Theme.BG);
    } catch (err) {
      Logger.warn('设置窗口背景失败，使用默认背景');
    }

    windowStage.loadContent('pages/Index', (err: BusinessError) => {
      if (err && err.code) {
        Logger.error(`加载首页失败: code=${err.code} message=${err.message ?? ''}`);
        return;
      }
      Logger.info('首页加载完成');
      ThemeService.applyWindow(this.context);
    });
  }

  onConfigurationUpdate(newConfig: Configuration): void {
    try {
      const dark = newConfig.colorMode === ConfigurationConstant.ColorMode.COLOR_MODE_DARK;
      ThemeService.setSystemDark(dark);
      ThemeService.applyWindow(this.context);
    } catch (err) {
      Logger.warn('系统主题变化处理失败');
    }
  }

  onWindowStageDestroy(): void {
    Logger.info('EntryAbility onWindowStageDestroy');
  }

  onForeground(): void {
    Logger.info('EntryAbility onForeground');
    try {
      ThemeService.applyWindow(this.context);
    } catch (err) {
      // 主题窗口同步失败可忽略
    }
  }

  onBackground(): void {
    Logger.info('EntryAbility onBackground');
  }

  onDestroy(): void {
    Logger.info('EntryAbility onDestroy');
  }
}
