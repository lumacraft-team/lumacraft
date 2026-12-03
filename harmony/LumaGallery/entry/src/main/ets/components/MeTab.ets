import { common } from '@kit.AbilityKit';
import { router } from '@kit.ArkUI';
import { fileIo } from '@kit.CoreFileKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import { PhotoSyncManager } from '../common/PhotoSyncManager';
import { Settings } from '../common/Settings';
import {
  ACCENT_OPTIONS,
  AccentOption,
  THEME_MODE_OPTIONS,
  Theme,
  ThemeModeOption,
  ThemeService
} from '../common/Theme';
import { MediaFilterKind } from '../common/Types';
import { Toast } from '../common/Toast';

const STORAGE_SCAN_LIMIT: number = 1000;

/**
 * “我的” Tab：
 * - 本地相册 · 无账号，不虚构云空间/会员；
 * - 主题与外观：五项主题 + 六种强调色，即时生效；
 * - 存储统计、网格列数、默认导出、清除整理缓存、关于与隐私说明；
 * - 系统未提供公开回收站恢复接口时显示说明，不放假入口。
 */
@Component
export struct MeTab {
  @Prop @Watch('onRefreshTokenChanged') refreshToken: number = 0;
  onPermissionLost: () => void = () => {};

  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('gridColumns') gridColumns: number = 0;

  @State totalCount: number = 0;
  @State storageBytes: number = 0;
  @State scannedCount: number = 0;
  @State statsLoading: boolean = false;
  @State defaultFormat: string = 'jpeg';
  @State defaultQuality: number = 92;
  @State statsNote: string = '';

  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private alive: boolean = true;
  private statsToken: CancelToken = new CancelToken();

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    // 应用运行期间恢复手机同步的自动上传（已配对且开关开启时）。
    const sync = PhotoSyncManager.get(ctx);
    sync.init().then(() => {
      sync.onAppStart();
    }).catch((err: Error) => {
      Logger.warn(`恢复手机同步失败: ${err.message}`);
    });
    this.defaultFormat = Settings.getDefaultFormat();
    this.defaultQuality = Settings.getDefaultQuality();
    this.loadStorageStats();
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.statsToken.cancel();
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  onRefreshTokenChanged(): void {
    if (this.alive) {
      this.loadStorageStats();
    }
  }

  private async loadStorageStats(): Promise<void> {
    const lib = this.lib;
    if (lib === undefined || this.statsLoading) {
      return;
    }
    this.statsToken.cancel();
    const token = new CancelToken();
    this.statsToken = token;
    this.statsLoading = true;
    this.statsNote = '';
    try {
      const count = await lib.countMedia({ kind: MediaFilterKind.ALL });
      if (token.isCancelled() || !this.alive) {
        return;
      }
      this.totalCount = count;
      let offset = 0;
      let scanned = 0;
      let bytes = 0;
      while (scanned < STORAGE_SCAN_LIMIT && offset < count) {
        token.throwIfCancelled();
        const page = await lib.queryPhotos(offset, 100, { kind: MediaFilterKind.ALL });
        if (token.isCancelled() || !this.alive) {
          return;
        }
        if (page.length === 0) {
          break;
        }
        for (let i = 0; i < page.length && scanned < STORAGE_SCAN_LIMIT; i++) {
          bytes += page[i].sizeBytes > 0 ? page[i].sizeBytes : 0;
          scanned++;
        }
        offset += page.length;
        if (page.length < 100) {
          break;
        }
      }
      this.storageBytes = bytes;
      this.scannedCount = scanned;
      this.statsNote = count > scanned ? `仅统计前 ${scanned} 项（共 ${Format.count(count)} 项）` : '';
    } catch (err) {
      if (!this.alive || token.isCancelled()) {
        return;
      }
      const error = err as Error;
      if (isCancelledError(error)) {
        return;
      }
      const be = error as BusinessError;
      if (isPermissionDenied(be)) {
        this.onPermissionLost();
        return;
      }
      this.statsNote = `存储统计失败：${Format.friendlyError(describeError(error))}`;
      Logger.warn(`存储统计失败: ${describeError(error)}`);
    } finally {
      if (this.alive && token === this.statsToken) {
        this.statsLoading = false;
      }
    }
  }

  private applyTheme(mode: string): void {
    ThemeService.setMode(mode);
    if (this.context !== undefined) {
      ThemeService.applyWindow(this.context);
    }
    Toast.show(`主题：${ThemeService.modeName(mode)}`);
  }

  private applyAccent(accent: AccentOption): void {
    ThemeService.setAccent(accent.id);
    if (this.context !== undefined) {
      ThemeService.applyWindow(this.context);
    }
    Toast.show(`强调色：${accent.name}`);
  }

  private setGridColumns(columns: number): void {
    Settings.setGridColumns(columns);
    try {
      AppStorage.setOrCreate<number>('gridColumns', columns);
    } catch (err) {
      // AppStorage 不可用时仅持久化
    }
    Toast.show(columns === 0 ? '网格列数：自动' : `网格列数：${columns} 列`);
  }

  private async clearCache(): Promise<void> {
    const ctx = this.context;
    if (ctx === undefined) {
      return;
    }
    try {
      // 异步删除，避免在 UI 点击回调中执行同步文件系统调用。
      await fileIo.unlink(`${ctx.filesDir}/organizer_cache.json`);
      Toast.show('已清除整理缓存；下次进入整理页需重新扫描');
    } catch (err) {
      Toast.show('没有可清除的缓存或缓存已清理');
    }
  }

  private openSync(): void {
    router.pushUrl({
      url: 'pages/SyncPage'
    }).catch((err: BusinessError) => {
      Logger.warn(`打开手机同步页失败: ${err.message}`);
      Toast.show('打开手机同步页失败');
    });
  }

  private showPrivacy(): void {    AlertDialog.show({
      title: '隐私说明',
      message: '所有照片读取、整理、调色与导出均在本机完成；不依赖 GMS / ML Kit，不上传原图，不含账号与云同步。' +
        '编辑结果另存为新副本，不覆盖原图。',
      autoCancel: true,
      alignment: DialogAlignment.Center,
      confirm: {
        value: '知道了',
        fontColor: Theme.ACCENT_CYAN,
        action: () => {
        }
      }
    });
  }

  private showRecycleBinInfo(): void {
    AlertDialog.show({
      title: '回收站',
      message: 'HarmonyOS 当前未向第三方应用公开回收站的浏览/恢复接口。应用内删除会让系统媒体库把项目移入系统回收站，' +
        '恢复请使用系统图库。本页不提供假入口。',
      autoCancel: true,
      alignment: DialogAlignment.Center,
      confirm: {
        value: '知道了',
        fontColor: Theme.ACCENT_CYAN,
        action: () => {
        }
      }
    });
  }

  private showAbout(): void {
    AlertDialog.show({
      title: '关于 LumaCraft 相册',
      message: '版本 1.2.4 · 本地相册 · 端侧处理\n' +
        '滤镜为代码生成的原创意向风格；自动调色为端侧启发式建议，不是大模型。\n' +
        '开源许可与隐私说明见项目文档。',
      autoCancel: true,
      alignment: DialogAlignment.Center,
      confirm: {
        value: '关闭',
        fontColor: Theme.ACCENT_CYAN,
        action: () => {
        }
      }
    });
  }

  // ---------------- UI ----------------

  @Builder
  SectionTitle(title: string) {
    Text(title)
      .fontSize(15)
      .fontWeight(FontWeight.Medium)
      .fontColor(Theme.TEXT)
      .width('100%')
      .margin({ top: 18, bottom: 8 })
  }

  @Builder
  ThemeRow(option: ThemeModeOption) {
    Row({ space: 10 }) {
      Circle({ width: 20, height: 20 })
        .fill(ThemeService.currentMode() === option.id ? Theme.ACCENT_CYAN : Color.Transparent)
        .stroke(ThemeService.currentMode() === option.id ? Theme.ACCENT_CYAN : Theme.BORDER_STRONG)
        .strokeWidth(2)
      Column({ space: 2 }) {
        Text(option.name)
          .fontSize(14)
          .fontColor(Theme.TEXT)
        Text(option.subtitle)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
      if (ThemeService.currentMode() === option.id) {
        Text('✓')
          .fontSize(15)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.ACCENT_CYAN)
      }
    }
    .width('100%')
    .height(48)
    .padding({ left: 4, right: 4 })
    .onClick(() => {
      this.applyTheme(option.id);
    })
  }

  @Builder
  AccentChip(option: AccentOption) {
    Column({ space: 5 }) {
      Stack({ alignContent: Alignment.Center }) {
        Circle({ width: 30, height: 30 })
          // 强调色预览按当前主题明暗取色：深色主题用 dark，浅色/暖纸用 light。
          .fill(ThemeService.palette().dark ? option.dark : option.light)
          .stroke(ThemeService.currentAccent() === option.id ? Theme.TEXT : Theme.BORDER)
          .strokeWidth(ThemeService.currentAccent() === option.id ? 2 : 1)
        if (ThemeService.currentAccent() === option.id) {
          Text('✓')
            .fontSize(13)
            .fontWeight(FontWeight.Bold)
            .fontColor(ThemeService.palette().dark ? option.onDark : option.onLight)
        }
      }
      Text(option.name)
        .fontSize(9)
        .fontColor(ThemeService.currentAccent() === option.id ? Theme.TEXT : Theme.TEXT_MUTED)
    }
    .width(48)
    .height(48)
    .justifyContent(FlexAlign.Center)
    .onClick(() => {
      this.applyAccent(option);
    })
  }

  @Builder
  ThemePreview() {
    Column({ space: 6 }) {
      Row({ space: 5 }) {
        ForEach([0, 1, 2], (item: number) => {
          Column()
            .width(34)
            .height(34)
            .borderRadius(5)
            .backgroundColor(item === 1 ? Theme.ACCENT_CONTAINER : Theme.SURFACE_HIGH)
        }, (item: number): string => `preview_${item}`)
        Column({ space: 3 }) {
          Rect().width(56).height(6).radiusWidth(3).radiusHeight(3).fill(Theme.TEXT_SECONDARY)
          Rect().width(40).height(6).radiusWidth(3).radiusHeight(3).fill(Theme.SURFACE_HIGH)
        }
        .alignItems(HorizontalAlign.Start)
      }
      Row({ space: 8 }) {
        Text('按钮')
          .fontSize(10)
          .fontColor(Theme.ON_ACCENT)
          .backgroundColor(Theme.ACCENT_CYAN)
          .borderRadius(10)
          .padding({ left: 10, right: 10, top: 4, bottom: 4 })
        Text('照片')
          .fontSize(10)
          .fontColor(Theme.ACCENT_CYAN)
        Text('相册')
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
        Blank()
        Text('主题仅影响界面')
          .fontSize(8)
          .fontColor(Theme.TEXT_MUTED)
      }
      .width('100%')
    }
    .width('100%')
    .padding(12)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  FormatChip(label: string, id: string) {
    Text(label)
      .fontSize(12)
      .fontColor(this.defaultFormat === id ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.defaultFormat === id ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .padding({ left: 12, right: 12, top: 6, bottom: 6 })
      .onClick(() => {
        this.defaultFormat = id;
        Settings.setDefaultFormat(id);
      })
  }

  @Builder
  ColumnChip(label: string, value: number) {
    Text(label)
      .fontSize(11)
      .fontColor(this.gridColumns === value ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.gridColumns === value ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .padding({ left: 10, right: 10, top: 5, bottom: 5 })
      .onClick(() => {
        this.setGridColumns(value);
      })
  }

  @Builder
  SettingRow(title: string, subtitle: string, actionKind: number) {
    Row() {
      Column({ space: 2 }) {
        Text(title)
          .fontSize(14)
          .fontColor(Theme.TEXT)
        if (subtitle.length > 0) {
          Text(subtitle)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
        }
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
      Text('›')
        .fontSize(18)
        .fontColor(Theme.TEXT_MUTED)
    }
    .width('100%')
    .height(52)
    .padding({ left: 4, right: 4 })
    .onClick(() => {
      if (actionKind === 0) {
        this.clearCache();
      } else if (actionKind === 1) {
        Toast.show('导出保存到系统媒体库；具体目录由系统相册服务决定');
      } else if (actionKind === 2) {
        this.showPrivacy();
      } else if (actionKind === 3) {
        Toast.show('语言跟随系统设置');
      } else if (actionKind === 4) {
        this.showAbout();
      } else if (actionKind === 5) {
        this.openSync();
      }
    })
  }

  build() {
    Scroll() {
      Column({ space: 2 }) {
        Column({ space: 2 }) {
          Text('我的')
            .fontSize(24)
            .fontWeight(FontWeight.Bold)
            .fontColor(Theme.TEXT)
          Text('本地相册 · 无账号 · 端侧处理')
            .fontSize(11)
            .fontColor(Theme.TEXT_MUTED)
        }
        .alignItems(HorizontalAlign.Start)
        .width('100%')
        .padding({ top: this.safeTop + 10, bottom: 8 })

        Column({ space: 8 }) {
          Row() {
            Text('存储')
              .fontSize(13)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.TEXT)
            Blank()
            Text(this.statsLoading ? '统计中…' : `已统计 ${this.scannedCount} 项`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
          }
          .width('100%')
          Text(this.statsLoading ? '正在读取媒体库…' : `${Format.bytes(this.storageBytes)} · 共 ${Format.count(this.totalCount)} 项`)
            .fontSize(17)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          if (this.statsNote.length > 0) {
            Text(this.statsNote)
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
          }
          Row({ space: 10 }) {
            Text('存储管理')
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .onClick(() => {
                Toast.show(this.statsNote.length > 0 ? this.statsNote : '存储统计仅为应用可读取的媒体大小，不含系统缓存');
              })
            Text('回收站')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
              .onClick(() => {
                this.showRecycleBinInfo();
              })
          }
        }
        .width('100%')
        .padding(14)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        this.SectionTitle('外观')
        Column() {
          ForEach(THEME_MODE_OPTIONS, (option: ThemeModeOption) => {
            this.ThemeRow(option)
          }, (option: ThemeModeOption): string => option.id)
          Divider().color(Theme.BORDER).margin({ top: 6, bottom: 6 })
          Text('强调色')
            .fontSize(12)
            .fontColor(Theme.TEXT_SECONDARY)
            .width('100%')
            .margin({ bottom: 8 })
          Row({ space: 6 }) {
            ForEach(ACCENT_OPTIONS, (option: AccentOption) => {
              this.AccentChip(option)
            }, (option: AccentOption): string => option.id)
          }
          .width('100%')
          .justifyContent(FlexAlign.SpaceBetween)
          .margin({ bottom: 10 })
          this.ThemePreview()
          Text('手机端不提供照片背景；主题只影响界面，取景器 chrome 始终为暗色。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
            .lineHeight(14)
            .margin({ top: 8 })
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        this.SectionTitle('通用设置')
        Column() {
          Row() {
            Text('网格列数')
              .fontSize(14)
              .fontColor(Theme.TEXT)
            Blank()
          }
          .width('100%')
          .padding({ top: 4, bottom: 6 })
          Row({ space: 8 }) {
            this.ColumnChip('自动', 0)
            this.ColumnChip('2', 2)
            this.ColumnChip('3', 3)
            this.ColumnChip('4', 4)
            this.ColumnChip('5', 5)
          }
          .width('100%')
          .margin({ bottom: 10 })

          Divider().color(Theme.BORDER).margin({ top: 4, bottom: 8 })
          Row() {
            Text('默认导出')
              .fontSize(14)
              .fontColor(Theme.TEXT)
            Blank()
            Text(this.defaultFormat.toUpperCase())
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
          }
          .width('100%')
          .padding({ top: 4, bottom: 6 })
          Row({ space: 8 }) {
            this.FormatChip('JPEG', 'jpeg')
            this.FormatChip('PNG', 'png')
            this.FormatChip('WebP', 'webp')
          }
          .width('100%')
          Row() {
            Text('质量')
              .fontSize(12)
              .fontColor(Theme.TEXT_SECONDARY)
            Slider({ value: this.defaultQuality, min: 40, max: 100, step: 1, style: SliderStyle.OutSet })
              .layoutWeight(1)
              .selectedColor(Theme.ACCENT_CYAN)
              .trackColor(Theme.SURFACE_HIGH)
              .blockColor(Theme.ACCENT_PURPLE)
              .onChange((value: number) => {
                const quality = Math.round(value);
                if (quality !== this.defaultQuality) {
                  this.defaultQuality = quality;
                  Settings.setDefaultQuality(quality);
                }
              })
            Text(`${this.defaultQuality}`)
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .width(28)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(40)
          .margin({ top: 4 })

          Divider().color(Theme.BORDER).margin({ top: 4, bottom: 4 })
          this.SettingRow('清除缓存', '删除整理扫描缓存（不删除照片）', 0)
          this.SettingRow('手机同步', '配对电脑、P2P 传输照片与电脑工作流处理', 5)
          this.SettingRow('导出目录', '系统媒体库（Pictures/LumaCraft）', 1)
          this.SettingRow('隐私说明', '端侧处理、不上传原图、无账号', 2)
          this.SettingRow('语言', '跟随系统（应用内不提供语言切换）', 3)
          this.SettingRow('关于 LumaCraft', '版本 1.2.4 · 开源许可与隐私', 4)
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Text('说明：主题与相机 App 各自独立保存；若希望外观一致，请两个应用都选择「跟随系统」。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
          .margin({ top: 14, bottom: this.safeBottom + 24 })
      }
      .width('100%')
      .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
    .backgroundColor(Theme.BG)
  }
}
