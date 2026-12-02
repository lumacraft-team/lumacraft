import { common, Want } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';

/** 与 LumaCamera 约定的互通契约（bundleName 见 architecture 3.1）。 */
export const GALLERY_BUNDLE_NAME: string = 'com.lumacraft.gallery';
export const CAMERA_BUNDLE_NAME: string = 'com.lumacraft.camera';
export const CAMERA_ABILITY_NAME: string = 'EntryAbility';
export const CAMERA_MAIN_ACTION: string = 'action.system.home';

/** eventHub 事件名：相机/其他入口带入的媒体 URI；媒体库内容变化。 */
export const EVENT_PENDING_MEDIA: string = 'lumacraft.event.pendingMedia';
export const EVENT_MEDIA_CHANGED: string = 'lumacraft.event.mediaChanged';

export interface OpenAppResult {
  success: boolean;
  message: string;
}

/**
 * 双应用互通：
 * - 相册 → 相机：显式 want（bundleName + abilityName），不依赖私有文件或 AIDL；
 * - 相机 → 相册：want.uri 携带媒体库 URI，EntryAbility 缓存后由 Index 打开查看器。
 */
export class Interop {
  private static pendingMediaUri: string = '';

  /** 解析入口 want。只接受 file:// 媒体 URI，避免任意 URI 注入。 */
  static consumeIncomingWant(want: Want): void {
    try {
      const raw = want.uri;
      if (!raw || raw.length === 0 || raw.length > 4096) {
        return;
      }
      if (raw.indexOf('file://') !== 0) {
        return;
      }
      Interop.pendingMediaUri = raw;
    } catch (err) {
      // 入口参数异常不应影响应用启动
    }
  }

  static hasPendingMedia(): boolean {
    return Interop.pendingMediaUri.length > 0;
  }

  /** 取出并清空待打开 URI（幂等：重复调用第二次返回空串）。 */
  static takePendingMediaUri(): string {
    const uri = Interop.pendingMediaUri;
    Interop.pendingMediaUri = '';
    return uri;
  }

  /** 显式打开 LumaCamera；未安装时返回可读提示而不是崩溃。 */
  static async openCamera(context: common.UIAbilityContext): Promise<OpenAppResult> {
    const want: Want = {
      bundleName: CAMERA_BUNDLE_NAME,
      abilityName: CAMERA_ABILITY_NAME
    };
    try {
      await context.startAbility(want);
      return { success: true, message: '已打开相机' };
    } catch (err) {
      const e = err as BusinessError;
      // 16000001: ability 不存在；16000003: 指定的 ID 不存在（不同 API 版本差异）
      if (e.code === 16000001 || e.code === 16000003) {
        return { success: false, message: '未检测到 LumaCamera 相机应用，请先安装独立相机 App' };
      }
      return { success: false, message: `无法打开相机：${e.message ?? '未知错误'}` };
    }
  }

  /**
   * 视频交给系统播放器。
   * TODO: 隐式 want 的行为随设备与系统版本不同，未在真机验证；
   * 调用方需保留失败提示，不能把该能力当作必然可用。
   */
  static async tryOpenVideoExternally(context: common.UIAbilityContext, uri: string): Promise<boolean> {
    if (!uri || uri.length === 0) {
      return false;
    }
    const want: Want = {
      action: 'ohos.want.action.viewData',
      uri: uri,
      type: 'video/*'
    };
    try {
      await context.startAbility(want);
      return true;
    } catch (err) {
      return false;
    }
  }

  /** 通知主页面媒体库发生变化（删除/新增），用于刷新列表与整理缓存。 */
  static emitMediaChanged(context: common.UIAbilityContext): void {
    try {
      context.eventHub.emit(EVENT_MEDIA_CHANGED);
    } catch (err) {
      // eventHub 未就绪时忽略
    }
  }

  /** 通知主页面处理待打开的媒体 URI。 */
  static emitPendingMedia(context: common.UIAbilityContext): void {
    try {
      context.eventHub.emit(EVENT_PENDING_MEDIA);
    } catch (err) {
      // eventHub 未就绪时忽略
    }
  }
}
