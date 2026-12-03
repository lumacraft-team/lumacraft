import { common, wantAgent, WantAgent } from '@kit.AbilityKit';
import { backgroundTaskManager } from '@kit.BackgroundTasksKit';
import { Logger } from './Logger';

/**
 * 远程处理保活：P2P 连接与处理任务由 PhotoSyncManager（进程级单例）持有，
 * 本模块只负责在连接/处理期间申请后台持续任务，避免切页、锁屏后退后台被系统挂起。
 *
 * HarmonyOS 的 startBackgroundRunning 需要：
 * - module.json5 声明 ohos.permission.KEEP_BACKGROUND_RUNNING；
 * - EntryAbility 声明 backgroundModes: ["dataTransfer"]。
 * 部分设备/发行版可能拒绝持续任务，失败时静默降级为普通进程存活。
 */
class KeepAliveKeeper {
  private running: boolean = false;
  private starting: boolean = false;
  private stopping: boolean = false;
  /** 期望状态：启动/停止交错时以最后一次 sync 为准。 */
  private desired: boolean = false;

  ensure(context: common.UIAbilityContext): void {
    this.desired = true;
    if (this.running || this.starting) {
      return;
    }
    this.starting = true;
    this.start(context).catch((err: Error): void => {
      Logger.warn(`后台保活任务启动失败：${err.message}`);
    }).finally((): void => {
      this.starting = false;
    });
  }

  stop(context: common.UIAbilityContext): void {
    this.desired = false;
    if (!this.running || this.stopping) {
      return;
    }
    this.stopping = true;
    this.doStop(context).catch((err: Error): void => {
      Logger.warn(`后台保活任务停止失败：${err.message}`);
    }).finally((): void => {
      this.stopping = false;
    });
  }

  isRunning(): boolean {
    return this.running;
  }

  private async start(context: common.UIAbilityContext): Promise<void> {
    try {
      const info: wantAgent.WantAgentInfo = {
        wants: [
          {
            bundleName: context.abilityInfo.bundleName,
            abilityName: context.abilityInfo.name
          }
        ],
        actionType: wantAgent.OperationType.START_ABILITY,
        requestCode: 0,
        actionFlags: [wantAgent.WantAgentFlags.UPDATE_PRESENT_FLAG]
      };
      const agent: WantAgent = await wantAgent.getWantAgent(info);
      if (!this.desired) {
        return;
      }
      await backgroundTaskManager.startBackgroundRunning(
        context,
        backgroundTaskManager.BackgroundMode.DATA_TRANSFER,
        agent
      );
      if (!this.desired) {
        // 启动期间连接已结束：立即释放持续任务，避免通知常驻。
        await this.doStop(context);
        return;
      }
      this.running = true;
      Logger.info('远程处理后台保活任务已开启');
    } catch (err) {
      // API 不可用/权限未授予/系统限制：保持当前进程存活即可。
      this.running = false;
    }
  }

  private async doStop(context: common.UIAbilityContext): Promise<void> {
    try {
      await backgroundTaskManager.stopBackgroundRunning(context);
    } finally {
      this.running = false;
    }
  }
}

const keeper: KeepAliveKeeper = new KeepAliveKeeper();

export class P2pKeepAlive {
  /** 需要保活时启动持续任务；不需要时停止（幂等，异步失败不影响功能）。 */
  static sync(context: common.UIAbilityContext, shouldKeep: boolean): void {
    if (shouldKeep) {
      keeper.ensure(context);
    } else {
      keeper.stop(context);
    }
  }

  static ensure(context: common.UIAbilityContext): void {
    keeper.ensure(context);
  }

  static stop(context: common.UIAbilityContext): void {
    keeper.stop(context);
  }

  static isRunning(): boolean {
    return keeper.isRunning();
  }
}
