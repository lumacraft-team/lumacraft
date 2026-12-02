import { promptAction } from '@kit.ArkUI';

/** Toast 统一封装：防止在页面销毁后调用导致异常。支持字符串或资源。 */
export class Toast {
  static show(message: ResourceStr): void {
    if (message === undefined || message === null) {
      return;
    }
    try {
      promptAction.showToast({
        message: message,
        duration: 2200,
        bottom: '15%'
      });
    } catch (err) {
      // Toast 失败不影响业务
    }
  }
}
