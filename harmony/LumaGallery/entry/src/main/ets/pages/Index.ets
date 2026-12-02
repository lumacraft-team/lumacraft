import { common } from '@kit.AbilityKit';
import { router } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { describeError } from '../common/Async';
import { EVENT_MEDIA_CHANGED, EVENT_PENDING_MEDIA, Interop } from '../common/Interop';
import { Logger } from '../common/Logger';
import { MediaLib } from '../common/MediaLib';
import { SafeArea } from '../common/SafeArea';
import { Settings } from '../common/Settings';
import { Theme, ThemeService } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';
import { AlbumsTab } from '../components/AlbumsTab';
import { MeTab } from '../components/MeTab';
import { OrganizeTab } from '../components/OrganizeTab';
import { PermissionGuide } from '../components/PermissionGuide';
import { PhotoTab } from '../components/PhotoTab';
import { SearchTab } from '../components/SearchTab';

const PERMISSION_CHECKING: number = 0;
const PERMISSION_GRANTED: number = 1;
const PERMISSION_DENIED: number = 2;

const TAB_PHOTOS: number = 0;
const TAB_ALBUMS: number = 1;
const TAB_SEARCH: number = 2;
const TAB_ORGANIZE: number = 3;
const TAB_ME: number = 4;

/**
 * 主页面：权限门禁 + 五个 Tab（照片 / 相册 / 搜索 / 整理 / 我的）+ 相机入口。
 *
 * 刷新策略：
 * - 相册内删除/编辑保存：eventHub 媒体变更事件增量刷新；
 * - 打开 LumaCamera 返回：onPageShow 检测 needsRefresh 后刷新；
 * - 相机 want.uri 回传：EntryAbility 缓存后由这里打开查看器；
 * - 安全区由 SafeArea 统一写入 AppStorage，所有页面通过 @StorageProp 读取。
 */
@Entry
@Component
struct Index {
  @State permissionState: number = PERMISSION_CHECKING;
  @State permissionMessage: string = '';
  @State requesting: boolean = false;
  @State activeTab: number = TAB_PHOTOS;
  @State refreshToken: number = 0;
  @State selectionMode: boolean = false;
  @State selectionResetToken: number = 0;

  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;

  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private tabsController: TabsController = new TabsController();
  private pendingHandler: () => void = () => {};
  private mediaChangedHandler: () => void = () => {};
  private alive: boolean = true;
  private needsRefresh: boolean = false;

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.pendingHandler = () => {
      this.handlePendingMedia();
    };
    this.mediaChangedHandler = () => {
      this.refreshToken++;
    };
    try {
      ctx.eventHub.on(EVENT_PENDING_MEDIA, this.pendingHandler);
      ctx.eventHub.on(EVENT_MEDIA_CHANGED, this.mediaChangedHandler);
    } catch (err) {
      Logger.warn('注册 eventHub 监听失败');
    }
    SafeArea.init(ctx);
    Settings.init(ctx).then(() => {
      ThemeService.apply();
      ThemeService.applyWindow(ctx);
    }).catch((err: Error) => {
      ThemeService.apply();
    });
    this.requestPermission();
  }

  aboutToDisappear(): void {
    this.alive = false;
    if (this.context !== undefined) {
      try {
        this.context.eventHub.off(EVENT_PENDING_MEDIA, this.pendingHandler);
        this.context.eventHub.off(EVENT_MEDIA_CHANGED, this.mediaChangedHandler);
      } catch (err) {
        // 页面销毁时忽略解绑失败
      }
    }
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
    SafeArea.dispose();
    ViewerBridge.clear();
  }

  onPageShow(): void {
    if (this.needsRefresh) {
      this.needsRefresh = false;
      this.refreshToken++;
    }
    this.handlePendingMedia();
  }

  onBackPress(): boolean {
    if (this.selectionMode) {
      this.selectionMode = false;
      this.selectionResetToken++;
      return true;
    }
    if (this.activeTab !== TAB_PHOTOS) {
      this.activeTab = TAB_PHOTOS;
      this.tabsController.changeIndex(TAB_PHOTOS);
      return true;
    }
    return false;
  }

  // ---------------- 权限 ----------------

  private async requestPermission(): Promise<void> {
    const lib = this.lib;
    if (lib === undefined || this.requesting) {
      return;
    }
    this.requesting = true;
    this.permissionState = PERMISSION_CHECKING;
    this.permissionMessage = '';
    try {
      const granted = await lib.requestReadPermission();
      if (!this.alive) {
        return;
      }
      if (granted) {
        this.permissionState = PERMISSION_GRANTED;
        this.refreshToken++;
        this.handlePendingMedia();
      } else {
        this.permissionState = PERMISSION_DENIED;
        this.permissionMessage = '未获得相册权限。若已选择「禁止且不再询问」，请按下方路径手动开启后返回。';
      }
    } catch (err) {
      if (!this.alive) {
        return;
      }
      const error = err as Error;
      this.permissionState = PERMISSION_DENIED;
      this.permissionMessage = `权限请求失败：${describeError(error)}`;
      Logger.error(`权限请求异常: ${describeError(error)}`);
    } finally {
      if (this.alive) {
        this.requesting = false;
      }
    }
  }

  private setPermissionLost(): void {
    this.permissionState = PERMISSION_DENIED;
    this.permissionMessage = '相册访问权限已失效或未授权，请重新授权后重试。';
  }

  private handlePendingMedia(): void {
    if (this.permissionState !== PERMISSION_GRANTED) {
      return;
    }
    const uri = Interop.takePendingMediaUri();
    if (uri.length === 0) {
      return;
    }
    router.pushUrl({
      url: 'pages/ViewerPage',
      params: { uri: uri, displayName: '' }
    }).catch((err: BusinessError) => {
      Logger.warn(`打开相机回传照片失败: ${describeError(err)}`);
      Toast.show('打开拍摄照片失败');
    });
  }

  // ---------------- 互通与刷新 ----------------

  private async openCamera(): Promise<void> {
    if (this.context === undefined) {
      return;
    }
    this.needsRefresh = true;
    const result = await Interop.openCamera(this.context);
    if (!result.success) {
      this.needsRefresh = false;
      Toast.show(result.message);
    }
  }

  private onMediaChanged(): void {
    this.refreshToken++;
  }

  private switchTab(index: number): void {
    if (index < 0 || index > TAB_ME || index === this.activeTab) {
      return;
    }
    this.activeTab = index;
    this.tabsController.changeIndex(index);
  }

  // ---------------- UI ----------------

  @Builder
  CheckingView() {
    Column({ space: 16 }) {
      Stack({ alignContent: Alignment.Center }) {
        Circle({ width: 96, height: 96 })
          .fill(Theme.SURFACE_HIGH)
          .stroke(Theme.BORDER)
          .strokeWidth(1)
        Circle({ width: 66, height: 66 })
          .fill(Theme.SURFACE)
        Text('L')
          .fontSize(32)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.ACCENT_CYAN)
      }
      Text('LumaCraft 相册')
        .fontSize(20)
        .fontWeight(FontWeight.Bold)
        .fontColor(Theme.TEXT)
      LoadingProgress()
        .width(32)
        .height(32)
        .color(Theme.ACCENT_CYAN)
      Text('正在检查相册权限…')
        .fontSize(12)
        .fontColor(Theme.TEXT_SECONDARY)
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
    .backgroundColor(Theme.BG)
  }

  @Builder
  TabIcon(index: number) {
    Path({
      width: 24,
      height: 24,
      commands: index === TAB_PHOTOS
        ? 'M3 3 H21 V21 H3 Z M3 9 H21 M9 9 V21'
        : (index === TAB_ALBUMS
          ? 'M3 7 H10 L12 9 H21 V20 H3 Z'
          : (index === TAB_SEARCH
            ? 'M10 3 A7 7 0 1 0 10 17 A7 7 0 1 0 10 3 Z M15 15 L21 21'
            : (index === TAB_ORGANIZE
              ? 'M3 6 H21 M3 12 H21 M3 18 H21 M8 3 V9 M16 9 V15 M11 15 V21'
              : 'M12 4 A4 4 0 1 0 12 12 A4 4 0 1 0 12 4 Z M4 21 C4 16 8 14 12 14 C16 14 20 16 20 21')))
    })
      .width(24)
      .height(24)
      .fill(Color.Transparent)
      .stroke(this.activeTab === index ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
      .strokeWidth(2)
  }

  @Builder
  TabBarBuilder(index: number, title: string) {
    Column({ space: 4 }) {
      this.TabIcon(index)
      Text(title)
        .fontSize(11)
        .fontWeight(this.activeTab === index ? FontWeight.Medium : FontWeight.Regular)
        .fontColor(this.activeTab === index ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
      Rect()
        .width(this.activeTab === index ? 20 : 0)
        .height(3)
        .radiusWidth(2)
        .radiusHeight(2)
        .fill(this.activeTab === index ? Theme.ACCENT_CYAN : Color.Transparent)
    }
    .width('100%')
    .height(64)
    .justifyContent(FlexAlign.Center)
  }

  @Builder
  CameraFab() {
    Button() {
      Path({ width: 24, height: 20, commands: 'M3 6 H8 L10 3 H14 L16 6 H21 V18 H3 Z M12 8 A3.5 3.5 0 1 0 12 15 A3.5 3.5 0 1 0 12 8 Z' })
        .fill(Color.Transparent)
        .stroke(Theme.ON_ACCENT)
        .strokeWidth(2)
    }
    .type(ButtonType.Circle)
    .width(56)
    .height(56)
    .backgroundColor(Color.Transparent)
    .linearGradient({
      angle: 90,
      colors: [[Theme.ACCENT_CYAN, 0], [Theme.ACCENT_PURPLE, 1]]
    })
    .margin({ right: 20 + this.safeRight, bottom: 64 + this.safeBottom + 16 })
    .shadow({ radius: 18, color: '#3322D3EE', offsetX: 0, offsetY: 8 })
    .onClick(() => {
      this.openCamera();
    })
  }

  @Builder
  MainTabs() {
    Stack({ alignContent: Alignment.BottomEnd }) {
      Tabs({ barPosition: BarPosition.End, index: this.activeTab, controller: this.tabsController }) {
        TabContent() {
          PhotoTab({
            refreshToken: this.refreshToken,
            selectionResetToken: this.selectionResetToken,
            onMediaChanged: () => {
              this.onMediaChanged();
            },
            onPermissionLost: () => {
              this.setPermissionLost();
            },
            onSelectionModeChange: (active: boolean) => {
              this.selectionMode = active;
            }
          })
        }
        .tabBar(this.TabBarBuilder(TAB_PHOTOS, '照片'))

        TabContent() {
          AlbumsTab({
            refreshToken: this.refreshToken,
            active: this.activeTab === TAB_ALBUMS,
            onOpenOrganize: () => {
              this.switchTab(TAB_ORGANIZE);
            },
            onPermissionLost: () => {
              this.setPermissionLost();
            }
          })
        }
        .tabBar(this.TabBarBuilder(TAB_ALBUMS, '相册'))

        TabContent() {
          SearchTab({
            refreshToken: this.refreshToken,
            onPermissionLost: () => {
              this.setPermissionLost();
            }
          })
        }
        .tabBar(this.TabBarBuilder(TAB_SEARCH, '搜索'))

        TabContent() {
          OrganizeTab({
            refreshToken: this.refreshToken,
            onMediaChanged: () => {
              this.onMediaChanged();
            },
            onPermissionLost: () => {
              this.setPermissionLost();
            }
          })
        }
        .tabBar(this.TabBarBuilder(TAB_ORGANIZE, '整理'))

        TabContent() {
          MeTab({
            refreshToken: this.refreshToken,
            onPermissionLost: () => {
              this.setPermissionLost();
            }
          })
        }
        .tabBar(this.TabBarBuilder(TAB_ME, '我的'))
      }
      .barHeight(this.selectionMode ? 0 : 64 + this.safeBottom)
      .barBackgroundColor(Theme.SURFACE)
      .animationDuration(180)
      .onChange((index: number) => {
        if (this.selectionMode && index !== TAB_PHOTOS) {
          this.selectionMode = false;
          this.selectionResetToken++;
        }
        this.activeTab = index;
      })
      .width('100%')
      .height('100%')
      .padding({ left: this.safeLeft, right: this.safeRight })

      if (this.activeTab === TAB_PHOTOS && !this.selectionMode) {
        this.CameraFab()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }

  build() {
    Stack() {
      if (this.permissionState === PERMISSION_CHECKING) {
        this.CheckingView()
      } else if (this.permissionState === PERMISSION_DENIED) {
        PermissionGuide({
          requesting: this.requesting,
          message: this.permissionMessage,
          onRequest: () => {
            this.requestPermission();
          }
        })
      } else {
        this.MainTabs()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}
