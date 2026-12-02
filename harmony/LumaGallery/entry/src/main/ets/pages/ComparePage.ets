import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { router } from '@kit.ArkUI';
import { image } from '@kit.ImageKit';
import { clamp, describeError, isCancelledError } from '../common/Async';
import { Format } from '../common/Format';
import { isPermissionDenied, MediaLib } from '../common/MediaLib';
import { Logger } from '../common/Logger';
import { SelectionBridge } from '../common/SelectionBridge';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { MediaEntry } from '../common/Types';

interface CompareCell {
  pixelMap: image.PixelMap | null;
  loading: boolean;
  errorMessage: string;
  scale: number;
  offsetX: number;
  offsetY: number;
  imageWidth: number;
  imageHeight: number;
  cellWidth: number;
  cellHeight: number;
}

function emptyCompareCell(): CompareCell {
  const cell: CompareCell = {
    pixelMap: null,
    loading: false,
    errorMessage: '',
    scale: 1,
    offsetX: 0,
    offsetY: 0,
    imageWidth: 0,
    imageHeight: 0,
    cellWidth: 0,
    cellHeight: 0
  };
  return cell;
}

/**
 * 2–4 图对比页：
 * - 2 张仅 1×2，4 张仅 2×2；3 张在入口处拦截；
 * - 同步缩放/平移默认开启；关闭后单击单元格设为主格；
 * - 每格独立 loading/error/retry；加载并发最多 2，避免 4 张大图同时解码 OOM；
 * - 不提供导出/编辑，保持页面职责单一。
 */
@Entry
@Component
struct ComparePage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;
  @StorageProp('safeLeft') safeLeft: number = 0;
  @StorageProp('safeRight') safeRight: number = 0;

  @State entries: MediaEntry[] = [];
  @State cells: CompareCell[] = [];
  @State syncZoom: boolean = true;
  @State selectedIndex: number = 0;
  @State invalidMessage: string = '';
  @State layoutMode: number = 0;
  /** 1:1 按钮当前实际倍率提示（基于采样图，不是原图像素）。 */
  @State oneToOneNote: string = '';

  private context: common.UIAbilityContext | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private alive: boolean = true;
  private startScale: number = 1;
  private startX: number = 0;
  private startY: number = 0;

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.lib = new MediaLib(ctx);
    this.entries = SelectionBridge.take();
    if (this.entries.length !== 2 && this.entries.length !== 4) {
      this.invalidMessage = '请选择 2 张或 4 张图片进行对比';
      return;
    }
    for (let i = 0; i < this.entries.length; i++) {
      if (this.entries[i].isVideo) {
        this.invalidMessage = '对比页仅支持图片，视频请使用查看器';
        return;
      }
    }
    this.layoutMode = this.entries.length === 2 ? 1 : 2;
    const cells: CompareCell[] = [];
    for (let i = 0; i < this.entries.length; i++) {
      cells.push(emptyCompareCell());
    }
    this.cells = cells;
    this.loadAll();
  }

  aboutToDisappear(): void {
    this.alive = false;
    this.releaseAll();
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  private cloneCell(cell: CompareCell): CompareCell {
    const copy: CompareCell = {
      pixelMap: cell.pixelMap,
      loading: cell.loading,
      errorMessage: cell.errorMessage,
      scale: cell.scale,
      offsetX: cell.offsetX,
      offsetY: cell.offsetY,
      imageWidth: cell.imageWidth,
      imageHeight: cell.imageHeight,
      cellWidth: cell.cellWidth,
      cellHeight: cell.cellHeight
    };
    return copy;
  }

  private updateCell(index: number, cell: CompareCell): void {
    if (index < 0 || index >= this.cells.length) {
      return;
    }
    const next = this.cells.slice(0);
    next[index] = cell;
    this.cells = next;
  }

  private releaseAll(): void {
    for (let i = 0; i < this.cells.length; i++) {
      const map = this.cells[i].pixelMap;
      if (map !== null) {
        try {
          map.release().catch((releaseErr: BusinessError) => {
            // 已释放
          });
        } catch (err) {
          // 已释放
        }
      }
    }
    this.cells = [];
  }

  private async loadAll(): Promise<void> {
    const total = this.cells.length;
    let cursor = 0;
    while (cursor < total && this.alive) {
      const tasks: Array<Promise<void>> = [];
      for (let k = 0; k < 2 && cursor < total; k++) {
        const index = cursor;
        cursor++;
        tasks.push(this.loadCell(index));
      }
      await Promise.all(tasks);
    }
  }

  private async loadCell(index: number): Promise<void> {
    const lib = this.lib;
    if (lib === undefined || index < 0 || index >= this.entries.length ||
      index >= this.cells.length || !this.alive) {
      return;
    }
    const current = this.cloneCell(this.cells[index]);
    current.loading = true;
    current.errorMessage = '';
    this.updateCell(index, current);
    let map: image.PixelMap | null = null;
    try {
      const maxDim = this.entries.length === 2 ? 2048 : 1440;
      map = await lib.loadSampledPixelMap(this.entries[index].uri, maxDim);
      if (!this.alive) {
        map.release().catch((releaseErr: BusinessError) => {
          // 页面已销毁
        });
        return;
      }
      const info = await map.getImageInfo();
      if (!this.alive || index >= this.cells.length) {
        try {
          map.release().catch((releaseErr: BusinessError) => {
            // 页面已销毁
          });
        } catch (err) {
          // 已释放
        }
        map = null;
        return;
      }
      const updated = this.cloneCell(current);
      if (updated.pixelMap !== null) {
        updated.pixelMap.release().catch((releaseErr: BusinessError) => {
          // 旧图已释放
        });
      }
      updated.pixelMap = map;
      updated.loading = false;
      updated.errorMessage = '';
      updated.imageWidth = Math.floor(info.size.width);
      updated.imageHeight = Math.floor(info.size.height);
      updated.scale = 1;
      updated.offsetX = 0;
      updated.offsetY = 0;
      this.updateCell(index, updated);
      map = null;
    } catch (err) {
      if (!this.alive) {
        return;
      }
      const error = err as Error;
      if (isCancelledError(error)) {
        return;
      }
      const be = error as BusinessError;
      const message = isPermissionDenied(be) ? '相册权限不可用' : Format.friendlyError(describeError(error));
      const failed = this.cloneCell(current);
      failed.loading = false;
      failed.errorMessage = message;
      this.updateCell(index, failed);
      Logger.warn(`对比加载失败: ${describeError(error)}`);
    } finally {
      if (map !== null) {
        try {
          map.release().catch((releaseErr: BusinessError) => {
            // 过量释放保护
          });
        } catch (err) {
          // 已释放
        }
      }
    }
  }

  private applyScale(index: number, scale: number, maxScale: number = 5): void {
    const safe = clamp(scale, 1, maxScale, 1);
    const next = this.cells.slice(0);
    for (let i = 0; i < next.length; i++) {
      if (this.syncZoom || i === index) {
        const cell = this.cloneCell(next[i]);
        cell.scale = safe;
        if (safe <= 1.02) {
          cell.offsetX = 0;
          cell.offsetY = 0;
        }
        next[i] = cell;
      }
    }
    this.cells = next;
  }

  private applyOffset(index: number, offsetX: number, offsetY: number): void {
    const next = this.cells.slice(0);
    for (let i = 0; i < next.length; i++) {
      if (this.syncZoom || i === index) {
        const cell = this.cloneCell(next[i]);
        const limitX = Math.max(0, cell.cellWidth * (cell.scale - 1) / 2);
        const limitY = Math.max(0, cell.cellHeight * (cell.scale - 1) / 2);
        cell.offsetX = clamp(offsetX, -limitX, limitX, 0);
        cell.offsetY = clamp(offsetY, -limitY, limitY, 0);
        next[i] = cell;
      }
    }
    this.cells = next;
  }

  private resetFit(): void {
    const next = this.cells.slice(0);
    for (let i = 0; i < next.length; i++) {
      const cell = this.cloneCell(next[i]);
      cell.scale = 1;
      cell.offsetX = 0;
      cell.offsetY = 0;
      next[i] = cell;
    }
    this.cells = next;
  }

  /**
   * “100% 采样”按钮：按当前采样 PixelMap 的像素与显示宽度计算真实倍率。
   * 由于每格加载的是 2048/1440 长边采样图，无法保证与原图像素 1:1；
   * 因此按钮文案改为“100% 采样”，并在顶部说明，不把采样倍率冒充源像素 1:1。
   * 单格选择时的倍率上限放宽到 12×，覆盖 2048 采样图在手机分格中的显示需求。
   */
  private oneToOne(index: number): void {
    const next = this.cells.slice(0);
    let applied = 0;
    for (let i = 0; i < next.length; i++) {
      if (this.syncZoom || i === index) {
        const cell = this.cloneCell(next[i]);
        if (cell.imageWidth > 0 && cell.imageHeight > 0 && cell.cellWidth > 0 && cell.cellHeight > 0) {
          const imageAspect = cell.imageWidth / cell.imageHeight;
          const cellAspect = cell.cellWidth / cell.cellHeight;
          let displayedWidth = cell.cellWidth;
          if (imageAspect < cellAspect) {
            displayedWidth = cell.cellHeight * imageAspect;
          }
          const scale = cell.imageWidth / Math.max(1, displayedWidth);
          cell.scale = clamp(scale, 1, 12, 1);
          applied = cell.scale;
          cell.offsetX = 0;
          cell.offsetY = 0;
        }
        next[i] = cell;
      }
    }
    this.cells = next;
    if (applied > 0) {
      this.oneToOneNote = `100% 采样显示（${Math.round(applied * 100)}% 于采样图像素）`;
      Toast.show(`已按采样图像素显示：${Math.round(applied * 100)}%`);
    }
  }

  private toggleSync(): void {
    this.syncZoom = !this.syncZoom;
    if (this.syncZoom) {
      const selected = this.cells[this.selectedIndex];
      if (selected !== undefined) {
        this.applyScale(this.selectedIndex, selected.scale);
        this.applyOffset(this.selectedIndex, selected.offsetX, selected.offsetY);
      }
    }
  }

  private setLayout(mode: number): void {
    if (mode === 1 && this.entries.length !== 2) {
      Toast.show('1×2 仅支持 2 张图片');
      return;
    }
    if (mode === 2 && this.entries.length !== 4) {
      Toast.show('2×2 仅支持 4 张图片');
      return;
    }
    this.layoutMode = mode;
  }

  // ---------------- UI ----------------

  @Builder
  TopBar() {
    Row({ space: 4 }) {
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
        router.back();
      })
      Column({ space: 1 }) {
        Text(this.invalidMessage.length > 0 ? $r('app.string.compare_title') :
          $r('app.string.compare_title_count', this.entries.length))
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Text(this.oneToOneNote.length > 0 ? this.oneToOneNote :
          '同步缩放 · 双指 1–5× · 双击 2.5× · 100% 为采样图像素')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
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
  CellView(index: number) {
    Stack() {
      if (this.cells[index].pixelMap !== null) {
        Image(this.cells[index].pixelMap as image.PixelMap)
          .width('100%')
          .height('100%')
          .objectFit(ImageFit.Contain)
          .scale({ x: this.cells[index].scale, y: this.cells[index].scale })
          .translate({ x: this.cells[index].offsetX, y: this.cells[index].offsetY })
      }

      Row({ space: 6 }) {
        Text(`${index + 1}/${this.cells.length}`)
          .fontSize(9)
          .fontColor(Theme.TEXT)
          .backgroundColor('#99000000')
          .borderRadius(8)
          .padding({ left: 7, right: 7, top: 2, bottom: 2 })
        if (this.entries.length > index) {
          Text(this.entries[index].displayName)
            .fontSize(9)
            .fontColor(Theme.TEXT_SECONDARY)
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
            .layoutWeight(1)
        }
      }
      .width('100%')
      .padding({ left: 8, right: 8, top: 8 })
      .position({ x: 0, y: 0 })
      .hitTestBehavior(HitTestMode.Transparent)

      if (this.cells[index].loading) {
        Column({ space: 8 }) {
          LoadingProgress()
            .width(28)
            .height(28)
            .color(Theme.ACCENT_CYAN)
          Text($r('app.string.compare_loading'))
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
      }

      if (this.cells[index].errorMessage.length > 0) {
        Column({ space: 8 }) {
          Text('无法加载')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
          Text(this.cells[index].errorMessage)
            .fontSize(10)
            .fontColor(Theme.TEXT_SECONDARY)
            .textAlign(TextAlign.Center)
            .maxLines(3)
          Button($r('app.string.common_retry'))
            .type(ButtonType.Capsule)
            .fontSize(11)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .height(48)
            .onClick(() => {
              this.loadCell(index);
            })
        }
        .width('100%')
        .height('100%')
        .justifyContent(FlexAlign.Center)
        .padding(12)
      }
    }
    .width('100%')
    .height('100%')
    .clip(true)
    .backgroundColor('#08090C')
    .border({
      width: this.syncZoom ? 0 : (this.selectedIndex === index ? 2 : 0),
      color: Theme.ACCENT_CYAN
    })
    .onAreaChange((_oldArea: Area, newArea: Area) => {
      const width = Number(newArea.width);
      const height = Number(newArea.height);
      if (index < this.cells.length && (width !== this.cells[index].cellWidth || height !== this.cells[index].cellHeight)) {
        const cell = this.cloneCell(this.cells[index]);
        cell.cellWidth = Number.isFinite(width) ? width : 0;
        cell.cellHeight = Number.isFinite(height) ? height : 0;
        this.updateCell(index, cell);
      }
    })
    .onClick(() => {
      if (!this.syncZoom) {
        this.selectedIndex = index;
      }
    })
    .gesture(
      GestureGroup(GestureMode.Parallel,
        PinchGesture({ fingers: 2 })
          .onActionStart(() => {
            this.startScale = this.cells[index].scale;
          })
          .onActionUpdate((event: GestureEvent) => {
            this.applyScale(index, this.startScale * event.scale);
          })
          .onActionEnd(() => {
            if (this.cells[index].scale <= 1.05) {
              this.applyScale(index, 1);
            }
          }),
        PanGesture({ fingers: 1, direction: PanDirection.All, distance: 6 })
          .onActionStart(() => {
            this.startX = this.cells[index].offsetX;
            this.startY = this.cells[index].offsetY;
          })
          .onActionUpdate((event: GestureEvent) => {
            if (this.cells[index].scale > 1.02) {
              this.applyOffset(index, this.startX + event.offsetX, this.startY + event.offsetY);
            }
          }),
        TapGesture({ count: 2 })
          .onAction(() => {
            if (this.cells[index].scale > 1.05) {
              this.applyScale(index, 1);
            } else {
              this.applyScale(index, 2.5);
            }
          })
      )
    )
  }

  @Builder
  ContentArea() {
    if (this.invalidMessage.length > 0) {
      Column({ space: 12 }) {
        Text($r('app.string.compare_invalid'))
          .fontSize(17)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
        Text(this.invalidMessage)
          .fontSize(13)
          .fontColor(Theme.TEXT_SECONDARY)
          .textAlign(TextAlign.Center)
        Button($r('app.string.common_back'))
          .type(ButtonType.Capsule)
          .fontSize(13)
          .fontColor(Theme.ON_ACCENT)
          .backgroundColor(Theme.ACCENT_CYAN)
          .height(48)
          .onClick(() => {
            router.back();
          })
      }
      .width('100%')
      .height('100%')
      .justifyContent(FlexAlign.Center)
      .padding(24)
    } else if (this.cells.length < this.entries.length) {
      Column({ space: 10 }) {
        LoadingProgress()
          .width(32)
          .height(32)
          .color(Theme.ACCENT_CYAN)
        Text('正在准备对比视图…')
          .fontSize(11)
          .fontColor(Theme.TEXT_SECONDARY)
      }
      .width('100%')
      .height('100%')
      .justifyContent(FlexAlign.Center)
    } else if (this.layoutMode === 1) {
      Row({ space: 2 }) {
        Column() {
          this.CellView(0)
        }
        .layoutWeight(1)
        .height('100%')
        Column() {
          this.CellView(1)
        }
        .layoutWeight(1)
        .height('100%')
      }
      .width('100%')
      .height('100%')
      .backgroundColor(Theme.BG_DEEP)
    } else {
      Column({ space: 2 }) {
        Row({ space: 2 }) {
          Column() {
            this.CellView(0)
          }
          .layoutWeight(1)
          .height('100%')
          Column() {
            this.CellView(1)
          }
          .layoutWeight(1)
          .height('100%')
        }
        .layoutWeight(1)
        .width('100%')
        Row({ space: 2 }) {
          Column() {
            this.CellView(2)
          }
          .layoutWeight(1)
          .height('100%')
          Column() {
            this.CellView(3)
          }
          .layoutWeight(1)
          .height('100%')
        }
        .layoutWeight(1)
        .width('100%')
      }
      .width('100%')
      .height('100%')
      .backgroundColor(Theme.BG_DEEP)
    }
  }

  @Builder
  BottomBar() {
    Row({ space: 4 }) {
      Text('1×2')
        .fontSize(11)
        .fontColor(this.layoutMode === 1 ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
        .textAlign(TextAlign.Center)
        .backgroundColor(this.layoutMode === 1 ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
        .borderRadius(10)
        .height(48)
        .constraintSize({ minWidth: 48 })
        .padding({ left: 8, right: 8 })
        .opacity(this.entries.length === 2 ? 1 : 0.4)
        .onClick(() => {
          this.setLayout(1);
        })
      Text('2×2')
        .fontSize(11)
        .fontColor(this.layoutMode === 2 ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
        .textAlign(TextAlign.Center)
        .backgroundColor(this.layoutMode === 2 ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
        .borderRadius(10)
        .height(48)
        .constraintSize({ minWidth: 48 })
        .padding({ left: 8, right: 8 })
        .opacity(this.entries.length === 4 ? 1 : 0.4)
        .onClick(() => {
          this.setLayout(2);
        })
      Blank()
      Row({ space: 5 }) {
        Text($r('app.string.compare_sync_zoom'))
          .fontSize(10)
          .fontColor(Theme.TEXT_SECONDARY)
        Toggle({ type: ToggleType.Switch, isOn: this.syncZoom })
          .selectedColor(Theme.ACCENT_CYAN)
          .switchPointColor(Theme.ON_ACCENT)
          .onChange((isOn: boolean) => {
            if (isOn !== this.syncZoom) {
              this.toggleSync();
            }
          })
      }
      .height(48)
      Text($r('app.string.compare_fit'))
        .fontSize(11)
        .fontColor(Theme.TEXT_SECONDARY)
        .textAlign(TextAlign.Center)
        .height(48)
        .constraintSize({ minWidth: 48 })
        .padding({ left: 8, right: 8 })
        .onClick(() => {
          this.resetFit();
          this.oneToOneNote = '';
        })
      Text($r('app.string.compare_sample_100'))
        .fontSize(10)
        .fontColor(Theme.TEXT_SECONDARY)
        .textAlign(TextAlign.Center)
        .height(48)
        .constraintSize({ minWidth: 48 })
        .padding({ left: 4, right: 4 })
        .onClick(() => {
          this.oneToOne(this.selectedIndex);
        })
    }
    .width('100%')
    .height(56 + this.safeBottom)
    .padding({
      left: 8 + this.safeLeft,
      right: 8 + this.safeRight,
      bottom: this.safeBottom
    })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  build() {
    Column() {
      this.TopBar()
      Column() {
        this.ContentArea()
      }
      .width('100%')
      .layoutWeight(1)
      if (this.invalidMessage.length === 0) {
        this.BottomBar()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}
