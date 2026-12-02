import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { router } from '@kit.ArkUI';
import display from '@ohos.display';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import { SelectionBridge } from '../common/SelectionBridge';
import { Settings } from '../common/Settings';
import { MediaEntry, MediaFilter, MediaFilterKind } from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';
import { EmptyStateView } from './EmptyStateView';

const MIN_PHOTO_COLUMNS: number = 2;
const MAX_PHOTO_COLUMNS: number = 8;
/** 以 vp 为单位的目标单元格宽度，与 Android GridColumns.photos 对齐。 */
const PHOTO_CELL_WIDTH_VP: number = 120;
const DAY_MS: number = 24 * 60 * 60 * 1000;
const WEEK_LABELS: string[] = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];

/**
 * 时间线行：日期头（跨整行）或媒体单元格。
 * 与 Android TimelineAdapter 的 Header/Media 两种 view type 对应。
 */
interface TimelineRowModel {
  isHeader: boolean;
  key: string;
  dayStart: number;
  title: string;
  /** 日期头展示当天已加载数量；媒体行为 0。 */
  count: number;
  entry: MediaEntry | null;
  /** 媒体在 items 中的索引，用于打开查看器；日期头为 -1。 */
  mediaIndex: number;
}

const EMPTY_TIMELINE_ROW: TimelineRowModel = {
  isHeader: true,
  key: 'timeline-empty',
  dayStart: 0,
  title: '',
  count: 0,
  entry: null,
  mediaIndex: -1
};

/** 时间线数据源：日期头与媒体行混合，保持 LazyForEach 虚拟化与稳定 key。 */
class TimelineDataSource implements IDataSource {
  private rows: TimelineRowModel[] = [];
  private listeners: DataChangeListener[] = [];

  totalCount(): number {
    return this.rows.length;
  }

  getData(index: number): Object {
    if (index < 0 || index >= this.rows.length) {
      return EMPTY_TIMELINE_ROW;
    }
    return this.rows[index];
  }

  setRows(rows: TimelineRowModel[]): void {
    this.rows = rows.slice(0);
    this.listeners.forEach((listener: DataChangeListener) => {
      listener.onDataReloaded();
    });
  }

  appendRows(rows: TimelineRowModel[]): void {
    if (rows.length === 0) {
      return;
    }
    const start = this.rows.length;
    for (let i = 0; i < rows.length; i++) {
      this.rows.push(rows[i]);
    }
    this.listeners.forEach((listener: DataChangeListener) => {
      for (let i = 0; i < rows.length; i++) {
        listener.onDataAdd(start + i);
      }
    });
  }

  notifyRowChanged(index: number): void {
    if (index < 0 || index >= this.rows.length) {
      return;
    }
    this.listeners.forEach((listener: DataChangeListener) => {
      listener.onDataChange(index);
    });
  }

  registerDataChangeListener(listener: DataChangeListener): void {
    if (this.listeners.indexOf(listener) < 0) {
      this.listeners.push(listener);
    }
  }

  unregisterDataChangeListener(listener: DataChangeListener): void {
    const index = this.listeners.indexOf(listener);
    if (index >= 0) {
      this.listeners.splice(index, 1);
    }
  }
}

/**
 * 照片 Tab：
 * - Grid + LazyForEach 虚拟化渲染，分页 100，滚动到底自动加载；
 * - 长按进入多选，批量删除走系统确认（deleteAssets）；
 * - 点击打开 ViewerPage，并通过 ViewerBridge 携带相邻条目实现滑动切换。
 */
@Component
export struct PhotoTab {
  @Prop @Watch('onRefreshTokenChanged') refreshToken: number = 0;
  @Prop @Watch('onSelectionResetTokenChanged') selectionResetToken: number = 0;
  onMediaChanged: () => void = () => {};
  onPermissionLost: () => void = () => {};
  onSelectionModeChange: (active: boolean) => void = () => {};

  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;
  @StorageProp('gridColumns') @Watch('onGridColumnsChanged') gridColumns: number = 0;

  @State entriesCount: number = 0;
  @State loading: boolean = false;
  @State loadingMore: boolean = false;
  @State deleting: boolean = false;
  @State errorMessage: string = '';
  @State filterIndex: number = 0;
  @State selectionMode: boolean = false;
  @State selectedUris: string[] = [];
  @State columns: number = 3;
  /** 滚动时吸顶显示当前日期；完全回到顶部时清空。 */
  @State stickyTitle: string = '';

  private timelineSource: TimelineDataSource = new TimelineDataSource();
  private firstVisibleRow: number = 0;
  private gridScroller: Scroller = new Scroller();
  private rows: TimelineRowModel[] = [];
  private items: MediaEntry[] = [];
  private gridOptions: GridLayoutOptions = {
    regularSize: [1, 1],
    irregularIndexes: [],
    onGetIrregularSizeByIndex: (index: number): [number, number] => {
      return [1, this.columns];
    }
  };
  private autoColumns: number = 3;
  private lastViewWidth: number = 0;
  private lib: MediaLib | undefined = undefined;
  private pageSize: number = 100;
  private pageOffset: number = 0;
  private hasMore: boolean = true;
  private knownUris: Set<string> = new Set<string>();
  private loadToken: CancelToken = new CancelToken();
  private alive: boolean = true;
  private lastLongPressAt: number = 0;

  aboutToAppear(): void {
    this.alive = true;
    this.columns = this.resolveInitialColumns();
    this.autoColumns = this.columns;
    this.refreshGridOptions();
    const context = getContext(this) as common.UIAbilityContext;
    this.lib = new MediaLib(context);
    this.reload();
  }

  // ---------------- 时间线分组与列数 ----------------

  /** 手动列数优先（设置持久化），否则按可用宽度自动计算 2–8 列。 */
  private resolveInitialColumns(): number {
    if (this.gridColumns >= MIN_PHOTO_COLUMNS && this.gridColumns <= MAX_PHOTO_COLUMNS) {
      return this.gridColumns;
    }
    try {
      const widthVp = px2vp(display.getDefaultDisplaySync().width) - this.safeLeft - this.safeRight;
      return this.computeAutoColumns(widthVp);
    } catch (err) {
      return this.computeAutoColumns(360);
    }
  }

  private computeAutoColumns(widthVp: number): number {
    const safeWidth = Number.isFinite(widthVp) && widthVp > 0 ? widthVp : 360;
    const columns = Math.floor(safeWidth / PHOTO_CELL_WIDTH_VP);
    return Math.max(MIN_PHOTO_COLUMNS, Math.min(MAX_PHOTO_COLUMNS, columns));
  }

  private applyViewWidth(widthVp: number): void {
    if (!Number.isFinite(widthVp) || widthVp <= 0) {
      return;
    }
    this.lastViewWidth = widthVp;
    this.autoColumns = this.computeAutoColumns(widthVp);
    if (this.gridColumns >= MIN_PHOTO_COLUMNS && this.gridColumns <= MAX_PHOTO_COLUMNS) {
      this.columns = this.gridColumns;
    } else {
      this.columns = this.autoColumns;
    }
    this.refreshGridOptions();
  }

  private refreshGridOptions(): void {
    const irregular: number[] = [];
    for (let i = 0; i < this.rows.length; i++) {
      if (this.rows[i].isHeader) {
        irregular.push(i);
      }
    }
    this.gridOptions = {
      regularSize: [1, 1],
      irregularIndexes: irregular,
      onGetIrregularSizeByIndex: (index: number): [number, number] => {
        return [1, this.columns];
      }
    };
  }

  private entryTimeMs(entry: MediaEntry): number {
    if (Number.isFinite(entry.dateAdded) && entry.dateAdded > 0) {
      return entry.dateAdded;
    }
    if (entry.dateModified !== undefined && Number.isFinite(entry.dateModified) && entry.dateModified > 0) {
      return entry.dateModified;
    }
    return 0;
  }

  private dayStart(ms: number): number {
    if (!Number.isFinite(ms) || ms <= 0) {
      return 0;
    }
    try {
      const date = new Date(ms);
      date.setHours(0, 0, 0, 0);
      return date.getTime();
    } catch (err) {
      return 0;
    }
  }

  /** 日期头文案：今天/昨天/yyyy年M月d日 · 周X，与 Android Formatters.dayTitle 对齐。 */
  private dayTitle(dayStartMs: number): string {
    if (dayStartMs <= 0) {
      return '未知日期';
    }
    try {
      const now = new Date();
      const todayStart = new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime();
      const yesterdayStart = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1).getTime();
      if (dayStartMs === todayStart) {
        return '今天';
      }
      if (dayStartMs === yesterdayStart) {
        return '昨天';
      }
      const date = new Date(dayStartMs);
      const week = date.getDay() >= 0 && date.getDay() <= 6 ? WEEK_LABELS[date.getDay()] : '';
      return `${date.getFullYear()}年${date.getMonth() + 1}月${date.getDate()}日 · ${week}`;
    } catch (err) {
      return '未知日期';
    }
  }

  // ---------------- 吸顶日期标题 ----------------

  private resetStickyHeader(): void {
    this.firstVisibleRow = 0;
    if (this.stickyTitle.length > 0) {
      this.stickyTitle = '';
    }
  }

  /**
   * 用 Grid 的首个可见行号回溯最近的日期头；滚动偏移为 0（回到顶部）时隐藏。
   * 覆盖层不拦截触摸，列表本身仍可正常点按。
   */
  private updateStickyDate(firstIndex: number): void {
    const safeFirst = Number.isFinite(firstIndex) ? Math.floor(firstIndex) : 0;
    this.firstVisibleRow = Math.max(0, safeFirst);
    let offset = 0;
    try {
      offset = this.gridScroller.currentOffset().yOffset;
    } catch (err) {
      offset = 0;
    }
    if (!Number.isFinite(offset) || offset <= 0.5 || this.rows.length === 0) {
      if (this.stickyTitle.length > 0) {
        this.stickyTitle = '';
      }
      return;
    }
    let index = Math.min(this.firstVisibleRow, this.rows.length - 1);
    while (index >= 0 && !this.rows[index].isHeader) {
      index--;
    }
    const title = index >= 0 ? this.rows[index].title : '';
    if (title !== this.stickyTitle) {
      this.stickyTitle = title;
    }
  }

  /** 由 items 全量重建时间线（刷新/乱序兜底）。 */
  private rebuildTimeline(): void {
    const rows: TimelineRowModel[] = [];
    let currentHeader: TimelineRowModel | null = null;
    let currentDay = Number.NaN;
    for (let i = 0; i < this.items.length; i++) {
      const entry = this.items[i];
      const day = this.dayStart(this.entryTimeMs(entry));
      if (currentHeader === null || day !== currentDay) {
        currentHeader = {
          isHeader: true,
          key: `day:${day}:${entry.uri}`,
          dayStart: day,
          title: this.dayTitle(day),
          count: 0,
          entry: null,
          mediaIndex: -1
        };
        rows.push(currentHeader);
        currentDay = day;
      }
      currentHeader.count++;
      const mediaRow: TimelineRowModel = {
        isHeader: false,
        key: `media:${entry.uri}`,
        dayStart: day,
        title: '',
        count: 0,
        entry: entry,
        mediaIndex: i
      };
      rows.push(mediaRow);
    }
    this.rows = rows;
    this.refreshGridOptions();
    this.timelineSource.setRows(rows);
  }

  /**
   * 追加一页条目：沿用最后一个日期头或新建日期头，只对新增行通知 LazyForEach。
   * 若新页出现比当前最后日期更新/乱序的数据，回退为全量重建，保证分组顺序正确。
   */
  private appendTimelineEntries(fresh: MediaEntry[]): void {
    if (fresh.length === 0) {
      return;
    }
    let lastHeader: TimelineRowModel | null = null;
    let lastHeaderIndex = -1;
    for (let i = this.rows.length - 1; i >= 0; i--) {
      if (this.rows[i].isHeader) {
        lastHeader = this.rows[i];
        lastHeaderIndex = i;
        break;
      }
    }
    const firstDay = this.dayStart(this.entryTimeMs(fresh[0]));
    // 页内/跨页日期必须非递增；出现乱序或更新的条目时全量重建，避免重复日期头。
    let previousDay = lastHeader !== null ? lastHeader.dayStart : Number.NaN;
    let outOfOrder = lastHeader !== null && firstDay > previousDay;
    for (let i = 0; !outOfOrder && i < fresh.length; i++) {
      const day = this.dayStart(this.entryTimeMs(fresh[i]));
      if (Number.isFinite(previousDay) && day > previousDay) {
        outOfOrder = true;
      }
      previousDay = day;
    }
    if (outOfOrder) {
      for (let i = 0; i < fresh.length; i++) {
        this.items.push(fresh[i]);
      }
      this.rebuildTimeline();
      return;
    }

    const newRows: TimelineRowModel[] = [];
    let header = lastHeader;
    let headerIndex = lastHeaderIndex;
    let changedExistingHeader = -1;
    for (let i = 0; i < fresh.length; i++) {
      const entry = fresh[i];
      const day = this.dayStart(this.entryTimeMs(entry));
      if (header === null || day !== header.dayStart) {
        header = {
          isHeader: true,
          key: `day:${day}:${entry.uri}`,
          dayStart: day,
          title: this.dayTitle(day),
          count: 0,
          entry: null,
          mediaIndex: -1
        };
        headerIndex = this.rows.length;
        this.rows.push(header);
        newRows.push(header);
      } else {
        changedExistingHeader = headerIndex;
      }
      header.count++;
      const mediaRow: TimelineRowModel = {
        isHeader: false,
        key: `media:${entry.uri}`,
        dayStart: day,
        title: '',
        count: 0,
        entry: entry,
        mediaIndex: this.items.length
      };
      this.items.push(entry);
      this.rows.push(mediaRow);
      newRows.push(mediaRow);
    }
    this.refreshGridOptions();
    this.timelineSource.appendRows(newRows);
    if (changedExistingHeader >= 0) {
      this.timelineSource.notifyRowChanged(changedExistingHeader);
    }
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.loadToken.cancel();
    if (this.selectionMode) {
      this.selectionMode = false;
      this.selectedUris = [];
      this.onSelectionModeChange(false);
    }
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  onRefreshTokenChanged(): void {
    if (this.lib !== undefined) {
      this.reload();
    }
  }

  onSelectionResetTokenChanged(): void {
    if (this.selectionMode) {
      this.exitSelection();
    }
  }

  onGridColumnsChanged(): void {
    if (this.gridColumns >= MIN_PHOTO_COLUMNS && this.gridColumns <= MAX_PHOTO_COLUMNS) {
      this.columns = this.gridColumns;
    } else if (this.gridColumns === 0) {
      this.columns = this.autoColumns > 0 ? this.autoColumns : this.computeAutoColumns(this.lastViewWidth);
    }
    this.refreshGridOptions();
  }

  private setSelectionMode(active: boolean): void {
    if (this.selectionMode === active) {
      return;
    }
    this.selectionMode = active;
    if (!active) {
      this.selectedUris = [];
    }
    this.onSelectionModeChange(active);
  }

  // ---------------- 数据加载 ----------------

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

  private async queryPage(offset: number): Promise<MediaEntry[]> {
    if (this.lib === undefined) {
      throw new Error('媒体库尚未初始化');
    }
    return this.lib.queryPhotos(offset, this.pageSize, this.currentFilter());
  }

  private async reload(): Promise<void> {
    this.loadToken.cancel();
    const token = new CancelToken();
    this.loadToken = token;
    this.loading = true;
    this.loadingMore = false;
    this.errorMessage = '';
    this.pageOffset = 0;
    this.hasMore = true;
    this.knownUris = new Set<string>();
    this.items = [];
    this.rows = [];
    this.entriesCount = 0;
    this.resetStickyHeader();
    this.refreshGridOptions();
    this.timelineSource.setRows([]);
    this.setSelectionMode(false);
    try {
      const page = await this.queryPage(0);
      if (token.isCancelled() || !this.alive) {
        return;
      }
      this.items = [];
      for (let i = 0; i < page.length; i++) {
        if (!this.knownUris.has(page[i].uri)) {
          this.knownUris.add(page[i].uri);
          this.items.push(page[i]);
        }
      }
      this.rebuildTimeline();
      this.entriesCount = this.items.length;
      this.pageOffset = page.length;
      this.hasMore = page.length >= this.pageSize;
    } catch (err) {
      this.handleLoadError(err as Error);
    } finally {
      if (this.loadToken === token && this.alive) {
        this.loading = false;
      }
    }
  }

  private async loadMore(): Promise<void> {
    if (this.loading || this.loadingMore || !this.hasMore) {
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
        // 系统分页异常或相册在翻页期间变化，停止继续请求，避免死循环
        this.hasMore = false;
        return;
      }
      this.appendTimelineEntries(fresh);
      this.entriesCount = this.items.length;
      this.hasMore = page.length >= this.pageSize;
    } catch (err) {
      if (token === this.loadToken) {
        const error = err as Error;
        if (!isCancelledError(error)) {
          const be = error as BusinessError;
          if (isPermissionDenied(be)) {
            this.onPermissionLost();
          } else {
            Toast.show(Format.friendlyError(describeError(error)));
          }
        }
      }
    } finally {
      if (token === this.loadToken && this.alive) {
        this.loadingMore = false;
      }
    }
  }

  private handleLoadError(err: Error): void {
    if (isCancelledError(err)) {
      return;
    }
    const be = err as BusinessError;
    if (isPermissionDenied(be)) {
      this.onPermissionLost();
      return;
    }
    this.errorMessage = Format.friendlyError(describeError(err));
    Logger.warn(`照片加载失败: ${describeError(err)}`);
  }

  // ---------------- 交互 ----------------

  private isSelected(uri: string): boolean {
    return this.selectedUris.indexOf(uri) >= 0;
  }

  private toggleSelection(uri: string): void {
    const next: string[] = [];
    let removed = false;
    for (let i = 0; i < this.selectedUris.length; i++) {
      if (this.selectedUris[i] === uri) {
        removed = true;
      } else {
        next.push(this.selectedUris[i]);
      }
    }
    if (!removed) {
      next.push(uri);
    }
    this.selectedUris = next;
  }

  private selectAllOrClear(): void {
    const items = this.items;
    if (items.length === 0) {
      return;
    }
    if (this.selectedUris.length >= items.length) {
      this.selectedUris = [];
      return;
    }
    const all: string[] = [];
    for (let i = 0; i < items.length && all.length < 300; i++) {
      all.push(items[i].uri);
    }
    this.selectedUris = all;
    if (items.length > all.length) {
      Toast.show('一次最多选择 300 项，已选择前 300 项');
    }
  }

  private exitSelection(): void {
    this.setSelectionMode(false);
  }

  private selectedEntries(): MediaEntry[] {
    const items = this.items;
    const selected: MediaEntry[] = [];
    for (let i = 0; i < items.length; i++) {
      if (this.isSelected(items[i].uri)) {
        selected.push(items[i]);
      }
    }
    return selected;
  }

  private openCompare(): void {
    const selected = this.selectedEntries();
    if (selected.length !== 2 && selected.length !== 4) {
      Toast.show('请选择 2 张或 4 张进行对比');
      return;
    }
    for (let i = 0; i < selected.length; i++) {
      if (selected[i].isVideo) {
        Toast.show('对比页仅支持图片');
        return;
      }
    }
    SelectionBridge.set(selected);
    router.pushUrl({ url: 'pages/ComparePage' }).catch((err: BusinessError) => {
      Logger.warn(`打开对比页失败: ${describeError(err)}`);
      Toast.show('打开对比页失败');
    });
  }

  private openBatch(): void {
    const selected = this.selectedEntries();
    const images: MediaEntry[] = [];
    let skippedVideo = false;
    for (let i = 0; i < selected.length; i++) {
      if (selected[i].isVideo) {
        skippedVideo = true;
      } else if (images.length < 300) {
        images.push(selected[i]);
      }
    }
    if (images.length === 0) {
      Toast.show('批量导出仅支持图片');
      return;
    }
    if (skippedVideo) {
      Toast.show('已忽略视频，批量导出仅处理图片');
    }
    SelectionBridge.set(images);
    router.pushUrl({ url: 'pages/BatchPage' }).catch((err: BusinessError) => {
      Logger.warn(`打开批量导出失败: ${describeError(err)}`);
      Toast.show('打开批量导出失败');
    });
  }

  private changeFilter(index: number): void {
    if (this.filterIndex === index) {
      return;
    }
    this.filterIndex = index;
    this.exitSelection();
    this.reload();
  }

  private confirmDelete(): void {
    if (this.selectedUris.length === 0 || this.deleting) {
      return;
    }
    const count = this.selectedUris.length;
    AlertDialog.show({
      title: '删除选中项',
      message: `将删除 ${count} 项并移入系统回收站。是否继续？`,
      autoCancel: true,
      alignment: DialogAlignment.Center,
      primaryButton: {
        value: '取消',
        fontColor: Theme.TEXT_SECONDARY,
        action: () => {
        }
      },
      secondaryButton: {
        value: '删除',
        fontColor: Theme.DANGER,
        action: () => {
          this.performDelete();
        }
      }
    });
  }

  private async performDelete(): Promise<void> {
    const lib = this.lib;
    if (lib === undefined || this.deleting) {
      return;
    }
    const uris = this.selectedUris.slice(0);
    if (uris.length === 0) {
      return;
    }
    this.deleting = true;
    try {
      const result = await lib.deleteAssets(uris);
      if (!this.alive) {
        return;
      }
      Toast.show(result.message);
      if (result.success) {
        this.exitSelection();
        this.onMediaChanged();
        await this.reload();
      }
    } catch (err) {
      const error = err as Error;
      Toast.show(Format.friendlyError(describeError(error)));
      Logger.error(`批量删除异常: ${describeError(error)}`);
    } finally {
      if (this.alive) {
        this.deleting = false;
      }
    }
  }

  private async openViewer(index: number): Promise<void> {
    const items = this.items;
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
      const error = err as BusinessError;
      Logger.warn(`打开查看器失败: ${describeError(error)}`);
      Toast.show('打开查看器失败');
    }
  }

  // ---------------- UI ----------------

  @Builder
  Header() {
    Row() {
      Column({ space: 2 }) {
        Text(this.selectionMode ? `已选 ${this.selectedUris.length} 项` : '照片')
          .fontSize(24)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
        Text(this.selectionMode ? '点击缩略图继续选择' : `${Format.count(this.entriesCount)} 项 · 本地整理`)
          .fontSize(12)
          .fontColor(Theme.TEXT_SECONDARY)
      }
      .alignItems(HorizontalAlign.Start)

      Blank()

      if (this.selectionMode) {
        Text(this.selectedUris.length >= this.entriesCount && this.entriesCount > 0 ? '取消全选' : '全选')
          .fontSize(13)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ left: 10, right: 10, top: 6, bottom: 6 })
          .onClick(() => {
            this.selectAllOrClear();
          })
        Text('取消')
          .fontSize(13)
          .fontColor(Theme.TEXT_SECONDARY)
          .padding({ left: 10, right: 4, top: 6, bottom: 6 })
          .onClick(() => {
            this.exitSelection();
          })
      } else if (this.entriesCount > 0) {
        Text('选择')
          .fontSize(13)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ left: 10, right: 4, top: 6, bottom: 6 })
          .onClick(() => {
            this.setSelectionMode(true);
          })
      }
    }
    .width('100%')
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: this.safeTop + 10, bottom: 8 })
  }

  @Builder
  FilterChip(label: string, index: number) {
    Text(label)
      .fontSize(13)
      .fontWeight(this.filterIndex === index ? FontWeight.Medium : FontWeight.Normal)
      .fontColor(this.filterIndex === index ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
      .padding({ left: 10, right: 10, top: 6, bottom: 6 })
      .onClick(() => {
        this.changeFilter(index);
      })
  }

  @Builder
  FilterBar() {
    Row({ space: 8 }) {
      this.FilterChip('全部', 0)
      this.FilterChip('照片', 1)
      this.FilterChip('视频', 2)
      this.FilterChip('收藏', 3)
      Blank()
      Text('刷新')
        .fontSize(12)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 10, right: 4, top: 6, bottom: 6 })
        .onClick(() => {
          this.reload();
        })
    }
    .width('100%')
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, bottom: 8 })
  }

  @Builder
  DateHeader(row: TimelineRowModel) {
    Row() {
      Text(row.title)
        .fontSize(16)
        .fontWeight(FontWeight.Bold)
        .fontColor(Theme.TEXT)
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
        .layoutWeight(1)
      Text(`${Format.count(row.count)} 项`)
        .fontSize(11)
        .fontColor(Theme.TEXT_MUTED)
        .margin({ left: 8 })
    }
    .width('100%')
    .height(48)
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
    .alignItems(VerticalAlign.Bottom)
  }

  /** 滚动中吸顶的日期标题；隐藏于列表顶部，带内边距且不拦截触摸。 */
  @Builder
  StickyHeader() {
    Column() {
      Row() {
        Text(this.stickyTitle)
          .fontSize(14)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .layoutWeight(1)
      }
      .width('100%')
      .height(38)
      .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })

      Row()
        .width('100%')
        .height(1)
        .backgroundColor(Theme.BORDER)
    }
    .width('100%')
    .backgroundColor(Theme.BG)
    .position({ x: 0, y: 0 })
    .hitTestBehavior(HitTestMode.None)
  }

  @Builder
  TimelineCell(row: TimelineRowModel) {
    if (row.isHeader) {
      this.DateHeader(row)
    } else if (row.entry !== null) {
      this.PhotoCell(row.entry, row.mediaIndex)
    }
  }

  @Builder
  PhotoCell(item: MediaEntry, index: number) {
    Stack() {
      if (item.isVideo) {
        Column({ space: 6 }) {
          Stack({ alignContent: Alignment.Center }) {
            Circle({ width: 36, height: 36 })
              .fill('#66000000')
              .stroke('#66FFFFFF')
              .strokeWidth(1)
            Path({ width: 10, height: 14, commands: 'M0 0 L0 14 L10 7 Z' })
              .fill(Theme.TEXT)
          }
          Text('视频')
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
          if (item.duration > 0) {
            Text(Format.duration(item.duration))
              .fontSize(10)
              .fontColor(Theme.TEXT)
          }
        }
        .justifyContent(FlexAlign.Center)
        .width('100%')
        .height('100%')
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

      if (this.selectionMode) {
        Stack({ alignContent: Alignment.TopEnd }) {
          Stack({ alignContent: Alignment.Center }) {
            Circle({ width: 22, height: 22 })
              .fill(this.isSelected(item.uri) ? Theme.ACCENT_CYAN : '#66000000')
              .stroke('#FFFFFF')
              .strokeWidth(1)
            if (this.isSelected(item.uri)) {
              Text('✓')
                .fontSize(12)
                .fontWeight(FontWeight.Bold)
                .fontColor(Theme.ON_ACCENT)
            }
          }
        }
        .width('100%')
        .height('100%')
        .padding(6)
        .hitTestBehavior(HitTestMode.Transparent)
      }
    }
    .width('100%')
    .aspectRatio(1)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(6)
    .clip(true)
    .border(this.isSelected(item.uri) ?
      { width: 2, color: Theme.ACCENT_CYAN } : { width: 0, color: Theme.SURFACE })
    .onClick(() => {
      // 长按进入多选后，部分设备仍会补发一次 click，这里 500ms 内忽略
      if (Date.now() - this.lastLongPressAt < 500) {
        return;
      }
      if (this.selectionMode) {
        this.toggleSelection(item.uri);
      } else {
        this.openViewer(index);
      }
    })
    .gesture(LongPressGesture({ repeat: false, duration: 380 })
      .onAction(() => {
        this.lastLongPressAt = Date.now();
        if (!this.selectionMode) {
          this.setSelectionMode(true);
          this.selectedUris = [item.uri];
        }
      }))
  }

  @Builder
  LoadingState() {
    Column({ space: 12 }) {
      LoadingProgress()
        .width(38)
        .height(38)
        .color(Theme.ACCENT_CYAN)
      Text('正在读取媒体库…')
        .fontSize(13)
        .fontColor(Theme.TEXT_SECONDARY)
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
  }

  @Builder
  ErrorState() {
    Column({ space: 14 }) {
      Text('照片加载失败')
        .fontSize(16)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
      Text(this.errorMessage)
        .fontSize(12)
        .fontColor(Theme.TEXT_SECONDARY)
        .textAlign(TextAlign.Center)
        .lineHeight(18)
      Button('重试')
        .type(ButtonType.Capsule)
        .fontSize(14)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .height(38)
        .onClick(() => {
          this.reload();
        })
    }
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
    .padding(24)
  }

  @Builder
  SelectionBar() {
    Column() {
      Row({ space: 8 }) {
        Column({ space: 2 }) {
          Text(`已选 ${this.selectedUris.length} 项`)
            .fontSize(13)
            .fontColor(Theme.TEXT)
          Text(this.deleting ? '正在删除…' : '对比 2/4 张 · 批量仅图片')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
        }
        .alignItems(HorizontalAlign.Start)

        Blank()

        Text('对比')
          .fontSize(12)
          .fontColor(this.selectedUris.length === 2 || this.selectedUris.length === 4
            ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
          .padding({ left: 10, right: 10, top: 8, bottom: 8 })
          .onClick(() => {
            if (!this.deleting) {
              this.openCompare();
            }
          })
        Text('批量')
          .fontSize(12)
          .fontColor(this.selectedUris.length > 0 ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
          .padding({ left: 10, right: 10, top: 8, bottom: 8 })
          .onClick(() => {
            if (!this.deleting) {
              this.openBatch();
            }
          })
        Text(this.deleting ? '删除中…' : '删除')
          .fontSize(13)
          .fontWeight(FontWeight.Medium)
          .fontColor(this.selectedUris.length > 0 && !this.deleting ? Theme.DANGER : Theme.TEXT_MUTED)
          .padding({ left: 14, right: 14, top: 8, bottom: 8 })
          .backgroundColor(Theme.SURFACE_HIGH)
          .borderRadius(18)
          .onClick(() => {
            if (!this.deleting) {
              this.confirmDelete();
            }
          })
      }
      .width('100%')
      .height(64)
      .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
    }
    .width('100%')
    .padding({ bottom: this.safeBottom })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  build() {
    Column() {
      this.Header()
      this.FilterBar()

      Stack() {
        if (this.loading && this.entriesCount === 0) {
          this.LoadingState()
        } else if (this.errorMessage.length > 0) {
          this.ErrorState()
        } else if (this.entriesCount === 0) {
          EmptyStateView({
            title: this.filterIndex === 3 ? '暂无收藏' : (this.filterIndex === 2 ? '暂无视频' : (this.filterIndex === 1 ? '暂无照片' : '相册为空')),
            subtitle: '用 LumaCamera 拍摄，或把照片导入系统相册后会显示在这里。',
            actionLabel: '重新加载',
            onAction: () => {
              this.reload();
            }
          })
        } else {
          Grid(this.gridScroller, this.gridOptions) {
            LazyForEach(this.timelineSource, (row: TimelineRowModel) => {
              GridItem() {
                this.TimelineCell(row)
              }
            }, (row: TimelineRowModel): string => row.key)
          }
          .columnsTemplate(`repeat(${this.columns}, 1fr)`)
          .columnsGap(3)
          .rowsGap(3)
          .cachedCount(18)
          .scrollBar(BarState.Off)
          .width('100%')
          .height('100%')
          .onReachEnd(() => {
            this.loadMore();
          })
          .onScrollIndex((first: number, _last: number) => {
            this.updateStickyDate(first);
          })
          .onDidScroll((_scrollOffset: number, _scrollState: ScrollState) => {
            this.updateStickyDate(this.firstVisibleRow);
          })
          .onScrollStop(() => {
            this.updateStickyDate(this.firstVisibleRow);
          })
          .onReachStart(() => {
            this.resetStickyHeader();
          })
          .gesture(
            PinchGesture({ fingers: 2 })
              .onActionEnd((event: GestureEvent) => {
                let next = this.columns;
                if (event.scale > 1.12 && this.columns > MIN_PHOTO_COLUMNS) {
                  next = this.columns - 1;
                } else if (event.scale < 0.88 && this.columns < MAX_PHOTO_COLUMNS) {
                  next = this.columns + 1;
                }
                if (next !== this.columns) {
                  this.columns = next;
                  this.refreshGridOptions();
                  // Settings 的持久化范围是 0..5；6–8 列仅本次会话生效，重启后按屏幕宽度自适应。
                  if (next <= 5) {
                    Settings.setGridColumns(next);
                  } else {
                    this.autoColumns = next;
                    Settings.setGridColumns(0);
                  }
                  Toast.show(`${next} 列`);
                }
              })
          )
        }

        if (this.stickyTitle.length > 0) {
          this.StickyHeader()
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

        if (this.deleting) {
          Row({ space: 10 }) {
            LoadingProgress()
              .width(18)
              .height(18)
              .color(Theme.ACCENT_CYAN)
            Text('正在删除…')
              .fontSize(12)
              .fontColor(Theme.TEXT)
          }
          .padding(16)
          .backgroundColor('#E6171A21')
          .borderRadius(14)
        }
      }
      .layoutWeight(1)
      .width('100%')

      if (this.selectionMode) {
        this.SelectionBar()
      }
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
