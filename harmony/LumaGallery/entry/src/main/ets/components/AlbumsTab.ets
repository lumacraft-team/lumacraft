import { common } from '@kit.AbilityKit';
import { router } from '@kit.ArkUI';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { BusinessError } from '@kit.BasicServicesKit';
import display from '@ohos.display';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import { Organizer } from '../common/Organizer';
import {
  AlbumEntry,
  AlbumKind,
  AlbumRouteParams,
  EventGroup,
  OrganizeResult,
  SmartAlbum
} from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { EmptyStateView } from './EmptyStateView';

const MIN_ALBUM_COLUMNS: number = 2;
const MAX_ALBUM_COLUMNS: number = 6;
/** 以 vp 为单位的相册卡片目标宽度，与 Android GridColumns.albums 对齐。 */
const ALBUM_CARD_WIDTH_VP: number = 180;

/**
 * 相册 Tab：
 * - 用户相册与系统相册均通过 PhotoAccessHelper.getAlbums 获取
 *   （HarmonyOS Stage 模型不暴露 bucket_id/relative_path，不能按 MediaStore 目录聚合）；
 * - 智能相册来自整理缓存（截图/重复/模糊/人物/花鸟/夜景/美食等），人物与场景为实验性；
 * - 轮盘选相册：横向卡片随滑动旋转/缩放吸附，点击进入智能相册，入口不遮挡既有按钮；
 * - 事件相册来自整理缓存（扫描一次后即可浏览）。
 */
@Component
export struct AlbumsTab {
  @Prop @Watch('onRefreshTokenChanged') refreshToken: number = 0;
  @Prop @Watch('onActiveChanged') active: boolean = false;
  onOpenOrganize: () => void = () => {};
  onPermissionLost: () => void = () => {};

  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;

  @State userAlbums: AlbumEntry[] = [];
  @State systemAlbums: AlbumEntry[] = [];
  @State events: EventGroup[] = [];
  @State smartAlbums: SmartAlbum[] = [];
  @State hasSmartCache: boolean = false;
  @State loading: boolean = true;
  @State errorMessage: string = '';
  @State wheelVisible: boolean = false;
  @State wheelIndex: number = 0;
  @State columns: number = 2;

  private lib: MediaLib | undefined = undefined;
  private context: common.UIAbilityContext | undefined = undefined;
  private loadToken: CancelToken = new CancelToken();
  private alive: boolean = true;
  private hasLoaded: boolean = false;
  private dirty: boolean = false;

  aboutToAppear(): void {
    this.alive = true;
    this.columns = this.resolveInitialColumns();
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    if (this.active) {
      this.load();
    }
  }

  // ---------------- 自适应列数 ----------------

  private computeColumns(contentWidth: number): number {
    const safeWidth = Number.isFinite(contentWidth) && contentWidth > 0 ? contentWidth : 328;
    const columns = Math.floor(safeWidth / ALBUM_CARD_WIDTH_VP);
    return Math.max(MIN_ALBUM_COLUMNS, Math.min(MAX_ALBUM_COLUMNS, columns));
  }

  private resolveInitialColumns(): number {
    try {
      const widthVp = px2vp(display.getDefaultDisplaySync().width) - 2 * Theme.PAGE_PADDING;
      return this.computeColumns(widthVp);
    } catch (err) {
      return this.computeColumns(328);
    }
  }

  private applyContentWidth(width: number): void {
    if (!Number.isFinite(width) || width <= 0) {
      return;
    }
    const contentWidth = width - 2 * Theme.PAGE_PADDING;
    const next = this.computeColumns(contentWidth);
    if (next !== this.columns) {
      this.columns = next;
    }
  }

  /** Flex SpaceBetween + 百分比宽度；列数越多间距略增大，保持卡片不重叠。 */
  private albumCardWidth(): string {
    const cols = this.columns > 0 ? this.columns : MIN_ALBUM_COLUMNS;
    const percent = 100 / cols - 2;
    return `${percent.toFixed(2)}%`;
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.loadToken.cancel();
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  onRefreshTokenChanged(): void {
    if (this.active) {
      this.load();
    } else if (this.hasLoaded) {
      this.dirty = true;
    }
  }

  onActiveChanged(): void {
    if (!this.active) {
      if (this.loading) {
        this.loadToken.cancel();
        this.loading = false;
        this.dirty = true;
      }
      return;
    }
    if (!this.hasLoaded || this.dirty) {
      this.load();
    } else {
      // 相册列表不必每次重查，但智能相册/事件来自整理缓存，每次进入本 Tab 时刷新一次
      this.loadCachedOrganizer();
    }
  }

  private async load(): Promise<void> {
    this.hasLoaded = true;
    this.dirty = false;
    this.loadToken.cancel();
    const token = new CancelToken();
    this.loadToken = token;
    this.loading = true;
    this.errorMessage = '';
    try {
      const lib = this.lib;
      if (lib === undefined) {
        throw new Error('媒体库尚未初始化');
      }
      const albums = await lib.loadAlbums(token);
      if (token.isCancelled() || !this.alive) {
        return;
      }
      const users: AlbumEntry[] = [];
      const systems: AlbumEntry[] = [];
      for (let i = 0; i < albums.length; i++) {
        const album = albums[i];
        if (album.albumType === photoAccessHelper.AlbumType.USER) {
          users.push(album);
        } else {
          systems.push(album);
        }
      }
      this.userAlbums = users;
      this.systemAlbums = systems;
      this.loadCachedOrganizer();
      this.loading = false;
    } catch (err) {
      if (token.isCancelled() || !this.alive) {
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
      this.errorMessage = Format.friendlyError(describeError(error));
      this.loading = false;
      Logger.warn(`相册加载失败: ${describeError(error)}`);
    } finally {
      if (token === this.loadToken && this.alive) {
        this.loading = false;
      }
    }
  }

  private async readCache(): Promise<OrganizeResult | undefined> {
    if (this.context === undefined) {
      return undefined;
    }
    try {
      return await Organizer.loadCache(this.context);
    } catch (err) {
      return undefined;
    }
  }

  private async loadCachedOrganizer(): Promise<void> {
    const cache = await this.readCache();
    if (!this.alive) {
      return;
    }
    if (cache === undefined) {
      this.events = [];
      this.smartAlbums = [];
      this.hasSmartCache = false;
      return;
    }
    this.hasSmartCache = true;
    this.events = Array.isArray(cache.events) ? cache.events.slice(0, 20) : [];
    const albums: SmartAlbum[] = [];
    if (Array.isArray(cache.smartAlbums)) {
      for (let i = 0; i < cache.smartAlbums.length; i++) {
        const album = cache.smartAlbums[i];
        // 事件在下方单独展示，避免智能相册区重复。
        if (album.kind !== AlbumKind.EVENT) {
          albums.push(album);
        }
      }
    }
    this.smartAlbums = albums;
    if (this.wheelIndex >= albums.length) {
      this.wheelIndex = 0;
    }
  }

  private isUserAlbum(album: AlbumEntry): boolean {
    return album.albumType === photoAccessHelper.AlbumType.USER;
  }

  private openAlbum(album: AlbumEntry): void {
    const params: AlbumRouteParams = {
      title: album.name,
      kind: album.kind,
      albumUri: album.albumUri,
      albumType: album.albumType,
      albumSubtype: album.albumSubtype,
      startMs: album.startMs,
      endMs: album.endMs
    };
    router.pushUrl({ url: 'pages/AlbumPage', params: params }).catch((err: BusinessError) => {
      Logger.warn(`打开相册失败: ${describeError(err)}`);
      Toast.show('打开相册失败');
    });
  }

  private openEvent(event: EventGroup): void {
    const album: AlbumEntry = {
      id: event.id,
      name: event.title,
      kind: AlbumKind.EVENT,
      coverUri: event.coverUri,
      count: event.count,
      startMs: event.startMs,
      endMs: event.endMs
    };
    this.openAlbum(album);
  }

  private openSmartAlbum(album: SmartAlbum): void {
    if (album.kind === AlbumKind.PEOPLE && album.personId !== undefined && album.personId > 0) {
      router.pushUrl({
        url: 'pages/PersonDetailPage',
        params: { personId: album.personId }
      }).catch((err: BusinessError) => {
        Logger.warn(`打开人物详情失败: ${describeError(err)}`);
        Toast.show('打开人物详情失败');
      });
      return;
    }
    let params: AlbumRouteParams;
    if (album.kind === AlbumKind.VIDEO) {
      params = { title: album.title, kind: AlbumKind.VIDEO };
    } else if (album.kind === AlbumKind.FAVORITE) {
      params = { title: album.title, kind: AlbumKind.FAVORITE };
    } else if (album.uris !== undefined && album.uris.length > 0) {
      params = {
        title: album.title,
        kind: album.kind,
        uris: album.uris,
        experimental: album.experimental === true
      };
    } else {
      Toast.show('该智能相册暂无可用媒体，请重新扫描');
      return;
    }
    router.pushUrl({ url: 'pages/AlbumPage', params: params }).catch((err: BusinessError) => {
      Logger.warn(`打开智能相册失败: ${describeError(err)}`);
      Toast.show('打开智能相册失败');
    });
  }

  private openWheelAlbum(album: SmartAlbum): void {
    this.wheelVisible = false;
    this.openSmartAlbum(album);
  }

  private kindLabel(album: SmartAlbum): string {
    if (album.experimental === true) {
      return album.kind === AlbumKind.PEOPLE ? '实验性人脸' : '实验性场景';
    }
    if (album.kind === AlbumKind.SCREENSHOT) {
      return '截图';
    }
    if (album.kind === AlbumKind.DUPLICATE) {
      return '重复';
    }
    if (album.kind === AlbumKind.BLURRY) {
      return '模糊';
    }
    if (album.kind === AlbumKind.VIDEO) {
      return '视频';
    }
    if (album.kind === AlbumKind.FAVORITE) {
      return '收藏';
    }
    return '智能相册';
  }

  private coverText(album: SmartAlbum): string {
    return album.title.length > 0 ? album.title.substring(0, 1) : 'L';
  }

  // ---------------- UI ----------------

  @Builder
  Header() {
    Row() {
      Column({ space: 2 }) {
        Text('相册')
          .fontSize(24)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
        Text(this.loading
          ? '正在读取相册…'
          : `${this.userAlbums.length + this.systemAlbums.length} 个相册 · ${this.smartAlbums.length} 个智能相册`)
          .fontSize(12)
          .fontColor(Theme.TEXT_SECONDARY)
      }
      .alignItems(HorizontalAlign.Start)

      Blank()

      Text(this.loading ? '停止' : '刷新')
        .fontSize(12)
        .fontColor(this.loading ? Theme.WARNING : Theme.ACCENT_CYAN)
        .padding({ left: 10, right: 4, top: 6, bottom: 6 })
        .onClick(() => {
          if (this.loading) {
            this.loadToken.cancel();
            this.loading = false;
            Toast.show('已停止读取相册');
          } else {
            this.load();
          }
        })
    }
    .width('100%')
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: this.safeTop + 10, bottom: 10 })
  }

  @Builder
  SectionTitle(title: string, subtitle: string) {
    Column({ space: 2 }) {
      Text(title)
        .fontSize(16)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
      if (subtitle.length > 0) {
        Text(subtitle)
          .fontSize(11)
          .fontColor(Theme.TEXT_MUTED)
      }
    }
    .alignItems(HorizontalAlign.Start)
    .width('100%')
    .margin({ top: 16, bottom: 10 })
  }

  @Builder
  WheelEntryCard() {
    Row({ space: 12 }) {
      Stack({ alignContent: Alignment.Center }) {
        Circle({ width: 42, height: 42 })
          .fill(Theme.SURFACE_HIGH)
          .stroke(Theme.BORDER)
          .strokeWidth(1)
        Text('◎')
          .fontSize(20)
          .fontColor(this.smartAlbums.length > 0 ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
      }
      Column({ space: 3 }) {
        Text('轮盘选相册')
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Text(this.smartAlbums.length > 0
          ? '横向 3D 卡片 · 点击进入智能相册'
          : (this.hasSmartCache ? '暂未生成智能相册，可前往整理页重新扫描' : '先在整理页扫描生成智能相册'))
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      Text('打开')
        .fontSize(12)
        .fontColor(this.smartAlbums.length > 0 ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
        .padding({ left: 10, right: 4, top: 6, bottom: 6 })
    }
    .width('100%')
    .padding(12)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
    .onClick(() => {
      if (this.smartAlbums.length === 0) {
        Toast.show(this.hasSmartCache ? '智能相册为空，请重新扫描' : '请先在整理页扫描生成智能相册');
        return;
      }
      this.wheelIndex = 0;
      this.wheelVisible = true;
    })
  }

  @Builder
  SmartAlbumCover(album: SmartAlbum) {
    Stack({ alignContent: Alignment.BottomEnd }) {
      if (album.coverUri.length > 0) {
        Image(album.coverUri)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Cover)
          .sourceSize({ width: 360, height: 240 })
          .alt($r('app.media.photo_placeholder'))
          .backgroundColor(Theme.SURFACE_HIGH)
      } else {
        Column({ space: 4 }) {
          Text(this.coverText(album))
            .fontSize(26)
            .fontWeight(FontWeight.Bold)
            .fontColor(Theme.TEXT)
          Text(album.title)
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
            .maxLines(1)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .linearGradient({
          angle: 150,
          colors: [[Theme.SURFACE_HIGH, 0], [Theme.SURFACE, 1]]
        })
      }

      Row() {
        Text(`${Format.count(album.count)} 项`)
          .fontSize(10)
          .fontColor(Theme.TEXT)
      }
      .padding({ left: 7, right: 7, top: 3, bottom: 3 })
      .backgroundColor('#B3000000')
      .borderRadius(9)
      .margin({ right: 8, bottom: 8 })
    }
    .width('100%')
    .height(116)
    .borderRadius(Theme.RADIUS_SMALL)
    .clip(true)
    .backgroundColor(Theme.SURFACE_HIGH)
  }

  @Builder
  SmartAlbumCard(album: SmartAlbum) {
    Column({ space: 7 }) {
      this.SmartAlbumCover(album)
      Text(album.title)
        .fontSize(13)
        .fontColor(Theme.TEXT)
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
        .width('100%')
      Text(this.kindLabel(album))
        .fontSize(10)
        .fontColor(album.experimental === true ? Theme.WARNING : Theme.TEXT_MUTED)
        .width('100%')
    }
    .width(this.albumCardWidth())
    .padding(8)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
    .margin({ bottom: 12 })
    .onClick(() => {
      this.openSmartAlbum(album);
    })
  }

  @Builder
  AlbumCover(album: AlbumEntry) {
    Stack({ alignContent: Alignment.BottomEnd }) {
      if (album.coverUri.length > 0) {
        Image(album.coverUri)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Cover)
          .sourceSize({ width: 360, height: 240 })
          .alt($r('app.media.photo_placeholder'))
          .backgroundColor(Theme.SURFACE_HIGH)
      } else {
        Column({ space: 4 }) {
          Text(album.name.length > 0 ? album.name.substring(0, 1) : 'L')
            .fontSize(26)
            .fontWeight(FontWeight.Bold)
            .fontColor(Theme.TEXT)
          Text('LumaCraft')
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .linearGradient({
          angle: 150,
          colors: [[Theme.SURFACE_HIGH, 0], [Theme.SURFACE, 1]]
        })
      }

      Row() {
        Text(`${Format.count(album.count)} 项`)
          .fontSize(10)
          .fontColor(Theme.TEXT)
      }
      .padding({ left: 7, right: 7, top: 3, bottom: 3 })
      .backgroundColor('#B3000000')
      .borderRadius(9)
      .margin({ right: 8, bottom: 8 })
    }
    .width('100%')
    .height(116)
    .borderRadius(Theme.RADIUS_SMALL)
    .clip(true)
    .backgroundColor(Theme.SURFACE_HIGH)
  }

  @Builder
  AlbumCard(album: AlbumEntry) {
    Column({ space: 7 }) {
      this.AlbumCover(album)
      Text(album.name)
        .fontSize(13)
        .fontColor(Theme.TEXT)
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
        .width('100%')
      Text(this.isUserAlbum(album) ? '用户相册' : '系统相册')
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
    }
    .width(this.albumCardWidth())
    .padding(8)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
    .margin({ bottom: 12 })
    .onClick(() => {
      this.openAlbum(album);
    })
  }

  @Builder
  EventCard(event: EventGroup) {
    Row() {
      Column({ space: 3 }) {
        Text(event.title)
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
        Text(`${Format.count(event.count)} 张 · ${Format.dateTimeShort(event.startMs)}`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
      Text('查看')
        .fontSize(11)
        .fontColor(Theme.ACCENT_CYAN)
    }
    .width('100%')
    .padding(14)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
    .margin({ bottom: 10 })
    .onClick(() => {
      this.openEvent(event);
    })
  }

  @Builder
  WheelCard(album: SmartAlbum, index: number) {
    Column() {
      Stack({ alignContent: Alignment.BottomStart }) {
        if (album.coverUri.length > 0) {
          Image(album.coverUri)
            .width('100%')
            .height('100%')
            .objectFit(ImageFit.Cover)
            .sourceSize({ width: 720, height: 960 })
            .alt($r('app.media.photo_placeholder'))
            .backgroundColor(Theme.SURFACE_HIGH)
        } else {
          Column({ space: 8 }) {
            Text(this.coverText(album))
              .fontSize(52)
              .fontWeight(FontWeight.Bold)
              .fontColor(Theme.TEXT)
            Text(album.title)
              .fontSize(14)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .width('100%')
          .height('100%')
          .justifyContent(FlexAlign.Center)
          .linearGradient({
            angle: 150,
            colors: [[Theme.SURFACE_HIGH, 0], [Theme.SURFACE, 1]]
          })
        }

        Column()
          .width('100%')
          .height('55%')
          .linearGradient({
            angle: 180,
            colors: [['#00000000', 0], ['#D9000000', 1]]
          })

        Column({ space: 4 }) {
          Row({ space: 6 }) {
            Text(album.title)
              .fontSize(20)
              .fontWeight(FontWeight.Bold)
              .fontColor('#FFFFFF')
              .maxLines(1)
              .textOverflow({ overflow: TextOverflow.Ellipsis })
              .layoutWeight(1)
            if (album.experimental === true) {
              Text('实验性')
                .fontSize(9)
                .fontColor(Theme.WARNING)
                .backgroundColor('#CC000000')
                .borderRadius(8)
                .padding({ left: 7, right: 7, top: 3, bottom: 3 })
            }
          }
          .width('100%')

          Text(`${Format.count(album.count)} 项 · ${this.kindLabel(album)}`)
            .fontSize(11)
            .fontColor('#CCFFFFFF')
        }
        .alignItems(HorizontalAlign.Start)
        .width('100%')
        .padding({ left: 16, right: 16, bottom: 18 })
      }
      .width('100%')
      .height('100%')
      .borderRadius(20)
      .clip(true)
      .backgroundColor(Theme.SURFACE)
      .border({ width: 1, color: this.wheelIndex === index ? Theme.ACCENT_CYAN : Theme.BORDER })
    }
    .width('100%')
    .height(330)
    .scale({
      x: this.wheelIndex === index ? 1 : 0.84,
      y: this.wheelIndex === index ? 1 : 0.84
    })
    .rotate({
      angle: this.wheelIndex === index ? 0 : (index < this.wheelIndex ? 26 : -26),
      x: 0,
      y: 1,
      z: 0
    })
    .opacity(this.wheelIndex === index ? 1 : 0.55)
    .animation({ duration: 220, curve: Curve.EaseOut })
    .onClick(() => {
      this.openWheelAlbum(album);
    })
  }

  @Builder
  WheelOverlay() {
    Stack({ alignContent: Alignment.Center }) {
      Rect()
        .width('100%')
        .height('100%')
        .fill('#E608090C')
        .onClick(() => {
          this.wheelVisible = false;
        })

      Column({ space: 12 }) {
        Row() {
          Column({ space: 2 }) {
            Text('轮盘选相册')
              .fontSize(18)
              .fontWeight(FontWeight.Bold)
              .fontColor(Theme.TEXT)
            Text(`${this.smartAlbums.length} 个智能相册 · 横向滑动吸附`)
              .fontSize(10)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .alignItems(HorizontalAlign.Start)

          Blank()

          Text('关闭')
            .fontSize(13)
            .fontColor(Theme.ACCENT_CYAN)
            .padding({ left: 12, right: 4, top: 8, bottom: 8 })
            .onClick(() => {
              this.wheelVisible = false;
            })
        }
        .width('100%')
        .padding({ left: 4, right: 4 })

        Swiper() {
          ForEach(this.smartAlbums, (album: SmartAlbum, index: number) => {
            this.WheelCard(album, index)
          }, (album: SmartAlbum): string => album.id)
        }
        .index(this.wheelIndex)
        .loop(false)
        .indicator(false)
        .displayCount(1)
        .prevMargin(56)
        .nextMargin(56)
        .itemSpace(8)
        .duration(260)
        .curve(Curve.Friction)
        .width('100%')
        .height(360)
        .onChange((index: number) => {
          this.wheelIndex = index;
        })

        Row({ space: 5 }) {
          ForEach(this.smartAlbums, (album: SmartAlbum, index: number) => {
            Rect()
              .width(this.wheelIndex === index ? 14 : 6)
              .height(6)
              .radiusWidth(3)
              .radiusHeight(3)
              .fill(this.wheelIndex === index ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
              .animation({ duration: 180, curve: Curve.EaseOut })
          }, (album: SmartAlbum): string => `dot_${album.id}`)
        }
        .justifyContent(FlexAlign.Center)
        .width('100%')

        Text(`${this.wheelIndex + 1} / ${this.smartAlbums.length} · 左右滑动，点卡片打开`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
      }
      .width('100%')
      .padding({ left: 20, right: 20 })
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  LoadingState() {
    Column({ space: 12 }) {
      LoadingProgress()
        .width(38)
        .height(38)
        .color(Theme.ACCENT_CYAN)
      Text('正在读取相册…')
        .fontSize(13)
        .fontColor(Theme.TEXT_SECONDARY)
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
  }

  build() {
    Stack({ alignContent: Alignment.TopStart }) {
      Scroll() {
        Column() {
          this.Header()
          this.WheelEntryCard()

          if (this.loading) {
            this.LoadingState()
          } else if (this.errorMessage.length > 0) {
            EmptyStateView({
              title: '相册加载失败',
              subtitle: this.errorMessage,
              actionLabel: '重试',
              onAction: () => {
                this.load();
              }
            })
          } else {
            if (this.smartAlbums.length > 0) {
              this.SectionTitle('智能相册', '来自整理扫描 · 人物/场景为实验性启发式')
              Flex({ wrap: FlexWrap.Wrap, justifyContent: FlexAlign.SpaceBetween }) {
                ForEach(this.smartAlbums, (album: SmartAlbum) => {
                  this.SmartAlbumCard(album)
                }, (album: SmartAlbum): string => album.id)
              }
              .width('100%')
            } else {
              this.SectionTitle('智能相册', this.hasSmartCache
                ? '整理缓存中没有智能相册，可前往整理页重新扫描'
                : '在整理页扫描后可生成智能相册')
              Row({ space: 10 }) {
                Text(this.hasSmartCache ? '智能相册为空' : '还没有智能相册')
                  .fontSize(12)
                  .fontColor(Theme.TEXT_SECONDARY)
                  .layoutWeight(1)
                Text('去整理')
                  .fontSize(12)
                  .fontColor(Theme.ACCENT_CYAN)
                  .onClick(() => {
                    this.onOpenOrganize();
                  })
              }
              .width('100%')
              .padding(14)
              .backgroundColor(Theme.SURFACE)
              .borderRadius(Theme.RADIUS_CARD)
              .border({ width: 1, color: Theme.BORDER })
            }

            if (this.userAlbums.length > 0) {
              this.SectionTitle('用户相册', '通过系统相册服务创建/维护的相册')
              Flex({ wrap: FlexWrap.Wrap, justifyContent: FlexAlign.SpaceBetween }) {
                ForEach(this.userAlbums, (album: AlbumEntry) => {
                  this.AlbumCard(album)
                }, (album: AlbumEntry): string => album.id)
              }
              .width('100%')
            }

            if (this.systemAlbums.length > 0) {
              this.SectionTitle('系统相册', '收藏 / 视频 / 全部照片等（随系统版本略有差异）')
              Flex({ wrap: FlexWrap.Wrap, justifyContent: FlexAlign.SpaceBetween }) {
                ForEach(this.systemAlbums, (album: AlbumEntry) => {
                  this.AlbumCard(album)
                }, (album: AlbumEntry): string => album.id)
              }
              .width('100%')
            }

            if (this.userAlbums.length === 0 && this.systemAlbums.length === 0) {
              EmptyStateView({
                title: '暂无相册',
                subtitle: '请确认已授予相册读取权限；系统相册可能需要先在系统图库中生成内容。',
                actionLabel: '重新加载',
                onAction: () => {
                  this.load();
                }
              })
            }

            if (this.events.length > 0) {
              this.SectionTitle('事件', '来自最近一次整理扫描（时间 + GPS 聚类）')
              ForEach(this.events, (event: EventGroup) => {
                this.EventCard(event)
              }, (event: EventGroup): string => event.id)
            } else {
              this.SectionTitle('事件', '在整理页扫描后可生成事件相册')
              Row({ space: 10 }) {
                Text('还没有事件相册')
                  .fontSize(12)
                  .fontColor(Theme.TEXT_SECONDARY)
                  .layoutWeight(1)
                Text('去整理')
                  .fontSize(12)
                  .fontColor(Theme.ACCENT_CYAN)
                  .onClick(() => {
                    this.onOpenOrganize();
                  })
              }
              .width('100%')
              .padding(14)
              .backgroundColor(Theme.SURFACE)
              .borderRadius(Theme.RADIUS_CARD)
              .border({ width: 1, color: Theme.BORDER })
            }

            Text('说明：HarmonyOS Stage 模型不提供 MediaStore 的目录 bucket/RELATIVE_PATH；' +
              '本页使用系统相册服务（getAlbums）展示用户与系统相册，智能相册来自本地整理缓存。')
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width('100%')
              .lineHeight(16)
              .margin({ top: 12, bottom: this.safeBottom + 24 })
          }
        }
        .width('100%')
        .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
        .alignItems(HorizontalAlign.Start)
      }
      .width('100%')
      .height('100%')
      .scrollBar(BarState.Off)
      .backgroundColor(Theme.BG)

      if (this.wheelVisible) {
        this.WheelOverlay()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
    .onAreaChange((oldValue: Area, newValue: Area) => {
      if (typeof newValue.width === 'number' && newValue.width > 0) {
        this.applyContentWidth(newValue.width);
      }
    })
  }
}
