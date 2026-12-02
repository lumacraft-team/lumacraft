import { common } from '@kit.AbilityKit';
import { router } from '@kit.ArkUI';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { fileShare } from '@kit.CoreFileKit';
import { BusinessError } from '@kit.BasicServicesKit';
import display from '@ohos.display';
import { FacePerson, FacePersonStore, facePersonPhotoCount } from '../common/FacePersonStore';
import { Format } from '../common/Format';
import { Interop } from '../common/Interop';
import { Logger } from '../common/Logger';
import { MediaLib } from '../common/MediaLib';
import { Organizer } from '../common/Organizer';
import { MediaEntry } from '../common/Types';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';
import { ViewerBridge } from '../common/ViewerBridge';
import { MediaDataSource } from '../components/MediaDataSource';
import { EmptyStateView } from '../components/EmptyStateView';

interface PersonRouteParams {
  personId: number;
}

interface SelectionSplit {
  mediaUris: string[];
  externalUris: string[];
}

/**
 * 人物详情 / 人物组：
 * - 网格展示该人物的媒体库照片与系统照片选择器加入的外部照片；
 * - 长按进入多选，底部操作栏支持“移动到其他人物 / 新建人物 / 移出人物”；
 * - 顶部支持重命名与添加外部照片；
 * - 所有修改立即写入 FacePersonStore 并同步整理缓存，扫描不会覆盖手动归属。
 *
 * 人物分组为实验性外观相似聚类，不做身份识别。
 */
@Entry
@Component
struct PersonDetailPage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;

  @State personId: number = 0;
  @State person: FacePerson | null = null;
  @State entryCount: number = 0;
  @State loading: boolean = true;
  @State selecting: boolean = false;
  @State selectedUris: string[] = [];
  @State busy: boolean = false;
  @State columns: number = 3;
  @State renameVisible: boolean = false;
  @State renameDraft: string = '';
  @State moveVisible: boolean = false;
  @State moveTargets: FacePerson[] = [];

  private dataSource: MediaDataSource = new MediaDataSource();
  private context: common.UIAbilityContext | undefined = undefined;
  private store: FacePersonStore | undefined = undefined;
  private lib: MediaLib | undefined = undefined;
  private alive: boolean = true;
  private pageShown: boolean = false;
  private lastLongPressAt: number = 0;

  private updateColumns(): void {
    try {
      const widthVp = px2vp(display.getDefaultDisplaySync().width);
      this.columns = Math.max(3, Math.min(6, Math.floor(widthVp / 120)));
    } catch (e) {
      this.columns = 3;
    }
  }

  aboutToAppear(): void {
    this.alive = true;
    this.updateColumns();
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    this.store = FacePersonStore.forContext(ctx);
    this.lib = new MediaLib(ctx);
    this.parseParams();
    if (this.personId <= 0) {
      this.loading = false;
      Toast.show('人物参数无效');
      router.back();
      return;
    }
    this.loadPerson();
  }

  aboutToDisappear(): void {
    this.alive = false;
    if (this.lib !== undefined) {
      this.lib.dispose();
      this.lib = undefined;
    }
  }

  /** 过滤已被系统/查看器删除的媒体；查询不可靠时保留原列表，避免误清空。 */
  private async existingMediaUris(uris: string[]): Promise<string[]> {
    const lib = this.lib;
    if (lib === undefined || uris.length === 0) {
      return uris;
    }
    try {
      const existing = await lib.queryExistingUris(uris);
      if (existing.size > 0) {
        const filtered: string[] = [];
        for (let i = 0; i < uris.length; i++) {
          if (existing.has(uris[i])) {
            filtered.push(uris[i]);
          }
        }
        return filtered;
      }
      // in 谓词可能不被设备支持：抽样确认，若样本仍存在则不做清理。
      const sampleCount = Math.min(3, uris.length);
      for (let i = 0; i < sampleCount; i++) {
        try {
          const entry = await lib.queryEntryByUri(uris[i]);
          if (entry !== undefined) {
            return uris;
          }
        } catch (err) {
          return uris;
        }
      }
      return [];
    } catch (err) {
      return uris;
    }
  }

  onPageShow(): void {
    if (this.lib === undefined && this.context !== undefined) {
      this.lib = new MediaLib(this.context);
    }
    if (this.pageShown && this.personId > 0) {
      this.loadPerson();
    }
    this.pageShown = true;
  }

  private parseParams(): void {
    let params: PersonRouteParams | undefined = undefined;
    try {
      params = router.getParams() as PersonRouteParams;
    } catch (err) {
      params = undefined;
    }
    if (params !== undefined && params !== null && typeof params.personId === 'number' &&
      Number.isFinite(params.personId) && params.personId > 0) {
      this.personId = Math.floor(params.personId);
    }
  }

  private async loadPerson(): Promise<void> {
    const store = this.store;
    if (store === undefined || this.personId <= 0) {
      return;
    }
    this.loading = true;
    try {
      const snapshot = await store.snapshot();
      if (!this.alive) {
        return;
      }
      let found: FacePerson | undefined = undefined;
      for (let i = 0; i < snapshot.persons.length; i++) {
        if (snapshot.persons[i].id === this.personId) {
          found = snapshot.persons[i];
          break;
        }
      }
      if (found === undefined) {
        Toast.show('人物不存在或已被移除');
        router.back();
        return;
      }
      this.person = found;
      if (found.externalMediaUris.length > 0) {
        await FacePersonStore.activateExternalUris(found.externalMediaUris);
      }
      const entries: MediaEntry[] = [];
      const seen: Set<string> = new Set<string>();
      const existingMediaUris = await this.existingMediaUris(found.mediaUris);
      for (let i = 0; i < existingMediaUris.length; i++) {
        const uri = existingMediaUris[i];
        if (!seen.has(uri)) {
          seen.add(uri);
          entries.push(MediaLib.fallbackEntry(uri, this.nameFromUri(uri)));
        }
      }
      for (let i = 0; i < found.externalMediaUris.length; i++) {
        const uri = found.externalMediaUris[i];
        if (!seen.has(uri)) {
          seen.add(uri);
          entries.push(MediaLib.fallbackEntry(uri, this.nameFromUri(uri)));
        }
      }
      this.dataSource.setItems(entries);
      this.entryCount = entries.length;
      this.selectedUris = [];
      this.selecting = false;
      this.loading = false;
    } catch (err) {
      if (this.alive) {
        this.loading = false;
        Logger.warn(`人物详情加载失败: ${describeErrorLocal(err as Error)}`);
        Toast.show('人物详情加载失败');
      }
    }
  }

  private nameFromUri(uri: string): string {
    const slash = uri.lastIndexOf('/');
    if (slash >= 0 && slash + 1 < uri.length) {
      return uri.substring(slash + 1, Math.min(uri.length, slash + 41));
    }
    return '照片';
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
    this.selecting = next.length > 0;
  }

  private exitSelection(): void {
    this.selecting = false;
    this.selectedUris = [];
  }

  private openViewer(index: number): void {
    const items = this.dataSource.getItems();
    if (index < 0 || index >= items.length) {
      return;
    }
    ViewerBridge.set(items, index);
    router.pushUrl({
      url: 'pages/ViewerPage',
      params: { uri: items[index].uri, displayName: items[index].displayName }
    }).catch((err: BusinessError) => {
      Logger.warn(`人物详情打开查看器失败: ${describeErrorLocal(err)}`);
      Toast.show('打开查看器失败');
    });
  }

  private splitSelection(): SelectionSplit {
    const mediaUris: string[] = [];
    const externalUris: string[] = [];
    const person = this.person;
    if (person === null) {
      const empty: SelectionSplit = { mediaUris: mediaUris, externalUris: externalUris };
      return empty;
    }
    for (let i = 0; i < this.selectedUris.length; i++) {
      const uri = this.selectedUris[i];
      if (person.externalMediaUris.indexOf(uri) >= 0) {
        externalUris.push(uri);
      } else if (person.mediaUris.indexOf(uri) >= 0) {
        mediaUris.push(uri);
      }
    }
    const result: SelectionSplit = { mediaUris: mediaUris, externalUris: externalUris };
    return result;
  }

  // ---------------- 重命名 ----------------

  private openRename(): void {
    const person = this.person;
    if (person === null) {
      return;
    }
    this.renameDraft = person.name;
    this.renameVisible = true;
  }

  private async confirmRename(): Promise<void> {
    const store = this.store;
    const context = this.context;
    if (store === undefined || context === undefined || this.busy) {
      return;
    }
    this.busy = true;
    try {
      const ok = await store.rename(this.personId, this.renameDraft);
      if (!this.alive) {
        return;
      }
      if (!ok) {
        Toast.show('重命名失败：名称不能为空');
        return;
      }
      this.renameVisible = false;
      await Organizer.refreshCachedPersonAlbums(context);
      Interop.emitMediaChanged(context);
      await this.loadPerson();
      Toast.show('已重命名');
    } catch (err) {
      Toast.show('重命名失败');
      Logger.warn(`人物重命名失败: ${describeErrorLocal(err as Error)}`);
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  // ---------------- 移动 / 移出 ----------------

  private async openMovePicker(): Promise<void> {
    if (this.selectedUris.length === 0) {
      return;
    }
    const store = this.store;
    if (store === undefined) {
      return;
    }
    try {
      const snapshot = await store.snapshot();
      if (!this.alive) {
        return;
      }
      const targets: FacePerson[] = [];
      for (let i = 0; i < snapshot.persons.length; i++) {
        if (snapshot.persons[i].id !== this.personId) {
          targets.push(snapshot.persons[i]);
        }
      }
      targets.sort((a: FacePerson, b: FacePerson): number => a.id - b.id);
      this.moveTargets = targets;
      this.moveVisible = true;
    } catch (err) {
      Toast.show('读取人物列表失败');
    }
  }

  private async performMove(targetPersonId: number): Promise<void> {
    const store = this.store;
    const context = this.context;
    if (store === undefined || context === undefined || this.busy) {
      return;
    }
    this.moveVisible = false;
    this.busy = true;
    try {
      const split = this.splitSelection();
      let ok = true;
      if (targetPersonId > 0) {
        if (split.mediaUris.length > 0) {
          ok = await store.moveMedia(split.mediaUris, this.personId, targetPersonId) && ok;
        }
        if (split.externalUris.length > 0) {
          ok = await store.moveExternalMedia(split.externalUris, this.personId, targetPersonId) && ok;
        }
      } else {
        const created = await store.createPersonWithMedia(
          split.mediaUris, this.personId, undefined, split.externalUris
        );
        ok = created !== undefined;
      }
      if (!this.alive) {
        return;
      }
      if (!ok) {
        Toast.show('移动失败');
        return;
      }
      await Organizer.refreshCachedPersonAlbums(context);
      Interop.emitMediaChanged(context);
      const moved = this.selectedUris.length;
      this.exitSelection();
      await this.loadPerson();
      Toast.show(targetPersonId > 0 ? `已移动 ${moved} 张` : `已新建人物并移入 ${moved} 张`);
    } catch (err) {
      Toast.show('移动失败');
      Logger.warn(`人物照片移动失败: ${describeErrorLocal(err as Error)}`);
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  private confirmRemove(): void {
    if (this.selectedUris.length === 0 || this.busy) {
      return;
    }
    const count = this.selectedUris.length;
    const name = this.person !== null ? this.person.name : '该人物';
    AlertDialog.show({
      title: '移出人物',
      message: `将把 ${count} 张照片从「${name}」移出。后续扫描不会自动加回该人物。是否继续？`,
      autoCancel: true,
      alignment: DialogAlignment.Center,
      primaryButton: {
        value: '取消',
        fontColor: Theme.TEXT_SECONDARY,
        action: () => {
        }
      },
      secondaryButton: {
        value: '移出',
        fontColor: Theme.DANGER,
        action: () => {
          this.performRemove();
        }
      }
    });
  }

  private async performRemove(): Promise<void> {
    const store = this.store;
    const context = this.context;
    if (store === undefined || context === undefined || this.busy) {
      return;
    }
    this.busy = true;
    try {
      const split = this.splitSelection();
      let ok = true;
      if (split.mediaUris.length > 0) {
        ok = await store.removeMedia(split.mediaUris, this.personId) && ok;
      }
      if (split.externalUris.length > 0) {
        ok = await store.removeExternalMedia(split.externalUris, this.personId) && ok;
      }
      if (!this.alive) {
        return;
      }
      if (!ok) {
        Toast.show('移出失败');
        return;
      }
      await Organizer.refreshCachedPersonAlbums(context);
      Interop.emitMediaChanged(context);
      const removed = this.selectedUris.length;
      this.exitSelection();
      await this.loadPerson();
      Toast.show(`已移出 ${removed} 张，后续扫描不会自动加回`);
    } catch (err) {
      Toast.show('移出失败');
      Logger.warn(`人物照片移出失败: ${describeErrorLocal(err as Error)}`);
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  // ---------------- 外部照片 ----------------

  private async addExternalPhotos(): Promise<void> {
    if (this.busy) {
      return;
    }
    let uris: string[] = [];
    try {
      const picker = new photoAccessHelper.PhotoViewPicker();
      const options: photoAccessHelper.PhotoSelectOptions = {
        MIMEType: photoAccessHelper.PhotoViewMIMETypes.IMAGE_TYPE,
        maxSelectNumber: 30
      };
      const result = await picker.select(options);
      uris = result.photoUris;
    } catch (err) {
      Logger.warn(`打开系统照片选择器失败: ${describeErrorLocal(err as Error)}`);
      Toast.show('无法打开系统照片选择器');
      return;
    }
    if (uris.length === 0) {
      return;
    }
    const persisted: string[] = [];
    let failed = 0;
    for (let i = 0; i < uris.length; i++) {
      try {
        const policy: fileShare.PolicyInfo = {
          uri: uris[i],
          operationMode: fileShare.OperationMode.READ_MODE
        };
        await fileShare.persistPermission([policy]);
        persisted.push(uris[i]);
      } catch (err) {
        failed++;
        Logger.warn(`持久化外部照片权限失败: ${describeErrorLocal(err as Error)}`);
      }
    }
    if (persisted.length === 0) {
      Toast.show('无法持久化外部照片访问权限；请在系统设置允许文件访问后重试');
      return;
    }
    await FacePersonStore.activateExternalUris(persisted);
    const store = this.store;
    const context = this.context;
    if (store === undefined || context === undefined) {
      return;
    }
    this.busy = true;
    try {
      const ok = await store.addExternalMedia(this.personId, persisted);
      if (!this.alive) {
        return;
      }
      if (!ok) {
        Toast.show('添加外部照片失败');
        return;
      }
      Interop.emitMediaChanged(context);
      await this.loadPerson();
      Toast.show(failed > 0
        ? `已添加 ${persisted.length} 张外部照片，${failed} 张权限失败`
        : `已添加 ${persisted.length} 张外部照片`);
    } catch (err) {
      Toast.show('添加外部照片失败');
      Logger.warn(`添加外部照片失败: ${describeErrorLocal(err as Error)}`);
    } finally {
      if (this.alive) {
        this.busy = false;
      }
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
        Text(this.person !== null ? this.person.name : '人物')
          .fontSize(18)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
        Text(`${Format.count(this.entryCount)} 张 · 实验性人物分组，非身份识别`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      Text('重命名')
        .fontSize(12)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 6, right: 6, top: 8, bottom: 8 })
        .onClick(() => {
          this.openRename();
        })
      Text('添加照片')
        .fontSize(12)
        .fontColor(Theme.ACCENT_CYAN)
        .padding({ left: 6, right: 12, top: 8, bottom: 8 })
        .onClick(() => {
          this.addExternalPhotos();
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
      Image(item.uri)
        .width('100%')
        .height('100%')
        .objectFit(ImageFit.Cover)
        .sourceSize({ width: 360, height: 360 })
        .alt($r('app.media.photo_placeholder'))
        .backgroundColor(Theme.SURFACE_HIGH)
        .draggable(false)

      if (this.selecting) {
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
    .borderRadius(6)
    .clip(true)
    .backgroundColor(Theme.SURFACE)
    .border(this.isSelected(item.uri) ?
      { width: 2, color: Theme.ACCENT_CYAN } : { width: 0, color: Theme.SURFACE })
    .onClick(() => {
      if (Date.now() - this.lastLongPressAt < 500) {
        return;
      }
      if (this.selecting) {
        this.toggleSelection(item.uri);
      } else {
        this.openViewer(index);
      }
    })
    .gesture(LongPressGesture({ repeat: false, duration: 380 })
      .onAction(() => {
        this.lastLongPressAt = Date.now();
        if (!this.selecting) {
          this.selecting = true;
          this.selectedUris = [item.uri];
        } else {
          this.toggleSelection(item.uri);
        }
      }))
  }

  @Builder
  SelectionBar() {
    Row({ space: 10 }) {
      Column({ space: 2 }) {
        Text(`已选 ${this.selectedUris.length} 张`)
          .fontSize(12)
          .fontColor(Theme.TEXT)
        Text(this.busy ? '正在处理…' : '移动 / 移出人物')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)

      Blank()

      Text('取消')
        .fontSize(12)
        .fontColor(Theme.TEXT_SECONDARY)
        .padding({ left: 8, right: 8, top: 6, bottom: 6 })
        .onClick(() => {
          if (!this.busy) {
            this.exitSelection();
          }
        })
      Text('移出')
        .fontSize(12)
        .fontColor(this.selectedUris.length > 0 && !this.busy ? Theme.DANGER : Theme.TEXT_MUTED)
        .padding({ left: 10, right: 10, top: 8, bottom: 8 })
        .onClick(() => {
          if (!this.busy) {
            this.confirmRemove();
          }
        })
      Text('移动')
        .fontSize(13)
        .fontWeight(FontWeight.Medium)
        .fontColor(this.selectedUris.length > 0 && !this.busy ? Theme.ON_ACCENT : Theme.TEXT_MUTED)
        .padding({ left: 14, right: 14, top: 9, bottom: 9 })
        .backgroundColor(Theme.ACCENT_CYAN)
        .borderRadius(19)
        .onClick(() => {
          if (!this.busy) {
            this.openMovePicker();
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
              this.confirmRename();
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

  @Builder
  MoveOverlay() {
    Stack({ alignContent: Alignment.Center }) {
      Rect()
        .width('100%')
        .height('100%')
        .fill('#99000000')
        .onClick(() => {
          this.moveVisible = false;
        })
      Column({ space: 10 }) {
        Text('移动到人物')
          .fontSize(17)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
          .width('100%')
        Text(`已选 ${this.selectedUris.length} 张`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
        Scroll() {
          Column({ space: 8 }) {
            ForEach(this.moveTargets, (target: FacePerson) => {
              Row({ space: 10 }) {
                Column({ space: 2 }) {
                  Text(target.name)
                    .fontSize(14)
                    .fontColor(Theme.TEXT)
                    .maxLines(1)
                    .textOverflow({ overflow: TextOverflow.Ellipsis })
                  Text(`${Format.count(facePersonPhotoCount(target))} 张`)
                    .fontSize(10)
                    .fontColor(Theme.TEXT_MUTED)
                }
                .alignItems(HorizontalAlign.Start)
                .layoutWeight(1)
                Text('选择')
                  .fontSize(12)
                  .fontColor(Theme.ACCENT_CYAN)
              }
              .width('100%')
              .padding(12)
              .backgroundColor(Theme.SURFACE_HIGH)
              .borderRadius(Theme.RADIUS_SMALL)
              .onClick(() => {
                this.performMove(target.id);
              })
            }, (target: FacePerson): string => `move_${target.id}`)

            Row({ space: 10 }) {
              Column({ space: 2 }) {
                Text('新建人物')
                  .fontSize(14)
                  .fontColor(Theme.ACCENT_CYAN)
                Text('把所选照片移入一个全新人物')
                  .fontSize(10)
                  .fontColor(Theme.TEXT_MUTED)
              }
              .alignItems(HorizontalAlign.Start)
              .layoutWeight(1)
              Text('新建')
                .fontSize(12)
                .fontColor(Theme.ACCENT_CYAN)
            }
            .width('100%')
            .padding(12)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(Theme.RADIUS_SMALL)
            .onClick(() => {
              this.performMove(-1);
            })
          }
          .width('100%')
        }
        .width('100%')
        .constraintSize({ maxHeight: 360 })
        .scrollBar(BarState.Off)

        Button('取消')
          .type(ButtonType.Capsule)
          .width('100%')
          .height(38)
          .fontSize(13)
          .fontColor(Theme.TEXT)
          .backgroundColor(Theme.SURFACE_HIGH)
          .onClick(() => {
            this.moveVisible = false;
          })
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
        this.TopBar()

        Stack() {
          if (this.loading) {
            Column({ space: 12 }) {
              LoadingProgress()
                .width(38)
                .height(38)
                .color(Theme.ACCENT_CYAN)
              Text('正在加载人物照片…')
                .fontSize(12)
                .fontColor(Theme.TEXT_SECONDARY)
            }
            .width('100%')
            .height('100%')
            .justifyContent(FlexAlign.Center)
          } else if (this.entryCount === 0) {
            EmptyStateView({
              title: '该人物暂无照片',
              subtitle: '可点击右上角「添加照片」从系统照片选择器加入外部照片，或等待下次深度续扫。',
              actionLabel: '添加照片',
              onAction: () => {
                this.addExternalPhotos();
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
          }
        }
        .width('100%')
        .layoutWeight(1)

        if (this.selecting) {
          this.SelectionBar()
        }
      }
      .width('100%')
      .height('100%')
      .backgroundColor(Theme.BG)

      if (this.renameVisible) {
        this.RenameOverlay()
      }
      if (this.moveVisible) {
        this.MoveOverlay()
      }
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}

/** 本页不依赖 common/Async 的错误格式化，保留简短可读信息。 */
function describeErrorLocal(err: Error): string {
  const be = err as BusinessError;
  if (be !== undefined && be !== null && be.message && be.message.length > 0) {
    return be.code > 0 ? `${be.message}（错误码 ${be.code}）` : be.message;
  }
  return '未知错误';
}
