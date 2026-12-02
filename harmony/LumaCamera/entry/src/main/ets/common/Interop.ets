import { common, Want } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { formatError } from './SafeAsync';
import { Logger } from './Log';

/**
 * 双应用互通契约。
 *
 * LumaCamera 与 LumaGallery 是独立安装、独立 bundleName 的两个应用，不共享进程/文件。
 * 这里只做显式 Want 跳转，不通过私有文件或隐式 AIDL 耦合，保证两端可独立安装升级。
 *
 * 已知限制（TODO）：
 * - 系统设置页的 abilityName 可能随 HarmonyOS 版本/设备变化；打开系统设置失败时只能提示用户手动操作。
 * - LumaGallery 若尚未安装，startAbility 返回 16000001，这里转换为可读提示而不是崩溃。
 */
const TAG: string = 'Interop';

export class InteropContract {
  static readonly CAMERA_BUNDLE: string = 'com.lumacraft.camera';
  static readonly GALLERY_BUNDLE: string = 'com.lumacraft.gallery';
  static readonly ENTRY_ABILITY: string = 'EntryAbility';
  /** 跳转时携带的照片 URI 参数键（与 LumaGallery 约定，首版可忽略）。 */
  static readonly PARAM_PHOTO_URI: string = 'lumacraft.photoUri';
  static readonly PARAM_SOURCE: string = 'lumacraft.source';
}

export class InteropResult {
  readonly success: boolean;
  readonly message: string;

  constructor(success: boolean, message: string) {
    this.success = success;
    this.message = message;
  }
}

export class Interop {
  /**
   * 打开 LumaGallery。photoUri 为空时只打开相册首页；不为空时把 URI 通过 want.uri 传入，
   * 相册可自行决定是否直接进入查看器。
   */
  static async openGallery(context: common.UIAbilityContext, photoUri: string = ''): Promise<InteropResult> {
    const want: Want = {
      bundleName: InteropContract.GALLERY_BUNDLE,
      abilityName: InteropContract.ENTRY_ABILITY
    };
    if (photoUri !== undefined && photoUri.length > 0) {
      want.uri = photoUri;
    }
    try {
      await context.startAbility(want);
      return new InteropResult(true, '');
    } catch (error) {
      Logger.warn(TAG, `打开 LumaGallery 失败：${formatError(error as Object)}`);
      return new InteropResult(false, Interop.describeStartError(error as Object));
    }
  }

  /** 供 LumaGallery 侧对齐的相机入口（本工程暂不调用，保留契约完整性）。 */
  static async openCamera(context: common.UIAbilityContext): Promise<InteropResult> {
    const want: Want = {
      bundleName: InteropContract.CAMERA_BUNDLE,
      abilityName: InteropContract.ENTRY_ABILITY
    };
    try {
      await context.startAbility(want);
      return new InteropResult(true, '');
    } catch (error) {
      Logger.warn(TAG, `打开 LumaCamera 失败：${formatError(error as Object)}`);
      return new InteropResult(false, Interop.describeStartError(error as Object));
    }
  }

  private static describeStartError(error: Object): string {
    const business = error as BusinessError;
    if (business !== undefined && business.code !== undefined) {
      if (business.code === 16000001) {
        return '未安装 LumaGallery（com.lumacraft.gallery）';
      }
      if (business.code === 16000002) {
        return 'LumaGallery 的 EntryAbility 不可用';
      }
      if (business.code === 201) {
        return '没有启动 LumaGallery 的权限';
      }
    }
    return `无法打开 LumaGallery：${formatError(error)}`;
  }
}
