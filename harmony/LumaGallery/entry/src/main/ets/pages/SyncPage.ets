import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { router } from '@kit.ArkUI';
import { Format } from '../common/Format';
import { Logger } from '../common/Logger';
import { PhotoSyncManager } from '../common/PhotoSyncManager';
import {
  isValidIpv4,
  isValidPairingCode,
  isValidPort,
  SyncConnectionOutcome,
  SyncConnectionState,
  SyncEndpoint,
  SyncException,
  SyncFailure,
  SyncProgress
} from '../common/SyncProtocol';
import { Theme } from '../common/Theme';
import { Toast } from '../common/Toast';

const MAX_BATCH: number = 50;
const CONNECTION_IDLE: number = 0;
const CONNECTION_BUSY: number = 1;
const CONNECTION_OK: number = 2;
const CONNECTION_ERROR: number = 3;

/**
 * 手机 ↔ 电脑同步页。
 *
 * 协议见 docs/phone-pc-sync.md：
 * - 首次：手动输入电脑 IP/端口 → 6 位配对码配对 → 保存 token；
 * - 再次：使用已保存的 IP/端口 + token 重连，无需重新配对；
 * - 手动同步：系统照片选择器最多 50 张，逐张上传并显示进度/失败明细；
 * - 局域网直连、无 TLS；token 仅存本机，不显示、不写日志。
 */
@Entry
@Component
struct SyncPage {
  @StorageProp('themeVersion') themeVersion: number = 0;
  @StorageProp('safeTop') safeTop: number = 0;
  @StorageProp('safeBottom') safeBottom: number = 0;

  @State paired: boolean = false;
  @State serverName: string = '';
  @State serverIp: string = '';
  @State serverPort: number = 47821;
  @State needsRepair: boolean = false;
  @State connectionKind: number = CONNECTION_IDLE;
  @State connectionText: string = '尚未配对电脑';
  @State remoteReceived: number = 0;
  @State remoteFolder: string = '';
  @State lastSyncText: string = '尚无同步记录';

  @State busy: boolean = false;
  @State scanning: boolean = false;
  @State scanText: string = '';
  @State devices: SyncEndpoint[] = [];
  @State manualIp: string = '';
  @State manualPort: string = '47821';
  @State probeText: string = '';
  @State probeOk: boolean = false;
  @State probedName: string = '';
  @State pairCode: string = '';
  @State pairText: string = '';
  @State autoSync: boolean = false;
  @State autoStatus: string = '';

  @State syncing: boolean = false;
  @State progressCurrent: number = 0;
  @State progressTotal: number = 0;
  @State progressName: string = '';
  @State syncSummary: string = '';
  @State failures: SyncFailure[] = [];

  private context: common.UIAbilityContext | undefined = undefined;
  private manager: PhotoSyncManager | undefined = undefined;
  private alive: boolean = true;

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    const manager = PhotoSyncManager.get(ctx);
    this.manager = manager;
    manager.setStatusListener((text: string) => {
      if (!this.alive) {
        return;
      }
      this.autoStatus = text;
      this.refreshState();
    });
    manager.init().then(() => {
      if (!this.alive) {
        return;
      }
      this.refreshState();
      manager.onAppStart();
      if (this.paired) {
        this.reconnect(false);
      } else {
        this.scanComputers();
      }
    }).catch((err: Error) => {
      if (!this.alive) {
        return;
      }
      this.connectionKind = CONNECTION_ERROR;
      this.connectionText = `同步设置加载失败：${reasonOf(err)}`;
    });
  }

  aboutToDisappear(): void {
    this.alive = false;
    const manager = this.manager;
    if (manager !== undefined) {
      manager.setStatusListener(null);
    }
  }

  private refreshState(): void {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    this.paired = manager.isPaired();
    this.needsRepair = manager.needsRepair();
    this.autoSync = manager.isAutoSyncEnabled();
    this.autoStatus = manager.autoStatusText();
    const endpoint = manager.savedEndpoint();
    if (endpoint !== null) {
      this.serverName = endpoint.displayName();
      this.serverIp = endpoint.ip;
      this.serverPort = endpoint.port;
    }
    const lastSync = manager.lastSyncAtMs();
    this.lastSyncText = lastSync > 0 ? Format.dateTime(lastSync) : '尚无同步记录';
    if (!this.paired) {
      this.connectionKind = CONNECTION_IDLE;
      this.connectionText = '尚未配对电脑';
      this.remoteReceived = 0;
      this.remoteFolder = '';
    }
  }

  private applyOutcome(outcome: SyncConnectionOutcome, showToast: boolean): void {
    if (outcome.state === SyncConnectionState.CONNECTED) {
      this.connectionKind = CONNECTION_OK;
      this.connectionText = outcome.message;
      if (outcome.remote !== null) {
        this.remoteReceived = outcome.remote.received;
        this.remoteFolder = outcome.remote.folder;
      }
    } else if (outcome.state === SyncConnectionState.TOKEN_INVALID) {
      this.connectionKind = CONNECTION_ERROR;
      this.connectionText = outcome.message;
    } else if (outcome.state === SyncConnectionState.FAILED) {
      this.connectionKind = CONNECTION_ERROR;
      this.connectionText = outcome.message;
    } else {
      this.connectionKind = CONNECTION_IDLE;
      this.connectionText = outcome.message;
    }
    this.refreshState();
    if (showToast) {
      Toast.show(outcome.message);
    }
  }

  private async reconnect(showToast: boolean): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.busy) {
      return;
    }
    if (!manager.isPaired()) {
      this.refreshState();
      if (showToast) {
        Toast.show('尚未配对电脑');
      }
      return;
    }
    this.busy = true;
    this.connectionKind = CONNECTION_BUSY;
    this.connectionText = '正在连接电脑…';
    try {
      const outcome = await manager.connect();
      if (!this.alive) {
        return;
      }
      this.applyOutcome(outcome, showToast);
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.connectionKind = CONNECTION_ERROR;
      this.connectionText = `连接失败：${reasonOf(err as Error)}`;
      if (showToast) {
        Toast.show(this.connectionText);
      }
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  private async probeManual(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.busy) {
      return;
    }
    const ip = this.manualIp.trim();
    const port = parsePort(this.manualPort);
    if (!isValidIpv4(ip)) {
      Toast.show('请输入有效的电脑 IPv4 地址，例如 192.168.1.10');
      return;
    }
    if (!isValidPort(port)) {
      Toast.show('端口应为 1–65535，默认 47821');
      return;
    }
    this.busy = true;
    this.probeOk = false;
    this.probeText = '正在测试连接…';
    try {
      const ping = await manager.probe(ip, port);
      if (!this.alive) {
        return;
      }
      this.probedName = ping.name;
      this.probeOk = true;
      this.probeText = `已找到电脑：${ping.name}`;
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.probeOk = false;
      this.probeText = `连接失败：${reasonOf(err as Error)}`;
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  private async scanComputers(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.scanning || this.busy) {
      return;
    }
    this.scanning = true;
    this.scanText = '正在扫描局域网中的电脑（约 1.5 秒）…';
    this.devices = [];
    try {
      const found = await manager.discover();
      if (!this.alive) {
        return;
      }
      this.devices = found;
      this.scanText = found.length > 0
        ? `发现 ${found.length} 台电脑，点击选择后输入配对码`
        : '未发现电脑。请确认电脑端已启动「手机同步」、手机与电脑在同一 Wi-Fi，并允许防火墙入站；也可手动输入 IP。';
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.scanText = `扫描失败：${reasonOf(err as Error)}`;
    } finally {
      if (this.alive) {
        this.scanning = false;
      }
    }
  }

  private selectDevice(endpoint: SyncEndpoint): void {
    this.manualIp = endpoint.ip;
    this.manualPort = `${endpoint.port}`;
    this.probedName = endpoint.name;
    this.probeOk = true;
    this.probeText = `已选择电脑：${endpoint.displayName()}（${endpoint.address()}）`;
    this.pairText = '';
  }

  private async toggleAutoSync(enabled: boolean): Promise<void> {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    const previous = this.autoSync;
    this.autoSync = enabled;
    try {
      const ok = await manager.setAutoSyncEnabled(enabled);
      if (!this.alive) {
        return;
      }
      this.autoSync = manager.isAutoSyncEnabled();
      this.autoStatus = manager.autoStatusText();
      if (!ok) {
        this.autoSync = previous;
        Toast.show(this.autoStatus);
      }
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.autoSync = previous;
      Toast.show(`自动同步设置失败：${reasonOf(err as Error)}`);
    }
  }

  private async startPair(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.busy) {
      return;
    }
    const code = this.pairCode.trim();
    if (!isValidPairingCode(code)) {
      Toast.show('配对码应为 6 位数字');
      return;
    }
    const ip = this.manualIp.trim();
    const port = parsePort(this.manualPort);
    if (!isValidIpv4(ip)) {
      Toast.show('请先填写电脑 IPv4 地址');
      return;
    }
    if (!isValidPort(port)) {
      Toast.show('端口应为 1–65535，默认 47821');
      return;
    }
    this.busy = true;
    this.pairText = '正在配对…';
    this.connectionKind = CONNECTION_BUSY;
    this.connectionText = '正在配对电脑…';
    try {
      const outcome = await manager.pair(new SyncEndpoint(this.probedName, ip, port), code);
      if (!this.alive) {
        return;
      }
      this.applyOutcome(outcome, false);
      if (outcome.state === SyncConnectionState.CONNECTED) {
        this.pairCode = '';
        this.pairText = '配对成功，token 已保存到本机';
        Toast.show('配对成功');
      } else {
        this.pairText = outcome.message;
        Toast.show(outcome.message);
      }
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.pairText = `配对失败：${reasonOf(err as Error)}`;
      this.connectionKind = CONNECTION_ERROR;
      this.connectionText = this.pairText;
      Toast.show(this.pairText);
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  private confirmUnpair(): void {
    if (this.busy) {
      return;
    }
    AlertDialog.show({
      title: '解除配对',
      message: '将删除本机保存的电脑地址、token 与同步记录；电脑端已配对记录可在 LumaCraft Studio 中另行移除。是否继续？',
      autoCancel: true,
      alignment: DialogAlignment.Center,
      primaryButton: {
        value: '取消',
        fontColor: Theme.TEXT_SECONDARY,
        action: () => {
        }
      },
      secondaryButton: {
        value: '解除配对',
        fontColor: Theme.DANGER,
        action: () => {
          this.doUnpair();
        }
      }
    });
  }

  private async doUnpair(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.busy) {
      return;
    }
    this.busy = true;
    try {
      await manager.unpair();
      if (!this.alive) {
        return;
      }
      this.paired = false;
      this.connectionKind = CONNECTION_IDLE;
      this.connectionText = '已解除配对';
      this.pairText = '';
      this.probeText = '';
      this.probeOk = false;
      this.probedName = '';
      this.syncSummary = '';
      this.failures = [];
      this.refreshState();
      Toast.show('已解除配对');
    } catch (err) {
      if (this.alive) {
        Toast.show(`解除配对失败：${reasonOf(err as Error)}`);
      }
    } finally {
      if (this.alive) {
        this.busy = false;
      }
    }
  }

  private async pickAndSync(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.syncing || this.busy) {
      return;
    }
    if (!manager.isPaired()) {
      Toast.show('请先配对电脑');
      return;
    }
    let uris: string[] = [];
    try {
      const picker = new photoAccessHelper.PhotoViewPicker();
      const options: photoAccessHelper.PhotoSelectOptions = {
        MIMEType: photoAccessHelper.PhotoViewMIMETypes.IMAGE_TYPE,
        maxSelectNumber: MAX_BATCH
      };
      const result = await picker.select(options);
      uris = result.photoUris;
    } catch (err) {
      Logger.warn('打开系统照片选择器失败');
      Toast.show('无法打开系统照片选择器');
      return;
    }
    if (uris.length === 0) {
      return;
    }
    if (uris.length > MAX_BATCH) {
      const limited: string[] = [];
      for (let i = 0; i < MAX_BATCH; i++) {
        limited.push(uris[i]);
      }
      uris = limited;
    }
    this.syncing = true;
    this.progressCurrent = 0;
    this.progressTotal = uris.length;
    this.progressName = '';
    this.syncSummary = '';
    this.failures = [];
    try {
      const outcome = await manager.syncPhotos(uris, (progress: SyncProgress) => {
        if (!this.alive) {
          return;
        }
        this.progressCurrent = progress.current;
        this.progressTotal = progress.total;
        this.progressName = progress.fileName;
      });
      if (!this.alive) {
        return;
      }
      this.syncSummary = outcome.message;
      this.failures = outcome.failures;
      if (outcome.abortedByAuth) {
        this.connectionKind = CONNECTION_ERROR;
        this.connectionText = outcome.message;
      } else if (outcome.succeeded > 0) {
        this.connectionKind = CONNECTION_OK;
      }
      this.refreshState();
      Toast.show(outcome.message);
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.syncSummary = `同步失败：${reasonOf(err as Error)}`;
      Toast.show(this.syncSummary);
    } finally {
      if (this.alive) {
        this.syncing = false;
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
        Text('手机同步')
          .fontSize(18)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
        Text('局域网直连 · 无账号 · 不上传云端')
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
    }
    .width('100%')
    .height(58 + this.safeTop)
    .padding({ left: 4, right: 4, top: this.safeTop })
    .backgroundColor(Theme.SURFACE)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  StatusDot() {
    Circle({ width: 10, height: 10 })
      .fill(this.connectionKind === CONNECTION_OK
        ? Theme.SUCCESS
        : (this.connectionKind === CONNECTION_ERROR
          ? Theme.DANGER
          : (this.connectionKind === CONNECTION_BUSY
            ? Theme.WARNING : Theme.TEXT_MUTED)))
  }

  @Builder
  StatusCard() {
    Column({ space: 7 }) {
      Row({ space: 8 }) {
        this.StatusDot()
        Text(this.paired ? `已配对：${this.serverName}` : '未配对电脑')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
          .layoutWeight(1)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
        if (this.busy) {
          LoadingProgress()
            .width(18)
            .height(18)
            .color(Theme.ACCENT_CYAN)
        }
      }
      .width('100%')

      if (this.paired) {
        Text(`${this.serverIp}:${this.serverPort}`)
          .fontSize(11)
          .fontColor(Theme.TEXT_SECONDARY)
          .width('100%')
      }
      Text(this.connectionText)
        .fontSize(12)
        .fontColor(this.connectionKind === CONNECTION_ERROR ? Theme.DANGER : Theme.TEXT_SECONDARY)
        .width('100%')
        .lineHeight(17)
      if (this.needsRepair) {
        Text('电脑端已解除配对或重置。请使用新的 6 位配对码重新配对。')
          .fontSize(10)
          .fontColor(Theme.WARNING)
          .width('100%')
          .lineHeight(15)
      }
      if (this.paired) {
        Text(this.remoteReceived > 0
          ? `电脑已接收 ${this.remoteReceived} 张`
          : '电脑接收数量：配对后首次同步时更新')
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
        if (this.remoteFolder.length > 0) {
          Text(`电脑保存目录：${this.remoteFolder}`)
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
            .maxLines(2)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
        }
      }
      Text(`上次同步：${this.lastSyncText}`)
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')

      Row({ space: 10 }) {
        if (this.paired) {
          Button('重新连接')
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(36)
            .fontSize(12)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .enabled(!this.busy && !this.syncing)
            .onClick(() => {
              this.reconnect(true);
            })
          Button('解除配对')
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(36)
            .fontSize(12)
            .fontColor(Theme.DANGER)
            .backgroundColor(Theme.SURFACE_HIGH)
            .enabled(!this.busy && !this.syncing)
            .onClick(() => {
              this.confirmUnpair();
            })
        } else {
          Text('请在下方填写电脑地址与配对码。')
            .fontSize(11)
            .fontColor(Theme.TEXT_SECONDARY)
        }
      }
      .width('100%')
      .margin({ top: 2 })
    }
    .width('100%')
    .padding(14)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  PairCard() {
    Column({ space: 9 }) {
      Text('配对电脑')
        .fontSize(15)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
        .width('100%')
      Text('在电脑端 LumaCraft Studio 打开「手机同步」，确认服务已启动并查看 6 位配对码。' +
        '可扫描局域网自动发现，也可直接填写电脑 IP（跨网段时请手动输入）。')
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(15)

      Button(this.scanning ? '正在扫描…' : '扫描电脑')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(38)
        .fontSize(13)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .enabled(!this.scanning && !this.busy)
        .onClick(() => {
          this.scanComputers();
        })
      if (this.scanText.length > 0) {
        Text(this.scanText)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(15)
      }
      if (this.devices.length > 0) {
        Column({ space: 6 }) {
          ForEach(this.devices, (device: SyncEndpoint) => {
            Row({ space: 8 }) {
              Column({ space: 2 }) {
                Text(device.displayName())
                  .fontSize(13)
                  .fontColor(Theme.TEXT)
                  .width('100%')
                  .maxLines(1)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
                Text(device.address())
                  .fontSize(9)
                  .fontColor(Theme.TEXT_MUTED)
                  .width('100%')
              }
              .alignItems(HorizontalAlign.Start)
              .layoutWeight(1)
              Text(this.manualIp === device.ip && parsePort(this.manualPort) === device.port
                ? '已选择' : '选择')
                .fontSize(11)
                .fontColor(Theme.ACCENT_CYAN)
            }
            .width('100%')
            .padding(10)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(Theme.RADIUS_SMALL)
            .onClick(() => {
              this.selectDevice(device);
            })
          }, (device: SyncEndpoint): string => device.ip)
        }
        .width('100%')
      }

      Divider()
        .color(Theme.BORDER)
        .margin({ top: 2, bottom: 2 })
      Text('手动输入电脑地址')
        .fontSize(11)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
      Row({ space: 8 }) {
        TextInput({ text: this.manualIp, placeholder: '电脑 IP，如 192.168.1.10' })
          .layoutWeight(1)
          .height(40)
          .fontSize(13)
          .backgroundColor(Theme.SURFACE_HIGH)
          .fontColor(Theme.TEXT)
          .placeholderColor(Theme.TEXT_MUTED)
          .maxLength(15)
          .onChange((value: string) => {
            this.manualIp = value;
          })
        TextInput({ text: this.manualPort, placeholder: '47821' })
          .width(86)
          .height(40)
          .fontSize(13)
          .type(InputType.Number)
          .maxLength(5)
          .backgroundColor(Theme.SURFACE_HIGH)
          .fontColor(Theme.TEXT)
          .placeholderColor(Theme.TEXT_MUTED)
          .onChange((value: string) => {
            this.manualPort = value;
          })
      }
      .width('100%')

      Button('测试连接')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(38)
        .fontSize(13)
        .fontColor(Theme.TEXT)
        .backgroundColor(Theme.SURFACE_HIGH)
        .enabled(!this.busy && !this.syncing)
        .onClick(() => {
          this.probeManual();
        })
      if (this.probeText.length > 0) {
        Text(this.probeText)
          .fontSize(11)
          .fontColor(this.probeOk ? Theme.SUCCESS : Theme.DANGER)
          .width('100%')
          .lineHeight(16)
      }

      TextInput({ text: this.pairCode, placeholder: '6 位数字配对码' })
        .width('100%')
        .height(42)
        .fontSize(16)
        .type(InputType.Number)
        .maxLength(6)
        .textAlign(TextAlign.Center)
        .backgroundColor(Theme.SURFACE_HIGH)
        .fontColor(Theme.TEXT)
        .placeholderColor(Theme.TEXT_MUTED)
        .onChange((value: string) => {
          this.pairCode = value;
        })
      Button('配对')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(40)
        .fontSize(14)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .enabled(!this.busy && !this.syncing && this.pairCode.length === 6)
        .onClick(() => {
          this.startPair();
        })
      if (this.pairText.length > 0) {
        Text(this.pairText)
          .fontSize(11)
          .fontColor(this.connectionKind === CONNECTION_ERROR ? Theme.DANGER : Theme.TEXT_SECONDARY)
          .width('100%')
          .lineHeight(16)
      }
    }
    .width('100%')
    .padding(14)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  @Builder
  SyncCard() {
    Column({ space: 10 }) {
      Row({ space: 10 }) {
        Column({ space: 2 }) {
          Text('自动同步（应用运行期间）')
            .fontSize(15)
            .fontWeight(FontWeight.Medium)
            .fontColor(Theme.TEXT)
            .width('100%')
          Text('实验性：监听系统相册新增照片并自动上传')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
        }
        .alignItems(HorizontalAlign.Start)
        .layoutWeight(1)
        Toggle({ type: ToggleType.Switch, isOn: this.autoSync })
          .selectedColor(Theme.ACCENT_CYAN)
          .enabled(!this.syncing && !this.busy)
          .onChange((isOn: boolean) => {
            this.toggleAutoSync(isOn);
          })
      }
      .width('100%')
      if (this.autoStatus.length > 0) {
        Text(this.autoStatus)
          .fontSize(10)
          .fontColor(this.autoStatus.indexOf('未生效') >= 0 || this.autoStatus.indexOf('失败') >= 0
            ? Theme.WARNING : Theme.TEXT_SECONDARY)
          .width('100%')
          .lineHeight(15)
      }
      Text('受 HarmonyOS 后台限制：应用被系统挂起或退出后不会自动上传；重新打开应用后会补传开启之后新增的照片。' +
        '首次开启只同步开启时间之后的新照片，不上传历史图库。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)

      Divider()
        .color(Theme.BORDER)
        .margin({ top: 2, bottom: 2 })

      Text('手动同步')
        .fontSize(15)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
        .width('100%')
      Text('从系统照片选择器选择照片，逐张上传到电脑端的「LumaCraft Sync」目录。单次最多 50 张，单张最大 512 MB。')
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(15)

      Button(this.syncing ? '正在上传…' : '选择照片并上传')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(42)
        .fontSize(14)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .enabled(!this.syncing && !this.busy)
        .onClick(() => {
          this.pickAndSync();
        })

      if (this.syncing) {
        Progress({
          value: this.progressCurrent,
          total: this.progressTotal > 0 ? this.progressTotal : 1,
          type: ProgressType.Linear
        })
          .width('100%')
          .height(6)
          .color(Theme.ACCENT_CYAN)
          .backgroundColor(Theme.SURFACE_HIGH)
        Text(this.progressName.length > 0
          ? `${this.progressCurrent}/${this.progressTotal} · ${this.progressName}`
          : `准备上传 ${this.progressTotal} 张…`)
          .fontSize(10)
          .fontColor(Theme.TEXT_SECONDARY)
          .width('100%')
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
      }
      if (this.syncSummary.length > 0) {
        Text(this.syncSummary)
          .fontSize(11)
          .fontColor(Theme.TEXT)
          .width('100%')
          .lineHeight(16)
      }
      if (this.failures.length > 0) {
        Text('失败明细')
          .fontSize(11)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.DANGER)
          .width('100%')
        Column({ space: 6 }) {
          ForEach(this.failures, (item: SyncFailure) => {
            Column({ space: 2 }) {
              Text(item.fileName)
                .fontSize(10)
                .fontColor(Theme.TEXT)
                .width('100%')
                .maxLines(1)
                .textOverflow({ overflow: TextOverflow.Ellipsis })
              Text(item.reason)
                .fontSize(9)
                .fontColor(Theme.DANGER)
                .width('100%')
                .lineHeight(13)
            }
            .width('100%')
            .padding({ left: 8, right: 8, top: 6, bottom: 6 })
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(Theme.RADIUS_SMALL)
          }, (item: SyncFailure, index: number): string => `${index}_${item.fileName}`)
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
  NotesCard() {
    Column({ space: 6 }) {
      Text('说明')
        .fontSize(12)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
      Text('· 局域网直连，不经过云端；协议当前不做 TLS，请仅在可信 Wi-Fi 下使用。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)
      Text('· 电脑端需允许防火墙入站（TCP 47821；UDP 发现 47822）。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)
      Text('· 配对 token 仅保存在本机应用私有存储中，不显示在界面、不写入日志。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)
      Text('· 文件在电脑端保存为原始字节；重名时由电脑端自动追加后缀。')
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
  }

  build() {
    Column() {
      this.TopBar()
      Scroll() {
        Column({ space: 12 }) {
          this.StatusCard()
          if (!this.paired) {
            this.PairCard()
          } else {
            this.SyncCard()
          }
          this.NotesCard()
          Text('手机同步为局域网直连功能；电脑需运行 LumaCraft Studio 并开启「手机同步」。')
            .fontSize(9)
            .fontColor(Theme.TEXT_MUTED)
            .width('100%')
            .lineHeight(14)
            .margin({ bottom: this.safeBottom + 16 })
        }
        .width('100%')
        .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: 12 })
        .alignItems(HorizontalAlign.Start)
      }
      .layoutWeight(1)
      .width('100%')
      .scrollBar(BarState.Off)
    }
    .width('100%')
    .height('100%')
    .backgroundColor(Theme.BG)
  }
}

function parsePort(raw: string): number {
  const value = Number(raw.trim());
  if (!Number.isFinite(value)) {
    return -1;
  }
  return Math.floor(value);
}

function reasonOf(err: Error): string {
  if (err instanceof SyncException) {
    return err.message;
  }
  const be = err as BusinessError;
  if (be !== undefined && be !== null && typeof be.message === 'string' &&
    be.message.length > 0) {
    if (typeof be.code === 'number' && be.code > 0) {
      return `${be.message}（错误码 ${be.code}）`;
    }
    return be.message;
  }
  return '未知错误';
}
