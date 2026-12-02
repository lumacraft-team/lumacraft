import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { router } from '@kit.ArkUI';
import display from '@ohos.display';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import { Settings } from '../common/Settings';
import { MediaEntry, MediaFilter, MediaFilterKind } from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';
import { MediaDataSource } from './MediaDataSource';

const SEARCH_PAGE_SIZE: number = 200;
const SEARCH_MAX_SCAN: number = 10000;
const SEARCH_MAX_RESULTS: number = 1000;
const MIN_SEARCH_COLUMNS: number = 2;
const MAX_SEARCH_COLUMNS: number = 8;
const SEARCH_CELL_WIDTH_VP: number = 120;

/**
 * 搜索 Tab：
 * - 只搜索本地文件名（不搜索画面语义，不请求云端）；
 * - 输入 250ms 防抖，旧查询用令牌作废；
 * - 最近搜索持久化到 Preferences，最多 8 条；
 * - 结果使用 LazyForEach 网格，点击进入查看器。
 */
@Component
export struct SearchTab {
  @Prop @Watch('onRefreshTokenChanged') refreshToken: number = 0;
  onPermissionLost: () => void = () => {};

  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;

  @State query: string = '';
  @State filterIndex: number = 0;
  @State loading: boolean = false;
  @State searched: boolean = false;
  @State resultCount: number = 0;
  @State recent: string[] = [];
  @State errorMessage: string = '';
  @State hint: string = '';
  @State columns: number = 3;

  private dataSource: MediaDataSource = new MediaDataSource();
  private lib: MediaLib | undefined = undefined;
  private alive: boolean = true;
  private searchToken: CancelToken = new CancelToken();
  private debounceTimer: number = -1;
  private rows: MediaEntry[] = [];

  private updateColumns(): void {
    try {
      const widthVp = px2vp(display.getDefaultDisplaySync().width);
      this.columns = Math.max(MIN_SEARCH_COLUMNS, Math.min(MAX_SEARCH_COLUMNS, Math.floor(widthVp / SEARCH_CELL_WIDTH_VP)));
    } catch (e) {
      this.columns = 3;
    }
  }

  private applyViewWidth(width: number): void {
    if (!Number.isFinite(width) || width <= 0) {
      return;
    }
    const next = Math.max(MIN_SEARCH_COLUMNS,
      Math.min(MAX_SEARCH_COLUMNS, Math.floor(width / SEARCH_CELL_WIDTH_VP)));
    if (next !== this.columns) {
      this.columns = next;
    }
  }

  aboutToAppear(): void {
    this.alive = true;
    this.updateColumns();
    const ctx = getContext(this) as common.UIAbilityContext;
    this.lib = new MediaLib(ctx);
    this.recent = Settings.getRecentSearches();
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.searchToken.cancel();
    if (this.debounceTimer >= 0) {
      clearTimeout(this.debounceTimer);
      this.debounceTimer = -1;
    }
    this.rows = [];
    this.dataSource.setItems([]);
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  onRefreshTokenChanged(): void {
    if (this.query.trim().length > 0) {
      this.scheduleSearch(0);
    }
    this.recent = Settings.getRecentSearches();
  }

  private currentFilter(): MediaFilter {
    if (this.filterIndex === 1) {
      return { kind: MediaFilterKind.IMAGES };
    }
    if (this.filterIndex === 2) {
      return { kind: MediaFilterKind.VIDEOS };
    }
    if (this.filterIndex === 3) {
      return { kind: MediaFilterKind.FAVORITE };
    }
    return { kind: MediaFilterKind.ALL };
  }

  private scheduleSearch(delayMs: number): void {
    if (this.debounceTimer >= 0) {
      clearTimeout(this.debounceTimer);
      this.debounceTimer = -1;
    }
    this.debounceTimer = setTimeout(() => {
      this.debounceTimer = -1;
      this.performSearch();
    }, Math.max(0, delayMs));
  }

  private onQueryChanged(value: string): void {
    this.query = value;
    if (value.trim().length === 0) {
      this.searchToken.cancel();
      this.loading = false;
      this.searched = false;
      this.resultCount = 0;
      this.rows = [];
      this.dataSource.setItems([]);
      this.errorMessage = '';
      this.hint = '';
      return;
    }
    this.scheduleSearch(250);
  }

  private async performSearch(): Promise<void> {
    const keyword = this.query.trim().toLowerCase();
    if (keyword.length === 0) {
      return;
    }
    const lib = this.lib;
    if (lib === undefined) {
      return;
    }
    this.searchToken.cancel();
    const token = new CancelToken();
    this.searchToken = token;
    this.loading = true;
    this.searched = false;
    this.errorMessage = '';
    this.hint = '';
    this.resultCount = 0;
    this.rows = [];
    this.dataSource.setItems([]);
    const filter = this.currentFilter();
    let offset = 0;
    let scanned = 0;
    const found: MediaEntry[] = [];
    try {
      while (offset < SEARCH_MAX_SCAN && found.length < SEARCH_MAX_RESULTS) {
        token.throwIfCancelled();
        const page = await lib.queryPhotos(offset, SEARCH_PAGE_SIZE, filter);
        if (token.isCancelled() || !this.alive) {
          return;
        }
        if (page.length === 0) {
          break;
        }
        for (let i = 0; i < page.length && found.length < SEARCH_MAX_RESULTS; i++) {
          if (page[i].displayName.toLowerCase().indexOf(keyword) >= 0) {
            found.push(page[i]);
          }
        }
        scanned += page.length;
        offset += page.length;
        if (page.length < SEARCH_PAGE_SIZE) {
          break;
        }
      }
      if (token.isCancelled() || !this.alive) {
        return;
      }
      this.rows = found;
      this.dataSource.setItems(found);
      this.resultCount = found.length;
      this.searched = true;
      this.hint = found.length >= SEARCH_MAX_RESULTS
        ? `仅显示前 ${SEARCH_MAX_RESULTS} 条，请缩小关键词`
        : (scanned >= SEARCH_MAX_SCAN ? `已扫描前 ${SEARCH_MAX_SCAN} 项，可缩小关键词` : '');
      Settings.addRecentSearch(this.query.trim());
      this.recent = Settings.getRecentSearches();
      this.loading = false;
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
      this.errorMessage = Format.friendlyError(describeError(error));
      this.loading = false;
      Logger.warn(`搜索失败: ${describeError(error)}`);
    }
  }

  private openViewer(index: number): void {
    if (index < 0 || index >= this.rows.length) {
      return;
    }
    const entry = this.rows[index];
    ViewerBridge.set(this.rows, index);
    router.pushUrl({
      url: 'pages/ViewerPage',
      params: { uri: entry.uri, displayName: entry.displayName }
    }).catch((err: BusinessError) => {
      Logger.warn(`搜索打开查看器失败: ${describeError(err)}`);
      Toast.show('打开查看器失败');
    });
  }

  @Builder
  FilterChip(label: string, index: number) {
    Text(label)
      .fontSize(13)
      .fontWeight(this.filterIndex === index ? FontWeight.Medium : FontWeight.Normal)
      .fontColor(this.filterIndex === index ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
      .padding({ left: 10, right: 10, top: 6, bottom: 6 })
      .onClick(() => {
        if (this.filterIndex !== index) {
          this.filterIndex = index;
          if (this.query.trim().length > 0) {
            this.scheduleSearch(0);
          }
        }
      })
  }

  @Builder
  RecentChips() {
    Column({ space: 10 }) {
      Row() {
        Text('最近搜索')
          .fontSize(15)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Blank()
        if (this.recent.length > 0) {
          Text('清空')
            .fontSize(12)
            .fontColor(Theme.ACCENT_CYAN)
            .onClick(() => {
              Settings.clearRecentSearches();
              this.recent = [];
            })
        }
      }
      .width('100%')

      if (this.recent.length === 0) {
        Text('暂无最近搜索')
          .fontSize(12)
          .fontColor(Theme.TEXT_MUTED)
      } else {
        Flex({ wrap: FlexWrap.Wrap }) {
          ForEach(this.recent, (item: string, index: number) => {
            Text(item)
              .fontSize(12)
              .fontColor(Theme.TEXT_SECONDARY)
              .backgroundColor(Theme.SURFACE_HIGH)
              .borderRadius(14)
              .padding({ left: 12, right: 12, top: 7, bottom: 7 })
              .margin({ right: 8, bottom: 8 })
              .onClick(() => {
                this.onQueryChanged(item);
                this.scheduleSearch(0);
              })
          }, (item: string, index: number): string => `recent_${index}_${item}`)
        }
        .width('100%')
      }
    }
    .width('100%')
    .padding(14)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  ResultCell(item: MediaEntry, index: number) {
    Stack() {
      if (item.isVideo) {
        Column({ space: 5 }) {
          Stack({ alignContent: Alignment.Center }) {
            Circle({ width: 28, height: 28 })
              .fill('#66000000')
            Path({ width: 8, height: 11, commands: 'M0 0 L0 11 L8 5.5 Z' })
              .fill(Theme.TEXT)
          }
          Text('视频')
            .fontSize(9)
            .fontColor(Theme.TEXT_SECONDARY)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .linearGradient({ angle: 160, colors: [[Theme.SURFACE_HIGH, 0], [Theme.SURFACE, 1]] })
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
    .onClick(() => {
      this.openViewer(index);
    })
  }

  build() {
    Column() {
      Column({ space: 10 }) {
        Row() {
          Column({ space: 2 }) {
            Text('搜索')
              .fontSize(24)
              .fontWeight(FontWeight.Bold)
              .fontColor(Theme.TEXT)
            Text('本地文件名搜索 · 不上传画面')
              .fontSize(11)
              .fontColor(Theme.TEXT_MUTED)
          }
          .alignItems(HorizontalAlign.Start)
          Blank()
        }
        .width('100%')

        Search({ value: this.query, placeholder: '搜索文件名…' })
          .width('100%')
          .height(48)
          .backgroundColor(Theme.SURFACE_HIGH)
          .placeholderColor(Theme.TEXT_MUTED)
          .fontColor(Theme.TEXT)
          .onChange((value: string) => {
            this.onQueryChanged(value);
          })
          .onSubmit((value: string) => {
            this.onQueryChanged(value);
            this.scheduleSearch(0);
          })

        Row({ space: 8 }) {
          this.FilterChip('全部', 0)
          this.FilterChip('图片', 1)
          this.FilterChip('视频', 2)
          this.FilterChip('收藏', 3)
        }
        .width('100%')
      }
      .width('100%')
      .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: this.safeTop + 10, bottom: 10 })

      Stack() {
        if (this.query.trim().length === 0) {
          Column({ space: 14 }) {
            this.RecentChips()
            Text('输入文件名关键词开始搜索；首版不搜索画面语义、不读取云端索引。')
              .fontSize(11)
              .fontColor(Theme.TEXT_MUTED)
              .lineHeight(17)
              .width('100%')
          }
          .width('100%')
          .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
        } else if (this.loading) {
          Column({ space: 12 }) {
            LoadingProgress()
              .width(34)
              .height(34)
              .color(Theme.ACCENT_CYAN)
            Text('正在搜索本地媒体…')
              .fontSize(12)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .width('100%')
          .height('100%')
          .justifyContent(FlexAlign.Center)
        } else if (this.errorMessage.length > 0) {
          Column({ space: 12 }) {
            Text('搜索失败')
              .fontSize(16)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.TEXT)
            Text(this.errorMessage)
              .fontSize(12)
              .fontColor(Theme.TEXT_SECONDARY)
              .textAlign(TextAlign.Center)
            Button('重试')
              .type(ButtonType.Capsule)
              .fontSize(13)
              .fontColor(Theme.ON_ACCENT)
              .backgroundColor(Theme.ACCENT_CYAN)
              .height(36)
              .onClick(() => {
                this.performSearch();
              })
          }
          .width('100%')
          .height('100%')
          .justifyContent(FlexAlign.Center)
          .padding(24)
        } else if (this.searched && this.resultCount === 0) {
          Column({ space: 10 }) {
            Text('没有匹配的照片')
              .fontSize(16)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.TEXT)
            Text('换个关键词或筛选条件试试。当前搜索范围为文件名；相册名与用户标签为后续增强。')
              .fontSize(12)
              .fontColor(Theme.TEXT_SECONDARY)
              .textAlign(TextAlign.Center)
              .lineHeight(18)
          }
          .width('100%')
          .height('100%')
          .justifyContent(FlexAlign.Center)
          .padding(24)
        } else {
          Column({ space: 6 }) {
            Row() {
              Text(`结果 ${Format.count(this.resultCount)} 项`)
                .fontSize(12)
                .fontColor(Theme.TEXT_SECONDARY)
              Blank()
              Text('本地搜索')
                .fontSize(10)
                .fontColor(Theme.TEXT_MUTED)
            }
            .width('100%')
            .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, bottom: 4 })

            if (this.hint.length > 0) {
              Text(this.hint)
                .fontSize(10)
                .fontColor(Theme.WARNING)
                .width('100%')
                .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
            }

            Grid() {
              LazyForEach(this.dataSource, (item: MediaEntry, index: number) => {
                GridItem() {
                  this.ResultCell(item, index)
                }
              }, (item: MediaEntry): string => item.uri)
            }
            .columnsTemplate(`repeat(${this.columns}, 1fr)`)
            .columnsGap(3)
            .rowsGap(3)
            .cachedCount(18)
            .scrollBar(BarState.Off)
            .width('100%')
            .layoutWeight(1)
          }
          .width('100%')
          .height('100%')
        }
      }
      .width('100%')
      .layoutWeight(1)
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
    .onAreaChange((oldValue: Area, newValue: Area) => {
      if (typeof newValue.width === 'number' && newValue.width > 0) {
        this.applyViewWidth(newValue.width);
      }
    })
  }
}
