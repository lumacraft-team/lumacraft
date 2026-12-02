import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { router } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { FacePerson, FacePersonStore, facePersonPhotoCount } from '../common/FacePersonStore';
import { Format } from '../common/Format';
import { Interop } from '../common/Interop';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import { Organizer } from '../common/Organizer';
import {
  AlbumKind,
  AlbumRouteParams,
  CleanupReason,
  CleanupSuggestion,
  DuplicateGroup,
  EventGroup,
  FACE_STATUS_PARTIAL,
  FACE_STATUS_UNAVAILABLE,
  MediaEntry,
  OrganizeResult,
  SCAN_MODE_DEEP,
  SCAN_MODE_INCREMENTAL,
  SCAN_MODE_QUICK,
  SCAN_MODE_QUICK_INCREMENTAL,
  ScanOptions,
  ScanProgress,
  SmartAlbum,
  isIncrementalScanMode,
  isQuickScanMode,
  scanOptionsForMode
} from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';

const SECTION_DUPLICATES: string = 'duplicates';
const SECTION_PEOPLE: string = 'people';
const SECTION_BLURRY: string = 'blurry';
const SECTION_OLD_SCREENSHOTS: string = 'old_screenshots';
const SECTION_LARGE_VIDEOS: string = 'large_videos';
const SECTION_EVENTS: string = 'events';

/** 默认全部收起；用户主动展开的分区会持久化（与 Android SharedPreferences 行为一致）。 */
const DEFAULT_COLLAPSED_SECTIONS: string[] = [
  SECTION_DUPLICATES, SECTION_PEOPLE, SECTION_BLURRY,
  SECTION_OLD_SCREENSHOTS, SECTION_LARGE_VIDEOS, SECTION_EVENTS
];
const ALL_SECTIONS: string[] = [
  SECTION_DUPLICATES, SECTION_PEOPLE, SECTION_BLURRY,
  SECTION_OLD_SCREENSHOTS, SECTION_LARGE_VIDEOS, SECTION_EVENTS
];
/** 吸顶标题按实际渲染顺序查找最后一个越过顶部的分区。 */
const SECTION_RENDER_ORDER: string[] = [
  SECTION_DUPLICATES, SECTION_PEOPLE, SECTION_BLURRY,
  SECTION_OLD_SCREENSHOTS, SECTION_LARGE_VIDEOS, SECTION_EVENTS
];
const PREF_NAME: string = 'organizer_ui';
const KEY_EXPANDED_SECTIONS: string = 'expanded_sections';

/** 系统 deleteAssets 单次上限；超过时按批处理，避免把大结果直接判为不可操作。 */
const MAX_DELETE_BATCH: number = 300;
/** 重复组/清理建议渐进展示步长；不设不可达的硬截断。 */
const DUPLICATE_PAGE_SIZE: number = 100;
const CLEANUP_PAGE_SIZE: number = 200;

/**
 * 整理 Tab：
 * - 智能整理卡片可收起/展开；快速扫描 / 深度扫描（完成后变为深度续扫）两种入口；
 * - 分区（重复/人物/模糊/旧截图/大视频/事件）可折叠，人物分区默认收起；
 * - 持久人物卡片展示名称/数量/封面，支持重命名、管理与进入人物详情页；
 * - 清理建议支持勾选与批量删除，删除走系统确认。
 */
@Component
export struct OrganizeTab {
  @Prop @Watch('onRefreshTokenChanged') refreshToken: number = 0;
  onMediaChanged: () => void = () => {};
  onPermissionLost: () => void = () => {};

  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;

  @State result: OrganizeResult | null = null;
  @State people: FacePerson[] = [];
  @State scanning: boolean = false;
  @State scanProgress: number = 0;
  @State scanProcessed: number = 0;
  @State scanTotal: number = 0;
  @State scanPhase: string = '准备扫描';
  @State scanMode: string = SCAN_MODE_DEEP;
  @State scanNotice: string = '';
  @State errorMessage: string = '';
  @State selectedUris: string[] = [];
  @State deleting: boolean = false;
  @State stale: boolean = false;
  /** 是否已完成过一次完整深度扫描；完成后深度按钮自动变为「深度续扫」。 */
  @State deepScanBaseline: boolean = false;
  /** 滚动时吸顶显示当前分区标题；完全回到顶部时清空。 */
  @State stickySection: string = '';
  @State organizerExpanded: boolean = true;
  @State collapsedSections: string[] = DEFAULT_COLLAPSED_SECTIONS.slice();
  @State duplicateShown: number = DUPLICATE_PAGE_SIZE;
  @State blurryShown: number = CLEANUP_PAGE_SIZE;
  @State oldScreenshotsShown: number = CLEANUP_PAGE_SIZE;
  @State largeVideosShown: number = CLEANUP_PAGE_SIZE;
  @State renameVisible: boolean = false;
  @State renamePersonId: number = 0;
  @State renameDraft: string = '';

  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private store: FacePersonStore | undefined = undefined;
  private sectionPrefs: preferences.Preferences | undefined = undefined;
  private sectionPrefsTouched: boolean = false;
  private scanToken: CancelToken = new CancelToken();
  private alive: boolean = true;
  private ignoreNextRefresh: boolean = false;
  private options: ScanOptions = scanOptionsForMode(SCAN_MODE_DEEP);
  /** 整理内容滚动器：吸顶标题需要绝对滚动偏移。 */
  private contentScroller: Scroller = new Scroller();
  /** 分区标题在 ResultContent 内的相对 y（vp）与标题文案；吸顶时用绝对偏移匹配。 */
  private sectionTops: Map<string, number> = new Map<string, number>();
  private sectionTitles: Map<string, string> = new Map<string, string>();
  /** ResultContent 在滚动内容中的相对 y（vp）；无结果时人物分区直接挂在内容列下，记为 0。 */
  private resultContentTop: number = 0;
  /** 长按进入多选后，部分设备会补发 click；500ms 内忽略，避免同时打开查看器。 */
  private lastLongPressAt: number = 0;

  private ignoreClickAfterLongPress(): boolean {
    return Date.now() - this.lastLongPressAt < 500;
  }

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.store = FacePersonStore.forContext(ctx);
    this.loadCache();
    this.loadSectionPrefs();
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.scanToken.cancel();
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  /**
   * 读取用户主动展开过的分区；默认全部收起。
   * 只存小体积字符串，读取失败时保持默认收起，不影响整理功能。
   */
  private async loadSectionPrefs(): Promise<void> {
    const context = this.context;
    if (context === undefined) {
      return;
    }
    try {
      const store = await preferences.getPreferences(context, PREF_NAME);
      this.sectionPrefs = store;
      if (this.sectionPrefsTouched) {
        return;
      }
      const raw = await store.get(KEY_EXPANDED_SECTIONS, '');
      if (typeof raw !== 'string' || raw.length === 0) {
        return;
      }
      let expanded: string[] = [];
      try {
        const parsed = JSON.parse(raw) as string[];
        if (Array.isArray(parsed)) {
          expanded = parsed;
        }
      } catch (parseErr) {
        return;
      }
      const next: string[] = [];
      for (let i = 0; i < ALL_SECTIONS.length; i++) {
        if (expanded.indexOf(ALL_SECTIONS[i]) < 0) {
          next.push(ALL_SECTIONS[i]);
        }
      }
      this.collapsedSections = next;
    } catch (err) {
      Logger.warn('整理分区展开状态读取失败，使用默认收起');
    }
  }

  /** 持久化“用户主动展开”的分区集合（未列出的分区按默认收起处理）。 */
  private persistSectionPrefs(): void {
    const expanded: string[] = [];
    for (let i = 0; i < ALL_SECTIONS.length; i++) {
      if (!this.isCollapsed(ALL_SECTIONS[i])) {
        expanded.push(ALL_SECTIONS[i]);
      }
    }
    const text = JSON.stringify(expanded);
    const store = this.sectionPrefs;
    if (store === undefined) {
      if (this.context === undefined) {
        return;
      }
      // 预加载尚未完成时先复用它，避免并发创建/写入两个 Preferences 实例。
      this.loadSectionPrefs().then(() => {
        const loaded = this.sectionPrefs;
        if (loaded === undefined) {
          return;
        }
        return loaded.put(KEY_EXPANDED_SECTIONS, text).then(() => {
          return loaded.flush();
        });
      }).catch((err: Error) => {
        Logger.warn(`整理分区展开状态写入失败: ${describeError(err)}`);
      });
      return;
    }
    try {
      store.put(KEY_EXPANDED_SECTIONS, text).then(() => {
        return store.flush();
      }).catch((err: Error) => {
        Logger.warn(`整理分区展开状态写入失败: ${describeError(err)}`);
      });
    } catch (err) {
      Logger.warn('整理分区展开状态写入异常');
    }
  }

  onRefreshTokenChanged(): void {
    if (this.ignoreNextRefresh) {
      this.ignoreNextRefresh = false;
      return;
    }
    this.selectedUris = [];
    this.loadCache();
    if (this.result !== null) {
      this.stale = true;
    }
  }

  private async loadCache(): Promise<void> {
    if (this.context === undefined) {
      return;
    }
    try {
      const cached = await Organizer.loadCache(this.context);
      if (cached !== undefined && this.alive) {
        this.result = cached;
        this.scanMode = cached.scanMode;
      }
    } catch (err) {
      // 缓存读取失败按无缓存处理
    }
    await this.reloadPeople();
  }

  private async reloadPeople(): Promise<void> {
    const store = this.store;
    if (store === undefined) {
      return;
    }
    try {
      const snapshot = await store.snapshot();
      const externalUris: string[] = [];
      for (let i = 0; i < snapshot.persons.length; i++) {
        for (let j = 0; j < snapshot.persons[i].externalMediaUris.length; j++) {
          externalUris.push(snapshot.persons[i].externalMediaUris[j]);
        }
      }
      if (externalUris.length > 0) {
        await FacePersonStore.activateExternalUris(externalUris);
      }
      if (this.alive) {
        this.people = snapshot.persons;
        this.deepScanBaseline = snapshot.fullScanCompleted;
      }
    } catch (err) {
      Logger.warn(`读取人物库失败: ${describeError(err as Error)}`);
    }
  }

  // ---------------- 吸顶分区标题 ----------------

  private registerSectionTop(section: string, title: string, y: number): void {
    this.sectionTitles.set(section, title);
    if (Number.isFinite(y)) {
      this.sectionTops.set(section, y);
    }
    this.updateStickySection();
  }

  private updateStickySection(): void {
    let offset: number = 0;
    try {
      offset = this.contentScroller.currentOffset().yOffset;
    } catch (err) {
      offset = 0;
    }
    if (!Number.isFinite(offset) || offset <= 0.5) {
      if (this.stickySection.length > 0) {
        this.stickySection = '';
      }
      return;
    }
    let bestTitle: string = '';
    let bestTop: number = -1;
    for (let i = 0; i < SECTION_RENDER_ORDER.length; i++) {
      const section = SECTION_RENDER_ORDER[i];
      const top = this.sectionTops.get(section);
      if (top === undefined) {
        continue;
      }
      const absoluteTop = this.resultContentTop + top;
      if (absoluteTop <= offset + 1 && absoluteTop >= bestTop) {
        bestTop = absoluteTop;
        const title = this.sectionTitles.get(section);
        bestTitle = title !== undefined ? title : '';
      }
    }
    if (bestTitle !== this.stickySection) {
      this.stickySection = bestTitle;
    }
  }

  private phaseLabel(phase: string): string {
    if (phase === 'querying') {
      return '扫描媒体库';
    }
    if (phase === 'analyzing') {
      return '分析图片';
    }
    if (phase === 'grouping') {
      return '分组与聚类';
    }
    if (phase === 'done') {
      return '完成';
    }
    return '准备扫描';
  }

  private async startScan(mode: string): Promise<void> {
    const lib = this.lib;
    const context = this.context;
    if (this.scanning || lib === undefined || context === undefined) {
      return;
    }
    this.scanToken.cancel();
    const token = new CancelToken();
    this.scanToken = token;
    this.scanMode = mode;
    this.options = scanOptionsForMode(mode);
    this.scanning = true;
    this.organizerExpanded = true;
    this.errorMessage = '';
    this.scanNotice = '';
    this.scanProgress = 0;
    this.scanProcessed = 0;
    this.scanTotal = 0;
    this.scanPhase = '准备扫描';
    this.selectedUris = [];
    this.stickySection = '';
    this.duplicateShown = DUPLICATE_PAGE_SIZE;
    this.blurryShown = CLEANUP_PAGE_SIZE;
    this.oldScreenshotsShown = CLEANUP_PAGE_SIZE;
    this.largeVideosShown = CLEANUP_PAGE_SIZE;
    try {
      const scanned = await Organizer.scan(
        lib,
        context,
        this.options,
        token,
        (progress: ScanProgress) => {
          if (!this.alive || token.isCancelled()) {
            return;
          }
          const label = this.phaseLabel(progress.phase);
          const percent = progress.total > 0
            ? Math.min(100, Math.round(progress.processed * 100 / progress.total))
            : 0;
          if (percent !== this.scanProgress || label !== this.scanPhase ||
            progress.processed === progress.total) {
            this.scanProgress = percent;
            this.scanProcessed = progress.processed;
            this.scanTotal = progress.total;
            this.scanPhase = label;
          }
          const message = progress.message;
          if (message !== undefined && message.length > 0 && message !== this.scanNotice &&
            (message.indexOf('回退') >= 0 || message.indexOf('未写入') >= 0 ||
              message.indexOf('不可用') >= 0)) {
            this.scanNotice = message;
            Toast.show(message);
          }
        }
      );
      if (token.isCancelled() || !this.alive) {
        return;
      }
      this.result = scanned;
      this.scanMode = scanned.scanMode;
      this.stale = false;
      this.selectedUris = [];
      await this.reloadPeople();
      if (isIncrementalScanMode(scanned.scanMode)) {
        Toast.show(scanned.scannedCount > 0
          ? `${scanned.scanMode === SCAN_MODE_QUICK_INCREMENTAL ? '快速扫描完成' : '深度续扫完成'}：新增/变化 ${scanned.scannedCount} 张`
          : '没有发现新增/变化的照片');
      } else {
        Toast.show(`扫描完成：分析 ${scanned.scannedCount} 项，人物 ${this.people.length} 人`);
      }
    } catch (err) {
      const error = err as Error;
      if (isCancelledError(error)) {
        Toast.show('扫描已取消');
        return;
      }
      if (!this.alive) {
        return;
      }
      const be = error as BusinessError;
      if (isPermissionDenied(be)) {
        this.onPermissionLost();
        return;
      }
      this.errorMessage = Format.friendlyError(describeError(error));
      Logger.error(`整理扫描失败: ${describeError(error)}`);
      Toast.show('扫描失败，请重试');
    } finally {
      if (this.scanToken === token && this.alive) {
        this.scanning = false;
        this.scanProgress = 100;
      }
    }
  }

  private cancelScan(): void {
    if (!this.scanning) {
      return;
    }
    this.scanToken.cancel();
    Toast.show('正在取消扫描…');
  }

  /**
   * 快速扫描：首次使用轻量完整分析，之后只处理新增/变化照片。
   * 是否有历史结果由当前缓存判断，底层在缺少基线时会自动回退。
   */
  private onQuickScan(): void {
    const mode: string = (this.result === null && !this.deepScanBaseline)
      ? SCAN_MODE_QUICK : SCAN_MODE_QUICK_INCREMENTAL;
    this.startScan(mode);
  }

  /** 深度扫描：未建立人脸基线时完整分析，完成后自动变为只处理新增/变化照片的「深度续扫」。 */
  private onDeepScan(): void {
    const mode: string = this.deepScanBaseline ? SCAN_MODE_INCREMENTAL : SCAN_MODE_DEEP;
    this.startScan(mode);
  }

  private deepScanLabel(): string {
    return this.deepScanBaseline ? '深度续扫' : '深度扫描';
  }

  // ---------------- 结果访问与选择 ----------------

  private hasResult(): boolean {
    return this.result !== null;
  }

  private groups(): DuplicateGroup[] {
    return this.result === null ? [] : this.result.duplicateGroups;
  }

  private cleanupItems(): CleanupSuggestion[] {
    return this.result === null ? [] : this.result.cleanup;
  }

  private cleanupByReason(reason: CleanupReason): CleanupSuggestion[] {
    const source = this.cleanupItems();
    const filtered: CleanupSuggestion[] = [];
    for (let i = 0; i < source.length; i++) {
      if (source[i].reason === reason) {
        filtered.push(source[i]);
      }
    }
    return filtered;
  }

  private cleanupLimit(reason: CleanupReason): number {
    if (reason === CleanupReason.BLURRY) {
      return this.blurryShown;
    }
    if (reason === CleanupReason.OLD_SCREENSHOT) {
      return this.oldScreenshotsShown;
    }
    if (reason === CleanupReason.LARGE_VIDEO) {
      return this.largeVideosShown;
    }
    return CLEANUP_PAGE_SIZE;
  }

  private cleanupPreview(reason: CleanupReason): CleanupSuggestion[] {
    const source = this.cleanupByReason(reason);
    const limit = this.cleanupLimit(reason);
    return source.length > limit ? source.slice(0, limit) : source;
  }

  private showMoreCleanup(reason: CleanupReason): void {
    if (reason === CleanupReason.BLURRY) {
      this.blurryShown += CLEANUP_PAGE_SIZE;
    } else if (reason === CleanupReason.OLD_SCREENSHOT) {
      this.oldScreenshotsShown += CLEANUP_PAGE_SIZE;
    } else if (reason === CleanupReason.LARGE_VIDEO) {
      this.largeVideosShown += CLEANUP_PAGE_SIZE;
    }
  }

  private countByReason(reason: CleanupReason): number {
    return this.cleanupByReason(reason).length;
  }

  private events(): EventGroup[] {
    return this.result === null ? [] : this.result.events;
  }

  private groupsPreview(): DuplicateGroup[] {
    const source = this.groups();
    return source.length > this.duplicateShown ? source.slice(0, this.duplicateShown) : source;
  }

  private showMoreGroups(): void {
    this.duplicateShown += DUPLICATE_PAGE_SIZE;
  }

  /** 未渲染的重复组也能一键选中（删除时会按系统上限分批确认）。 */
  private duplicateNonBestCount(): number {
    const source = this.groups();
    let count = 0;
    for (let i = 0; i < source.length; i++) {
      for (let j = 0; j < source[i].uris.length; j++) {
        if (source[i].uris[j] !== source[i].bestUri) {
          count++;
        }
      }
    }
    return count;
  }

  private selectAllDuplicateNonBest(): void {
    const source = this.groups();
    const seen: Set<string> = new Set<string>();
    const next: string[] = [];
    for (let i = 0; i < source.length; i++) {
      for (let j = 0; j < source[i].uris.length; j++) {
        const uri = source[i].uris[j];
        if (uri === source[i].bestUri || seen.has(uri)) {
          continue;
        }
        seen.add(uri);
        next.push(uri);
      }
    }
    this.selectedUris = next;
    if (next.length > 0) {
      Toast.show(next.length > MAX_DELETE_BATCH
        ? `已选择 ${next.length} 项，将分 ${Math.ceil(next.length / MAX_DELETE_BATCH)} 批删除`
        : `已选择 ${next.length} 项`);
    }
  }

  private peoplePreview(): FacePerson[] {
    return this.people.slice(0, 100);
  }

  private eventsPreview(): EventGroup[] {
    return this.events().slice(0, 30);
  }

  private scannedCountText(): string {
    return this.result === null ? '0' : Format.count(this.result.scannedCount);
  }

  private scannedAtText(): string {
    return this.result === null ? '尚未扫描' : Format.dateTime(this.result.scannedAt);
  }

  private scanModeName(mode: string): string {
    if (mode === SCAN_MODE_QUICK || mode === SCAN_MODE_QUICK_INCREMENTAL) {
      return '快速扫描';
    }
    if (mode === SCAN_MODE_DEEP) {
      return '深度扫描';
    }
    return '深度续扫';
  }

  private scanCountLabel(): string {
    if (this.result === null) {
      return '';
    }
    return isIncrementalScanMode(this.result.scanMode)
      ? `新增/变化 ${this.scannedCountText()} 张`
      : `已分析 ${this.scannedCountText()} 项`;
  }

  private lastScanLine(): string {
    if (this.result === null) {
      return '尚未扫描 · 建议先快速扫描或深度扫描';
    }
    return `上次 ${this.scannedAtText()} · ${this.scanModeName(this.result.scanMode)} · ${this.scanCountLabel()}`;
  }

  private headerSubtitle(): string {
    if (this.scanning) {
      return `${this.scanPhase} · ${this.scanProgress}%`;
    }
    if (this.result !== null) {
      return this.lastScanLine();
    }
    return '本地分析 · 不上传原图';
  }

  private faceStatusText(): string {
    const current = this.result;
    if (current === null) {
      return '';
    }
    if (isQuickScanMode(current.scanMode)) {
      return '快速扫描不启用人脸检测；使用深度扫描或深度续扫可生成/更新人物分组。';
    }
    if (current.faceStatus === FACE_STATUS_UNAVAILABLE) {
      return '本机端侧人脸检测不可用，人物分组已降级并保留既有成员；其余整理功能不受影响。';
    }
    if (current.faceStatus === FACE_STATUS_PARTIAL) {
      return '部分图片人脸检测失败，人物分组可能不完整（实验性）。';
    }
    return '端侧人脸检测已启用；人物分组基于外观相似度，属于实验性功能，不是身份识别。';
  }

  private peopleEmptyHint(): string {
    if (this.result === null) {
      return '请先执行深度扫描生成人物分组。';
    }
    if (isQuickScanMode(this.result.scanMode)) {
      return '快速扫描未启用人脸检测；使用深度扫描或深度续扫可生成人物分组。';
    }
    if (this.result.faceStatus === FACE_STATUS_UNAVAILABLE) {
      return '本机端侧人脸检测不可用，人物分组已降级；既有成员不会被删除。';
    }
    return '暂未发现可聚类的真人脸。人物分组为实验性外观相似聚类，不是身份识别。';
  }

  private isTruncated(): boolean {
    return this.result !== null && this.result.truncated;
  }

  private failedCount(): number {
    return this.result === null ? 0 : this.result.failedCount;
  }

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

  private selectNonBest(group: DuplicateGroup): void {
    const next = this.selectedUris.slice(0);
    for (let i = 0; i < group.uris.length; i++) {
      const uri = group.uris[i];
      if (uri === group.bestUri) {
        continue;
      }
      if (next.indexOf(uri) < 0) {
        next.push(uri);
      }
    }
    this.selectedUris = next;
  }

  private selectAllSuggestions(): void {
    const items = this.cleanupItems();
    const seen: Set<string> = new Set<string>();
    const next: string[] = [];
    for (let i = 0; i < items.length; i++) {
      const uri = items[i].uri;
      if (seen.has(uri)) {
        continue;
      }
      seen.add(uri);
      next.push(uri);
    }
    this.selectedUris = next;
    if (next.length > MAX_DELETE_BATCH) {
      Toast.show(`已选择 ${next.length} 项，删除时将分 ${Math.ceil(next.length / MAX_DELETE_BATCH)} 批确认`);
    }
  }

  private clearSelection(): void {
    this.selectedUris = [];
  }

  private reasonLabel(reason: CleanupReason): string {
    if (reason === CleanupReason.DUPLICATE) {
      return '重复';
    }
    if (reason === CleanupReason.BLURRY) {
      return '模糊';
    }
    if (reason === CleanupReason.OLD_SCREENSHOT) {
      return '旧截图';
    }
    if (reason === CleanupReason.LARGE_VIDEO) {
      return '大视频';
    }
    return '建议';
  }

  private reasonColor(reason: CleanupReason): string {
    if (reason === CleanupReason.DUPLICATE) {
      return Theme.ACCENT_PURPLE;
    }
    if (reason === CleanupReason.BLURRY) {
      return Theme.WARNING;
    }
    if (reason === CleanupReason.OLD_SCREENSHOT) {
      return Theme.ACCENT_CYAN;
    }
    if (reason === CleanupReason.LARGE_VIDEO) {
      return Theme.DANGER;
    }
    return Theme.TEXT_SECONDARY;
  }

  // ---------------- 折叠 ----------------

  private isCollapsed(section: string): boolean {
    return this.collapsedSections.indexOf(section) >= 0;
  }

  private toggleSection(section: string): void {
    const next: string[] = [];
    let removed = false;
    for (let i = 0; i < this.collapsedSections.length; i++) {
      if (this.collapsedSections[i] === section) {
        removed = true;
      } else {
        next.push(this.collapsedSections[i]);
      }
    }
    if (!removed) {
      next.push(section);
    }
    this.collapsedSections = next;
    this.sectionPrefsTouched = true;
    this.persistSectionPrefs();
  }

  // ---------------- 查看器 / 人物详情 ----------------

  private entryForUri(uri: string): MediaEntry {
    const items = this.cleanupItems();
    for (let i = 0; i < items.length; i++) {
      if (items[i].uri === uri) {
        const entry: MediaEntry = {
          uri: uri,
          displayName: items[i].displayName,
          isVideo: items[i].isVideo,
          dateAdded: items[i].dateAdded,
          duration: 0,
          width: 0,
          height: 0,
          isFavorite: false,
          sizeBytes: items[i].sizeBytes
        };
        return entry;
      }
    }
    return MediaLib.fallbackEntry(uri, '照片');
  }

  private openViewerForUris(uris: string[], index: number): void {
    const valid: string[] = [];
    for (let i = 0; i < uris.length && valid.length < 500; i++) {
      const uri = uris[i];
      if (uri && uri.length <= 4096 && uri.indexOf('file://') === 0) {
        valid.push(uri);
      }
    }
    if (valid.length === 0) {
      Toast.show('没有可查看的媒体');
      return;
    }
    const entries: MediaEntry[] = [];
    for (let i = 0; i < valid.length; i++) {
      entries.push(this.entryForUri(valid[i]));
    }
    const safeIndex = Math.min(entries.length - 1, Math.max(0, Math.floor(index)));
    ViewerBridge.set(entries, safeIndex);
    router.pushUrl({
      url: 'pages/ViewerPage',
      params: { uri: entries[safeIndex].uri, displayName: entries[safeIndex].displayName }
    }).catch((err: BusinessError) => {
      Logger.warn(`打开整理查看器失败: ${describeError(err)}`);
      Toast.show('打开查看器失败');
    });
  }

  private openDuplicate(group: DuplicateGroup, index: number): void {
    this.openViewerForUris(group.uris, index);
  }

  private openCleanup(item: CleanupSuggestion): void {
    this.openViewerForUris([item.uri], 0);
  }

  private personUris(person: FacePerson): string[] {
    const uris: string[] = [];
    for (let i = 0; i < person.mediaUris.length; i++) {
      uris.push(person.mediaUris[i]);
    }
    for (let i = 0; i < person.externalMediaUris.length; i++) {
      uris.push(person.externalMediaUris[i]);
    }
    return uris;
  }

  private personCoverUri(person: FacePerson): string {
    if (person.mediaUris.length > 0) {
      return person.mediaUris[0];
    }
    if (person.externalMediaUris.length > 0) {
      return person.externalMediaUris[0];
    }
    return '';
  }

  private openPersonViewer(person: FacePerson): void {
    this.openViewerForUris(this.personUris(person), 0);
  }

  private openPersonDetail(person: FacePerson): void {
    router.pushUrl({
      url: 'pages/PersonDetailPage',
      params: { personId: person.id }
    }).catch((err: BusinessError) => {
      Logger.warn(`打开人物详情失败: ${describeError(err)}`);
      Toast.show('打开人物详情失败');
    });
  }

  private showRenamePerson(person: FacePerson): void {
    this.renamePersonId = person.id;
    this.renameDraft = person.name;
    this.renameVisible = true;
  }

  private async confirmRenamePerson(): Promise<void> {
    const store = this.store;
    const context = this.context;
    if (store === undefined || context === undefined || this.renamePersonId <= 0) {
      return;
    }
    const name = this.renameDraft;
    const ok = await store.rename(this.renamePersonId, name);
    if (!this.alive) {
      return;
    }
    if (!ok) {
      Toast.show('重命名失败：名称不能为空');
      return;
    }
    this.renameVisible = false;
    await Organizer.refreshCachedPersonAlbums(context);
    await this.reloadPeople();
    await this.loadCache();
    this.ignoreNextRefresh = true;
    this.onMediaChanged();
    if (context !== undefined) {
      Interop.emitMediaChanged(context);
    }
    Toast.show('已重命名');
  }

  private openEvent(event: EventGroup): void {
    const params: AlbumRouteParams = {
      title: event.title,
      kind: AlbumKind.EVENT,
      startMs: event.startMs,
      endMs: event.endMs
    };
    router.pushUrl({ url: 'pages/AlbumPage', params: params }).catch((err: BusinessError) => {
      Logger.warn(`打开事件相册失败: ${describeError(err)}`);
      Toast.show('打开事件相册失败');
    });
  }

  // ---------------- 删除 ----------------

  private confirmDelete(): void {
    if (this.selectedUris.length === 0 || this.deleting) {
      return;
    }
    const count = this.selectedUris.length;
    const batches = Math.ceil(count / MAX_DELETE_BATCH);
    const message = batches > 1
      ? `将删除 ${count} 项并移入系统回收站；系统单次最多确认 ${MAX_DELETE_BATCH} 项，将分 ${batches} 批处理。`
      : `将删除 ${count} 项并移入系统回收站。是否继续？`;
    AlertDialog.show({
      title: '删除选中项',
      message: message,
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
      const deleted: string[] = [];
      let failureMessage = '';
      for (let start = 0; start < uris.length; start += MAX_DELETE_BATCH) {
        const end = Math.min(uris.length, start + MAX_DELETE_BATCH);
        const batch = uris.slice(start, end);
        const outcome = await lib.deleteAssets(batch);
        if (!this.alive) {
          return;
        }
        if (!outcome.success) {
          failureMessage = outcome.message;
          break;
        }
        for (let i = 0; i < batch.length; i++) {
          deleted.push(batch[i]);
        }
      }
      if (deleted.length > 0) {
        this.removeUrisFromResult(deleted);
        const remaining: string[] = [];
        for (let i = 0; i < uris.length; i++) {
          if (deleted.indexOf(uris[i]) < 0) {
            remaining.push(uris[i]);
          }
        }
        this.selectedUris = remaining;
        if (this.context !== undefined && this.result !== null) {
          await Organizer.saveCache(this.context, this.result);
        }
        this.ignoreNextRefresh = true;
        this.onMediaChanged();
      }
      if (deleted.length === uris.length) {
        Toast.show(`已删除 ${deleted.length} 项（移入系统回收站）`);
      } else if (deleted.length > 0) {
        Toast.show(`已删除 ${deleted.length}/${uris.length} 项；其余未处理：${failureMessage}`);
      } else {
        Toast.show(failureMessage.length > 0 ? failureMessage : '未删除任何项目');
      }
    } catch (err) {
      const error = err as Error;
      Toast.show(Format.friendlyError(describeError(error)));
      Logger.error(`整理页删除失败: ${describeError(error)}`);
    } finally {
      if (this.alive) {
        this.deleting = false;
      }
    }
  }

  /** 删除成功后本地减量更新；事件统计无法精确重算，标记 stale 提示重新扫描。 */
  private removeUrisFromResult(uris: string[]): void {
    if (this.result === null) {
      return;
    }
    const removed: Set<string> = new Set<string>();
    for (let i = 0; i < uris.length; i++) {
      removed.add(uris[i]);
    }
    const current = this.result;

    const newGroups: DuplicateGroup[] = [];
    for (let i = 0; i < current.duplicateGroups.length; i++) {
      const group = current.duplicateGroups[i];
      const remaining: string[] = [];
      for (let j = 0; j < group.uris.length; j++) {
        if (!removed.has(group.uris[j])) {
          remaining.push(group.uris[j]);
        }
      }
      if (remaining.length >= 2) {
        const best = remaining.indexOf(group.bestUri) >= 0 ? group.bestUri : remaining[0];
        newGroups.push({ id: group.id, uris: remaining, bestUri: best });
      }
    }

    const newCleanup: CleanupSuggestion[] = [];
    for (let i = 0; i < current.cleanup.length; i++) {
      if (!removed.has(current.cleanup[i].uri)) {
        newCleanup.push(current.cleanup[i]);
      }
    }

    const newEvents: EventGroup[] = [];
    for (let i = 0; i < current.events.length; i++) {
      const event = current.events[i];
      newEvents.push({
        id: event.id,
        title: event.title,
        startMs: event.startMs,
        endMs: event.endMs,
        count: event.count,
        coverUri: removed.has(event.coverUri) ? '' : event.coverUri
      });
    }

    const newAlbums: SmartAlbum[] = [];
    for (let i = 0; i < current.smartAlbums.length; i++) {
      const album = current.smartAlbums[i];
      if (album.uris === undefined || album.uris.length === 0) {
        newAlbums.push(album);
        continue;
      }
      const remaining: string[] = [];
      for (let j = 0; j < album.uris.length; j++) {
        if (!removed.has(album.uris[j])) {
          remaining.push(album.uris[j]);
        }
      }
      if (remaining.length === 0) {
        if (album.kind === AlbumKind.EVENT) {
          newAlbums.push(album);
        }
        continue;
      }
      newAlbums.push({
        id: album.id,
        title: album.title,
        kind: album.kind,
        count: remaining.length,
        coverUri: remaining[0],
        uris: remaining,
        experimental: album.experimental === true,
        personId: album.personId
      });
    }

    const nextResult: OrganizeResult = {
      version: current.version,
      scannedAt: current.scannedAt,
      scannedCount: Math.max(0, current.scannedCount - removed.size),
      totalCount: current.totalCount,
      truncated: current.truncated,
      failedCount: current.failedCount,
      scanMode: current.scanMode,
      faceStatus: current.faceStatus,
      smartAlbums: newAlbums,
      duplicateGroups: newGroups,
      cleanup: newCleanup,
      events: newEvents
    };
    this.result = nextResult;
    this.stale = true;
  }

  // ---------------- UI ----------------

  @Builder
  Header() {
    Row() {
      Column({ space: 2 }) {
        Text('整理')
          .fontSize(24)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
        Text(this.scanning ? '正在扫描媒体库…' : (this.hasResult() ? this.lastScanLine() : '快速扫描 / 深度扫描 · 本地分析'))
          .fontSize(12)
          .fontColor(Theme.TEXT_SECONDARY)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
    }
    .width('100%')
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: this.safeTop + 10, bottom: 10 })
  }

  @Builder
  SectionHeader(section: string, title: string, subtitle: string) {
    Row({ space: 8 }) {
      Column({ space: 2 }) {
        Text(title)
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        if (subtitle.length > 0) {
          Text(subtitle)
            .fontSize(11)
            .fontColor(Theme.TEXT_MUTED)
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
        }
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      Text(this.isCollapsed(section) ? '展开' : '收起')
        .fontSize(11)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 8, right: 4, top: 6, bottom: 6 })
    }
    .width('100%')
    .margin({ top: 16, bottom: 10 })
    .onAreaChange((_oldArea: Area, newArea: Area) => {
      const y: number = Number(newArea.position.y);
      this.registerSectionTop(section, title, y);
    })
    .onClick(() => {
      this.toggleSection(section);
    })
  }

  @Builder
  BulletRow(text: string) {
    Row({ space: 10 }) {
      Circle({ width: 6, height: 6 })
        .fill(Theme.ACCENT_CYAN)
      Text(text)
        .fontSize(12)
        .fontColor(Theme.TEXT_SECONDARY)
        .lineHeight(19)
        .layoutWeight(1)
    }
    .width('100%')
    .alignItems(VerticalAlign.Top)
  }

  @Builder
  ScanCard() {
    Column({ space: 12 }) {
      Row({ space: 10 }) {
        Stack({ alignContent: Alignment.Center }) {
          Circle({ width: 42, height: 42 })
            .fill(Theme.SURFACE_HIGH)
            .stroke(Theme.BORDER)
            .strokeWidth(1)
          Text('L')
            .fontSize(18)
            .fontWeight(FontWeight.Bold)
            .fontColor(Theme.ACCENT_CYAN)
        }
        Column({ space: 3 }) {
          Text('智能整理')
            .fontSize(16)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text(this.headerSubtitle())
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
        }
        .alignItems(HorizontalAlign.Start)
        .layoutWeight(1)

        Text(this.organizerExpanded ? '收起' : '展开')
          .fontSize(11)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ left: 8, right: 4, top: 6, bottom: 6 })
      }
      .width('100%')
      .onClick(() => {
        this.organizerExpanded = !this.organizerExpanded;
      })

      if (this.organizerExpanded) {
        Row({ space: 6 }) {
          Text('上次扫描')
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
          Text(this.scannedAtText())
            .fontSize(11)
            .fontColor(Theme.TEXT)
          if (this.hasResult()) {
            Text(this.scanModeName(this.scanMode))
              .fontSize(9)
              .fontColor(Theme.ACCENT_CYAN)
              .backgroundColor(Theme.SURFACE_HIGH)
              .borderRadius(7)
              .padding({ left: 6, right: 6, top: 2, bottom: 2 })
          }
        }
        .width('100%')

        Column({ space: 8 }) {
          this.BulletRow('再次扫描只处理新增/变化照片，保留人物名称与手动归属')
          this.BulletRow('深度扫描会检测人脸并建立人物分组；完成后可随时深度续扫')
          this.BulletRow('dHash 重复检测 · Laplacian 模糊检测 · 时间聚类事件')
          this.BulletRow('深度模式用 CoreVisionKit 检测人脸并匹配持久人物库')
          this.BulletRow('场景（花鸟/夜景/美食/城市/日落/雪景/文档）为实验性像素启发式')
        }
        .width('100%')

        Row({ space: 10 }) {
          Button('快速扫描')
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(42)
            .fontSize(13)
            .fontColor(Theme.TEXT)
            .backgroundColor(Theme.SURFACE_HIGH)
            .enabled(!this.scanning)
            .onClick(() => {
              this.onQuickScan();
            })
          Button(this.deepScanLabel())
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(42)
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .enabled(!this.scanning)
            .onClick(() => {
              this.onDeepScan();
            })
        }
        .width('100%')

        Text('没有扫描基线、缓存损坏或检测到大量已分析照片变化时，扫描会自动回退到完整扫描并提示。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .lineHeight(14)
          .width('100%')

        if (this.faceStatusText().length > 0) {
          Text(this.faceStatusText())
            .fontSize(10)
            .fontColor(this.result !== null && this.result.faceStatus === FACE_STATUS_UNAVAILABLE
              ? Theme.WARNING : Theme.TEXT_MUTED)
            .lineHeight(15)
            .width('100%')
        }

        if (this.scanNotice.length > 0) {
          Text(this.scanNotice)
            .fontSize(10)
            .fontColor(Theme.WARNING)
            .lineHeight(15)
            .width('100%')
        }

        if (this.scanning) {
          this.ProgressCard()
        }
      } else if (this.scanning) {
        Row({ space: 8 }) {
          LoadingProgress()
            .width(16)
            .height(16)
            .color(Theme.ACCENT_CYAN)
          Text(`${this.scanPhase} · ${this.scanProgress}%`)
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
          Blank()
          Text('取消')
            .fontSize(11)
            .fontColor(Theme.DANGER)
            .onClick(() => {
              this.cancelScan();
            })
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
  ProgressCard() {
    Column({ space: 10 }) {
      Row() {
        Text(this.scanPhase)
          .fontSize(13)
          .fontColor(Theme.TEXT)
        Blank()
        Text(`${this.scanProgress}%`)
          .fontSize(13)
          .fontColor(Theme.ACCENT_CYAN)
      }
      .width('100%')

      Progress({ value: this.scanProgress, total: 100, type: ProgressType.Linear })
        .width('100%')
        .height(6)
        .color(Theme.ACCENT_CYAN)
        .backgroundColor(Theme.SURFACE_HIGH)

      Row() {
        Text(`已处理 ${Format.count(this.scanProcessed)} / ${Format.count(this.scanTotal)}`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
        Blank()
        Text('取消扫描')
          .fontSize(11)
          .fontColor(Theme.DANGER)
          .onClick(() => {
            this.cancelScan();
          })
      }
      .width('100%')
    }
    .width('100%')
    .padding(12)
    .backgroundColor(Theme.SURFACE_HIGH)
    .borderRadius(Theme.RADIUS_SMALL)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  StatsRow() {
    Row({ space: 8 }) {
      this.StatCard('重复组', `${this.groups().length}`, Theme.ACCENT_PURPLE)
      this.StatCard('人物', `${this.people.length}`, Theme.ACCENT_CYAN)
      this.StatCard('清理建议', `${this.cleanupItems().length}`, Theme.WARNING)
      this.StatCard('已扫描', this.scannedCountText(), Theme.TEXT)
    }
    .width('100%')
  }

  @Builder
  StatCard(label: string, value: string, color: string) {
    Column({ space: 4 }) {
      Text(value)
        .fontSize(20)
        .fontWeight(FontWeight.Bold)
        .fontColor(color)
      Text(label)
        .fontSize(10)
        .fontColor(Theme.TEXT_SECONDARY)
    }
    .layoutWeight(1)
    .padding({ top: 12, bottom: 12, left: 6, right: 6 })
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_SMALL)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  ActionRow() {
    Row({ space: 10 }) {
      Button('选中全部建议')
        .type(ButtonType.Capsule)
        .layoutWeight(1)
        .height(40)
        .fontSize(13)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .onClick(() => {
          this.selectAllSuggestions();
        })
    }
    .width('100%')
  }

  @Builder
  StaleBanner() {
    Row({ space: 8 }) {
      Text('相册内容已变化，统计可能过期。')
        .fontSize(11)
        .fontColor(Theme.WARNING)
        .layoutWeight(1)
      Text(this.deepScanLabel())
        .fontSize(11)
        .fontColor(Theme.ACCENT_CYAN)
        .onClick(() => {
          this.onDeepScan();
        })
    }
    .width('100%')
    .padding(12)
    .backgroundColor('#1AFBBF24')
    .borderRadius(Theme.RADIUS_SMALL)
    .border({ width: 1, color: '#33FBBF24' })
  }

  @Builder
  HintRow(text: string) {
    Text(text)
      .fontSize(11)
      .fontColor(Theme.TEXT_MUTED)
      .width('100%')
      .lineHeight(17)
      .padding(12)
      .backgroundColor(Theme.SURFACE)
      .borderRadius(Theme.RADIUS_SMALL)
      .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  Thumb(uri: string, isVideo: boolean, size: number, selected: boolean, best: boolean) {
    Stack({ alignContent: Alignment.TopEnd }) {
      if (isVideo) {
        Column({ space: 4 }) {
          Text('视频')
            .fontSize(12)
            .fontColor(Theme.TEXT)
          Text('大文件')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .linearGradient({
          angle: 150,
          colors: [[Theme.SURFACE_HIGH, 0], [Theme.SURFACE, 1]]
        })
      } else {
        Image(uri)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Cover)
          .sourceSize({ width: size * 2, height: size * 2 })
          .alt($r('app.media.photo_placeholder'))
          .backgroundColor(Theme.SURFACE_HIGH)
          .draggable(false)
      }

      if (best) {
        Text('最佳')
          .fontSize(9)
          .fontColor(Theme.ON_ACCENT)
          .backgroundColor(Theme.ACCENT_CYAN)
          .borderRadius(6)
          .padding({ left: 5, right: 5, top: 2, bottom: 2 })
          .margin(4)
      }
    }
    .width(size)
    .height(size)
    .borderRadius(8)
    .clip(true)
    .border(selected ?
      { width: 2, color: Theme.ACCENT_CYAN } : { width: 0, color: Theme.SURFACE })
    .backgroundColor(Theme.SURFACE_HIGH)
  }

  @Builder
  DuplicateGroupCard(group: DuplicateGroup, index: number) {
    Column({ space: 10 }) {
      Row() {
        Column({ space: 2 }) {
          Text(`重复组 ${index + 1}`)
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text(`${group.uris.length} 张 · 点击标题或缩略图查看`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
        }
        .alignItems(HorizontalAlign.Start)
        .layoutWeight(1)
        .onClick(() => {
          this.openDuplicate(group, 0);
        })

        Text('选中其余')
          .fontSize(11)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ left: 8, right: 4, top: 4, bottom: 4 })
          .onClick(() => {
            this.selectNonBest(group);
          })
      }
      .width('100%')

      Scroll() {
        Row({ space: 8 }) {
          ForEach(group.uris, (uri: string, itemIndex: number) => {
            Column({ space: 4 }) {
              this.Thumb(uri, false, 86, this.isSelected(uri), uri === group.bestUri)
              Text(uri === group.bestUri ? '保留' : (this.isSelected(uri) ? '待删除' : '查看'))
                .fontSize(9)
                .fontColor(uri === group.bestUri ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
            }
            .onClick(() => {
              if (this.ignoreClickAfterLongPress()) {
                return;
              }
              this.openDuplicate(group, itemIndex);
            })
            .gesture(LongPressGesture({ repeat: false, duration: 380 })
              .onAction(() => {
                this.lastLongPressAt = Date.now();
                if (uri !== group.bestUri) {
                  this.toggleSelection(uri);
                }
              }))
          }, (uri: string): string => uri)
        }
        .padding({ right: 8 })
      }
      .width('100%')
      .scrollable(ScrollDirection.Horizontal)
      .scrollBar(BarState.Off)
    }
    .width('100%')
    .padding(12)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  PersonCard(person: FacePerson) {
    Row({ space: 10 }) {
      Column() {
        if (this.personCoverUri(person).length > 0) {
          Image(this.personCoverUri(person))
            .width(64)
            .height(64)
            .objectFit(ImageFit.Cover)
            .sourceSize({ width: 160, height: 160 })
            .alt($r('app.media.photo_placeholder'))
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(10)
            .clip(true)
            .draggable(false)
        } else {
          Stack({ alignContent: Alignment.Center }) {
            Circle({ width: 64, height: 64 })
              .fill(Theme.SURFACE_HIGH)
            Text(person.name.substring(0, 1))
              .fontSize(22)
              .fontWeight(FontWeight.Bold)
              .fontColor(Theme.TEXT)
          }
        }
      }
      .onClick(() => {
        this.openPersonViewer(person);
      })

      Column({ space: 4 }) {
        Row({ space: 6 }) {
          Text(person.name)
            .fontSize(14)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
          Text('实验性')
            .fontSize(8)
            .fontColor(Theme.WARNING)
            .backgroundColor('#1AFBBF24')
            .borderRadius(6)
            .padding({ left: 5, right: 5, top: 2, bottom: 2 })
        }
        .width('100%')

        Text(`${Format.count(facePersonPhotoCount(person))} 张 · 点击名称进入人物详情`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .width('100%')
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
      .onClick(() => {
        this.openPersonDetail(person);
      })

      Column({ space: 6 }) {
        Text('重命名')
          .fontSize(11)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ left: 6, right: 6, top: 4, bottom: 4 })
          .onClick(() => {
            this.showRenamePerson(person);
          })
        Text('管理')
          .fontSize(11)
          .fontColor(Theme.TEXT_SECONDARY)
          .padding({ left: 6, right: 6, top: 4, bottom: 4 })
          .onClick(() => {
            this.openPersonDetail(person);
          })
      }
      .alignItems(HorizontalAlign.End)
    }
    .width('100%')
    .padding(12)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  SelectionDot(uri: string) {
    Stack({ alignContent: Alignment.Center }) {
      Circle({ width: 22, height: 22 })
        .fill(this.isSelected(uri) ? Theme.ACCENT_CYAN : '#00000000')
        .stroke(this.isSelected(uri) ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
        .strokeWidth(1.5)
      if (this.isSelected(uri)) {
        Text('✓')
          .fontSize(12)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.ON_ACCENT)
      }
    }
    .onClick(() => {
      this.toggleSelection(uri);
    })
  }

  @Builder
  CleanupRow(item: CleanupSuggestion) {
    Row({ space: 10 }) {
      Row({ space: 10 }) {
        Column() {
          this.Thumb(item.uri, item.isVideo, 56, this.isSelected(item.uri), false)
        }

        Column({ space: 4 }) {
          Text(item.displayName)
            .fontSize(12)
            .fontColor(Theme.TEXT)
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .width('100%')
          Row({ space: 6 }) {
            Text(this.reasonLabel(item.reason))
              .fontSize(9)
              .fontColor(this.reasonColor(item.reason))
              .backgroundColor(Theme.SURFACE_HIGH)
              .borderRadius(6)
              .padding({ left: 5, right: 5, top: 2, bottom: 2 })
            Text(item.detail)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .maxLines(1)
              .textOverflow({ overflow: TextOverflow.Ellipsis })
              .layoutWeight(1)
          }
          .width('100%')
        }
        .layoutWeight(1)
        .alignItems(HorizontalAlign.Start)
      }
      .layoutWeight(1)
      .onClick(() => {
        if (this.ignoreClickAfterLongPress()) {
          return;
        }
        this.openCleanup(item);
      })
      .gesture(LongPressGesture({ repeat: false, duration: 380 })
        .onAction(() => {
          this.lastLongPressAt = Date.now();
          this.toggleSelection(item.uri);
        }))

      this.SelectionDot(item.uri)
    }
    .width('100%')
    .padding(10)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_SMALL)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  EventRow(event: EventGroup) {
    Row() {
      Column({ space: 3 }) {
        Text(event.title)
          .fontSize(13)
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
    .borderRadius(Theme.RADIUS_SMALL)
    .border({ width: 1, color: Theme.BORDER })
    .onClick(() => {
      this.openEvent(event);
    })
  }

  @Builder
  DuplicateSection() {
    this.SectionHeader(SECTION_DUPLICATES, '重复照片', `${this.groups().length} 组 · 点击查看原图`)
    if (!this.isCollapsed(SECTION_DUPLICATES)) {
      if (this.groups().length === 0) {
        this.HintRow('没有发现重复照片。快速扫描只追加新照片，深度扫描结果更完整。')
      } else {
        if (this.duplicateNonBestCount() > 0) {
          Row() {
            Text(`选中所有重复项（保留每组最佳，共 ${this.duplicateNonBestCount()} 项）`)
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .layoutWeight(1)
            Text('选中')
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .padding({ left: 8, right: 4, top: 6, bottom: 6 })
          }
          .width('100%')
          .padding({ left: 12, right: 12, top: 6, bottom: 6 })
          .backgroundColor(Theme.SURFACE)
          .borderRadius(Theme.RADIUS_SMALL)
          .border({ width: 1, color: Theme.BORDER })
          .onClick(() => {
            this.selectAllDuplicateNonBest();
          })
        }
        ForEach(this.groupsPreview(), (group: DuplicateGroup, index: number) => {
          Column() {
            this.DuplicateGroupCard(group, index)
          }
          .margin({ bottom: 10 })
        }, (group: DuplicateGroup): string => group.id)
        if (this.groups().length > this.groupsPreview().length) {
          Row({ space: 12 }) {
            Text(`已显示 ${this.groupsPreview().length} / ${this.groups().length} 组`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .layoutWeight(1)
            Text(`再显示 ${DUPLICATE_PAGE_SIZE} 组`)
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .padding({ left: 8, right: 4, top: 6, bottom: 6 })
              .onClick(() => {
                this.showMoreGroups();
              })
          }
          .width('100%')
        }
      }
    }
  }

  @Builder
  PeopleSection() {
    this.SectionHeader(SECTION_PEOPLE, '人物', `${this.people.length} 人 · 默认收起 · 实验性聚类`)
    if (!this.isCollapsed(SECTION_PEOPLE)) {
      if (this.people.length === 0) {
        this.HintRow(this.peopleEmptyHint());
      } else {
        ForEach(this.peoplePreview(), (person: FacePerson) => {
          Column() {
            this.PersonCard(person)
          }
          .margin({ bottom: 10 })
        }, (person: FacePerson): string => `person_${person.id}`)
        if (this.people.length > this.peoplePreview().length) {
          Text(`仅显示前 ${this.peoplePreview().length} 人，共 ${this.people.length} 人。`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
        }
      }
    }
  }

  @Builder
  CleanupSection(reason: CleanupReason, section: string, title: string, emptyHint: string) {
    this.SectionHeader(section, title, `${this.countByReason(reason)} 项 · 点击查看，右侧勾选或多选`)
    if (!this.isCollapsed(section)) {
      if (this.countByReason(reason) === 0) {
        this.HintRow(emptyHint)
      } else {
        ForEach(this.cleanupPreview(reason), (item: CleanupSuggestion) => {
          Column() {
            this.CleanupRow(item)
          }
          .margin({ bottom: 8 })
        }, (item: CleanupSuggestion): string => item.uri)
        if (this.countByReason(reason) > this.cleanupPreview(reason).length) {
          Row({ space: 12 }) {
            Text(`已显示 ${this.cleanupPreview(reason).length} / ${this.countByReason(reason)} 项`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .layoutWeight(1)
            Text(`再显示 ${CLEANUP_PAGE_SIZE} 项`)
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .padding({ left: 8, right: 4, top: 6, bottom: 6 })
              .onClick(() => {
                this.showMoreCleanup(reason);
              })
          }
          .width('100%')
        }
      }
    }
  }

  @Builder
  EventsSection() {
    this.SectionHeader(SECTION_EVENTS, '事件', `${this.events().length} 个事件 · 点击查看时间段`)
    if (!this.isCollapsed(SECTION_EVENTS)) {
      if (this.events().length === 0) {
        this.HintRow('暂无事件相册；深度扫描后按时间间隔自动聚类生成。')
      } else {
        ForEach(this.eventsPreview(), (event: EventGroup) => {
          Column() {
            this.EventRow(event)
          }
          .margin({ bottom: 8 })
        }, (event: EventGroup): string => event.id)
        if (this.events().length > this.eventsPreview().length) {
          Text(`仅显示最近 ${this.eventsPreview().length} 个事件。`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
        }
      }
    }
  }

  @Builder
  ResultContent() {
    Column({ space: 10 }) {
      if (this.isTruncated()) {
        Text(`本次已分析 ${this.scannedCountText()} 项；图库较大，深度扫描也受 5 万张上限保护。`)
          .fontSize(10)
          .fontColor(Theme.WARNING)
          .width('100%')
          .lineHeight(16)
      }
      if (this.failedCount() > 0) {
        Text(`${this.failedCount()} 张图片解码/分析失败，已跳过，不影响其他结果。`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(16)
      }
      if (this.stale) {
        this.StaleBanner()
      }

      this.DuplicateSection()
      this.PeopleSection()
      this.CleanupSection(CleanupReason.BLURRY, SECTION_BLURRY, '模糊废片',
        '没有发现清晰度明显偏低的照片。')
      this.CleanupSection(CleanupReason.OLD_SCREENSHOT, SECTION_OLD_SCREENSHOTS, '旧截图',
        '没有发现 30 天以上的旧截图。截图识别基于文件名；无相机 EXIF 且接近屏幕比例时也会兜底识别。')
      this.CleanupSection(CleanupReason.LARGE_VIDEO, SECTION_LARGE_VIDEOS, '大视频',
        '没有发现超过 200MB 的视频。')
      this.EventsSection()

      if (this.groups().length === 0 && this.cleanupItems().length === 0 &&
        this.events().length === 0 && this.people.length === 0) {
        Column({ space: 8 }) {
          Text('未发现明显需要清理的项目')
            .fontSize(14)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text('可尝试深度扫描：重复检测基于 dHash，模糊检测基于 Laplacian 方差，人物基于端侧人脸匹配。')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
            .lineHeight(17)
            .textAlign(TextAlign.Center)
        }
        .width('100%')
        .padding(24)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })
      }
    }
    .width('100%')
    .alignItems(HorizontalAlign.Start)
    .onAreaChange((_oldArea: Area, newArea: Area) => {
      const y: number = Number(newArea.position.y);
      if (Number.isFinite(y)) {
        this.resultContentTop = y;
      }
      this.updateStickySection();
    })
  }

  @Builder
  StickyHeader() {
    Column() {
      Row() {
        Text(this.stickySection)
          .fontSize(13)
          .fontWeight(FontWeight.Medium)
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
    .hitTestBehavior(HitTestMode.None)
  }

  @Builder
  SelectionBar() {
    Row({ space: 10 }) {
      Column({ space: 2 }) {
        Text(`已选 ${this.selectedUris.length} 项`)
          .fontSize(12)
          .fontColor(Theme.TEXT)
        Text(this.deleting ? '正在删除…' : '删除后移入系统回收站')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)

      Blank()

      Text('清空')
        .fontSize(12)
        .fontColor(Theme.TEXT_SECONDARY)
        .padding({ left: 8, right: 8, top: 6, bottom: 6 })
        .onClick(() => {
          if (!this.deleting) {
            this.clearSelection();
          }
        })
      Text(this.deleting ? '删除中…' : '删除选中')
        .fontSize(13)
        .fontWeight(FontWeight.Medium)
        .fontColor(this.deleting ? Theme.TEXT_MUTED : Theme.DANGER)
        .padding({ left: 14, right: 14, top: 9, bottom: 9 })
        .backgroundColor(Theme.SURFACE_HIGH)
        .borderRadius(19)
        .onClick(() => {
          if (!this.deleting) {
            this.confirmDelete();
          }
        })
    }
    .width('100%')
    .height(64)
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  RenameOverlay() {
    Stack({ alignContent: Alignment.Center }) {
      Rect()
        .width('100%')
        .height('100%')
        .fill('#99000000')
        .onClick(() => {
          this.renameVisible = false;
        })

      Column({ space: 14 }) {
        Text('重命名人物')
          .fontSize(17)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
          .width('100%')
        TextInput({ text: this.renameDraft, placeholder: '输入人物名称' })
          .width('100%')
          .height(44)
          .maxLength(40)
          .backgroundColor(Theme.SURFACE_HIGH)
          .fontColor(Theme.TEXT)
          .placeholderColor(Theme.TEXT_MUTED)
          .onChange((value: string) => {
            this.renameDraft = value;
          })
        Row({ space: 10 }) {
          Button('取消')
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(38)
            .fontSize(13)
            .fontColor(Theme.TEXT)
            .backgroundColor(Theme.SURFACE_HIGH)
            .onClick(() => {
              this.renameVisible = false;
            })
          Button('保存')
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(38)
            .fontSize(13)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .onClick(() => {
              this.confirmRenamePerson();
            })
        }
        .width('100%')
      }
      .width('86%')
      .padding(18)
      .backgroundColor(Theme.SURFACE)
      .borderRadius(Theme.RADIUS_CARD)
      .border({ width: 1, color: Theme.BORDER })
    }
    .width('100%')
    .height('100%')
  }

  build() {
    Stack({ alignContent: Alignment.TopStart }) {
      Column() {
        this.Header()

        if (this.errorMessage.length > 0) {
          Row({ space: 8 }) {
            Text(this.errorMessage)
              .fontSize(11)
              .fontColor(Theme.DANGER)
              .layoutWeight(1)
              .maxLines(2)
            Text('重试')
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .onClick(() => {
                this.onDeepScan();
              })
          }
          .width('100%')
          .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: 8, bottom: 8 })
        }

        Stack({ alignContent: Alignment.TopStart }) {
          Scroll(this.contentScroller) {
            Column({ space: 12 }) {
              this.ScanCard()
              if (this.hasResult() || this.people.length > 0) {
                this.StatsRow()
                if (!this.scanning && this.cleanupItems().length > 0) {
                  this.ActionRow()
                }
                if (this.hasResult()) {
                  this.ResultContent()
                } else {
                  this.PeopleSection()
                }
              }
            }
            .width('100%')
            .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, bottom: 24 })
            .alignItems(HorizontalAlign.Start)
          }
          .width('100%')
          .height('100%')
          .scrollBar(BarState.Off)
          .onDidScroll((_xOffset: number, _yOffset: number, _scrollState: ScrollState) => {
            this.updateStickySection();
          })
          .onScrollStop(() => {
            this.updateStickySection();
          })

          if (this.stickySection.length > 0) {
            this.StickyHeader()
          }
        }
        .width('100%')
        .layoutWeight(1)

        if (this.selectedUris.length > 0 || this.deleting) {
          this.SelectionBar()
        }
      }
      .width('100%')
      .height('100%')
      .backgroundColor(Theme.BG)

      if (this.renameVisible) {
        this.RenameOverlay()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}
