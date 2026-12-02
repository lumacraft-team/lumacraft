import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { router } from '@kit.ArkUI';
import display from '@ohos.display';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import {
  AlbumKind,
  AlbumRouteParams,
  MediaEntry,
  MediaFilter,
  MediaFilterKind
} from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';
import { EmptyStateView } from '../components/EmptyStateView';
import { MediaDataSource } from '../components/MediaDataSource';

/**
 * 相册详情：
 * - 由 getAlbums 返回的用户/系统相册 URI，或整理事件时间范围筛选媒体；
 * - Grid + LazyForEach 分页加载；
 * - 点击进入查看器，携带相邻条目（ViewerBridge）。
 */
@Entry
@Component
struct AlbumPage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;

  @State title: string = '相册';
  @State subtitle: string = '';
  @State loading: boolean = true;
  @State loadingMore: boolean = false;
  @State count: number = 0;
  @State errorMessage: string = '';
  @State columns: number = 3;

  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private dataSource: MediaDataSource = new MediaDataSource();
  private filter: MediaFilter = { kind: MediaFilterKind.ALL };
  private pageSize: number = 100;
  private pageOffset: number = 0;
  private hasMore: boolean = true;
  private knownUris: Set<string> = new Set<string>();
  private loadToken: CancelToken = new CancelToken();
  private alive: boolean = true;
  private pageShown: boolean = false;
  private invalidParams: boolean = false;
  /** 智能相册显式 URI 列表；非空时不再查询系统相册，直接按列表展示。 */
  private explicitEntries: MediaEntry[] = [];

  private updateColumns(): void {
    try {
      const widthVp = px2vp(display.getDefaultDisplaySync().width);
      this.columns = Math.max(3, Math.min(8, Math.floor(widthVp / 110)));
    } catch (e) {
      this.columns = 3;
    }
  }

  aboutToAppear(): void {
    this.alive = true;
    this.updateColumns();
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.parseParams();
    if (this.invalidParams) {
      this.loading = false;
    } else if (this.explicitEntries.length > 0) {
      this.dataSource.setItems(this.explicitEntries);
      this.count = this.explicitEntries.length;
      this.pageOffset = this.explicitEntries.length;
      this.hasMore = false;
      this.loading = false;
    } else {
      this.reload();
    }
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.loadToken.cancel();
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  onPageShow(): void {
    if (this.pageShown && !this.invalidParams && this.explicitEntries.length === 0) {
      this.reload();
    }
    this.pageShown = true;
  }

  /** 智能相册只携带 URI，列表可直接展示；查看器再按需补齐元数据。 */
  private buildExplicitEntries(params: AlbumRouteParams): MediaEntry[] {
    const entries: MediaEntry[] = [];
    if (!Array.isArray(params.uris)) {
      return entries;
    }
    const list = params.uris as string[];
    const seen: Set<string> = new Set<string>();
    for (let i = 0; i < list.length && entries.length < 5000; i++) {
      const uri = list[i];
      if (typeof uri !== 'string' || uri.length === 0 || uri.length > 4096 ||
        uri.indexOf('file://') !== 0 || seen.has(uri)) {
        continue;
      }
      seen.add(uri);
      entries.push(MediaLib.fallbackEntry(uri, '照片'));
    }
    return entries;
  }

  private isSmartOnlyKind(kind: string): boolean {
    return kind === AlbumKind.SCREENSHOT || kind === AlbumKind.DUPLICATE ||
      kind === AlbumKind.BLURRY || kind === AlbumKind.PEOPLE ||
      kind === AlbumKind.NATURE || kind === AlbumKind.NIGHT || kind === AlbumKind.FOOD;
  }

  private parseParams(): void {
    let params: AlbumRouteParams | undefined = undefined;
    try {
      params = router.getParams() as AlbumRouteParams;
    } catch (err) {
      params = undefined;
    }
    if (params === undefined || params === null) {
      this.invalidParams = true;
      this.errorMessage = '相册参数缺失';
      return;
    }
    if (typeof params.title === 'string' && params.title.length > 0 && params.title.length <= 200) {
      this.title = params.title;
    }
    const kind = typeof params.kind === 'string' ? params.kind : '';
    const explicit = this.buildExplicitEntries(params);
    if (explicit.length > 0) {
      this.explicitEntries = explicit;
      this.subtitle = params.experimental === true ? '智能相册 · 实验性' : '智能相册';
      return;
    }
    if (kind === AlbumKind.VIDEO) {
      this.filter = { kind: MediaFilterKind.VIDEOS };
      this.subtitle = '系统视频';
      return;
    }
    if (kind === AlbumKind.FAVORITE) {
      this.filter = { kind: MediaFilterKind.FAVORITE };
      this.subtitle = '收藏';
      return;
    }
    if (this.isSmartOnlyKind(kind)) {
      this.invalidParams = true;
      this.errorMessage = '智能相册没有可浏览的媒体，请重新扫描';
      return;
    }
    if (kind === AlbumKind.ALBUM) {
      const albumUri = typeof params.albumUri === 'string' ? params.albumUri : '';
      const albumType = typeof params.albumType === 'number' && Number.isFinite(params.albumType)
        ? params.albumType : -1;
      const albumSubtype = typeof params.albumSubtype === 'number' && Number.isFinite(params.albumSubtype)
        ? params.albumSubtype : -1;
      if (albumUri.length === 0 || albumUri.length > 4096 || albumType < 0 || albumSubtype < 0) {
        this.invalidParams = true;
        this.errorMessage = '相册标识无效';
        return;
      }
      this.filter = {
        kind: MediaFilterKind.ALBUM,
        albumUri: albumUri,
        albumType: albumType,
        albumSubtype: albumSubtype
      };
      this.subtitle = '系统相册服务';
    } else if (kind === AlbumKind.EVENT) {
      const startMs = typeof params.startMs === 'number' && Number.isFinite(params.startMs)
        ? params.startMs : 0;
      const endMs = typeof params.endMs === 'number' && Number.isFinite(params.endMs)
        ? params.endMs : 0;
      if (startMs <= 0 || endMs < startMs) {
        this.invalidParams = true;
        this.errorMessage = '事件时间范围无效';
        return;
      }
      this.filter = { kind: MediaFilterKind.TIME_RANGE, startMs: startMs, endMs: endMs };
      this.subtitle = '事件 · 按时间段';
    } else {
      this.filter = { kind: MediaFilterKind.ALL };
      this.subtitle = '全部媒体';
    }
  }

  private async queryPage(offset: number): Promise<MediaEntry[]> {
    if (this.lib === undefined) {
      throw new Error('媒体库尚未初始化');
    }
    return this.lib.queryPhotos(offset, this.pageSize, this.filter);
  }

  private async reload(): Promise<void> {
    if (this.explicitEntries.length > 0) {
      // 智能相册按固定 URI 列表展示，刷新时直接重建，避免退回“全部媒体”。
      this.dataSource.setItems(this.explicitEntries);
      this.count = this.explicitEntries.length;
      this.pageOffset = this.explicitEntries.length;
      this.hasMore = false;
      this.loading = false;
      this.errorMessage = '';
      return;
    }
    this.loadToken.cancel();
    const token = new CancelToken();
    this.loadToken = token;
    this.loading = true;
    this.loadingMore = false;
    this.errorMessage = '';
    this.pageOffset = 0;
    this.hasMore = true;
    this.knownUris = new Set<string>();
    try {
      const page = await this.queryPage(0);
      if (token.isCancelled() || !this.alive) {
        return;
      }
      this.dataSource.setItems(page);
      this.count = page.length;
      this.pageOffset = page.length;
      this.hasMore = page.length >= this.pageSize;
      for (let i = 0; i < page.length; i++) {
        this.knownUris.add(page[i].uri);
      }
    } catch (err) {
      this.handleError(err as Error);
    } finally {
      if (token === this.loadToken && this.alive) {
        this.loading = false;
      }
    }
  }

  private async loadMore(): Promise<void> {
    if (this.explicitEntries.length > 0 || this.loading || this.loadingMore || !this.hasMore) {
      return;
    }
    const token = this.loadToken;
    this.loadingMore = true;
    try {
      const page = await this.queryPage(this.pageOffset);
      if (token.isCancelled() || token !== this.loadToken || !this.alive) {
        return;
      }
      if (page.length === 0) {
        this.hasMore = false;
        return;
      }
      const fresh: MediaEntry[] = [];
      for (let i = 0; i < page.length; i++) {
        if (!this.knownUris.has(page[i].uri)) {
          this.knownUris.add(page[i].uri);
          fresh.push(page[i]);
        }
      }
      this.pageOffset += page.length;
      if (fresh.length === 0) {
        this.hasMore = false;
        return;
      }
      this.dataSource.append(fresh);
      this.count = this.dataSource.totalCount();
      this.hasMore = page.length >= this.pageSize;
    } catch (err) {
      if (token === this.loadToken) {
        const error = err as Error;
        if (!isCancelledError(error)) {
          Toast.show(Format.friendlyError(describeError(error)));
        }
      }
    } finally {
      if (token === this.loadToken && this.alive) {
        this.loadingMore = false;
      }
    }
  }

  private handleError(err: Error): void {
    if (isCancelledError(err)) {
      return;
    }
    const be = err as BusinessError;
    if (isPermissionDenied(be)) {
      this.errorMessage = '相册权限不可用，请返回首页重新授权';
      return;
    }
    this.errorMessage = Format.friendlyError(describeError(err));
    Logger.warn(`相册详情加载失败: ${describeError(err)}`);
  }

  private async openViewer(index: number): Promise<void> {
    const items = this.dataSource.getItems();
    if (index < 0 || index >= items.length) {
      return;
    }
    const entry = items[index];
    ViewerBridge.set(items, index);
    try {
      await router.pushUrl({
        url: 'pages/ViewerPage',
        params: { uri: entry.uri, displayName: entry.displayName }
      });
    } catch (err) {
      Logger.warn(`打开查看器失败: ${describeError(err as BusinessError)}`);
      Toast.show('打开查看器失败');
    }
  }

  // ---------------- UI ----------------

  @Builder
  TopBar() {
    Row({ space: 4 }) {
      Text('返回')
        .fontSize(13)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 12, right: 10, top: 8, bottom: 8 })
        .onClick(() => {
          router.back();
        })
      Column({ space: 1 }) {
        Text(this.title)
          .fontSize(18)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
        Text(`${this.subtitle} · ${Format.count(this.count)} 项${this.hasMore ? '（已加载）' : ''}`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
      Text('刷新')
        .fontSize(12)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 8, right: 12, top: 8, bottom: 8 })
        .onClick(() => {
          this.reload();
        })
    }
    .width('100%')
    .height(58 + this.safeTop)
    .padding({ left: 4, right: 4, top: this.safeTop })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  MediaCell(item: MediaEntry, index: number) {
    Stack() {
      if (item.isVideo) {
        Column({ space: 5 }) {
          Stack({ alignContent: Alignment.Center }) {
            Circle({ width: 34, height: 34 })
              .fill('#66000000')
              .stroke('#66FFFFFF')
              .strokeWidth(1)
            Path({ width: 9, height: 13, commands: 'M0 0 L0 13 L9 6.5 Z' })
              .fill(Theme.TEXT)
          }
          Text('视频')
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
          if (item.duration > 0) {
            Text(Format.duration(item.duration))
              .fontSize(9)
              .fontColor(Theme.TEXT)
          }
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .linearGradient({
          angle: 160,
          colors: [[Theme.SURFACE_HIGH, 0], [Theme.SURFACE, 1]]
        })
      } else {
        Image(item.uri)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Cover)
          .sourceSize({ width: 360, height: 360 })
          .alt($r('app.media.photo_placeholder'))
          .backgroundColor(Theme.SURFACE_HIGH)
          .draggable(false)
      }
    }
    .width('100%')
    .aspectRatio(1)
    .borderRadius(6)
    .clip(true)
    .backgroundColor(Theme.SURFACE)
    .onClick(() => {
      this.openViewer(index);
    })
  }

  build() {
    Column() {
      this.TopBar()

      Stack() {
        if (this.loading && this.count === 0) {
          Column({ space: 12 }) {
            LoadingProgress()
              .width(38)
              .height(38)
              .color(Theme.ACCENT_CYAN)
            Text('正在读取相册…')
              .fontSize(12)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .width('100%')
          .height('100%')
          .justifyContent(FlexAlign.Center)
        } else if (this.errorMessage.length > 0) {
          EmptyStateView({
            title: '无法打开相册',
            subtitle: this.errorMessage,
            actionLabel: this.invalidParams ? '返回' : '重试',
            onAction: () => {
              if (this.invalidParams) {
                router.back();
              } else {
                this.reload();
              }
            }
          })
        } else if (this.count === 0) {
          EmptyStateView({
            title: '没有找到媒体',
            subtitle: '该相册暂无照片，或筛选条件尚未匹配到内容。',
            actionLabel: '重新加载',
            onAction: () => {
              this.reload();
            }
          })
        } else {
          Grid() {
            LazyForEach(this.dataSource, (item: MediaEntry, index: number) => {
              GridItem() {
                this.MediaCell(item, index)
              }
            }, (item: MediaEntry): string => item.uri)
          }
          .columnsTemplate(`repeat(${this.columns}, 1fr)`)
          .columnsGap(3)
          .rowsGap(3)
          .cachedCount(12)
          .scrollBar(BarState.Off)
          .width('100%')
          .height('100%')
          .onReachEnd(() => {
            this.loadMore();
          })
        }

        if (this.loadingMore) {
          Column() {
            Row({ space: 8 }) {
              LoadingProgress()
                .width(16)
                .height(16)
                .color(Theme.ACCENT_CYAN)
              Text('加载中…')
                .fontSize(11)
                .fontColor(Theme.TEXT_SECONDARY)
            }
            .padding({ left: 14, right: 14, top: 8, bottom: 8 })
            .backgroundColor('#DD171A21')
            .borderRadius(16)
          }
          .width('100%')
          .height('100%')
          .justifyContent(FlexAlign.End)
          .padding({ bottom: 12 })
          .hitTestBehavior(HitTestMode.Transparent)
        }
      }
      .width('100%')
      .layoutWeight(1)
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}
