import { common } from '@kit.AbilityKit';
import { BusinessError, pasteboard } from '@kit.BasicServicesKit';
import { router } from '@kit.ArkUI';
import { image } from '@kit.ImageKit';
import { CancelToken, delay, describeError, isCancelledError } from '../common/Async';
import { AutoGrade, AutoSuggestion } from '../common/AutoGrade';
import { Format } from '../common/Format';
import {
  BeautifyParams,
  cloneBeautifyParams,
  cloneCurveSet,
  cloneEditState,
  cloneGradeParams,
  cloneLocalMask,
  cloneLogParams,
  cloneWheels,
  createLinearMask,
  createRadialMask,
  createRangeMask,
  CurveMath,
  CurvePoint,
  CurveSet,
  defaultBeautify,
  defaultCurvePoints,
  defaultCurves,
  defaultGrade,
  defaultLog,
  defaultWheels,
  EditState,
  GradeParams,
  LogKind,
  LogParams,
  LocalMask,
  MaskKind,
  RenderContext,
  WheelGroup,
  WheelValue,
  Wheels
} from '../common/Grading';
import { Interop } from '../common/Interop';
import { Logger } from '../common/Logger';
import { Lut3D, LutPresetDescriptor, LutPresets } from '../common/Lut';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { RenderResult, Renderer, RenderRequest } from '../common/Renderer';
import { DecodedRecipe, RecipeCodec, RecipeIO } from '../common/Recipe';
import { Settings } from '../common/Settings';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { EditorRouteParams, MediaEntry } from '../common/Types';
import { ColorWheelPad } from '../components/ColorWheelPad';
import { CurveChart } from '../components/CurveChart';

const PREVIEW_MAX_DIM: number = 1280;
const PRESET_THUMB_DIM: number = 96;
/** 默认保存/高清导出的最长边预算；预览 PixelMap 只用于显示，不直接保存。 */
const EXPORT_MAX_DIM: number = 3072;
const ROWS_PER_CHUNK: number = 64;
const MAX_LOCAL_MASKS: number = 8;
const MAX_HISTORY: number = 30;
/** 参数面板高度：clamp(208, 可用高度×30%, 300)（规范 6.7.1）。 */
const PANEL_MIN_HEIGHT: number = 208;
const PANEL_MAX_HEIGHT: number = 300;
/** 横屏/平板右侧面板宽度（规范 6.7.1：右 40%，预览最小 320 宽）。 */
const SIDE_PANEL_MAX_WIDTH: number = 400;
const SIDE_PANEL_MIN_WIDTH: number = 280;

interface PresetCardModel {
  id: string;
  name: string;
  description: string;
  pixelMap: image.PixelMap | null;
}

interface RgbaImage {
  buffer: ArrayBuffer;
  width: number;
  height: number;
}

function copyCurvePoints(points: CurvePoint[]): CurvePoint[] {
  const copy: CurvePoint[] = [];
  for (let i = 0; i < points.length; i++) {
    copy.push({ x: points[i].x, y: points[i].y });
  }
  return copy;
}

function curvePointsOf(set: CurveSet, channel: number): CurvePoint[] {
  if (channel === 1) {
    return copyCurvePoints(set.rgb);
  }
  if (channel === 2) {
    return copyCurvePoints(set.r);
  }
  if (channel === 3) {
    return copyCurvePoints(set.g);
  }
  if (channel === 4) {
    return copyCurvePoints(set.b);
  }
  return copyCurvePoints(set.luma);
}

function maskKindLabel(kind: MaskKind): string {
  if (kind === MaskKind.LINEAR) {
    return '线性';
  }
  if (kind === MaskKind.RANGE) {
    return '范围';
  }
  return '径向';
}

/**
 * 编辑器：9 工具（滤镜/色轮/调色/曲线/Log/局部/智能/美化/信息）。
 *
 * - 预览最长边 1280 采样，参数变化 150ms 防抖、旧渲染令牌作废；
 * - 默认“保存副本”与“高清”都按导出预算（最长边 3072，受内存/原图限制）重新渲染；
 *   预览 PixelMap 只用于显示，不再把 1280 预览直接保存（规范 8.6）；
 * - 保存前显示阶段/百分比，可取消；保存中禁止返回或重复保存；
 * - 撤销/重做保存 EditState 快照（最多 30 步）；
 * - 所有操作不覆盖原图，保存成功通知媒体库刷新。
 */
@Entry
@Component
struct EditorPage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;

  @State loading: boolean = true;
  @State loadError: string = '';
  @State hasImage: boolean = false;
  @State sourceWidth: number = 0;
  @State sourceHeight: number = 0;
  @State previewPixelMap: image.PixelMap | null = null;
  @State originalPixelMap: image.PixelMap | null = null;
  @State presetCards: PresetCardModel[] = [];
  @State selectedPresetId: string = 'identity';
  @State strength: number = 100;
  @State lutCategory: string = '热门';
  @State favoriteIds: string[] = [];

  @State toolIndex: number = 0;
  @State grade: GradeParams = defaultGrade();
  @State wheels: Wheels = defaultWheels();
  @State curves: CurveSet = defaultCurves();
  @State logParams: LogParams = defaultLog();
  @State locals: LocalMask[] = [];
  @State beautify: BeautifyParams = defaultBeautify();
  @State autoLabel: string = '';
  @State autoSuggestions: AutoSuggestion[] = [];
  @State analyzing: boolean = false;
  @State wheelChannel: number = 0;
  @State curveChannel: number = 0;
  @State curvePoints: CurvePoint[] = defaultCurvePoints();
  @State selectedMaskIndex: number = -1;
  @State showMaskOverlay: boolean = false;

  @State showOriginal: boolean = false;
  @State splitEnabled: boolean = false;
  @State splitRatio: number = 50;

  @State processing: boolean = false;
  @State renderProgress: number = 0;
  @State saving: boolean = false;
  @State saveProgress: number = 0;
  @State savePhase: string = '';
  @State statusMessage: string = '';
  @State dirty: boolean = false;
  @State showDirtyDialog: boolean = false;
  @State undoDepth: number = 0;
  @State redoDepth: number = 0;
  @State infoEntry: MediaEntry | null = null;
  @State previewWidth: number = 360;
  @State previewHeight: number = 300;
  @State windowWidth: number = 0;
  @State windowHeight: number = 0;

  private uri: string = '';
  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private sourceBuffer: ArrayBuffer | null = null;
  private alive: boolean = true;
  private loadToken: number = 0;
  private renderToken: number = 0;
  private presetToken: number = 0;
  private debounceTimer: number = -1;
  private wheelTimer: number = -1;
  private curveTimer: number = -1;
  private splitStartRatio: number = 50;
  private pendingSnapshot: string = '';
  private undoStack: string[] = [];
  private redoStack: string[] = [];
  private initialSnapshot: string = '';
  private wheelHistoryPending: boolean = false;
  private wheelHistoryBefore: string = '';
  private curveHistoryPending: boolean = false;
  private curveHistoryBefore: string = '';
  private saveToken: CancelToken = new CancelToken();

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.favoriteIds = Settings.getLutFavorites();
    this.readParams();
    if (this.uri.length === 0) {
      this.loading = false;
      this.loadError = '未收到有效的照片地址';
      return;
    }
    this.loadOriginal();
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.loadToken++;
    this.renderToken++;
    this.presetToken++;
    this.saveToken.cancel();
    if (this.debounceTimer >= 0) {
      clearTimeout(this.debounceTimer);
      this.debounceTimer = -1;
    }
    if (this.wheelTimer >= 0) {
      clearTimeout(this.wheelTimer);
      this.wheelTimer = -1;
    }
    if (this.curveTimer >= 0) {
      clearTimeout(this.curveTimer);
      this.curveTimer = -1;
    }
    this.releasePreview();
    this.releaseOriginal();
    this.releasePresetCards(this.presetCards);
    this.presetCards = [];
    this.sourceBuffer = null;
    this.undoStack = [];
    this.redoStack = [];
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  onBackPress(): boolean {
    if (this.saving) {
      AlertDialog.show({
        title: '正在保存',
        message: '保存任务尚未完成，是否取消并退出？',
        autoCancel: true,
        alignment: DialogAlignment.Center,
        primaryButton: {
          value: '继续保存',
          fontColor: Theme.TEXT_SECONDARY,
          action: () => {
          }
        },
        secondaryButton: {
          value: '取消保存',
          fontColor: Theme.DANGER,
          action: () => {
            this.saveToken.cancel();
          }
        }
      });
      return true;
    }
    if (this.showDirtyDialog) {
      // 对话框打开时返回键只关闭对话框（继续编辑），不退出页面。
      this.showDirtyDialog = false;
      return true;
    }
    if (this.dirty) {
      // 三个动作的语义固定：放弃修改 / 继续编辑 / 保存副本（规范 6.7.1）。
      this.showDirtyDialog = true;
      return true;
    }
    return false;
  }

  private async saveCopyAndExit(): Promise<void> {
    this.showDirtyDialog = false;
    const saved = await this.quickSave();
    if (saved && this.alive) {
      router.back();
    }
  }

  private readParams(): void {
    let params: EditorRouteParams | undefined = undefined;
    try {
      params = router.getParams() as EditorRouteParams;
    } catch (err) {
      params = undefined;
    }
    if (params === undefined || params === null) {
      return;
    }
    if (typeof params.uri === 'string' && params.uri.length <= 4096 && params.uri.indexOf('file://') === 0) {
      this.uri = params.uri;
    }
  }

  // ---------------- 状态与历史 ----------------

  private buildState(): EditState {
    const state: EditState = {
      presetId: this.selectedPresetId,
      strength: this.strength,
      grade: this.grade,
      wheels: this.wheels,
      curves: this.curves,
      log: this.logParams,
      locals: this.locals,
      beautify: this.beautify,
      autoLabel: this.autoLabel
    };
    return cloneEditState(state);
  }

  private snapshot(): string {
    return JSON.stringify(this.buildState());
  }

  private markDirty(): void {
    this.dirty = true;
  }

  private beginChange(): void {
    this.pendingSnapshot = this.snapshot();
  }

  private commitChange(): void {
    if (this.pendingSnapshot.length === 0) {
      return;
    }
    if (this.pendingSnapshot !== this.snapshot()) {
      this.pushUndoSnapshot(this.pendingSnapshot);
    }
    this.pendingSnapshot = '';
  }

  private pushUndoSnapshot(snapshot: string): void {
    if (snapshot.length === 0) {
      return;
    }
    this.undoStack.push(snapshot);
    if (this.undoStack.length > MAX_HISTORY) {
      this.undoStack.shift();
    }
    this.redoStack = [];
    this.undoDepth = this.undoStack.length;
    this.redoDepth = 0;
  }

  private pushUndoNow(): void {
    this.pushUndoSnapshot(this.snapshot());
  }

  private applyState(state: EditState): void {
    const next = cloneEditState(state);
    this.selectedPresetId = next.presetId;
    this.strength = next.strength;
    this.grade = next.grade;
    this.wheels = next.wheels;
    this.curves = next.curves;
    this.logParams = next.log;
    this.locals = next.locals;
    this.beautify = next.beautify;
    this.autoLabel = next.autoLabel;
    this.curvePoints = curvePointsOf(next.curves, this.curveChannel);
    if (this.selectedMaskIndex >= this.locals.length) {
      this.selectedMaskIndex = this.locals.length - 1;
    }
    this.dirty = this.snapshot() !== this.initialSnapshot;
    this.scheduleRender(true);
  }

  private undo(): void {
    if (this.undoStack.length === 0 || this.saving) {
      return;
    }
    const current = this.snapshot();
    const previous = this.undoStack.pop();
    if (previous === undefined) {
      return;
    }
    this.redoStack.push(current);
    this.undoDepth = this.undoStack.length;
    this.redoDepth = this.redoStack.length;
    try {
      this.applyState(JSON.parse(previous) as EditState);
    } catch (err) {
      Logger.warn('撤销快照解析失败');
    }
  }

  private redo(): void {
    if (this.redoStack.length === 0 || this.saving) {
      return;
    }
    const current = this.snapshot();
    const next = this.redoStack.pop();
    if (next === undefined) {
      return;
    }
    this.undoStack.push(current);
    if (this.undoStack.length > MAX_HISTORY) {
      this.undoStack.shift();
    }
    this.undoDepth = this.undoStack.length;
    this.redoDepth = this.redoStack.length;
    try {
      this.applyState(JSON.parse(next) as EditState);
    } catch (err) {
      Logger.warn('重做快照解析失败');
    }
  }

  // ---------------- 加载 ----------------

  private async loadOriginal(): Promise<void> {
    const lib = this.lib;
    if (lib === undefined) {
      return;
    }
    const token = ++this.loadToken;
    this.renderToken++;
    this.presetToken++;
    this.processing = false;
    this.renderProgress = 0;
    if (this.debounceTimer >= 0) {
      clearTimeout(this.debounceTimer);
      this.debounceTimer = -1;
    }
    this.loading = true;
    this.loadError = '';
    this.hasImage = false;
    this.releasePreview();
    this.releaseOriginal();
    this.releasePresetCards(this.presetCards);
    this.presetCards = [];
    this.sourceBuffer = null;

    let pixelMap: image.PixelMap | null = null;
    try {
      pixelMap = await lib.loadSampledPixelMap(this.uri, PREVIEW_MAX_DIM);
      if (!this.alive || token !== this.loadToken) {
        return;
      }
      const info = await pixelMap.getImageInfo();
      const width = Math.floor(info.size.width);
      const height = Math.floor(info.size.height);
      if (!Number.isFinite(width) || !Number.isFinite(height) || width < 2 || height < 2) {
        throw new Error('图片尺寸无效');
      }
      const buffer = new ArrayBuffer(width * height * 4);
      await pixelMap.readPixelsToBuffer(buffer);
      if (!this.alive || token !== this.loadToken) {
        return;
      }
      this.sourceBuffer = buffer;
      this.sourceWidth = width;
      this.sourceHeight = height;
      try {
        const original = await this.createPixelMap(buffer.slice(0), width, height);
        if (!this.alive || token !== this.loadToken) {
          original.release().catch((releaseErr: BusinessError) => {
            // 页面已销毁
          });
          return;
        }
        this.originalPixelMap = original;
      } catch (err) {
        this.originalPixelMap = null;
      }
      this.hasImage = true;
      this.loading = false;
      this.initialSnapshot = this.snapshot();
      this.dirty = false;
      this.undoStack = [];
      this.redoStack = [];
      this.undoDepth = 0;
      this.redoDepth = 0;
      this.buildPresetThumbnails();
      this.scheduleRender(true);
      this.loadEntryInfo(token);
    } catch (err) {
      if (token !== this.loadToken || !this.alive) {
        return;
      }
      const error = err as Error;
      if (isCancelledError(error)) {
        return;
      }
      const be = error as BusinessError;
      if (isPermissionDenied(be)) {
        this.loadError = '相册权限不可用，请返回首页重新授权';
      } else {
        this.loadError = Format.friendlyError(describeError(error));
      }
      this.loading = false;
      Logger.warn(`编辑器加载原图失败: ${describeError(error)}`);
    } finally {
      if (pixelMap !== null) {
        try {
          pixelMap.release().catch((releaseErr: BusinessError) => {
            // 已释放
          });
        } catch (err) {
          // 已释放
        }
      }
    }
  }

  private async loadEntryInfo(token: number): Promise<void> {
    const lib = this.lib;
    if (lib === undefined) {
      return;
    }
    try {
      const info = await lib.queryEntryByUri(this.uri);
      if (this.alive && token === this.loadToken && info !== undefined) {
        this.infoEntry = info;
      }
    } catch (err) {
      // 元数据缺失不影响编辑
    }
  }

  private downsampleRgba(source: ArrayBuffer, sourceWidth: number, sourceHeight: number,
    maxDim: number): RgbaImage {
    const scale = Math.min(1, maxDim / Math.max(sourceWidth, sourceHeight));
    const width = Math.max(1, Math.round(sourceWidth * scale));
    const height = Math.max(1, Math.round(sourceHeight * scale));
    const src = new Uint8Array(source);
    const dst = new Uint8Array(width * height * 4);
    for (let y = 0; y < height; y++) {
      let sourceY = Math.floor(y * sourceHeight / height);
      if (sourceY >= sourceHeight) {
        sourceY = sourceHeight - 1;
      }
      for (let x = 0; x < width; x++) {
        let sourceX = Math.floor(x * sourceWidth / width);
        if (sourceX >= sourceWidth) {
          sourceX = sourceWidth - 1;
        }
        const srcIndex = (sourceY * sourceWidth + sourceX) * 4;
        const dstIndex = (y * width + x) * 4;
        dst[dstIndex] = src[srcIndex];
        dst[dstIndex + 1] = src[srcIndex + 1];
        dst[dstIndex + 2] = src[srcIndex + 2];
        dst[dstIndex + 3] = src[srcIndex + 3];
      }
    }
    const result: RgbaImage = { buffer: dst.buffer as ArrayBuffer, width: width, height: height };
    return result;
  }

  private async buildPresetThumbnails(): Promise<void> {
    try {
      const source = this.sourceBuffer;
      if (source === null) {
        return;
      }
      const token = ++this.presetToken;
      const thumb = this.downsampleRgba(source, this.sourceWidth, this.sourceHeight, PRESET_THUMB_DIM);
      const descriptors: LutPresetDescriptor[] = LutPresets.descriptors();
      const cards: PresetCardModel[] = [];
      for (let i = 0; i < descriptors.length; i++) {
        if (!this.alive || token !== this.presetToken) {
          this.releasePresetCards(cards);
          return;
        }
        const descriptor = descriptors[i];
        try {
          const copy = new Uint8Array(thumb.buffer.slice(0));
          if (descriptor.id !== 'identity') {
            const lut = LutPresets.get(descriptor.id);
            lut.applyToRgbaRows(copy, thumb.width, thumb.height, 1.0, 0, thumb.height);
          }
          const pixelMap = await this.createPixelMap(copy.buffer as ArrayBuffer, thumb.width, thumb.height);
          const card: PresetCardModel = {
            id: descriptor.id,
            name: descriptor.name,
            description: descriptor.description,
            pixelMap: pixelMap
          };
          cards.push(card);
        } catch (err) {
          Logger.warn(`生成预设缩略图失败 ${descriptor.id}`);
        }
        if (i % 4 === 3) {
          await delay(0);
        }
      }
      if (!this.alive || token !== this.presetToken) {
        this.releasePresetCards(cards);
        return;
      }
      const old = this.presetCards;
      this.presetCards = cards;
      if (old.length > 0) {
        setTimeout(() => {
          this.releasePresetCards(old);
        }, 200);
      }
    } catch (err) {
      Logger.warn('生成预设缩略图异常');
    }
  }

  // ---------------- 渲染 ----------------

  private scheduleRender(immediate: boolean): void {
    if (this.debounceTimer >= 0) {
      clearTimeout(this.debounceTimer);
      this.debounceTimer = -1;
    }
    if (immediate) {
      this.renderNow();
      return;
    }
    this.debounceTimer = setTimeout(() => {
      this.debounceTimer = -1;
      this.renderNow();
    }, 150);
  }

  private async renderNow(): Promise<void> {
    const source = this.sourceBuffer;
    if (source === null || !this.hasImage || this.saving) {
      return;
    }
    const token = ++this.renderToken;
    const state = this.buildState();
    const width = this.sourceWidth;
    const height = this.sourceHeight;
    this.processing = true;
    this.renderProgress = 0;
    try {
      let lut: Lut3D | null = null;
      if (state.presetId !== 'identity' && state.strength > 0) {
        lut = LutPresets.get(state.presetId);
      }
      const context = new RenderContext(width, height, state, lut);
      const output = new Uint8Array(source.slice(0));
      for (let start = 0; start < height; start += ROWS_PER_CHUNK) {
        if (!this.alive || token !== this.renderToken) {
          return;
        }
        const end = Math.min(height, start + ROWS_PER_CHUNK);
        context.applyRows(output, start, end);
        const percent = Math.min(99, Math.round(end * 100 / height));
        if (percent !== this.renderProgress) {
          this.renderProgress = percent;
        }
        await delay(0);
      }
      if (!this.alive || token !== this.renderToken) {
        return;
      }
      const pixelMap = await this.createPixelMap(output.buffer as ArrayBuffer, width, height);
      if (!this.alive || token !== this.renderToken) {
        try {
          pixelMap.release().catch((releaseErr: BusinessError) => {
            // 过期结果
          });
        } catch (err) {
          // 过期结果
        }
        return;
      }
      const old = this.previewPixelMap;
      this.previewPixelMap = pixelMap;
      this.renderProgress = 100;
      if (old !== null) {
        setTimeout(() => {
          try {
            old.release().catch((releaseErr: BusinessError) => {
              // 已释放
            });
          } catch (err) {
            // 已释放
          }
        }, 160);
      }
    } catch (err) {
      if (token === this.renderToken) {
        const error = err as Error;
        this.statusMessage = `渲染失败：${Format.friendlyError(describeError(error))}`;
        Logger.error(`编辑预览渲染失败: ${describeError(error)}`);
      }
    } finally {
      if (token === this.renderToken && this.alive) {
        this.processing = false;
      }
    }
  }

  private createPixelMap(buffer: ArrayBuffer, width: number, height: number): Promise<image.PixelMap> {
    const options: image.InitializationOptions = {
      size: { width: width, height: height },
      pixelFormat: image.PixelMapFormat.RGBA_8888,
      editable: false
    };
    return image.createPixelMap(buffer, options);
  }

  private releasePreview(): void {
    const old = this.previewPixelMap;
    this.previewPixelMap = null;
    if (old === null) {
      return;
    }
    setTimeout(() => {
      old.release().catch((releaseErr: BusinessError) => {
        // 已释放
      });
    }, 100);
  }

  private releaseOriginal(): void {
    const old = this.originalPixelMap;
    this.originalPixelMap = null;
    if (old === null) {
      return;
    }
    setTimeout(() => {
      old.release().catch((releaseErr: BusinessError) => {
        // 已释放
      });
    }, 100);
  }

  private releasePresetCards(cards: PresetCardModel[]): void {
    for (let i = 0; i < cards.length; i++) {
      const pixelMap = cards[i].pixelMap;
      if (pixelMap !== null) {
        try {
          pixelMap.release().catch((releaseErr: BusinessError) => {
            // 已释放
          });
        } catch (err) {
          // 可能已释放
        }
      }
    }
  }

  // ---------------- 编辑操作 ----------------

  private changeGrade(key: string, value: number): void {
    const next = cloneGradeParams(this.grade);
    if (key === 'exposure') {
      next.exposure = Math.round(value * 10) / 10;
    } else if (key === 'contrast') {
      next.contrast = Math.round(value);
    } else if (key === 'highlights') {
      next.highlights = Math.round(value);
    } else if (key === 'shadows') {
      next.shadows = Math.round(value);
    } else if (key === 'temperature') {
      next.temperature = Math.round(value);
    } else if (key === 'tint') {
      next.tint = Math.round(value);
    } else if (key === 'saturation') {
      next.saturation = Math.round(value);
    } else if (key === 'vibrance') {
      next.vibrance = Math.round(value);
    } else if (key === 'clarity') {
      next.clarity = Math.round(value);
    } else if (key === 'vignette') {
      next.vignette = Math.round(value);
    } else if (key === 'grain') {
      next.grain = Math.round(value);
    }
    this.grade = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private selectPreset(id: string): void {
    if (this.selectedPresetId === id || this.saving) {
      return;
    }
    this.pushUndoNow();
    this.selectedPresetId = id;
    if (id === 'identity') {
      this.strength = 100;
    } else if (this.strength <= 0) {
      this.strength = 80;
    }
    this.markDirty();
    this.scheduleRender(false);
  }

  private changeStrength(value: number): void {
    const rounded = Math.round(value);
    if (rounded === this.strength) {
      return;
    }
    this.strength = rounded;
    this.markDirty();
    this.scheduleRender(false);
  }

  private toggleFavorite(id: string): void {
    if (id === 'identity') {
      return;
    }
    const added = Settings.toggleLutFavorite(id);
    this.favoriteIds = Settings.getLutFavorites();
    Toast.show(added ? `已收藏「${LutPresets.nameOf(id)}」` : `已取消收藏「${LutPresets.nameOf(id)}」`);
  }

  private wheelValueOf(group: WheelGroup, channel: number): WheelValue {
    if (channel === 1) {
      return group.r;
    }
    if (channel === 2) {
      return group.g;
    }
    if (channel === 3) {
      return group.b;
    }
    return group.master;
  }

  private wheelValue(groupIndex: number, channel: number): WheelValue {
    if (groupIndex === 1) {
      return this.wheelValueOf(this.wheels.gamma, channel);
    }
    if (groupIndex === 2) {
      return this.wheelValueOf(this.wheels.gain, channel);
    }
    return this.wheelValueOf(this.wheels.lift, channel);
  }

  private changeWheel(groupIndex: number, hue: number, strength: number): void {
    if (!this.wheelHistoryPending) {
      this.wheelHistoryPending = true;
      this.wheelHistoryBefore = this.snapshot();
    }
    if (this.wheelTimer >= 0) {
      clearTimeout(this.wheelTimer);
    }
    this.wheelTimer = setTimeout(() => {
      this.wheelTimer = -1;
      if (this.wheelHistoryPending) {
        this.wheelHistoryPending = false;
        this.pushUndoSnapshot(this.wheelHistoryBefore);
      }
    }, 600);
    const next = cloneWheels(this.wheels);
    const group = groupIndex === 1 ? next.gamma : (groupIndex === 2 ? next.gain : next.lift);
    const value = this.wheelValueOf(group, this.wheelChannel);
    value.hue = Math.round(hue) % 360;
    value.strength = Math.round(strength);
    this.wheels = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private switchWheelChannel(channel: number): void {
    this.wheelChannel = channel;
  }

  private resetWheels(): void {
    this.pushUndoNow();
    this.wheels = defaultWheels();
    this.markDirty();
    this.scheduleRender(false);
  }

  private switchCurveChannel(channel: number): void {
    if (channel === this.curveChannel) {
      return;
    }
    this.curveChannel = channel;
    this.curvePoints = curvePointsOf(this.curves, channel);
  }

  private changeCurve(points: CurvePoint[]): void {
    if (!this.curveHistoryPending) {
      this.curveHistoryPending = true;
      this.curveHistoryBefore = this.snapshot();
    }
    if (this.curveTimer >= 0) {
      clearTimeout(this.curveTimer);
    }
    this.curveTimer = setTimeout(() => {
      this.curveTimer = -1;
      if (this.curveHistoryPending) {
        this.curveHistoryPending = false;
        this.pushUndoSnapshot(this.curveHistoryBefore);
      }
    }, 600);
    const normalized = CurveMath.normalize(points);
    this.curvePoints = normalized;
    const next = cloneCurveSet(this.curves);
    if (this.curveChannel === 1) {
      next.rgb = normalized;
    } else if (this.curveChannel === 2) {
      next.r = normalized;
    } else if (this.curveChannel === 3) {
      next.g = normalized;
    } else if (this.curveChannel === 4) {
      next.b = normalized;
    } else {
      next.luma = normalized;
    }
    this.curves = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private resetCurve(): void {
    this.pushUndoNow();
    const next = cloneCurveSet(this.curves);
    const points = defaultCurvePoints();
    if (this.curveChannel === 1) {
      next.rgb = points;
    } else if (this.curveChannel === 2) {
      next.r = points;
    } else if (this.curveChannel === 3) {
      next.g = points;
    } else if (this.curveChannel === 4) {
      next.b = points;
    } else {
      next.luma = points;
    }
    this.curves = next;
    this.curvePoints = copyCurvePoints(points);
    this.markDirty();
    this.scheduleRender(false);
  }

  private selectLog(kind: LogKind): void {
    if (this.logParams.kind === kind || this.saving) {
      return;
    }
    this.pushUndoNow();
    const next = cloneLogParams(this.logParams);
    next.kind = kind;
    this.logParams = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private changeLogStrength(value: number): void {
    const next = cloneLogParams(this.logParams);
    next.strength = Math.round(value);
    this.logParams = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private changeBeautify(key: string, value: number): void {
    const next = cloneBeautifyParams(this.beautify);
    if (key === 'smooth') {
      next.smooth = Math.round(value);
    } else if (key === 'brighten') {
      next.brighten = Math.round(value);
    } else if (key === 'warm') {
      next.warm = Math.round(value);
    }
    this.beautify = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private toggleBeautify(isOn: boolean): void {
    const next = cloneBeautifyParams(this.beautify);
    next.enabled = isOn;
    this.beautify = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  // ---------------- 局部遮罩 ----------------

  private addMask(kind: MaskKind): void {
    if (this.locals.length >= MAX_LOCAL_MASKS) {
      Toast.show(`最多 ${MAX_LOCAL_MASKS} 个局部调整`);
      return;
    }
    this.pushUndoNow();
    let mask: LocalMask;
    if (kind === MaskKind.LINEAR) {
      mask = createLinearMask(this.locals.length);
    } else if (kind === MaskKind.RANGE) {
      mask = createRangeMask(this.locals.length);
    } else {
      mask = createRadialMask(this.locals.length);
    }
    const next = this.locals.slice(0);
    next.push(mask);
    this.locals = next;
    this.selectedMaskIndex = next.length - 1;
    this.showMaskOverlay = true;
    this.markDirty();
    this.scheduleRender(false);
  }

  private selectMask(index: number): void {
    this.selectedMaskIndex = index;
  }

  private toggleMask(index: number, enabled: boolean): void {
    this.updateMask(index, (mask: LocalMask) => {
      mask.enabled = enabled;
    });
  }

  private deleteMask(index: number): void {
    if (index < 0 || index >= this.locals.length) {
      return;
    }
    this.pushUndoNow();
    const next = this.locals.slice(0);
    next.splice(index, 1);
    this.locals = next;
    if (this.selectedMaskIndex >= this.locals.length) {
      this.selectedMaskIndex = this.locals.length - 1;
    }
    this.markDirty();
    this.scheduleRender(false);
  }

  private updateMask(index: number, mutate: (mask: LocalMask) => void): void {
    if (index < 0 || index >= this.locals.length) {
      return;
    }
    const next = this.locals.slice(0);
    const copy = cloneLocalMask(next[index]);
    mutate(copy);
    next[index] = copy;
    this.locals = next;
    this.markDirty();
    this.scheduleRender(false);
  }

  private changeMask(key: string, value: number): void {
    this.updateMask(this.selectedMaskIndex, (mask: LocalMask) => {
      if (key === 'exposure') {
        mask.exposure = Math.round(value * 10) / 10;
      } else if (key === 'contrast') {
        mask.contrast = Math.round(value);
      } else if (key === 'saturation') {
        mask.saturation = Math.round(value);
      } else if (key === 'temperature') {
        mask.temperature = Math.round(value);
      } else if (key === 'feather') {
        mask.feather = Math.round(value);
      } else if (key === 'strength') {
        mask.strength = Math.round(value);
      } else if (key === 'radius') {
        mask.radiusX = Math.max(0.05, value / 100);
        mask.radiusY = Math.max(0.05, value / 100);
      } else if (key === 'centerX') {
        mask.centerX = Math.min(1, Math.max(0, value / 100));
      } else if (key === 'centerY') {
        mask.centerY = Math.min(1, Math.max(0, value / 100));
      } else if (key === 'angle') {
        mask.angle = Math.round(value);
      } else if (key === 'position') {
        mask.position = Math.round(value);
      } else if (key === 'width') {
        mask.width = Math.round(value);
      } else if (key === 'lumaMin') {
        mask.lumaMin = Math.round(value);
        if (mask.lumaMin > mask.lumaMax) {
          mask.lumaMax = mask.lumaMin;
        }
      } else if (key === 'lumaMax') {
        mask.lumaMax = Math.round(value);
        if (mask.lumaMax < mask.lumaMin) {
          mask.lumaMin = mask.lumaMax;
        }
      } else if (key === 'colorTolerance') {
        mask.colorTolerance = Math.round(value);
      }
    });
  }

  // ---------------- 智能建议 ----------------

  private runAutoAnalyze(): void {
    const source = this.sourceBuffer;
    if (source === null || this.analyzing) {
      return;
    }
    this.analyzing = true;
    setTimeout(() => {
      if (!this.alive) {
        return;
      }
      try {
        this.autoSuggestions = AutoGrade.analyze(source, this.sourceWidth, this.sourceHeight);
        if (this.autoSuggestions.length === 0) {
          Toast.show('当前照片没有明显可应用的建议');
        }
      } catch (err) {
        Logger.warn(`自动调色分析失败: ${describeError(err as Error)}`);
        Toast.show('分析失败，请重试');
      } finally {
        if (this.alive) {
          this.analyzing = false;
        }
      }
    }, 10);
  }

  private applySuggestion(suggestion: AutoSuggestion): void {
    this.pushUndoNow();
    const next = AutoGrade.applySuggestion(this.buildState(), suggestion);
    this.applyState(next);
    this.toolIndex = 2;
    Toast.show(`已应用「${suggestion.name}」，可撤销`);
  }

  // ---------------- 保存 ----------------

  /**
   * 默认保存副本：不再编码 1280 预览，而是按导出预算重新渲染全分辨率/内存上限内的结果。
   * SaveButton 的临时授权会尽量直接使用；授权不足时自动回退系统“创建媒体资产”确认。
   * 返回 true 表示已成功保存到媒体库。
   */
  private async quickSave(): Promise<boolean> {
    const lib = this.lib;
    if (lib === undefined || this.saving) {
      return false;
    }
    if (this.processing || this.debounceTimer >= 0) {
      Toast.show('正在渲染，请稍候再保存');
      return false;
    }
    if (this.previewPixelMap === null) {
      Toast.show('暂无可保存的图片');
      return false;
    }
    this.saving = true;
    this.saveProgress = 0;
    this.savePhase = '正在按导出预算渲染…';
    this.saveToken = new CancelToken();
    const token: CancelToken = this.saveToken;
    let resultPath = '';
    let fileName = `LumaCraft_Edit_${Format.fileNameStamp(Date.now())}.jpg`;
    try {
      const baseName = this.infoEntry !== null ? this.infoEntry.displayName : 'Edit';
      const request: RenderRequest = {
        maxDim: EXPORT_MAX_DIM,
        format: 'jpeg',
        quality: 95,
        autoGrade: false,
        baseName: baseName,
        outputDir: this.context !== undefined ? `${this.context.filesDir}/edit_save` : '',
        originalWidth: this.infoEntry !== null ? this.infoEntry.width : this.sourceWidth,
        originalHeight: this.infoEntry !== null ? this.infoEntry.height : this.sourceHeight
      };
      const result: RenderResult = await Renderer.render(lib, this.uri, this.buildState(), request, token,
        (percent: number) => {
          if (this.alive) {
            this.saveProgress = percent;
            this.savePhase = percent < 90 ? `正在渲染并编码 ${percent}%…` : '正在保存到系统相册…';
          }
        });
      resultPath = result.path;
      fileName = result.fileName;
      if (token.isCancelled()) {
        throw new Error('用户取消');
      }
      this.saveProgress = 100;
      this.savePhase = '正在保存到系统相册…';
      await lib.saveImageToMediaLibrary(resultPath);
      if (this.context !== undefined) {
        Interop.emitMediaChanged(this.context);
      }
      const note = result.downsampled
        ? `（原图过大，已按 ${result.width}×${result.height} 降采样导出）`
        : `（${result.width}×${result.height}）`;
      this.statusMessage = `已保存副本：${fileName}${note}`;
      Toast.show('已保存到系统相册（新副本，原图未修改）');
      this.initialSnapshot = this.snapshot();
      this.dirty = false;
      return true;
    } catch (err) {
      return await this.handleSaveError(err as Error, resultPath, fileName);
    } finally {
      if (resultPath.length > 0 && this.lib !== undefined) {
        await this.lib.removeFileIfExists(resultPath);
      }
      if (this.alive) {
        this.saving = false;
        this.savePhase = '';
      }
    }
  }

  /** 保存失败降级：权限问题时尝试系统创建资产弹窗；返回是否最终保存成功。 */
  private async handleSaveError(error: Error, tempPath: string, fileName: string): Promise<boolean> {
    const lib = this.lib;
    if (lib === undefined) {
      return false;
    }
    const be = error as BusinessError;
    const message = describeError(error);
    if (isCancelledError(error) || this.saveToken.isCancelled() || message.indexOf('取消') >= 0) {
      this.statusMessage = '已取消保存副本';
      Toast.show('已取消保存副本');
      return false;
    }
    if (isPermissionDenied(be) && tempPath.length > 0) {
      try {
        await lib.saveImageViaCreationDialog(tempPath, fileName);
        if (this.context !== undefined) {
          Interop.emitMediaChanged(this.context);
        }
        this.statusMessage = `已通过系统授权保存副本：${fileName}`;
        Toast.show('已通过系统授权保存副本（原图未修改）');
        this.initialSnapshot = this.snapshot();
        this.dirty = false;
        return true;
      } catch (fallbackErr) {
        const fallbackMessage = describeError(fallbackErr as Error);
        if (fallbackMessage.indexOf('用户取消') >= 0) {
          this.statusMessage = '已取消保存副本';
          Toast.show('已取消保存副本');
          return false;
        }
        Logger.warn(`保存副本降级失败: ${fallbackMessage}`);
      }
    }
    if (isPermissionDenied(be)) {
      this.statusMessage = '保存被拒绝：请点击系统「保存」控件重新授权';
      Toast.show('保存被拒绝，请重试并在系统弹窗中允许');
    } else {
      this.statusMessage = `保存失败：${Format.friendlyError(message)}`;
      Toast.show($r('app.string.editor_save_failed'));
    }
    Logger.error(`保存编辑副本失败: ${message}`);
    return false;
  }

  private async exportHighQuality(): Promise<void> {
    const lib = this.lib;
    if (lib === undefined || this.saving || this.processing) {
      if (this.processing) {
        Toast.show('正在渲染预览，请稍候');
      }
      return;
    }
    this.saving = true;
    this.saveProgress = 0;
    this.savePhase = '正在准备全分辨率导出…';
    this.saveToken = new CancelToken();
    const token = this.saveToken;
    let resultPath = '';
    try {
      const baseName = this.infoEntry !== null ? this.infoEntry.displayName : 'Edit';
      const request: RenderRequest = {
        maxDim: EXPORT_MAX_DIM,
        format: 'jpeg',
        quality: 95,
        autoGrade: false,
        baseName: baseName,
        outputDir: this.context !== undefined ? `${this.context.filesDir}/edit_export` : '',
        originalWidth: this.infoEntry !== null ? this.infoEntry.width : this.sourceWidth,
        originalHeight: this.infoEntry !== null ? this.infoEntry.height : this.sourceHeight
      };
      const result: RenderResult = await Renderer.render(lib, this.uri, this.buildState(), request, token,
        (percent: number) => {
          if (this.alive) {
            this.saveProgress = percent;
            this.savePhase = percent < 90 ? `正在渲染并编码 ${percent}%…` : '正在保存到系统相册…';
          }
        });
      resultPath = result.path;
      if (token.isCancelled()) {
        throw new Error('用户取消');
      }
      this.savePhase = '正在等待系统保存确认…';
      await lib.saveImageViaCreationDialog(resultPath, result.fileName);
      if (this.context !== undefined) {
        Interop.emitMediaChanged(this.context);
      }
      const note = result.downsampled
        ? `（原图过大，已按 ${result.width}×${result.height} 导出）`
        : `（${result.width}×${result.height}）`;
      this.statusMessage = `已导出高清副本：${result.fileName}${note}`;
      Toast.show('已导出高清副本（原图未修改）');
      this.initialSnapshot = this.snapshot();
      this.dirty = false;
    } catch (err) {
      const error = err as Error;
      const message = describeError(error);
      if (token.isCancelled() || message.indexOf('用户取消') >= 0) {
        this.statusMessage = '已取消高清导出';
        Toast.show('已取消高清导出');
      } else {
        this.statusMessage = `高清导出失败：${Format.friendlyError(message)}`;
        Toast.show('高清导出失败');
        Logger.error(`高清导出失败: ${message}`);
      }
    } finally {
      if (resultPath.length > 0 && lib !== undefined) {
        await lib.removeFileIfExists(resultPath);
      }
      if (this.alive) {
        this.saving = false;
        this.savePhase = '';
      }
    }
  }

  // ---------------- UI：通用组件 ----------------

  @Builder
  TopBar() {
    Row({ space: 2 }) {
      Row() {
        Text($r('app.string.common_close'))
          .fontSize(12)
          .fontColor(Theme.ACCENT_CYAN)
      }
      .height(48)
      .constraintSize({ minWidth: 48 })
      .padding({ left: 8, right: 6 })
      .justifyContent(FlexAlign.Center)
      .onClick(() => {
        if (!this.saving) {
          if (this.dirty) {
            this.onBackPress();
          } else {
            router.back();
          }
        } else {
          Toast.show($r('app.string.editor_saving'));
        }
      })
      Text($r('app.string.editor_title'))
        .fontSize(15)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
        .maxLines(1)
        .layoutWeight(1)
      Row() {
        Text('↶')
          .fontSize(18)
          .fontColor(this.undoDepth > 0 ? Theme.TEXT : Theme.TEXT_MUTED)
      }
      .width(48)
      .height(48)
      .justifyContent(FlexAlign.Center)
      .onClick(() => {
        this.undo();
      })
      Row() {
        Text('↷')
          .fontSize(18)
          .fontColor(this.redoDepth > 0 ? Theme.TEXT : Theme.TEXT_MUTED)
      }
      .width(48)
      .height(48)
      .justifyContent(FlexAlign.Center)
      .onClick(() => {
        this.redo();
      })
      Row() {
        Text($r('app.string.editor_high_quality'))
          .fontSize(12)
          .fontColor(Theme.ACCENT_CYAN)
      }
      .height(48)
      .constraintSize({ minWidth: 48 })
      .padding({ left: 6, right: 6 })
      .justifyContent(FlexAlign.Center)
      .onClick(() => {
        this.exportHighQuality();
      })
      SaveButton({
        icon: SaveIconStyle.FULL_FILLED,
        text: SaveDescription.SAVE_IMAGE,
        buttonType: ButtonType.Capsule
      })
        .height(48)
        .onClick((_event: ClickEvent, result: SaveButtonOnClickResult) => {
          if (result !== SaveButtonOnClickResult.SUCCESS) {
            Toast.show('未获得临时保存授权，请重试');
            return;
          }
          this.quickSave();
        })
    }
    .width('100%')
    .height(54 + this.safeTop)
    .padding({ left: 4 + this.safeLeft, right: 4 + this.safeRight, top: this.safeTop })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  ParamSlider(label: string, key: string, value: number, min: number, max: number,
    step: number, suffix: string, decimals: number) {
    Row({ space: 6 }) {
      Text(label)
        .fontSize(11)
        .fontColor(Theme.TEXT_SECONDARY)
        .width(78)
      Slider({ value: value, min: min, max: max, step: step, style: SliderStyle.OutSet })
        .layoutWeight(1)
        .selectedColor(Theme.ACCENT_CYAN)
        .trackColor(Theme.SURFACE_HIGH)
        .blockColor(Theme.ACCENT_PURPLE)
        .onChange((sliderValue: number, mode: SliderChangeMode) => {
          if (mode === SliderChangeMode.Begin) {
            this.beginChange();
          }
          const rounded = decimals > 0 ? Math.round(sliderValue * 10) / 10 : Math.round(sliderValue);
          this.changeGrade(key, rounded);
          if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
            this.commitChange();
          }
        })
      Text(`${decimals > 0 ? value.toFixed(decimals) : Math.round(value)}${suffix}`)
        .fontSize(10)
        .fontColor(Theme.TEXT)
        .width(52)
        .textAlign(TextAlign.End)
    }
    .width('100%')
    .height(48)
  }

  @Builder
  SectionLabel(text: string) {
    Text(text)
      .fontSize(11)
      .fontWeight(FontWeight.Medium)
      .fontColor(Theme.ACCENT_CYAN)
      .width('100%')
      .padding({ top: 4 })
  }

  @Builder
  CategoryChip(label: string) {
    Text(label)
      .fontSize(11)
      .fontColor(this.lutCategory === label ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.lutCategory === label ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.lutCategory = label;
      })
  }

  @Builder
  WheelChannelChip(label: string, index: number) {
    Text(label)
      .fontSize(11)
      .fontColor(this.wheelChannel === index ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.wheelChannel === index ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.switchWheelChannel(index);
      })
  }

  @Builder
  CurveChannelChip(label: string, index: number) {
    Text(label)
      .fontSize(11)
      .fontColor(this.curveChannel === index ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.curveChannel === index ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.switchCurveChannel(index);
      })
  }

  @Builder
  LogChip(label: string, kind: LogKind) {
    Text(label)
      .fontSize(11)
      .fontColor(this.logParams.kind === kind ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.logParams.kind === kind ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.selectLog(kind);
      })
  }

  @Builder
  MaskAddChip(label: string, kind: MaskKind) {
    Text(label)
      .fontSize(11)
      .fontColor(Theme.TEXT_SECONDARY)
      .backgroundColor(Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.addMask(kind);
      })
  }

  // ---------------- UI：预览 ----------------

  @Builder
  PreviewArea() {
    Stack() {
      if (this.hasImage && !this.loading) {
        if (this.splitEnabled) {
          if (this.previewPixelMap !== null) {
            Image(this.previewPixelMap as image.PixelMap)
              .width('100%')
              .height('100%')
              .objectFit(ImageFit.Contain)
          }
          if (this.originalPixelMap !== null) {
            Stack({ alignContent: Alignment.TopStart }) {
              Image(this.originalPixelMap as image.PixelMap)
                .width(this.previewWidth)
                .height('100%')
                .objectFit(ImageFit.Contain)
            }
            .width(`${this.splitRatio}%`)
            .height('100%')
            .clip(true)
          }
          Row()
            .width(2)
            .height('100%')
            .backgroundColor(Theme.TEXT)
            .position({ x: this.previewWidth * this.splitRatio / 100 - 1, y: 0 })
          Row({ space: 4 }) {
            Text('原图')
              .fontSize(9)
              .fontColor(Theme.TEXT)
              .backgroundColor('#99000000')
              .borderRadius(6)
              .padding({ left: 6, right: 6, top: 2, bottom: 2 })
            Blank()
            Text('效果')
              .fontSize(9)
              .fontColor(Theme.TEXT)
              .backgroundColor('#99000000')
              .borderRadius(6)
              .padding({ left: 6, right: 6, top: 2, bottom: 2 })
          }
          .width('100%')
          .padding({ left: 8, right: 8, top: 6 })
          .position({ x: 0, y: 0 })
          .hitTestBehavior(HitTestMode.Transparent)
          Row()
            .width(48)
            .height(48)
            .backgroundColor('#33000000')
            .borderRadius(24)
            .position({ x: this.previewWidth * this.splitRatio / 100 - 24, y: this.previewHeight / 2 - 24 })
            .gesture(
              PanGesture({ distance: 0 })
                .onActionStart(() => {
                  this.splitStartRatio = this.splitRatio;
                })
                .onActionUpdate((event: GestureEvent) => {
                  const ratio = this.splitStartRatio + event.offsetX / Math.max(1, this.previewWidth) * 100;
                  this.splitRatio = Math.min(100, Math.max(0, Math.round(ratio)));
                })
            )
        } else if (this.showOriginal && this.originalPixelMap !== null) {
          Image(this.originalPixelMap as image.PixelMap)
            .width('100%')
            .height('100%')
            .objectFit(ImageFit.Contain)
        } else if (this.previewPixelMap !== null) {
          Image(this.previewPixelMap as image.PixelMap)
            .width('100%')
            .height('100%')
            .objectFit(ImageFit.Contain)
        }
      }

      if (this.loading) {
        Column({ space: 10 }) {
          LoadingProgress()
            .width(34)
            .height(34)
            .color(Theme.ACCENT_CYAN)
          Text('正在读取并采样图片…')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
      }

      if (!this.loading && this.loadError.length > 0) {
        Column({ space: 12 }) {
          Text('无法编辑这张图片')
            .fontSize(15)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text(this.loadError)
            .fontSize(12)
            .fontColor(Theme.TEXT_SECONDARY)
            .textAlign(TextAlign.Center)
            .lineHeight(18)
          Button('重试')
            .type(ButtonType.Capsule)
            .fontSize(13)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .height(36)
            .onClick(() => {
              this.loadOriginal();
            })
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .padding(24)
      }

      if (this.hasImage && this.toolIndex === 5 && this.showMaskOverlay &&
        this.selectedMaskIndex >= 0 && this.selectedMaskIndex < this.locals.length) {
        this.MaskOverlay()
      }

      if (this.processing) {
        Column() {
          Column({ space: 5 }) {
            Progress({ value: this.renderProgress, total: 100, type: ProgressType.Linear })
              .width('100%')
              .height(4)
              .color(Theme.ACCENT_CYAN)
              .backgroundColor(Theme.SURFACE_HIGH)
            Text(`预览渲染 ${this.renderProgress}%`)
              .fontSize(9)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .width('72%')
          .padding({ left: 12, right: 12, top: 8, bottom: 8 })
          .backgroundColor('#CC171A21')
          .borderRadius(10)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.End)
        .padding({ bottom: 12 })
        .hitTestBehavior(HitTestMode.Transparent)
      }

      if (this.saving) {
        Column({ space: 10 }) {
          Column({ space: 6 }) {
            Progress({ value: this.saveProgress, total: 100, type: ProgressType.Linear })
              .width('100%')
              .height(5)
              .color(Theme.ACCENT_CYAN)
              .backgroundColor(Theme.SURFACE_HIGH)
            Text(this.savePhase)
              .fontSize(10)
              .fontColor(Theme.TEXT)
              .maxLines(2)
            Text(`${this.saveProgress}%`)
              .fontSize(9)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .width('80%')
          .padding(14)
          .backgroundColor('#E6171A21')
          .borderRadius(14)
          if (this.savePhase.indexOf('渲染') >= 0) {
            Text($r('app.string.editor_cancel_export'))
              .fontSize(11)
              .fontColor(Theme.DANGER)
              .onClick(() => {
                this.saveToken.cancel();
              })
          }
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
      }

      if (this.hasImage && !this.loading && this.statusMessage.length === 0) {
        Text(`${LutPresets.nameOf(this.selectedPresetId)} · ${this.selectedPresetId === 'identity' ? '原始' : this.strength + '%'}${this.autoLabel.length > 0 ? ' · ' + this.autoLabel : ''}`)
          .fontSize(9)
          .fontColor(Theme.TEXT)
          .backgroundColor('#99000000')
          .borderRadius(8)
          .padding({ left: 7, right: 7, top: 2, bottom: 2 })
          .position({ x: 10, y: 10 })
          .hitTestBehavior(HitTestMode.Transparent)
      }
    }
    .width('100%')
    .height('100%')
    .clip(true)
    .backgroundColor(Theme.BG_DEEP)
    .onAreaChange((_oldArea: Area, newArea: Area) => {
      const width = Number(newArea.width);
      const height = Number(newArea.height);
      if (Number.isFinite(width) && width > 0) {
        this.previewWidth = width;
      }
      if (Number.isFinite(height) && height > 0) {
        this.previewHeight = height;
      }
    })
  }

  @Builder
  MaskOverlay() {
    if (this.locals[this.selectedMaskIndex].kind === MaskKind.RADIAL) {
      Ellipse({
        width: Math.max(16, this.locals[this.selectedMaskIndex].radiusX * 2 * this.previewWidth),
        height: Math.max(16, this.locals[this.selectedMaskIndex].radiusY * 2 * this.previewHeight)
      })
        .fill(Color.Transparent)
        .stroke(Theme.ACCENT_CYAN)
        .strokeWidth(1.5)
        .position({
          x: this.locals[this.selectedMaskIndex].centerX * this.previewWidth -
            this.locals[this.selectedMaskIndex].radiusX * this.previewWidth,
          y: this.locals[this.selectedMaskIndex].centerY * this.previewHeight -
            this.locals[this.selectedMaskIndex].radiusY * this.previewHeight
        })
        .hitTestBehavior(HitTestMode.Transparent)
    } else if (this.locals[this.selectedMaskIndex].kind === MaskKind.LINEAR) {
      Row()
        .width('100%')
        .height(2)
        .backgroundColor(Theme.ACCENT_CYAN)
        .position({ x: 0, y: this.locals[this.selectedMaskIndex].position / 100 * this.previewHeight })
        .hitTestBehavior(HitTestMode.Transparent)
    }
  }

  @Builder
  CompareBar() {
    Row({ space: 8 }) {
      Text($r('app.string.editor_hold_original'))
        .fontSize(11)
        .fontColor(this.showOriginal ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
        .height(48)
        .padding({ left: 12, right: 12 })
        .backgroundColor(Theme.SURFACE)
        .borderRadius(14)
        .onTouch((event: TouchEvent) => {
          if (this.splitEnabled) {
            return;
          }
          if (event.type === TouchType.Down || event.type === TouchType.Move) {
            this.showOriginal = true;
          } else if (event.type === TouchType.Up || event.type === TouchType.Cancel) {
            this.showOriginal = false;
          }
        })
      Blank()
      Row({ space: 6 }) {
        Text($r('app.string.editor_split_compare'))
          .fontSize(11)
          .fontColor(this.splitEnabled ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
        Toggle({ type: ToggleType.Switch, isOn: this.splitEnabled })
          .selectedColor(Theme.ACCENT_CYAN)
          .switchPointColor(Theme.ON_ACCENT)
          .onChange((isOn: boolean) => {
            if (this.saving) {
              return;
            }
            this.splitEnabled = isOn;
            if (isOn) {
              this.showOriginal = false;
            }
          })
      }
    }
    .width('100%')
    .height(48)
    .padding({ left: 12 + this.safeLeft, right: 12 + this.safeRight })
    .backgroundColor(Theme.SURFACE)
  }

  // ---------------- UI：工具轨 ----------------

  @Builder
  ToolItem(index: number, label: string) {
    Column({ space: 3 }) {
      Text(label)
        .fontSize(12)
        .fontWeight(this.toolIndex === index ? FontWeight.Medium : FontWeight.Regular)
        .fontColor(this.toolIndex === index ? Theme.ACCENT_CYAN : Theme.TEXT_SECONDARY)
      Rect()
        .width(this.toolIndex === index ? 18 : 0)
        .height(2)
        .radiusWidth(1)
        .radiusHeight(1)
        .fill(this.toolIndex === index ? Theme.ACCENT_CYAN : Color.Transparent)
    }
    .width(62)
    .height(48)
    .justifyContent(FlexAlign.Center)
    .onClick(() => {
      this.toolIndex = index;
    })
  }

  @Builder
  ToolRail() {
    Scroll() {
      Row() {
        this.ToolItem(0, '滤镜')
        this.ToolItem(1, '色轮')
        this.ToolItem(2, '调色')
        this.ToolItem(3, '曲线')
        this.ToolItem(4, 'Log')
        this.ToolItem(5, '局部')
        this.ToolItem(6, '智能')
        this.ToolItem(7, '美化')
        this.ToolItem(8, '信息')
      }
    }
    .scrollable(ScrollDirection.Horizontal)
    .scrollBar(BarState.Off)
    .width('100%')
    .height(48)
    .padding({ left: this.safeLeft, right: this.safeRight })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  // ---------------- UI：面板 ----------------

  @Builder
  FilterPanel() {
    Scroll() {
      Column({ space: 8 }) {
        Scroll() {
          Row() {
            ForEach(LutPresets.categories(), (label: string) => {
              this.CategoryChip(label)
            }, (label: string): string => `ecat_${label}`)
          }
        }
        .scrollable(ScrollDirection.Horizontal)
        .scrollBar(BarState.Off)
        .width('100%')

        if (this.presetCards.length === 0) {
          Text('正在生成预设缩略图…')
            .fontSize(11)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
        } else if (this.visiblePresets().length === 0) {
          Text('收藏夹为空：在滤镜卡片上长按可收藏')
            .fontSize(11)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
        } else {
          List({ space: 8 }) {
            ForEach(this.visiblePresets(), (card: PresetCardModel) => {
              ListItem() {
                this.PresetCardView(card)
              }
            }, (card: PresetCardModel): string => `ecard_${card.id}`)
          }
          .listDirection(Axis.Horizontal)
          .height(92)
          .scrollBar(BarState.Off)
          .width('100%')
        }

        Row() {
          Text('强度')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
          Slider({ value: this.strength, min: 0, max: 100, step: 1, style: SliderStyle.OutSet })
            .layoutWeight(1)
            .selectedColor(Theme.ACCENT_CYAN)
            .trackColor(Theme.SURFACE_HIGH)
            .blockColor(Theme.ACCENT_PURPLE)
            .enabled(this.selectedPresetId !== 'identity')
            .onChange((value: number, mode: SliderChangeMode) => {
              if (mode === SliderChangeMode.Begin) {
                this.beginChange();
              }
              this.changeStrength(value);
              if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
                this.commitChange();
              }
            })
          Text(this.selectedPresetId === 'identity' ? '—' : `${this.strength}%`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width(36)
            .textAlign(TextAlign.End)
        }
        .width('100%')

        Text('标准目录 30 项（含原始）+ 29 款风格；长按收藏。Log 还原是工具，不计入滤镜数。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  PresetCardView(card: PresetCardModel) {
    Column({ space: 4 }) {
      Stack({ alignContent: Alignment.Center }) {
        if (card.pixelMap !== null) {
          Image(card.pixelMap as image.PixelMap)
            .width(58)
            .height(58)
            .objectFit(ImageFit.Cover)
            .borderRadius(8)
        } else {
          Column() {
            Text(card.name.substring(0, 1))
              .fontSize(18)
              .fontColor(Theme.TEXT_SECONDARY)
          }
          .width(58)
          .height(58)
          .justifyContent(FlexAlign.Center)
          .borderRadius(8)
          .backgroundColor(Theme.SURFACE_HIGH)
        }
      }
      .width(62)
      .height(62)
      .borderRadius(10)
      .clip(true)
      .border(this.selectedPresetId === card.id ?
        { width: 2, color: Theme.ACCENT_CYAN } : { width: 1, color: Theme.BORDER })
      Text(card.name)
        .fontSize(10)
        .fontColor(this.selectedPresetId === card.id ? Theme.TEXT : Theme.TEXT_SECONDARY)
        .maxLines(1)
    }
    .width(68)
    .onClick(() => {
      this.selectPreset(card.id);
    })
    .gesture(LongPressGesture({ repeat: false, duration: 420 })
      .onAction(() => {
        this.toggleFavorite(card.id);
      }))
  }

  private visiblePresets(): PresetCardModel[] {
    const descriptors = LutPresets.descriptorsFor(this.lutCategory, this.favoriteIds);
    const result: PresetCardModel[] = [];
    for (let i = 0; i < descriptors.length; i++) {
      for (let j = 0; j < this.presetCards.length; j++) {
        if (this.presetCards[j].id === descriptors[i].id) {
          result.push(this.presetCards[j]);
          break;
        }
      }
    }
    return result;
  }

  @Builder
  WheelsPanel() {
    Scroll() {
      Column({ space: 8 }) {
        Row({ space: 6 }) {
          ForEach(['Master', 'R', 'G', 'B'], (label: string, index: number) => {
            this.WheelChannelChip(label, index)
          }, (label: string, index: number): string => `wch_${index}`)
        }
        .width('100%')

        Row({ space: 4 }) {
          ColorWheelPad({
            label: 'Lift',
            hue: this.wheelValue(0, this.wheelChannel).hue,
            strength: this.wheelValue(0, this.wheelChannel).strength,
            onChanged: (hue: number, strength: number) => {
              this.changeWheel(0, hue, strength);
            }
          })
          ColorWheelPad({
            label: 'Gamma',
            hue: this.wheelValue(1, this.wheelChannel).hue,
            strength: this.wheelValue(1, this.wheelChannel).strength,
            onChanged: (hue: number, strength: number) => {
              this.changeWheel(1, hue, strength);
            }
          })
          ColorWheelPad({
            label: 'Gain',
            hue: this.wheelValue(2, this.wheelChannel).hue,
            strength: this.wheelValue(2, this.wheelChannel).strength,
            onChanged: (hue: number, strength: number) => {
              this.changeWheel(2, hue, strength);
            }
          })
        }
        .width('100%')
        .justifyContent(FlexAlign.SpaceBetween)

        Row() {
          Text('三向色轮：Lift 加法 · Gamma 幂次 · Gain 乘法；手机端不做 Offset。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .layoutWeight(1)
            .lineHeight(13)
          Text('全部重置')
            .fontSize(10)
            .fontColor(Theme.ACCENT_CYAN)
            .onClick(() => {
              this.resetWheels();
            })
        }
        .width('100%')
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  GradePanel() {
    Scroll() {
      Column({ space: 2 }) {
        this.SectionLabel('基础')
        this.ParamSlider('曝光', 'exposure', this.grade.exposure, -2, 2, 0.1, ' EV', 1)
        this.ParamSlider('对比度', 'contrast', this.grade.contrast, -100, 100, 1, '', 0)
        this.ParamSlider('高光', 'highlights', this.grade.highlights, -100, 100, 1, '', 0)
        this.ParamSlider('阴影', 'shadows', this.grade.shadows, -100, 100, 1, '', 0)
        this.SectionLabel('白平衡')
        this.ParamSlider('色温', 'temperature', this.grade.temperature, -100, 100, 1, '', 0)
        this.ParamSlider('色调', 'tint', this.grade.tint, -100, 100, 1, '', 0)
        this.SectionLabel('色彩')
        this.ParamSlider('饱和度', 'saturation', this.grade.saturation, -100, 100, 1, '', 0)
        this.ParamSlider('自然饱和度', 'vibrance', this.grade.vibrance, -100, 100, 1, '', 0)
        this.SectionLabel('细节与效果')
        this.ParamSlider('清晰度', 'clarity', this.grade.clarity, 0, 100, 1, '', 0)
        this.ParamSlider('暗角', 'vignette', this.grade.vignette, 0, 100, 1, '', 0)
        this.ParamSlider('颗粒', 'grain', this.grade.grain, 0, 100, 1, '', 0)
        Row() {
          Text('参数与 Windows/Recipe 同名同范围。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .layoutWeight(1)
          Text('重置调色')
            .fontSize(10)
            .fontColor(Theme.ACCENT_CYAN)
            .height(48)
            .padding({ left: 8, right: 4 })
            .onClick(() => {
              this.pushUndoNow();
              this.grade = defaultGrade();
              this.markDirty();
              this.scheduleRender(false);
            })
        }
        .width('100%')
        .padding({ top: 4 })
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  CurvesPanel() {
    Scroll() {
      Column({ space: 8 }) {
        Row({ space: 6 }) {
          ForEach(['亮度', 'RGB', 'R', 'G', 'B'], (label: string, index: number) => {
            this.CurveChannelChip(label, index)
          }, (label: string, index: number): string => `cch_${index}`)
        }
        .width('100%')

        CurveChart({
          points: this.curvePoints,
          channel: this.curveChannel,
          accent: Theme.ACCENT_CYAN,
          onChanged: (points: CurvePoint[]) => {
            this.changeCurve(points);
          }
        })

        Row() {
          Text('曲线变化 150ms 防抖；最多 16 点，端点不可删除。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .layoutWeight(1)
            .lineHeight(13)
          Text('重置曲线')
            .fontSize(10)
            .fontColor(Theme.ACCENT_CYAN)
            .height(48)
            .padding({ left: 8, right: 4 })
            .onClick(() => {
              this.resetCurve();
            })
        }
        .width('100%')
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  LogPanel() {
    Scroll() {
      Column({ space: 8 }) {
        Row({ space: 6 }) {
          this.LogChip('关闭', LogKind.OFF)
          this.LogChip('S-Log3', LogKind.SLOG3)
          this.LogChip('V-Log', LogKind.VLOG)
          this.LogChip('LogC', LogKind.LOGC)
          this.LogChip('HLG', LogKind.HLG)
        }
        .width('100%')

        Row() {
          Text('强度')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
            .width(44)
          Slider({ value: this.logParams.strength, min: 0, max: 100, step: 1, style: SliderStyle.OutSet })
            .layoutWeight(1)
            .selectedColor(Theme.ACCENT_CYAN)
            .trackColor(Theme.SURFACE_HIGH)
            .blockColor(Theme.ACCENT_PURPLE)
            .enabled(this.logParams.kind !== LogKind.OFF)
            .onChange((value: number, mode: SliderChangeMode) => {
              if (mode === SliderChangeMode.Begin) {
                this.beginChange();
              }
              this.changeLogStrength(value);
              if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
                this.commitChange();
              }
            })
          Text(`${this.logParams.strength}%`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width(36)
            .textAlign(TextAlign.End)
        }
        .width('100%')

        Text('近似还原曲线，仅用于风格化，并非厂商官方 Log 管线。')
          .fontSize(10)
          .fontColor(Theme.WARNING)
          .width('100%')
          .lineHeight(15)
        Text('Log 还原属于工具，不混入 30 项标准滤镜目录；视频帧 Log 还原首版不做。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  MaskSlider(label: string, key: string, value: number, min: number, max: number,
    step: number, suffix: string, decimals: number) {
    Row({ space: 6 }) {
      Text(label)
        .fontSize(10)
        .fontColor(Theme.TEXT_SECONDARY)
        .width(64)
      Slider({ value: value, min: min, max: max, step: step, style: SliderStyle.OutSet })
        .layoutWeight(1)
        .selectedColor(Theme.ACCENT_CYAN)
        .trackColor(Theme.SURFACE_HIGH)
        .blockColor(Theme.ACCENT_PURPLE)
        .onChange((sliderValue: number, mode: SliderChangeMode) => {
          if (mode === SliderChangeMode.Begin) {
            this.beginChange();
          }
          const rounded = decimals > 0 ? Math.round(sliderValue * 10) / 10 : Math.round(sliderValue);
          this.changeMask(key, rounded);
          if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
            this.commitChange();
          }
        })
      Text(`${decimals > 0 ? value.toFixed(decimals) : Math.round(value)}${suffix}`)
        .fontSize(9)
        .fontColor(Theme.TEXT)
        .width(46)
        .textAlign(TextAlign.End)
    }
    .width('100%')
    .height(48)
  }

  @Builder
  LocalPanel() {
    Scroll() {
      Column({ space: 6 }) {
        Row({ space: 6 }) {
          this.MaskAddChip('+ 径向', MaskKind.RADIAL)
          this.MaskAddChip('+ 线性', MaskKind.LINEAR)
          this.MaskAddChip('+ 范围', MaskKind.RANGE)
          Blank()
          Text(`${this.locals.length}/${MAX_LOCAL_MASKS}`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
        }
        .width('100%')

        if (this.locals.length === 0) {
          Text('尚无局部调整。径向适合主体提亮，线性适合渐变，范围按亮度/颜色选择。')
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
            .lineHeight(14)
        } else {
          ForEach(this.locals, (mask: LocalMask, index: number) => {
            Row({ space: 6 }) {
              Text(`${index + 1}. ${maskKindLabel(mask.kind)}`)
                .fontSize(11)
                .fontColor(this.selectedMaskIndex === index ? Theme.ACCENT_CYAN : Theme.TEXT)
                .layoutWeight(1)
                .onClick(() => {
                  this.selectMask(index);
                })
              Toggle({ type: ToggleType.Switch, isOn: mask.enabled })
                .selectedColor(Theme.ACCENT_CYAN)
                .switchPointColor(Theme.ON_ACCENT)
                .onChange((isOn: boolean) => {
                  this.toggleMask(index, isOn);
                })
              Text('删除')
                .fontSize(10)
                .fontColor(Theme.DANGER)
                .height(48)
                .padding({ left: 8, right: 8 })
                .onClick(() => {
                  this.deleteMask(index);
                })
            }
            .width('100%')
            .height(48)
            .padding({ left: 4, right: 4 })
            .backgroundColor(this.selectedMaskIndex === index ? Theme.ACCENT_CONTAINER : Theme.SURFACE)
            .borderRadius(6)
          }, (mask: LocalMask, index: number): string => `mask_${mask.id}_${index}`)
        }

        if (this.selectedMaskIndex >= 0 && this.selectedMaskIndex < this.locals.length) {
          Row() {
            Text('显示遮罩')
              .fontSize(10)
              .fontColor(Theme.TEXT_SECONDARY)
            Toggle({ type: ToggleType.Switch, isOn: this.showMaskOverlay })
              .selectedColor(Theme.ACCENT_CYAN)
              .switchPointColor(Theme.ON_ACCENT)
              .onChange((isOn: boolean) => {
                this.showMaskOverlay = isOn;
              })
            Blank()
          }
          .width('100%')

          this.MaskSlider('曝光', 'exposure', this.locals[this.selectedMaskIndex].exposure, -2, 2, 0.1, ' EV', 1)
          this.MaskSlider('对比度', 'contrast', this.locals[this.selectedMaskIndex].contrast, -100, 100, 1, '', 0)
          this.MaskSlider('饱和度', 'saturation', this.locals[this.selectedMaskIndex].saturation, -100, 100, 1, '', 0)
          this.MaskSlider('色温', 'temperature', this.locals[this.selectedMaskIndex].temperature, -100, 100, 1, '', 0)
          this.MaskSlider('羽化', 'feather', this.locals[this.selectedMaskIndex].feather, 1, 100, 1, '', 0)
          this.MaskSlider('强度', 'strength', this.locals[this.selectedMaskIndex].strength, 0, 100, 1, '', 0)
          if (this.locals[this.selectedMaskIndex].kind === MaskKind.RADIAL) {
            this.MaskSlider('中心 X', 'centerX',
              this.locals[this.selectedMaskIndex].centerX * 100, 0, 100, 1, '%', 0)
            this.MaskSlider('中心 Y', 'centerY',
              this.locals[this.selectedMaskIndex].centerY * 100, 0, 100, 1, '%', 0)
            this.MaskSlider('半径', 'radius',
              this.locals[this.selectedMaskIndex].radiusX * 100, 5, 100, 1, '%', 0)
          } else if (this.locals[this.selectedMaskIndex].kind === MaskKind.LINEAR) {
            this.MaskSlider('角度', 'angle', this.locals[this.selectedMaskIndex].angle, 0, 360, 1, '°', 0)
            this.MaskSlider('位置', 'position', this.locals[this.selectedMaskIndex].position, 0, 100, 1, '', 0)
            this.MaskSlider('宽度', 'width', this.locals[this.selectedMaskIndex].width, 1, 100, 1, '', 0)
          } else {
            this.MaskSlider('亮度下限', 'lumaMin', this.locals[this.selectedMaskIndex].lumaMin, 0, 100, 1, '', 0)
            this.MaskSlider('亮度上限', 'lumaMax', this.locals[this.selectedMaskIndex].lumaMax, 0, 100, 1, '', 0)
            this.MaskSlider('颜色容差', 'colorTolerance',
              this.locals[this.selectedMaskIndex].colorTolerance, 0, 100, 1, '', 0)
          }
        }
        Text('局部调整先作用于预览，保存时按同一管线烘焙；不静默丢失参数。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(13)
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  SmartPanel() {
    Scroll() {
      Column({ space: 8 }) {
        Button(this.analyzing ? '正在分析…' : '分析当前照片')
          .width('100%')
          .height(42)
          .fontSize(13)
          .fontColor(Theme.ON_ACCENT)
          .backgroundColor(Theme.ACCENT_CYAN)
          .borderRadius(21)
          .enabled(!this.analyzing)
          .onClick(() => {
            this.runAutoAnalyze();
          })
        Text('端侧启发式分析 · 建议仅供参考；不上传原图、不使用大模型。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)

        if (this.autoSuggestions.length === 0) {
          Text(this.analyzing ? '正在统计亮度、对比与肤色分布…' : '点击上方按钮生成最多 3 个调色建议。')
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
            .lineHeight(15)
        } else {
          ForEach(this.autoSuggestions, (suggestion: AutoSuggestion) => {
            Column({ space: 4 }) {
              Row() {
                Text(suggestion.name)
                  .fontSize(12)
                  .fontWeight(FontWeight.Medium)
                  .fontColor(Theme.TEXT)
                Blank()
                Text(`置信度 ${suggestion.confidence}%`)
                  .fontSize(10)
                  .fontColor(Theme.ACCENT_CYAN)
              }
              .width('100%')
              Text(suggestion.reason)
                .fontSize(9)
                .fontColor(Theme.TEXT_SECONDARY)
                .width('100%')
                .lineHeight(13)
              Text('应用')
                .fontSize(10)
                .fontColor(Theme.ACCENT_CYAN)
                .onClick(() => {
                  this.applySuggestion(suggestion);
                })
            }
            .width('100%')
            .padding(10)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(8)
            .border({ width: 1, color: Theme.BORDER })
          }, (suggestion: AutoSuggestion): string => `sug_${suggestion.id}`)
        }
        if (this.autoLabel.length > 0) {
          Text(`当前建议：${this.autoLabel}（可在调色面板继续微调）`)
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
        }
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  @Builder
  BeautifyPanel() {
    Scroll() {
      Column({ space: 8 }) {
        Row({ space: 10 }) {
          Column({ space: 2 }) {
            Text('人像美化')
              .fontSize(13)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.TEXT)
            Text('肤色掩膜 + 轻量平滑，不改变五官结构')
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.beautify.enabled })
            .selectedColor(Theme.ACCENT_CYAN)
            .switchPointColor(Theme.ON_ACCENT)
            .onChange((isOn: boolean) => {
              this.toggleBeautify(isOn);
            })
        }
        .width('100%')

        Row() {
          Text('柔肤')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
            .width(44)
          Slider({ value: this.beautify.smooth, min: 0, max: 100, step: 1, style: SliderStyle.OutSet })
            .layoutWeight(1)
            .selectedColor(Theme.ACCENT_CYAN)
            .trackColor(Theme.SURFACE_HIGH)
            .blockColor(Theme.ACCENT_PURPLE)
            .enabled(this.beautify.enabled)
            .onChange((value: number, mode: SliderChangeMode) => {
              if (mode === SliderChangeMode.Begin) {
                this.beginChange();
              }
              this.changeBeautify('smooth', value);
              if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
                this.commitChange();
              }
            })
          Text(`${this.beautify.smooth}`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width(28)
            .textAlign(TextAlign.End)
        }
        .width('100%')
        Row() {
          Text('提亮')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
            .width(44)
          Slider({ value: this.beautify.brighten, min: 0, max: 100, step: 1, style: SliderStyle.OutSet })
            .layoutWeight(1)
            .selectedColor(Theme.ACCENT_CYAN)
            .trackColor(Theme.SURFACE_HIGH)
            .blockColor(Theme.ACCENT_PURPLE)
            .enabled(this.beautify.enabled)
            .onChange((value: number, mode: SliderChangeMode) => {
              if (mode === SliderChangeMode.Begin) {
                this.beginChange();
              }
              this.changeBeautify('brighten', value);
              if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
                this.commitChange();
              }
            })
          Text(`${this.beautify.brighten}`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width(28)
            .textAlign(TextAlign.End)
        }
        .width('100%')
        Row() {
          Text('暖肤')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
            .width(44)
          Slider({ value: this.beautify.warm, min: 0, max: 100, step: 1, style: SliderStyle.OutSet })
            .layoutWeight(1)
            .selectedColor(Theme.ACCENT_CYAN)
            .trackColor(Theme.SURFACE_HIGH)
            .blockColor(Theme.ACCENT_PURPLE)
            .enabled(this.beautify.enabled)
            .onChange((value: number, mode: SliderChangeMode) => {
              if (mode === SliderChangeMode.Begin) {
                this.beginChange();
              }
              this.changeBeautify('warm', value);
              if (mode === SliderChangeMode.End || mode === SliderChangeMode.Click) {
                this.commitChange();
              }
            })
          Text(`${this.beautify.warm}`)
            .fontSize(10)
            .fontColor(Theme.TEXT_MUTED)
            .width(28)
            .textAlign(TextAlign.End)
        }
        .width('100%')

        Text('说明：这是轻量人像美化，不提供换脸、瘦脸或“网红脸”预设；关闭总开关后三个滑杆禁用。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  private async exportRecipe(): Promise<void> {
    const ctx = this.context;
    if (ctx === undefined) {
      Toast.show('当前上下文不可用，无法导出配方');
      return;
    }
    try {
      const text: string = RecipeCodec.encode(this.buildState());
      await RecipeIO.exportToFile(ctx, text);
      Toast.show($r('app.string.editor_recipe_exported'));
    } catch (err) {
      const message: string = describeError(err as Error);
      if (message.indexOf('用户取消') >= 0) {
        Toast.show($r('app.string.common_cancel'));
      } else {
        Toast.show($r('app.string.editor_recipe_failed'));
        Logger.warn(`导出配方失败: ${message}`);
      }
    }
  }

  private async importRecipe(): Promise<void> {
    const ctx = this.context;
    if (ctx === undefined) {
      Toast.show('当前上下文不可用，无法导入配方');
      return;
    }
    try {
      const raw: string = await RecipeIO.importFromFile(ctx);
      const decoded: DecodedRecipe = RecipeCodec.decode(raw);
      if (!this.alive) {
        return;
      }
      this.pushUndoNow();
      this.applyState(decoded.state);
      this.toolIndex = 0;
      if (decoded.migrationNote.length > 0) {
        this.statusMessage = `配方已导入：${decoded.migrationNote}`;
        Toast.show(`配方已导入；${decoded.migrationNote}`);
      } else {
        this.statusMessage = '配方已导入（v1）';
        Toast.show($r('app.string.editor_recipe_imported'));
      }
    } catch (err) {
      const message: string = describeError(err as Error);
      if (message.indexOf('用户取消') >= 0) {
        Toast.show($r('app.string.common_cancel'));
      } else {
        this.statusMessage = `导入配方失败：${Format.friendlyError(message)}`;
        Toast.show($r('app.string.editor_recipe_failed'));
        Logger.warn(`导入配方失败: ${message}`);
      }
    }
  }

  @Builder
  InfoRow(label: string, value: string) {
    Row() {
      Text(label)
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width(84)
      Text(value.length > 0 ? value : '—')
        .fontSize(11)
        .fontColor(Theme.TEXT)
        .layoutWeight(1)
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
    }
    .width('100%')
    .height(26)
  }

  @Builder
  InfoPanel() {
    Scroll() {
      Column({ space: 2 }) {
        this.SectionLabel('文件')
        this.InfoRow('名称', this.infoEntry !== null ? this.infoEntry.displayName : '照片')
        this.InfoRow('类型', this.infoEntry !== null && this.infoEntry.isVideo ? '视频' : '图片')
        this.InfoRow('大小', this.infoEntry !== null ? Format.bytes(this.infoEntry.sizeBytes) : '—')
        this.InfoRow('分辨率', this.infoEntry !== null && this.infoEntry.width > 0
          ? `${this.infoEntry.width} × ${this.infoEntry.height}` : '—')
        this.InfoRow('加入时间', this.infoEntry !== null ? Format.dateTime(this.infoEntry.dateAdded) : '—')
        this.SectionLabel('编辑')
        this.InfoRow('滤镜', `${LutPresets.nameOf(this.selectedPresetId)} · ${this.selectedPresetId === 'identity' ? '原始' : `${this.strength}%`}`)
        this.InfoRow('Log', this.logParams.kind === LogKind.OFF ? '关闭' : `${this.logParams.kind} · ${this.logParams.strength}%`)
        this.InfoRow('局部调整', `${this.locals.length} 个`)
        this.InfoRow('智能建议', this.autoLabel.length > 0 ? this.autoLabel : '未应用')
        this.InfoRow('配方版本', 'mobile-edit-v1')
        this.SectionLabel('拍摄信息')
        this.InfoRow('设备/镜头', '—（HarmonyOS 媒体库暂不提供）')
        this.InfoRow('ISO/快门/光圈', '—')
        this.InfoRow('WB/EV/闪光', '—')
        this.InfoRow('LUT/平化', '—')
        this.InfoRow('陀螺仪旁车', '—')
        Text('提示：EXIF/LC_META 在 HarmonyOS 媒体库受限，缺失字段显示「—」，不伪造。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(13)
          .margin({ top: 4 })
        Row() {
          Text('复制编辑信息')
            .fontSize(10)
            .fontColor(Theme.ACCENT_CYAN)
            .height(48)
            .padding({ left: 4, right: 12 })
            .onClick(() => {
              this.copyInfo();
            })
          Blank()
        }
        .width('100%')
        .padding({ top: 6 })

        this.SectionLabel('配方')
        Row({ space: 8 }) {
          Button($r('app.string.editor_export_recipe'))
            .layoutWeight(1)
            .height(48)
            .fontSize(11)
            .fontColor(Theme.ACCENT_CYAN)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(14)
            .onClick(() => {
              this.exportRecipe();
            })
          Button($r('app.string.editor_import_recipe'))
            .layoutWeight(1)
            .height(48)
            .fontSize(11)
            .fontColor(Theme.ACCENT_CYAN)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(14)
            .onClick(() => {
              this.importRecipe();
            })
        }
        .width('100%')
        Text('`.lumarecipe.json` v1，与 Android/Windows 共用滤镜 ID 与调色字段；' +
          '旧滤镜 ID 会自动映射并提示。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(13)
          .margin({ top: 2, bottom: 4 })
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .scrollBar(BarState.Off)
  }

  private copyInfo(): void {
    const lines: string[] = [];
    lines.push(`LumaCraft 编辑信息 ${Format.dateTime(Date.now())}`);
    if (this.infoEntry !== null) {
      lines.push(`文件：${this.infoEntry.displayName}`);
      lines.push(`分辨率：${this.infoEntry.width} × ${this.infoEntry.height}`);
      lines.push(`大小：${Format.bytes(this.infoEntry.sizeBytes)}`);
    }
    lines.push(`滤镜：${LutPresets.nameOf(this.selectedPresetId)} ${this.strength}%`);
    lines.push(`Log：${this.logParams.kind} ${this.logParams.strength}%`);
    lines.push(`局部：${this.locals.length} 个`);
    lines.push(`智能建议：${this.autoLabel.length > 0 ? this.autoLabel : '未应用'}`);
    const text = lines.join('\n');
    try {
      const data = pasteboard.createData(pasteboard.MIMETYPE_TEXT_PLAIN, text);
      pasteboard.getSystemPasteboard().setData(data).then(() => {
        Toast.show('已复制纯文本（不含私有路径）');
      }).catch((err: BusinessError) => {
        Toast.show('复制失败');
      });
    } catch (err) {
      Toast.show('复制失败');
    }
  }

  @Builder
  PanelBody() {
    Column() {
      if (this.toolIndex === 0) {
        this.FilterPanel()
      } else if (this.toolIndex === 1) {
        this.WheelsPanel()
      } else if (this.toolIndex === 2) {
        this.GradePanel()
      } else if (this.toolIndex === 3) {
        this.CurvesPanel()
      } else if (this.toolIndex === 4) {
        this.LogPanel()
      } else if (this.toolIndex === 5) {
        this.LocalPanel()
      } else if (this.toolIndex === 6) {
        this.SmartPanel()
      } else if (this.toolIndex === 7) {
        this.BeautifyPanel()
      } else {
        this.InfoPanel()
      }
    }
    .width('100%')
    .height('100%')
  }

  @Builder
  PanelContainer() {
    Column() {
      this.PanelBody()
    }
    .width('100%')
    .height(this.panelHeight())
    .padding({
      left: Theme.PAGE_PADDING + this.safeLeft,
      right: Theme.PAGE_PADDING + this.safeRight,
      top: 8,
      bottom: this.safeBottom + 8
    })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  SidePanelContainer() {
    Column() {
      this.PanelBody()
    }
    .width('100%')
    .layoutWeight(1)
    .padding({
      left: 12 + this.safeLeft,
      right: 12 + this.safeRight,
      top: 8,
      bottom: this.safeBottom + 8
    })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  /**
   * 横屏 / 平板两栏布局：预览左、对比条 + 工具轨 + 参数面板右。
   * 只要窗口横向或宽度 ≥720vp 就切换，避免 640×360 横屏时预览被固定 252 面板挤到 0。
   */
  private isSideLayout(): boolean {
    if (this.windowWidth <= 0 || this.windowHeight <= 0) {
      return false;
    }
    return this.windowWidth > this.windowHeight || this.windowWidth >= 720;
  }

  private sidePanelWidth(): number {
    return Math.min(SIDE_PANEL_MAX_WIDTH, Math.max(SIDE_PANEL_MIN_WIDTH, this.windowWidth * 0.4));
  }

  /** 竖屏面板高度 clamp(208, 可用高度×30%, 300)；不足时内部滚动，不压缩预览到 220 以下。 */
  private panelHeight(): number {
    const available: number = this.windowHeight > 0 ? this.windowHeight : 800;
    return Math.max(PANEL_MIN_HEIGHT, Math.min(PANEL_MAX_HEIGHT, Math.round(available * 0.3)));
  }

  private onRootAreaChange(newArea: Area): void {
    const width: number = Number(newArea.width);
    const height: number = Number(newArea.height);
    if (Number.isFinite(width) && width > 0) {
      this.windowWidth = width;
    }
    if (Number.isFinite(height) && height > 0) {
      this.windowHeight = height;
    }
  }

  @Builder
  DirtyDialog() {
    Stack() {
      Column({ space: 12 }) {
        Text($r('app.string.editor_dirty_title'))
          .fontSize(18)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
          .width('100%')
        Text($r('app.string.editor_dirty_message'))
          .fontSize(12)
          .fontColor(Theme.TEXT_SECONDARY)
          .width('100%')
          .lineHeight(18)
        Row({ space: 8 }) {
          Button($r('app.string.editor_discard'))
            .layoutWeight(1)
            .height(48)
            .fontSize(13)
            .fontColor(Theme.DANGER)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(24)
            .onClick(() => {
              this.showDirtyDialog = false;
              router.back();
            })
          Button($r('app.string.editor_keep_editing'))
            .layoutWeight(1)
            .height(48)
            .fontSize(13)
            .fontColor(Theme.TEXT)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(24)
            .onClick(() => {
              this.showDirtyDialog = false;
            })
          Button($r('app.string.editor_save_copy'))
            .layoutWeight(1)
            .height(48)
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .borderRadius(24)
            .enabled(!this.saving)
            .onClick(() => {
              this.saveCopyAndExit();
            })
        }
        .width('100%')
      }
      .width('90%')
      .constraintSize({ maxWidth: 560 })
      .padding(20)
      .backgroundColor(Theme.SURFACE)
      .borderRadius(24)
      .border({ width: 1, color: Theme.BORDER })
    }
    .width('100%')
    .height('100%')
    .alignContent(Alignment.Center)
    .backgroundColor('#99000000')
    // 拦截背景点击，避免误触到编辑面板。
    .onClick(() => {
    })
  }

  build() {
    Stack() {
      Column() {
        this.TopBar()
        if (this.isSideLayout()) {
          Row() {
            Column() {
              this.PreviewArea()
            }
            .layoutWeight(1)
            .height('100%')
            Column() {
              this.CompareBar()
              this.ToolRail()
              this.SidePanelContainer()
            }
            .width(this.sidePanelWidth())
            .height('100%')
          }
          .width('100%')
          .layoutWeight(1)
        } else {
          Column() {
            this.PreviewArea()
          }
          .width('100%')
          .layoutWeight(1)
          this.CompareBar()
          this.ToolRail()
          this.PanelContainer()
        }
        if (this.statusMessage.length > 0) {
          Text(this.statusMessage)
            .fontSize(9)
            .fontColor(this.statusMessage.indexOf('失败') >= 0 ? Theme.DANGER : Theme.TEXT_MUTED)
            .width('100%')
            .maxLines(2)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .padding({
              left: 12 + this.safeLeft,
              right: 12 + this.safeRight,
              top: 4,
              bottom: 4
            })
            .backgroundColor(Theme.SURFACE)
        }
      }
      .width('100%')
      .height('100%')
      .backgroundColor(Theme.BG)

      if (this.showDirtyDialog) {
        this.DirtyDialog()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
    .onAreaChange((_oldArea: Area, newArea: Area) => {
      this.onRootAreaChange(newArea);
    })
  }
}
