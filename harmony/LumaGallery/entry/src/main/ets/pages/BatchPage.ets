import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo, statfs } from '@kit.CoreFileKit';
import { router } from '@kit.ArkUI';
import { CancelToken, describeError, isCancelledError } from '../common/Async';
import { cloneEditState, defaultEditState, EditState, LogKind } from '../common/Grading';
import { Format } from '../common/Format';
import { Logger } from '../common/Logger';
import { LutPresetDescriptor, LutPresets } from '../common/Lut';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { DecodedRecipe, RecipeCodec, RecipeIO } from '../common/Recipe';
import { Renderer, RenderRequest, RenderResult } from '../common/Renderer';
import { SelectionBridge } from '../common/SelectionBridge';
import { Settings } from '../common/Settings';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { MediaEntry } from '../common/Types';

interface BatchFailure {
  name: string;
  message: string;
}

const BATCH_SAVE_GROUP: number = 50;
const BATCH_MAX_ITEMS: number = 300;
/** 空间预检的安全余量：估算值之外再留 20%，避免系统弹窗期间元数据写满盘。 */
const SPACE_SAFETY_FACTOR: number = 1.2;

/**
 * 批量导出：
 * - 从多选进入，仅接受图片；LUT + 基础调色 + Log，逐张复用 Renderer（预览/导出同一管线）；
 * - 分组“渲染 50 张 → 保存 → 清理临时文件”，避免 300 张全部落盘占满沙箱；
 * - 启动前按尺寸/格式估算一组输出空间并检查剩余空间；
 * - 可取消：停止启动新文件，当前组已完成文件仍会尝试保存；失败不阻断后续项并汇总；
 * - 页面销毁时先取消任务，等保存流程结束后再清理临时文件，避免保存已删除文件。
 */
@Entry
@Component
struct BatchPage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;

  @State entries: MediaEntry[] = [];
  @State category: string = '热门';
  @State selectedPresetId: string = 'identity';
  @State strength: number = 80;
  @State sizeIndex: number = 0;
  @State format: string = 'jpeg';
  @State quality: number = 92;
  @State autoGrade: boolean = false;
  // ---- 基础调色 / Log（批量 v1 支持；曲线/局部/色轮仍只在编辑器） ----
  @State exposure: number = 0;
  @State contrastValue: number = 0;
  @State saturation: number = 0;
  @State logKind: LogKind = LogKind.OFF;
  @State logStrength: number = 80;
  // ---- 运行状态 ----
  @State running: boolean = false;
  @State cancelling: boolean = false;
  @State overallPercent: number = 0;
  @State currentName: string = '';
  @State processed: number = 0;
  @State savedCount: number = 0;
  @State failedCount: number = 0;
  @State failures: BatchFailure[] = [];
  @State resultMessage: string = '';
  @State outputNote: string = '';
  @State recipeName: string = '';

  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private token: CancelToken = new CancelToken();
  private alive: boolean = true;
  private exportTaskRunning: boolean = false;
  private pendingDispose: boolean = false;
  private tempPaths: string[] = [];
  private tempNames: string[] = [];
  /** 导入的完整配方；非空时优先于上方 UI 选项，可携带曲线/局部/色轮/美化。 */
  private importedRecipe: EditState | null = null;

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.format = Settings.getDefaultFormat();
    this.quality = Settings.getDefaultQuality();
    const selected = SelectionBridge.take();
    const images: MediaEntry[] = [];
    for (let i = 0; i < selected.length && images.length < BATCH_MAX_ITEMS; i++) {
      if (!selected[i].isVideo) {
        images.push(selected[i]);
      }
    }
    this.entries = images;
    if (selected.length > images.length) {
      Toast.show($r('app.string.batch_ignore_video'));
    }
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.token.cancel();
    if (this.exportTaskRunning) {
      // 保存流程可能正等待系统确认弹窗；先不删临时文件，由任务 finally 统一清理。
      this.pendingDispose = true;
      return;
    }
    this.cleanupTempFiles().catch((error: Error) => {
      Logger.warn(`退出批量页清理临时文件失败: ${describeError(error)}`);
    });
    this.disposeLib();
  }

  onBackPress(): boolean {
    if (this.running) {
      this.confirmCancel();
      return true;
    }
    return false;
  }

  private disposeLib(): void {
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  private async cleanupTempFiles(): Promise<void> {
    const lib = this.lib;
    for (let i = 0; i < this.tempPaths.length; i++) {
      if (lib !== undefined) {
        try {
          await lib.removeFileIfExists(this.tempPaths[i]);
        } catch (err) {
          // 单个临时文件清理失败忽略
        }
      }
    }
    this.tempPaths = [];
    this.tempNames = [];
  }

  /** 异步清理上次中断遗留的 batch_export 文件，不阻塞 UI。 */
  private async cleanOldBatchFiles(): Promise<void> {
    const ctx = this.context;
    if (ctx === undefined) {
      return;
    }
    const dir = `${ctx.filesDir}/batch_export`;
    try {
      const names = await fileIo.listFile(dir);
      for (let i = 0; i < names.length; i++) {
        try {
          await fileIo.unlink(`${dir}/${names[i]}`);
        } catch (err) {
          // 单个文件清理失败忽略
        }
      }
    } catch (err) {
      // 目录不存在
    }
  }

  /**
   * 估算一组输出需要的沙箱空间。JPEG/WebP 按压缩后像素保守估计，
   * PNG 按接近原始 RGBA 的一半估算；宁可偏保守，也不要写到一半才发现空间不足。
   */
  private estimateGroupBytes(): number {
    const dim = this.maxDim();
    const pixels = dim * dim;
    let perImage = 0;
    if (this.format === 'png') {
      perImage = pixels * 1.6;
    } else if (this.format === 'webp') {
      perImage = pixels * 0.25;
    } else {
      perImage = pixels * (0.30 + Math.max(40, this.quality) / 100 * 0.30);
    }
    const count = Math.min(BATCH_SAVE_GROUP, Math.max(1, this.entries.length));
    return Math.max(perImage, 256 * 1024) * count;
  }

  /** 预检剩余空间；查询失败时不阻止导出（系统保存阶段仍会报错）。 */
  private async hasEnoughSpace(): Promise<boolean> {
    const ctx = this.context;
    if (ctx === undefined) {
      return true;
    }
    try {
      const free = await statfs.getFreeSize(ctx.filesDir);
      return Number.isFinite(free) && free > this.estimateGroupBytes() * SPACE_SAFETY_FACTOR;
    } catch (err) {
      Logger.warn(`读取剩余空间失败，跳过预检: ${describeError(err as Error)}`);
      return true;
    }
  }

  private currentPresets(): LutPresetDescriptor[] {
    return LutPresets.descriptorsFor(this.category, Settings.getLutFavorites());
  }

  private selectPreset(id: string): void {
    if (id === this.selectedPresetId) {
      return;
    }
    this.selectedPresetId = id;
    if (id === 'identity') {
      this.strength = 100;
    } else if (this.strength <= 0) {
      this.strength = 80;
    }
  }

  private maxDim(): number {
    if (this.sizeIndex === 1) {
      return 2048;
    }
    return 4096;
  }

  private formatLabel(): string {
    if (this.format === 'png') {
      return 'PNG（无损）';
    }
    if (this.format === 'webp') {
      return 'WebP';
    }
    return 'JPEG';
  }

  private logLabel(kind: LogKind): string {
    if (kind === LogKind.SLOG3) {
      return 'S-Log3';
    }
    if (kind === LogKind.VLOG) {
      return 'V-Log';
    }
    if (kind === LogKind.LOGC) {
      return 'LogC';
    }
    if (kind === LogKind.HLG) {
      return 'HLG';
    }
    return '关闭';
  }

  private buildEditState(): EditState {
    if (this.importedRecipe !== null) {
      return cloneEditState(this.importedRecipe);
    }
    const state: EditState = defaultEditState();
    state.presetId = this.selectedPresetId;
    state.strength = this.strength;
    state.grade.exposure = this.exposure;
    state.grade.contrast = this.contrastValue;
    state.grade.saturation = this.saturation;
    state.log.kind = this.logKind;
    state.log.strength = this.logStrength;
    return state;
  }

  /** 导入完整配方（可含曲线/局部/色轮/美化），批量渲染时覆盖上方简化选项。 */
  private async importBatchRecipe(): Promise<void> {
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
      this.importedRecipe = decoded.state;
      this.recipeName = decoded.state.presetId;
      if (decoded.migrationNote.length > 0) {
        Toast.show(`配方已导入；${decoded.migrationNote}`);
      } else {
        Toast.show('配方已导入，将应用到本次批量导出');
      }
    } catch (err) {
      const message: string = describeError(err as Error);
      if (message.indexOf('用户取消') >= 0) {
        Toast.show('已取消导入配方');
      } else {
        Toast.show(`导入配方失败：${Format.friendlyError(message)}`);
        Logger.warn(`批量导入配方失败: ${message}`);
      }
    }
  }

  private clearImportedRecipe(): void {
    this.importedRecipe = null;
    this.recipeName = '';
    Toast.show('已清除配方，使用上方选项');
  }

  private async startExport(): Promise<void> {
    const lib = this.lib;
    if (lib === undefined || this.running) {
      return;
    }
    if (this.entries.length === 0) {
      Toast.show($r('app.string.batch_no_items'));
      return;
    }
    const spaceOk = await this.hasEnoughSpace();
    if (!spaceOk) {
      Toast.show('可用存储空间可能不足一组导出，请先清理空间或降低尺寸');
      return;
    }
    if (!this.alive) {
      return;
    }

    this.running = true;
    this.exportTaskRunning = true;
    this.pendingDispose = false;
    this.cancelling = false;
    this.token = new CancelToken();
    const token = this.token;
    this.overallPercent = 0;
    this.processed = 0;
    this.savedCount = 0;
    this.failedCount = 0;
    this.failures = [];
    this.resultMessage = '';
    this.outputNote = '';
    await this.cleanupTempFiles();
    await this.cleanOldBatchFiles();

    const state: EditState = this.buildEditState();
    const baseName = this.entries.length === 1 ? this.entries[0].displayName : 'Batch';
    const total = this.entries.length;
    let processed = 0;
    let rendered = 0;
    let saved = 0;
    let renderFailed = 0;
    let saveFailed = 0;
    let saveError = '';
    let cancelled = false;

    try {
      for (let start = 0; start < total; start += BATCH_SAVE_GROUP) {
        if (!this.alive || token.isCancelled()) {
          cancelled = true;
          break;
        }
        const end = Math.min(total, start + BATCH_SAVE_GROUP);
        const groupPaths: string[] = [];
        const groupNames: string[] = [];

        for (let i = start; i < end; i++) {
          if (!this.alive || token.isCancelled()) {
            cancelled = true;
            break;
          }
          const entry = this.entries[i];
          this.currentName = entry.displayName;
          const request: RenderRequest = {
            maxDim: this.maxDim(),
            format: this.format,
            quality: this.quality,
            autoGrade: this.autoGrade,
            baseName: `${baseName}_${i + 1}`,
            outputDir: this.context !== undefined ? `${this.context.filesDir}/batch_export` : '',
            originalWidth: entry.width,
            originalHeight: entry.height
          };
          try {
            const result: RenderResult = await Renderer.render(lib, entry.uri, state, request, token,
              (percent: number) => {
                if (!this.alive) {
                  return;
                }
                const current = (i + Math.min(100, Math.max(0, percent)) / 100) / total * 100;
                this.overallPercent = Math.min(99, Math.round(current));
              });
            groupPaths.push(result.path);
            groupNames.push(result.fileName);
            rendered++;
            if (result.downsampled) {
              this.outputNote = `部分图片按最长边 ${result.width}px 导出（原图 ${result.sourceWidth}px）`;
            }
          } catch (err) {
            if (!this.alive) {
              cancelled = true;
              break;
            }
            if (token.isCancelled() || isCancelledError(err as Error)) {
              cancelled = true;
              break;
            }
            const be = err as BusinessError;
            const message = isPermissionDenied(be) ? '相册权限不可用' :
              Format.friendlyError(describeError(err as Error));
            renderFailed++;
            if (this.failures.length < 10) {
              this.failures.push({ name: entry.displayName, message: message });
            }
            Logger.warn(`批量渲染失败 ${entry.displayName}: ${describeError(err as Error)}`);
          }
          processed++;
          this.processed = processed;
          this.overallPercent = Math.min(99, Math.round(processed / total * 100));
        }

        // 当前组已完成文件立即保存，成功/失败都清理临时文件，避免磁盘持续增长。
        if (groupPaths.length > 0) {
          if (!this.alive) {
            cancelled = true;
          } else {
            try {
              const count = await lib.saveBatchViaCreationDialog(groupPaths, groupNames);
              const validCount = Number.isFinite(count) ? Math.max(0, Math.min(groupPaths.length, count)) : 0;
              const missing = groupPaths.length - validCount;
              saved += validCount;
              saveFailed += missing;
              if (missing > 0 && this.failures.length < 10) {
                this.failures.push({
                  name: `保存组（${groupPaths.length} 项）`,
                  message: `${missing} 项复制到媒体库失败`
                });
              }
              this.savedCount = saved;
              this.resultMessage = `正在保存 ${saved} / ${rendered}`;
            } catch (err) {
              const error = err as Error;
              saveError = describeError(error);
              saveFailed += groupPaths.length;
              if (saveError.indexOf('取消') >= 0) {
                // 用户在系统保存弹窗中点取消：视为取消整个导出，不再弹下一组。
                cancelled = true;
              }
              if (this.failures.length < 10) {
                this.failures.push({
                  name: `保存组（${groupPaths.length} 项）`,
                  message: Format.friendlyError(saveError)
                });
              }
              Logger.warn(`批量保存失败: ${saveError}`);
            }
          }
          for (let i = 0; i < groupPaths.length; i++) {
            try {
              await lib.removeFileIfExists(groupPaths[i]);
            } catch (err) {
              // 单个临时文件清理失败忽略
            }
          }
        }
        // 取消后不再启动下一组；本组已完成文件已经尝试保存。
        if (cancelled || token.isCancelled()) {
          cancelled = true;
          break;
        }
      }

      this.cancelling = cancelled;
      this.savedCount = saved;
      this.failedCount = renderFailed + saveFailed;
      this.overallPercent = 100;
      if (saveError.length > 0) {
        this.resultMessage =
          `渲染 ${rendered} 项，保存 ${saved} 项，失败 ${this.failedCount} 项；保存中断：` +
            `${Format.friendlyError(saveError)}`;
      } else if (cancelled) {
        this.resultMessage =
          `已取消：渲染 ${rendered} 项，保存 ${saved} 项，失败 ${this.failedCount} 项；已完成文件保留在系统相册`;
      } else {
        this.resultMessage = `完成：保存 ${saved} 项，失败 ${this.failedCount} 项`;
      }
      if (saved > 0 && this.context !== undefined) {
        try {
          this.context.eventHub.emit('lumacraft.event.mediaChanged');
        } catch (err) {
          // 事件失败不影响导出
        }
      }
    } finally {
      await this.cleanupTempFiles();
      this.exportTaskRunning = false;
      if (this.pendingDispose || !this.alive) {
        this.disposeLib();
      }
      if (this.alive) {
        this.running = false;
        this.cancelling = false;
        this.currentName = '';
      }
    }
  }

  private confirmCancel(): void {
    AlertDialog.show({
      title: '取消导出？',
      message: '将停止启动新文件；已完成的文件会保留并尝试保存到系统相册。',
      autoCancel: true,
      alignment: DialogAlignment.Center,
      primaryButton: {
        value: '继续导出',
        fontColor: Theme.TEXT_SECONDARY,
        action: () => {
        }
      },
      secondaryButton: {
        value: '取消导出',
        fontColor: Theme.DANGER,
        action: () => {
          this.cancelling = true;
          this.token.cancel();
        }
      }
    });
  }

  // ---------------- UI ----------------

  @Builder
  CloseButton() {
    Row() {
      Text($r('app.string.common_close'))
        .fontSize(13)
        .fontColor(Theme.ACCENT_CYAN)
    }
    .height(48)
    .constraintSize({ minWidth: 48 })
    .padding({ left: 12, right: 10 })
    .justifyContent(FlexAlign.Center)
    .onClick(() => {
      if (this.running) {
        this.confirmCancel();
      } else {
        router.back();
      }
    })
  }

  @Builder
  TopBar() {
    Row({ space: 4 }) {
      this.CloseButton()
      Column({ space: 1 }) {
        Text($r('app.string.batch_title_count', this.entries.length))
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Text('仅图片 · 顺序处理 · 不覆盖原图')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
    }
    .width('100%')
    .height(54 + this.safeTop)
    .padding({ left: 4 + this.safeLeft, right: 4 + this.safeRight, top: this.safeTop })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  CategoryChip(label: string) {
    Text(label)
      .fontSize(11)
      .fontColor(this.category === label ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.category === label ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.category = label;
      })
  }

  @Builder
  PresetChip(item: LutPresetDescriptor) {
    Text(item.name)
      .fontSize(11)
      .fontColor(this.selectedPresetId === item.id ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.selectedPresetId === item.id ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(12)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.selectPreset(item.id);
      })
  }

  @Builder
  SizeChip(label: string, index: number) {
    Text(label)
      .fontSize(11)
      .fontColor(this.sizeIndex === index ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.sizeIndex === index ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(11)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.sizeIndex = index;
      })
  }

  @Builder
  FormatChip(label: string, id: string) {
    Text(label)
      .fontSize(11)
      .fontColor(this.format === id ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.format === id ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(11)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.format = id;
        Settings.setDefaultFormat(id);
      })
  }

  @Builder
  LogChip(kind: LogKind) {
    Text(this.logLabel(kind))
      .fontSize(11)
      .fontColor(this.logKind === kind ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.logKind === kind ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .borderRadius(11)
      .height(48)
      .padding({ left: 12, right: 12 })
      .margin({ right: 6 })
      .onClick(() => {
        this.logKind = kind;
      })
  }

  @Builder
  Options() {
    Scroll() {
      Column({ space: 12 }) {
        Column({ space: 4 }) {
          Text('输出')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text('系统媒体库（建议 Pictures/LumaCraft/Batch）· 通过系统「创建媒体资产」确认保存')
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
          Text('原图不会被覆盖；同名文件由系统自动处理。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Column({ space: 6 }) {
          Row({ space: 8 }) {
            Column({ space: 2 }) {
              Text('配方（可选）')
                .fontSize(13)
                .fontWeight(FontWeight.Medium)
                .fontColor(Theme.TEXT)
              Text(this.recipeName.length > 0
                ? `已载入 ${LutPresets.nameOf(this.recipeName)} · 配方将覆盖上方简化选项`
                : '导入 .lumarecipe.json 可携带曲线/局部/色轮/美化')
                .fontSize(9)
                .fontColor(Theme.TEXT_MUTED)
                .maxLines(2)
            }
            .alignItems(HorizontalAlign.Start)
            .layoutWeight(1)
          }
          .width('100%')
          Row({ space: 8 }) {
            Button('导入配方')
              .layoutWeight(1)
              .height(48)
              .fontSize(11)
              .fontColor(Theme.ACCENT_CYAN)
              .backgroundColor(Theme.SURFACE_HIGH)
              .borderRadius(14)
              .onClick(() => {
                this.importBatchRecipe();
              })
            if (this.importedRecipe !== null) {
              Button('清除配方')
                .layoutWeight(1)
                .height(48)
                .fontSize(11)
                .fontColor(Theme.DANGER)
                .backgroundColor(Theme.SURFACE_HIGH)
                .borderRadius(14)
                .onClick(() => {
                  this.clearImportedRecipe();
                })
            }
          }
          .width('100%')
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Column({ space: 8 }) {
          Text('滤镜')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
            .width('100%')
          Scroll() {
            Row() {
              ForEach(LutPresets.categories(), (label: string) => {
                this.CategoryChip(label)
              }, (label: string): string => `cat_${label}`)
            }
          }
          .scrollable(ScrollDirection.Horizontal)
          .scrollBar(BarState.Off)
          .width('100%')

          Scroll() {
            Row() {
              ForEach(this.currentPresets(), (item: LutPresetDescriptor) => {
                this.PresetChip(item)
              }, (item: LutPresetDescriptor): string => `preset_${item.id}`)
            }
          }
          .scrollable(ScrollDirection.Horizontal)
          .scrollBar(BarState.Off)
          .width('100%')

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
              .onChange((value: number) => {
                const rounded = Math.round(value);
                if (rounded !== this.strength) {
                  this.strength = rounded;
                }
              })
            Text(this.selectedPresetId === 'identity' ? '—' : `${this.strength}%`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width(34)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(48)
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Column({ space: 6 }) {
          Text('调色 / Log（可选）')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
            .width('100%')
          Row() {
            Text('曝光')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
              .width(52)
            Slider({ value: this.exposure, min: -2, max: 2, step: 0.1, style: SliderStyle.OutSet })
              .layoutWeight(1)
              .selectedColor(Theme.ACCENT_CYAN)
              .trackColor(Theme.SURFACE_HIGH)
              .blockColor(Theme.ACCENT_PURPLE)
              .onChange((value: number) => {
                this.exposure = Math.round(value * 10) / 10;
              })
            Text(`${this.exposure >= 0 ? '+' : ''}${this.exposure.toFixed(1)} EV`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width(54)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(48)
          Row() {
            Text('对比度')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
              .width(52)
            Slider({ value: this.contrastValue, min: -100, max: 100, step: 1, style: SliderStyle.OutSet })
              .layoutWeight(1)
              .selectedColor(Theme.ACCENT_CYAN)
              .trackColor(Theme.SURFACE_HIGH)
              .blockColor(Theme.ACCENT_PURPLE)
              .onChange((value: number) => {
                this.contrastValue = Math.round(value);
              })
            Text(`${this.contrastValue}`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width(34)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(48)
          Row() {
            Text('饱和度')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
              .width(52)
            Slider({ value: this.saturation, min: -100, max: 100, step: 1, style: SliderStyle.OutSet })
              .layoutWeight(1)
              .selectedColor(Theme.ACCENT_CYAN)
              .trackColor(Theme.SURFACE_HIGH)
              .blockColor(Theme.ACCENT_PURPLE)
              .onChange((value: number) => {
                this.saturation = Math.round(value);
              })
            Text(`${this.saturation}`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width(34)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(48)

          Text('Log 还原')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
            .width('100%')
            .margin({ top: 4 })
          Scroll() {
            Row() {
              this.LogChip(LogKind.OFF)
              this.LogChip(LogKind.SLOG3)
              this.LogChip(LogKind.VLOG)
              this.LogChip(LogKind.LOGC)
              this.LogChip(LogKind.HLG)
            }
          }
          .scrollable(ScrollDirection.Horizontal)
          .scrollBar(BarState.Off)
          .width('100%')

          Row() {
            Text('强度')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
            Slider({ value: this.logStrength, min: 0, max: 100, step: 1, style: SliderStyle.OutSet })
              .layoutWeight(1)
              .selectedColor(Theme.ACCENT_CYAN)
              .trackColor(Theme.SURFACE_HIGH)
              .blockColor(Theme.ACCENT_PURPLE)
              .enabled(this.logKind !== LogKind.OFF)
              .onChange((value: number) => {
                this.logStrength = Math.round(value);
              })
            Text(this.logKind === LogKind.OFF ? '—' : `${this.logStrength}%`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width(34)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(48)
          Text('Log 为近似还原，并非厂商官方管线。批量 v1 支持 LUT/基础调色/Log；' +
            '曲线、局部、色轮与美化请逐张在编辑器中处理。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
            .lineHeight(14)
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Column({ space: 8 }) {
          Text('尺寸')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
            .width('100%')
          Row() {
            this.SizeChip('原图（≤4096）', 0)
            this.SizeChip('2048', 1)
            this.SizeChip('4096', 2)
          }
          .width('100%')
          Text('超过上限时等比降采样，并在结果中提示，不静默降质。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')

          Text('格式')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
            .width('100%')
            .margin({ top: 4 })
          Row() {
            this.FormatChip('JPEG', 'jpeg')
            this.FormatChip('PNG', 'png')
            this.FormatChip('WebP', 'webp')
          }
          .width('100%')
          Row() {
            Text('质量')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
            Slider({ value: this.quality, min: 40, max: 100, step: 1, style: SliderStyle.OutSet })
              .layoutWeight(1)
              .selectedColor(Theme.ACCENT_CYAN)
              .trackColor(Theme.SURFACE_HIGH)
              .blockColor(Theme.ACCENT_PURPLE)
              .enabled(this.format !== 'png')
              .onChange((value: number) => {
                const rounded = Math.round(value);
                if (rounded !== this.quality) {
                  this.quality = rounded;
                  Settings.setDefaultQuality(rounded);
                }
              })
            Text(this.format === 'png' ? '无损' : `${this.quality}`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width(34)
              .textAlign(TextAlign.End)
          }
          .width('100%')
          .height(48)
        }
        .width('100%')
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Row({ space: 10 }) {
          Column({ space: 2 }) {
            Text('逐张自动调色')
              .fontSize(13)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.TEXT)
            Text('端侧启发式分析；可能延长导出时间，不宣称大模型')
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.autoGrade })
            .selectedColor(Theme.ACCENT_CYAN)
            .switchPointColor(Theme.ON_ACCENT)
            .onChange((isOn: boolean) => {
              this.autoGrade = isOn;
            })
        }
        .width('100%')
        .height(56)
        .padding(12)
        .backgroundColor(Theme.SURFACE)
        .borderRadius(Theme.RADIUS_CARD)
        .border({ width: 1, color: Theme.BORDER })

        Text(`当前：${LutPresets.nameOf(this.selectedPresetId)} · ${this.selectedPresetId === 'identity' ? '不套滤镜' : `${this.strength}%`} · ${this.formatLabel()} · ${this.maxDim()}px`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(15)
          .margin({ bottom: 12 })
      }
      .width('100%')
      .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: 12 })
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .layoutWeight(1)
    .scrollBar(BarState.Off)
  }

  @Builder
  ResultPanel() {
    Column({ space: 8 }) {
      Row({ space: 8 }) {
        Text(this.cancelling ? $r('app.string.batch_cancelled') : $r('app.string.batch_result'))
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Blank()
        Text(`成功 ${this.savedCount} · 失败 ${this.failedCount}`)
          .fontSize(11)
          .fontColor(this.failedCount > 0 ? Theme.WARNING : Theme.SUCCESS)
      }
      .width('100%')
      Text(this.resultMessage)
        .fontSize(11)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
        .lineHeight(16)
      if (this.outputNote.length > 0) {
        Text(this.outputNote)
          .fontSize(10)
          .fontColor(Theme.WARNING)
          .width('100%')
      }
      if (this.failures.length > 0) {
        Column({ space: 3 }) {
          ForEach(this.failures, (failure: BatchFailure) => {
            Text(`${failure.name}：${failure.message}`)
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
              .maxLines(1)
              .textOverflow({ overflow: TextOverflow.Ellipsis })
              .width('100%')
          }, (failure: BatchFailure): string => `fail_${failure.name}_${failure.message}`)
          if (this.failedCount > this.failures.length) {
            Text(`另有 ${this.failedCount - this.failures.length} 项失败`)
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
              .width('100%')
          }
        }
        .width('100%')
      }
      Button($r('app.string.common_done'))
        .width('100%')
        .height(48)
        .fontSize(14)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .borderRadius(24)
        .onClick(() => {
          router.back();
        })
    }
    .width('100%')
    .padding(14)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  RunningPanel() {
    Column({ space: 8 }) {
      Row() {
        Text(this.cancelling ? $r('app.string.batch_cancelling') : $r('app.string.batch_running'))
          .fontSize(13)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Blank()
        Text(`${this.overallPercent}%`)
          .fontSize(12)
          .fontColor(Theme.ACCENT_CYAN)
      }
      .width('100%')
      Progress({ value: this.overallPercent, total: 100, type: ProgressType.Linear })
        .width('100%')
        .height(6)
        .color(Theme.ACCENT_CYAN)
        .backgroundColor(Theme.SURFACE_HIGH)
      Text(`${this.processed} / ${this.entries.length} · ${this.currentName.length > 0 ? this.currentName : '准备中…'}`)
        .fontSize(10)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
      Button(this.cancelling ? $r('app.string.batch_cancelling') : $r('app.string.batch_cancel'))
        .width('100%')
        .height(48)
        .fontSize(13)
        .fontColor(this.cancelling ? Theme.TEXT_MUTED : Theme.DANGER)
        .backgroundColor(Theme.SURFACE_HIGH)
        .borderRadius(24)
        .enabled(!this.cancelling)
        .onClick(() => {
          if (!this.cancelling) {
            this.confirmCancel();
          }
        })
    }
    .width('100%')
    .padding(14)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  build() {
    Column() {
      this.TopBar()
      this.Options()
      Column() {
        if (this.running) {
          this.RunningPanel()
        } else if (this.resultMessage.length > 0) {
          this.ResultPanel()
        } else {
          Column({ space: 8 }) {
            Text(`输出 ${this.entries.length} 项 · ${this.formatLabel()} · ${this.maxDim()}px`)
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width('100%')
            Button($r('app.string.batch_start'))
              .width('100%')
              .height(48)
              .fontSize(15)
              .fontColor(Theme.ON_ACCENT)
              .backgroundColor(Theme.ACCENT_CYAN)
              .borderRadius(24)
              .enabled(this.entries.length > 0)
              .onClick(() => {
                this.startExport();
              })
          }
          .width('100%')
          .padding(14)
          .backgroundColor(Theme.SURFACE)
          .borderRadius(Theme.RADIUS_CARD)
          .border({ width: 1, color: Theme.BORDER })
        }
      }
      .width('100%')
      .padding({
        left: Theme.PAGE_PADDING + this.safeLeft,
        right: Theme.PAGE_PADDING + this.safeRight,
        top: 8,
        bottom: this.safeBottom + 10
      })
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}
