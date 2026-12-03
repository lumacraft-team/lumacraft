import { common } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { image } from '@kit.ImageKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import { router } from '@kit.ArkUI';
import { Format } from '../common/Format';
import { Logger } from '../common/Logger';
import { P2pStageTracker } from '../common/P2pClient';
import {
  DiscoveryOutcome,
  PcMediaListOutcome,
  PcPhotoInput,
  PcSessionState,
  PhotoSyncManager
} from '../common/PhotoSyncManager';
import {
  isValidBleTicket,
  isValidRelayHost,
  isValidRelayRoom,
  PcMediaItem,
  P2pException,
  P2pWorkflow,
  P2P_MAX_BATCH_PHOTOS,
  P2P_DEFAULT_PORT
} from '../common/P2pProtocol';
import {
  filenameFromUri,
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

/** 相册网格项；kind=folder 表示第一格的「处理结果」入口。 */
class AlbumTile {
  kind: string = 'album';
  id: string = '';
  name: string = '';
  size: number = 0;
  isVideo: boolean = false;
  modifiedMs: number = 0;
}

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

  // 模式保存在应用级 AppStorage：切页/重建后仍停留在用户选择的模式，
  // 处理中返回可直接看到恢复的进度与结果。
  @StorageLink('syncRemoteMode') remoteMode: boolean = false;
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

  @State selectedTicket: string = '';
  @State p2pKeyReady: boolean = false;
  @State p2pPortValue: number = P2P_DEFAULT_PORT;

  @State workflows: P2pWorkflow[] = [];
  @State workflowsLoading: boolean = false;
  @State selectedWorkflowId: string = '';
  @State workflowText: string = '';
  @State pcConnected: boolean = false;
  @State pcConnecting: boolean = false;
  @State pcDownloading: boolean = false;
  @State pcStatusText: string = '未连接电脑处理通道';
  @State pcBusy: boolean = false;
  @State pcCancelling: boolean = false;
  @State pcPercent: number = 0;
  @State pcProgressText: string = '';
  @State pcSummary: string = '';
  @State pcFailures: SyncFailure[] = [];
  @State pcSavedCount: number = 0;

  @State albumOpen: boolean = false;
  @State albumKind: string = 'album';
  @State albumTiles: AlbumTile[] = [];
  @State albumStatus: string = '';
  @State albumCacheOnly: boolean = false;
  @State albumLoading: boolean = false;
  @State albumRevision: number = 0;

  @State relayHost: string = '';
  @State relayPortText: string = '47824';
  @State relayRoom: string = '';
  @State relayText: string = '';

  private context: common.UIAbilityContext | undefined = undefined;
  private manager: PhotoSyncManager | undefined = undefined;
  private alive: boolean = true;
  private albumThumbs: Map<string, image.PixelMap> = new Map<string, image.PixelMap>();
  private thumbRequested: Set<string> = new Set<string>();
  private thumbFailed: Set<string> = new Set<string>();

  aboutToAppear(): void {
    this.alive = true;
    const ctx = getContext(this) as common.UIAbilityContext;
    this.context = ctx;
    const manager = PhotoSyncManager.get(ctx);
    this.manager = manager;
    P2pStageTracker.listener = (text: string): void => {
      if (!this.alive) {
        return;
      }
      // P2P 连接阶段只更新远程处理状态，不覆盖 HTTP 同步状态。
      this.pcConnecting = true;
      this.pcStatusText = text;
    };
    manager.setStatusListener((text: string) => {
      if (!this.alive) {
        return;
      }
      this.autoStatus = text;
      this.refreshState();
    });
    manager.setPcStateListener((state: PcSessionState): void => {
      if (!this.alive) {
        return;
      }
      this.applyPcState(state);
    });
    this.restorePcState();
    manager.init().then(() => {
      if (!this.alive) {
        return;
      }
      this.refreshState();
      this.loadRelaySettings();
      this.restorePcState();
      manager.onAppStart();
      if (this.paired) {
        this.reconnect(false);
      } else if (!this.remoteMode) {
        this.scanComputers(false);
      }
    }).catch((err: Error) => {
      if (!this.alive) {
        return;
      }
      this.connectionKind = CONNECTION_ERROR;
      this.connectionText = `同步设置加载失败：${reasonOf(err)}`;
    });
  }

  onPageShow(): void {
    // 从相机/其他页面返回：恢复单例里的连接状态、处理进度与结果。
    this.restorePcState();
    const manager = this.manager;
    if (this.remoteMode && manager !== undefined && manager.isPaired() &&
      !manager.isPcBusy() && !manager.hasP2pSession()) {
      this.loadWorkflows(false);
    }
  }

  onBackPress(): boolean {
    if (this.albumOpen) {
      if (this.albumKind === 'result') {
        this.loadAlbumItems('album');
      } else {
        // 只隐藏预览：在途缩略图请求与 P2P 连接保持不变。
        this.albumOpen = false;
      }
      return true;
    }
    return false;
  }

  aboutToDisappear(): void {
    this.alive = false;
    P2pStageTracker.listener = null;
    const manager = this.manager;
    if (manager !== undefined) {
      manager.setStatusListener(null);
      manager.setPcStateListener(null);
      // 不取消电脑处理、不关闭 P2P 连接：由 PhotoSyncManager 进程级单例
      // 与后台持续任务持有，切页/退后台后继续运行。
    }
  }

  /** 用单例快照恢复页面的远程处理状态。 */
  private restorePcState(): void {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    this.applyPcState(manager.pcState());
  }

  private applyPcState(state: PcSessionState): void {
    this.pcConnected = state.connected;
    this.pcConnecting = state.connecting;
    this.pcBusy = state.running;
    this.pcDownloading = state.downloading;
    if (state.statusText.length > 0) {
      this.pcStatusText = state.statusText;
    }
    this.pcPercent = state.progressPercent;
    this.pcProgressText = state.progressText;
    this.pcSummary = state.resultText;
    this.pcFailures = state.failures;
    this.pcSavedCount = state.savedCount;
    this.workflows = state.workflows;
    this.selectedWorkflowId = state.selectedWorkflowId;
    if (!state.running) {
      this.pcCancelling = false;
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
    this.p2pKeyReady = manager.hasP2pKey();
    this.p2pPortValue = manager.p2pPort();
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
      if (outcome.state === SyncConnectionState.CONNECTED && this.paired &&
        this.remoteMode) {
        this.loadWorkflows(false);
      }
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

  private async scanComputers(requestBlePermission: boolean = true): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.scanning || this.busy) {
      return;
    }
    this.scanning = true;
    this.scanText = '正在扫描局域网与蓝牙配对广播（约 5 秒）…';
    this.devices = [];
    this.selectedTicket = '';
    try {
      const result: DiscoveryOutcome = await manager.discover(requestBlePermission);
      if (!this.alive) {
        return;
      }
      this.devices = result.endpoints;
      if (result.endpoints.length > 0) {
        const bluetoothCount = result.endpoints.filter((endpoint: SyncEndpoint) =>
          endpoint.viaBluetooth()).length;
        this.scanText = `发现 ${result.endpoints.length} 台电脑` +
          (bluetoothCount > 0 ? `（其中 ${bluetoothCount} 台可蓝牙免码配对）` : '') +
          '，点击选择后配对';
      } else {
        this.scanText = '未发现电脑。请确认电脑端已启动「手机同步」、手机与电脑在同一 Wi-Fi，' +
          '并允许防火墙入站；也可手动输入 IP。';
      }
      if (result.bleMessage.length > 0) {
        this.scanText += `\n${result.bleMessage}`;
      }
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
    this.selectedTicket = endpoint.ticket;
    this.probeText = `已选择电脑：${endpoint.displayName()}（${endpoint.address()}）` +
      (endpoint.viaBluetooth() ? ' · 蓝牙免码配对' : '');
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
    const ticketReady = isValidBleTicket(this.selectedTicket);
    const code = this.pairCode.trim();
    if (!ticketReady && !isValidPairingCode(code)) {
      Toast.show('请输入 6 位数字配对码，或靠近电脑使用蓝牙免码配对');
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
      const endpoint = new SyncEndpoint(this.probedName, ip, port,
        ticketReady ? this.selectedTicket : '');
      const outcome = await manager.pair(endpoint, ticketReady ? '' : code);
      if (!this.alive) {
        return;
      }
      this.applyOutcome(outcome, false);
      if (outcome.state === SyncConnectionState.CONNECTED) {
        this.pairCode = '';
        this.selectedTicket = '';
        this.pairText = ticketReady
          ? '蓝牙配对成功，配对凭证已安全保存到本机'
          : '配对成功，配对凭证已安全保存到本机';
        Toast.show('配对成功');
        this.loadRelaySettings();
        if (this.remoteMode) {
          this.loadWorkflows(false);
        }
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
      message: '将删除本机保存的配对凭证、中继设置与同步记录；电脑端已配对记录可在 LumaCraft Studio 中另行移除。是否继续？',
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
      this.restorePcState();
      this.paired = false;
      this.connectionKind = CONNECTION_IDLE;
      this.connectionText = '已解除配对';
      this.pairText = '';
      this.probeText = '';
      this.probeOk = false;
      this.probedName = '';
      this.syncSummary = '';
      this.failures = [];
      this.workflows = [];
      this.selectedWorkflowId = '';
      this.workflowText = '';
      this.pcSummary = '';
      this.pcFailures = [];
      this.pcSavedCount = 0;
      this.relayText = '';
      this.loadRelaySettings();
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

  // ---------------------------------------------------------------------
  // 电脑处理（P2P v2）
  // ---------------------------------------------------------------------

  private loadRelaySettings(): void {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    this.relayHost = manager.relayHost();
    this.relayPortText = `${manager.relayPort()}`;
    this.relayRoom = manager.relayRoom();
  }

  private async saveRelaySettingsUI(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.pcBusy) {
      return;
    }
    const host = this.relayHost.trim();
    const room = this.relayRoom.trim().toLowerCase();
    const port = parsePort(this.relayPortText);
    if (host.length === 0 && room.length === 0) {
      try {
        await manager.saveRelaySettings('', 47824, '');
        if (!this.alive) {
          return;
        }
        this.relayText = '中继已清空，将使用局域网直连';
        this.workflows = [];
        this.selectedWorkflowId = '';
        this.loadWorkflows(false);
      } catch (err) {
        this.relayText = reasonOf(err as Error);
      }
      return;
    }
    if (!isValidRelayHost(host)) {
      this.relayText = '中继地址无效（可填 IPv4 或域名）';
      return;
    }
    if (!isValidPort(port)) {
      this.relayText = '中继端口应为 1–65535，默认 47824';
      return;
    }
    if (!isValidRelayRoom(room)) {
      this.relayText = '房间号必须是 8 位十六进制';
      return;
    }
    try {
      await manager.saveRelaySettings(host, port, room);
      if (!this.alive) {
        return;
      }
      this.relayHost = host;
      this.relayRoom = room;
      this.relayText = '中继已保存，将优先通过中继连接';
      this.workflows = [];
      this.selectedWorkflowId = '';
      this.loadWorkflows(false);
      Toast.show(this.relayText);
    } catch (err) {
      this.relayText = reasonOf(err as Error);
    }
  }

  private async loadWorkflows(announce: boolean): Promise<void> {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    if (!manager.isPaired() || this.workflowsLoading || manager.isPcBusy()) {
      return;
    }
    if (!manager.hasP2pKey()) {
      this.workflowText = '电脑处理通道不可用，请重新配对电脑';
      return;
    }
    this.workflowsLoading = true;
    this.workflowText = '正在连接电脑处理服务并获取工作流…';
    try {
      const list = await manager.listWorkflows();
      if (!this.alive) {
        return;
      }
      this.applyPcState(manager.pcState());
      this.workflows = list;
      if (list.length === 0) {
        this.selectedWorkflowId = '';
        this.workflowText = '未获取到工作流，请确认电脑端已配置工作流';
      } else {
        let keep = '';
        for (let i = 0; i < list.length; i++) {
          if (list[i].id === this.selectedWorkflowId) {
            keep = list[i].id;
          }
        }
        this.selectedWorkflowId = keep.length > 0 ? keep : list[0].id;
        manager.selectWorkflow(this.selectedWorkflowId);
        this.workflowText = `已获取 ${list.length} 个工作流`;
      }
      if (announce) {
        Toast.show(this.workflowText);
      }
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.applyPcState(manager.pcState());
      this.workflowText = `获取工作流失败：${reasonOf(err as Error)}`;
      if (announce) {
        Toast.show(this.workflowText);
      }
    } finally {
      if (this.alive) {
        this.workflowsLoading = false;
      }
    }
  }

  private selectWorkflow(workflow: P2pWorkflow): void {
    this.selectedWorkflowId = workflow.id;
    const manager = this.manager;
    if (manager !== undefined) {
      manager.selectWorkflow(workflow.id);
    }
    this.workflowText = `已选择：${workflow.displayName()}`;
  }

  /**
   * 手机同步 / 远程处理两种模式彻底分开：
   * 手机同步隐藏全部 P2P 处理 UI；远程处理隐藏 HTTP 配对/发现/自动同步 UI。
   * 两种模式共用同一份已保存配对（token 与 p2pKey）。
   */
  private switchMode(remote: boolean): void {
    if (this.remoteMode === remote) {
      return;
    }
    this.remoteMode = remote;
    this.restorePcState();
    const manager = this.manager;
    if (manager === undefined || !manager.isPaired() || manager.isPcBusy()) {
      return;
    }
    // 切到远程处理时恢复/建立 P2P 会话并拉取工作流。
    this.loadWorkflows(false);
  }

  private async refreshP2pUI(loadWorkflows: boolean): Promise<void> {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    if (!manager.isPaired()) {
      Toast.show('请先在「手机同步」中配对电脑');
      return;
    }
    try {
      await manager.refreshP2p(loadWorkflows);
      if (this.alive) {
        this.applyPcState(manager.pcState());
        if (loadWorkflows) {
          this.workflowText = manager.pcState().workflows.length > 0
            ? `已获取 ${manager.pcState().workflows.length} 个工作流`
            : '未获取到工作流，请确认电脑端已配置工作流';
        }
      }
    } catch (err) {
      if (this.alive) {
        this.applyPcState(manager.pcState());
        Toast.show(`连接失败：${reasonOf(err as Error)}`);
      }
    }
  }

  private currentWorkflow(): P2pWorkflow | null {
    const id = this.selectedWorkflowId;
    if (id.length === 0) {
      return null;
    }
    for (let i = 0; i < this.workflows.length; i++) {
      if (this.workflows[i].id === id) {
        return this.workflows[i];
      }
    }
    return null;
  }

  private async pickAndProcess(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.pcBusy || this.syncing || this.busy) {
      return;
    }
    if (!manager.isPaired()) {
      Toast.show('请先配对电脑');
      return;
    }
    const workflow = this.currentWorkflow();
    if (workflow === null) {
      Toast.show('请先选择电脑工作流');
      this.loadWorkflows(true);
      return;
    }
    let uris: string[] = [];
    try {
      const picker = new photoAccessHelper.PhotoViewPicker();
      const options: photoAccessHelper.PhotoSelectOptions = {
        MIMEType: photoAccessHelper.PhotoViewMIMETypes.IMAGE_TYPE,
        maxSelectNumber: P2P_MAX_BATCH_PHOTOS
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
    const inputs: PcPhotoInput[] = [];
    for (let i = 0; i < uris.length && i < P2P_MAX_BATCH_PHOTOS; i++) {
      const input = new PcPhotoInput();
      input.uri = uris[i];
      input.displayName = filenameFromUri(uris[i]);
      input.dateAddedSeconds = 0;
      inputs.push(input);
    }
    this.startPcProcessing(inputs, false);
  }

  private async processRecentPhotos(): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.pcBusy || this.syncing || this.busy) {
      return;
    }
    if (!manager.isPaired()) {
      Toast.show('请先配对电脑');
      return;
    }
    const workflow = this.currentWorkflow();
    if (workflow === null) {
      Toast.show('请先选择电脑工作流');
      this.loadWorkflows(true);
      return;
    }
    let candidates: PcPhotoInput[] = [];
    try {
      candidates = await manager.queryProcessCandidates(P2P_MAX_BATCH_PHOTOS);
    } catch (err) {
      if (this.alive) {
        Toast.show(`查询新照片失败：${reasonOf(err as Error)}`);
      }
      return;
    }
    if (!this.alive) {
      return;
    }
    if (candidates.length === 0) {
      Toast.show('没有可自动处理的新照片');
      return;
    }
    let message = `发现 ${candidates.length} 张新照片，将使用「${workflow.displayName()}」处理。`;
    if (candidates.length >= P2P_MAX_BATCH_PHOTOS) {
      message += `\n一次最多处理 ${P2P_MAX_BATCH_PHOTOS} 张，本次先处理最早的 ${P2P_MAX_BATCH_PHOTOS} 张。`;
    }
    AlertDialog.show({
      title: '自动批量处理',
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
        value: '开始处理',
        fontColor: Theme.ACCENT_CYAN,
        action: () => {
          this.startPcProcessing(candidates, true);
        }
      }
    });
  }

  private async startPcProcessing(inputs: PcPhotoInput[],
    advanceWatermark: boolean): Promise<void> {
    const manager = this.manager;
    if (manager === undefined || this.pcBusy || this.syncing || manager.isPcBusy()) {
      return;
    }
    const workflow = this.currentWorkflow();
    if (workflow === null) {
      Toast.show('请先选择电脑工作流');
      return;
    }
    this.pcBusy = true;
    this.pcCancelling = false;
    this.pcPercent = 0;
    this.pcProgressText = '准备处理…';
    this.pcSummary = '';
    this.pcFailures = [];
    this.pcSavedCount = 0;
    try {
      // 进度/结果由 PhotoSyncManager 单例写入并回调页面；页面销毁后任务继续。
      const outcome = await manager.processPhotosWithPc(inputs, workflow,
        advanceWatermark, null);
      if (!this.alive) {
        return;
      }
      this.applyPcState(manager.pcState());
      this.pcSummary = outcome.message;
      this.pcFailures = outcome.failures;
      this.pcSavedCount = outcome.savedCount;
      Toast.show(outcome.message);
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.pcSummary = `电脑处理失败：${reasonOf(err as Error)}`;
      Toast.show(this.pcSummary);
    } finally {
      if (this.alive) {
        this.pcBusy = false;
        this.pcCancelling = false;
      }
    }
  }

  private cancelPcProcessing(): void {
    const manager = this.manager;
    if (manager === undefined || !this.pcBusy) {
      return;
    }
    this.pcCancelling = true;
    manager.cancelPcProcessing();
    Toast.show('正在取消电脑处理…');
  }

  // ---------------------------------------------------------------------
  // 电脑相册浏览（低清缩略图网格 + 处理结果文件夹）
  // ---------------------------------------------------------------------

  private showPcAlbum(): void {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    if (!manager.isPaired()) {
      Toast.show('请先在「手机同步」中配对电脑');
      return;
    }
    this.albumOpen = true;
    this.albumThumbs.clear();
    this.thumbRequested.clear();
    this.thumbFailed.clear();
    this.albumRevision++;
    this.loadAlbumItems('album');
  }

  private albumTitle(): string {
    return this.albumKind === 'album' ? '电脑相册' : '处理结果';
  }

  private async loadAlbumItems(kind: string): Promise<void> {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    const safeKind = kind === 'result' ? 'result' : 'album';
    this.albumKind = safeKind;
    this.albumTiles = [];
    this.albumThumbs.clear();
    this.thumbRequested.clear();
    this.thumbFailed.clear();
    this.albumRevision++;
    this.albumLoading = true;
    // 处理任务/连接进行中时只读缓存，避免打断结果回传。
    const cacheOnly = manager.isPcBusy();
    this.albumCacheOnly = cacheOnly;
    this.albumStatus = cacheOnly ? '处理中：缓存预览' : '正在加载…';
    try {
      const outcome: PcMediaListOutcome = await manager.listPcMedia(safeKind, cacheOnly);
      if (!this.alive || !this.albumOpen) {
        return;
      }
      const tiles: AlbumTile[] = [];
      if (safeKind === 'album') {
        const folder = new AlbumTile();
        folder.kind = 'folder';
        folder.name = '处理结果';
        tiles.push(folder);
      }
      for (let i = 0; i < outcome.items.length; i++) {
        tiles.push(albumTileFrom(outcome.items[i]));
      }
      this.albumTiles = tiles;
      this.albumCacheOnly = outcome.cacheOnly;
      this.albumStatus = outcome.message;
      this.albumRevision++;
    } catch (err) {
      if (!this.alive) {
        return;
      }
      this.albumStatus = `加载失败：${reasonOf(err as Error)}`;
    } finally {
      if (this.alive) {
        this.albumLoading = false;
      }
    }
  }

  private onAlbumTileClick(tile: AlbumTile): void {
    if (tile.kind === 'folder') {
      this.loadAlbumItems('result');
      return;
    }
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    if (manager.isPcBusy()) {
      Toast.show('电脑正在处理任务，暂不能下载');
      return;
    }
    // 先关闭预览再下载；已在途的缩略图请求继续完成，不取消、不断开 P2P。
    this.albumOpen = false;
    manager.downloadPcMedia(tile.kind, tile.id, tile.name).then((savedName: string): void => {
      if (this.alive) {
        Toast.show(`已保存：${savedName}`);
      }
    }).catch((err: Error): void => {
      if (this.alive) {
        Toast.show(`下载失败：${reasonOf(err)}`);
      }
    });
  }

  private albumThumbKey(tile: AlbumTile): string {
    return `${tile.kind}:${tile.id}`;
  }

  private albumThumbOf(tile: AlbumTile): image.PixelMap | null {
    const value = this.albumThumbs.get(this.albumThumbKey(tile));
    return value === undefined ? null : value;
  }

  /** 网格项可见时按需拉取缩略图；关闭预览不取消在途请求。 */
  private ensureAlbumThumb(tile: AlbumTile): void {
    if (tile.kind === 'folder' || tile.isVideo || tile.id.length === 0) {
      return;
    }
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    const key = this.albumThumbKey(tile);
    if (this.albumThumbs.has(key) || this.thumbRequested.has(key) ||
      this.thumbFailed.has(key)) {
      return;
    }
    this.thumbRequested.add(key);
    this.loadAlbumThumbTask(tile, key);
  }

  private async loadAlbumThumbTask(tile: AlbumTile, key: string): Promise<void> {
    const manager = this.manager;
    if (manager === undefined) {
      return;
    }
    try {
      const outcome = await manager.loadPcMediaThumb(tile.kind, tile.id,
        this.albumCacheOnly);
      if (outcome === null) {
        this.thumbFailed.add(key);
        return;
      }
      const pixel = await decodeThumbPixelMap(outcome.bytes);
      if (!this.alive) {
        return;
      }
      if (pixel === null) {
        this.thumbFailed.add(key);
        return;
      }
      this.albumThumbs.set(key, pixel);
      // 重新赋值数组触发 ForEach 按新 key（已缓存）重绘该项。
      this.albumTiles = this.albumTiles.slice();
      this.albumRevision++;
    } catch (err) {
      this.thumbFailed.add(key);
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
        Text(this.remoteMode ? '远程处理' : '手机同步')
          .fontSize(18)
          .fontWeight(FontWeight.Bold)
          .fontColor(Theme.TEXT)
        Text(this.remoteMode
          ? 'P2P 加密 · 电脑工作流 · 电脑相册'
          : '局域网/中继 · 配对与自动同步')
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
  ModeButton(label: string, remote: boolean) {
    Button(label)
      .type(ButtonType.Capsule)
      .layoutWeight(1)
      .height(34)
      .fontSize(13)
      .fontWeight(this.remoteMode === remote ? FontWeight.Medium : FontWeight.Regular)
      .fontColor(this.remoteMode === remote ? Theme.ON_ACCENT : Theme.TEXT_SECONDARY)
      .backgroundColor(this.remoteMode === remote
        ? Theme.ACCENT_CYAN : Theme.SURFACE_HIGH)
      .onClick(() => {
        this.switchMode(remote);
      })
  }

  @Builder
  ModeSwitch() {
    Row({ space: 8 }) {
      this.ModeButton('手机同步', false)
      this.ModeButton('远程处理', true)
    }
    .width('100%')
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING, top: 10, bottom: 2 })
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
        Text(`HTTP ${this.serverIp}:${this.serverPort}`)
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
          ? `电脑已接收 ${this.remoteReceived} 个文件`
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
        '可扫描局域网与蓝牙配对广播自动发现；靠近电脑时可直接蓝牙免码配对，也可手动输入 IP。')
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(15)

      Button(this.scanning ? '正在扫描…' : '扫描电脑（局域网 + 蓝牙）')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(38)
        .fontSize(13)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .enabled(!this.scanning && !this.busy)
        .onClick(() => {
          this.scanComputers(true);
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
                Text(device.address() + (device.viaBluetooth() ? ' · 蓝牙免码' : ''))
                  .fontSize(9)
                  .fontColor(device.viaBluetooth() ? Theme.ACCENT_CYAN : Theme.TEXT_MUTED)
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
            this.selectedTicket = '';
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
            this.selectedTicket = '';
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

      if (isValidBleTicket(this.selectedTicket)) {
        Text('已通过蓝牙发现电脑，可直接配对（无需输入 6 位码）。')
          .fontSize(10)
          .fontColor(Theme.ACCENT_CYAN)
          .width('100%')
          .lineHeight(15)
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
        .enabled(!this.busy && !this.syncing && (this.pairCode.length === 6 ||
          isValidBleTicket(this.selectedTicket)))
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
  RemoteStatusCard() {
    Column({ space: 8 }) {
      Row({ space: 8 }) {
        Circle({ width: 10, height: 10 })
          .fill(this.pcConnected
            ? Theme.SUCCESS
            : ((this.pcConnecting || this.pcDownloading)
              ? Theme.WARNING : Theme.TEXT_MUTED))
        Text(this.pcConnected
          ? '电脑处理通道已连接'
          : (this.pcConnecting ? '正在连接电脑处理通道…' : '电脑处理通道未连接'))
          .fontSize(15)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.TEXT)
          .layoutWeight(1)
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
        if (this.pcConnecting || this.pcDownloading) {
          LoadingProgress()
            .width(18)
            .height(18)
            .color(Theme.ACCENT_CYAN)
        }
      }
      .width('100%')
      Text(this.pcStatusText)
        .fontSize(11)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
        .lineHeight(16)
      if (!this.paired) {
        Text('请先在「手机同步」中配对电脑；远程处理与手机同步共用同一配对凭证。')
          .fontSize(10)
          .fontColor(Theme.WARNING)
          .width('100%')
          .lineHeight(15)
      }
      if (this.needsRepair) {
        Text('电脑端已解除配对或重置。请在「手机同步」中使用新的配对码重新配对。')
          .fontSize(10)
          .fontColor(Theme.WARNING)
          .width('100%')
          .lineHeight(15)
      }
      Row({ space: 10 }) {
        if (this.paired) {
          Button(this.pcConnecting ? '正在连接…'
            : (this.pcConnected ? '重新连接' : '连接电脑处理'))
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(36)
            .fontSize(12)
            .fontColor(Theme.ON_ACCENT)
            .backgroundColor(Theme.ACCENT_CYAN)
            .enabled(!this.pcBusy && !this.pcConnecting && !this.pcDownloading)
            .onClick(() => {
              this.refreshP2pUI(true);
            })
        } else {
          Button('前往「手机同步」配对')
            .type(ButtonType.Capsule)
            .layoutWeight(1)
            .height(36)
            .fontSize(12)
            .fontColor(Theme.TEXT)
            .backgroundColor(Theme.SURFACE_HIGH)
            .onClick(() => {
              this.switchMode(false);
            })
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
  PcCard() {
    Column({ space: 10 }) {
      Text('电脑处理')
        .fontSize(15)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.TEXT)
        .width('100%')
      Text('选择电脑工作流后，把原图经 P2P 加密通道上传；电脑处理完成后回传结果，' +
        '保存到系统相册（Pictures/LumaCraft 由系统相册管理），原图保留。')
        .fontSize(10)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(15)

      Row({ space: 8 }) {
        Button(this.workflowsLoading ? '正在获取…' : '刷新工作流')
          .type(ButtonType.Capsule)
          .height(34)
          .fontSize(12)
          .fontColor(Theme.TEXT)
          .backgroundColor(Theme.SURFACE_HIGH)
          .enabled(!this.workflowsLoading && !this.pcBusy && !this.syncing &&
            !this.pcConnecting && !this.pcDownloading)
          .onClick(() => {
            this.loadWorkflows(true);
          })
        Text(`P2P 端口 ${this.p2pPortValue}`)
          .fontSize(10)
          .fontColor(Theme.TEXT_MUTED)
          .layoutWeight(1)
        Text(this.p2pKeyReady ? '电脑处理通道可用' : '需要重新配对电脑')
          .fontSize(10)
          .fontColor(this.p2pKeyReady ? Theme.SUCCESS : Theme.WARNING)
      }
      .width('100%')

      if (this.workflowText.length > 0) {
        Text(this.workflowText)
          .fontSize(10)
          .fontColor(this.workflowText.indexOf('失败') >= 0 ||
            this.workflowText.indexOf('未获取') >= 0
            ? Theme.WARNING : Theme.TEXT_SECONDARY)
          .width('100%')
          .lineHeight(15)
      }

      if (this.workflows.length > 0) {
        Text('电脑工作流')
          .fontSize(11)
          .fontColor(Theme.TEXT_SECONDARY)
          .width('100%')
        Column({ space: 6 }) {
          ForEach(this.workflows, (workflow: P2pWorkflow) => {
            Row({ space: 8 }) {
              Circle({ width: 14, height: 14 })
                .fill(this.selectedWorkflowId === workflow.id
                  ? Theme.ACCENT_CYAN : Color.Transparent)
                .stroke(this.selectedWorkflowId === workflow.id
                  ? Theme.ACCENT_CYAN : Theme.BORDER_STRONG)
                .strokeWidth(2)
              Column({ space: 2 }) {
                Text(workflow.displayName())
                  .fontSize(13)
                  .fontColor(Theme.TEXT)
                  .width('100%')
                  .maxLines(1)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
                Text(workflow.description.length > 0
                  ? workflow.description : `id: ${workflow.id}`)
                  .fontSize(9)
                  .fontColor(Theme.TEXT_MUTED)
                  .width('100%')
                  .maxLines(2)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
              }
              .alignItems(HorizontalAlign.Start)
              .layoutWeight(1)
            }
            .width('100%')
            .padding(9)
            .backgroundColor(Theme.SURFACE_HIGH)
            .borderRadius(Theme.RADIUS_SMALL)
            .onClick(() => {
              this.selectWorkflow(workflow);
            })
          }, (workflow: P2pWorkflow): string => workflow.id)
        }
        .width('100%')
      }

      Button(this.pcBusy ? '正在处理…' : '选择照片并处理')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(42)
        .fontSize(14)
        .fontWeight(FontWeight.Medium)
        .fontColor(Theme.ON_ACCENT)
        .backgroundColor(Theme.ACCENT_CYAN)
        .enabled(!this.pcBusy && !this.syncing && !this.workflowsLoading &&
          !this.pcConnecting && !this.pcDownloading && this.workflows.length > 0)
        .onClick(() => {
          this.pickAndProcess();
        })
      Button('自动批量处理新照片（最多 50 张）')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(38)
        .fontSize(12)
        .fontColor(Theme.TEXT)
        .backgroundColor(Theme.SURFACE_HIGH)
        .enabled(!this.pcBusy && !this.syncing && !this.workflowsLoading &&
          !this.pcConnecting && !this.pcDownloading && this.workflows.length > 0)
        .onClick(() => {
          this.processRecentPhotos();
        })
      Button(this.pcBusy ? '浏览电脑相册（缓存预览）' : '浏览电脑相册')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(38)
        .fontSize(12)
        .fontColor(Theme.ACCENT_CYAN)
        .backgroundColor(Theme.SURFACE_HIGH)
        .enabled(this.paired && !this.pcConnecting && !this.pcDownloading)
        .onClick(() => {
          this.showPcAlbum();
        })
      Text('相册第一格为「处理结果」文件夹；处理期间只显示已缓存的低清预览。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)

      if (this.pcBusy) {
        Progress({ value: this.pcPercent, total: 100, type: ProgressType.Linear })
          .width('100%')
          .height(6)
          .color(Theme.ACCENT_CYAN)
          .backgroundColor(Theme.SURFACE_HIGH)
        Text(this.pcProgressText)
          .fontSize(10)
          .fontColor(Theme.TEXT_SECONDARY)
          .width('100%')
          .lineHeight(15)
        Button(this.pcCancelling ? '正在取消…' : '取消处理')
          .type(ButtonType.Capsule)
          .width('100%')
          .height(34)
          .fontSize(12)
          .fontColor(Theme.DANGER)
          .backgroundColor(Theme.SURFACE_HIGH)
          .enabled(!this.pcCancelling)
          .onClick(() => {
            this.cancelPcProcessing();
          })
      }
      if (this.pcSummary.length > 0) {
        Text(this.pcSummary)
          .fontSize(11)
          .fontColor(Theme.TEXT)
          .width('100%')
          .lineHeight(16)
      }
      if (this.pcSavedCount > 0) {
        Text(`已保存到系统相册：${this.pcSavedCount} 张（原图保留）`)
          .fontSize(10)
          .fontColor(Theme.SUCCESS)
          .width('100%')
      }
      if (this.pcFailures.length > 0) {
        Text('处理失败明细')
          .fontSize(11)
          .fontWeight(FontWeight.Medium)
          .fontColor(Theme.DANGER)
          .width('100%')
        Column({ space: 6 }) {
          ForEach(this.pcFailures, (item: SyncFailure) => {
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
          }, (item: SyncFailure, index: number): string => `pc_${index}_${item.fileName}`)
        }
        .width('100%')
      }

      Divider()
        .color(Theme.BORDER)
        .margin({ top: 2, bottom: 2 })
      Text('远程中继（可选）')
        .fontSize(12)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
      Row({ space: 8 }) {
        TextInput({ text: this.relayHost, placeholder: '中继地址' })
          .layoutWeight(1)
          .height(38)
          .fontSize(12)
          .backgroundColor(Theme.SURFACE_HIGH)
          .fontColor(Theme.TEXT)
          .placeholderColor(Theme.TEXT_MUTED)
          .maxLength(253)
          .enabled(!this.pcBusy && !this.pcConnecting && !this.pcDownloading)
          .onChange((value: string) => {
            this.relayHost = value;
          })
        TextInput({ text: this.relayPortText, placeholder: '47824' })
          .width(82)
          .height(38)
          .fontSize(12)
          .type(InputType.Number)
          .maxLength(5)
          .backgroundColor(Theme.SURFACE_HIGH)
          .fontColor(Theme.TEXT)
          .placeholderColor(Theme.TEXT_MUTED)
          .enabled(!this.pcBusy && !this.pcConnecting && !this.pcDownloading)
          .onChange((value: string) => {
            this.relayPortText = value;
          })
      }
      .width('100%')
      TextInput({ text: this.relayRoom, placeholder: '房间号（8 位十六进制）' })
        .width('100%')
        .height(38)
        .fontSize(12)
        .maxLength(8)
        .backgroundColor(Theme.SURFACE_HIGH)
        .fontColor(Theme.TEXT)
        .placeholderColor(Theme.TEXT_MUTED)
        .enabled(!this.pcBusy && !this.pcConnecting && !this.pcDownloading)
        .onChange((value: string) => {
          this.relayRoom = value;
        })
      Button('保存中继设置')
        .type(ButtonType.Capsule)
        .width('100%')
        .height(34)
        .fontSize(12)
        .fontColor(Theme.TEXT)
        .backgroundColor(Theme.SURFACE_HIGH)
        .enabled(!this.pcBusy && !this.pcConnecting && !this.pcDownloading)
        .onClick(() => {
          this.saveRelaySettingsUI();
        })
      if (this.relayText.length > 0) {
        Text(this.relayText)
          .fontSize(10)
          .fontColor(this.relayText.indexOf('无效') >= 0
            ? Theme.DANGER : Theme.TEXT_SECONDARY)
          .width('100%')
          .lineHeight(15)
      }
      Text('异地使用需在电脑端开启中继并填写相同房间号；同一 Wi-Fi 下留空即可直连。' +
        '中继只转发字节，看不到照片内容。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)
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
      if (this.remoteMode) {
        Text('· 远程处理复用「手机同步」中已保存的配对凭证，无需再次输入配对码。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· P2P 直连 47823、中继 47824；帧使用 AES-256-GCM 认证加密与 HMAC 双向认证。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· 处理期间连接与任务由应用进程持有并申请后台持续任务，切页不中断；' +
          '相册只显示已缓存的低清预览。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· 电脑处理结果与相册下载保存为新资产，原图不会被删除或移动。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
      } else {
        Text('· 局域网直连电脑 P2P 47823；HTTP 上传/配对使用 47821，UDP 发现 47822。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· P2P 帧使用 AES-256-GCM 认证加密与 HMAC 双向认证；中继只转发密文。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· 电脑端需允许防火墙入站（TCP 47821/47823/47824；UDP 47822）。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· 配对凭证仅保存在本机应用私有存储中，不在界面显示、不写入日志；电脑端只显示设备名与连接状态。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
        Text('· 蓝牙仅用于发现与免码配对，不传照片；无蓝牙时回退局域网/手动 IP。')
          .fontSize(9)
          .fontColor(Theme.TEXT_MUTED)
          .width('100%')
          .lineHeight(14)
      }
    }
    .width('100%')
    .padding(12)
    .backgroundColor(Theme.SURFACE)
    .borderRadius(Theme.RADIUS_CARD)
    .border({ width: 1, color: Theme.BORDER })
  }

  // ---------------------------------------------------------------------
  // 相册预览覆盖层：关闭不影响在途缩略图请求与 P2P 连接。
  // ---------------------------------------------------------------------

  @Builder
  AlbumTileView(tile: AlbumTile) {
    Column({ space: 4 }) {
      Stack({ alignContent: Alignment.Center }) {
        if (tile.kind === 'folder') {
          Column({ space: 4 }) {
            Text('处理结果')
              .fontSize(13)
              .fontWeight(FontWeight.Medium)
              .fontColor(Theme.ACCENT_CYAN)
            Text('文件夹')
              .fontSize(9)
              .fontColor(Theme.TEXT_MUTED)
          }
        } else if (this.albumThumbOf(tile) !== null) {
          Image(this.albumThumbOf(tile) as image.PixelMap)
            .width('100%')
            .height('100%')
            .objectFit(ImageFit.Cover)
        } else {
          Column({ space: 3 }) {
            Text(tile.isVideo ? '视频' : '图片')
              .fontSize(11)
              .fontColor(Theme.TEXT_SECONDARY)
            if (this.albumCacheOnly) {
              Text('未缓存')
                .fontSize(9)
                .fontColor(Theme.TEXT_MUTED)
            }
          }
        }
        if (tile.isVideo) {
          Text('▶')
            .fontSize(12)
            .fontColor('#FFFFFF')
            .backgroundColor('#66000000')
            .borderRadius(8)
            .padding({ left: 5, right: 5, top: 1, bottom: 1 })
            .position({ x: 6, y: 6 })
        }
      }
      .width('100%')
      .aspectRatio(1)
      .backgroundColor(Theme.SURFACE_HIGH)
      .borderRadius(8)
      .clip(true)
      Text(tile.name)
        .fontSize(9)
        .fontColor(Theme.TEXT_SECONDARY)
        .width('100%')
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
    }
    .width('100%')
    .onAppear(() => {
      this.ensureAlbumThumb(tile);
    })
    .onClick(() => {
      this.onAlbumTileClick(tile);
    })
  }

  @Builder
  AlbumOverlay() {
    Column({ space: 10 }) {
      Row({ space: 10 }) {
        if (this.albumKind === 'result') {
          Text('返回')
            .fontSize(13)
            .fontColor(Theme.ACCENT_CYAN)
            .padding({ top: 6, bottom: 6, right: 6 })
            .onClick(() => {
              this.loadAlbumItems('album');
            })
        }
        Column({ space: 1 }) {
          Text(this.albumTitle())
            .fontSize(18)
            .fontWeight(FontWeight.Bold)
            .fontColor(Theme.TEXT)
            .width('100%')
          if (this.albumCacheOnly) {
            Text('处理中：缓存预览')
              .fontSize(10)
              .fontColor(Theme.WARNING)
              .width('100%')
          } else {
            Text('P2P 加密通道 · 低清预览')
              .fontSize(10)
              .fontColor(Theme.TEXT_MUTED)
              .width('100%')
          }
        }
        .alignItems(HorizontalAlign.Start)
        .layoutWeight(1)
        Text('关闭')
          .fontSize(13)
          .fontColor(Theme.ACCENT_CYAN)
          .padding({ top: 6, bottom: 6, left: 6 })
          .onClick(() => {
            // 只隐藏预览：不取消在途缩略图请求、不关闭 P2P 连接。
            this.albumOpen = false;
          })
      }
      .width('100%')

      Row({ space: 8 }) {
        Text(this.albumStatus)
          .fontSize(10)
          .fontColor(this.albumStatus.indexOf('失败') >= 0
            ? Theme.DANGER : Theme.TEXT_SECONDARY)
          .layoutWeight(1)
          .lineHeight(15)
        if (this.albumLoading) {
          LoadingProgress()
            .width(16)
            .height(16)
            .color(Theme.ACCENT_CYAN)
        }
      }
      .width('100%')

      Grid() {
        ForEach(this.albumTiles, (tile: AlbumTile) => {
          GridItem() {
            this.AlbumTileView(tile)
          }
        }, (tile: AlbumTile): string => {
          return `${tile.kind}:${tile.id}:` +
            (this.albumThumbs.has(this.albumThumbKey(tile)) ? '1' : '0');
        })
      }
      .columnsTemplate('1fr 1fr 1fr')
      .columnsGap(8)
      .rowsGap(10)
      .layoutWeight(1)
      .width('100%')
      .scrollBar(BarState.Off)

      Text('轻点图片下载原文件；第一格「处理结果」可重新下载电脑保存的处理结果。')
        .fontSize(9)
        .fontColor(Theme.TEXT_MUTED)
        .width('100%')
        .lineHeight(14)
        .margin({ bottom: this.safeBottom })
    }
    .width('100%')
    .height('100%')
    .padding({ left: Theme.PAGE_PADDING, right: Theme.PAGE_PADDING,
      top: this.safeTop + 10, bottom: 8 })
    .backgroundColor(Theme.BG)
  }

  build() {
    Stack({ alignContent: Alignment.TopStart }) {
      Column() {
        this.TopBar()
        this.ModeSwitch()
        Scroll() {
          Column({ space: 12 }) {
            if (!this.remoteMode) {
              this.StatusCard()
              if (!this.paired) {
                this.PairCard()
              } else {
                this.SyncCard()
              }
            } else {
              this.RemoteStatusCard()
              if (this.paired) {
                this.PcCard()
              }
            }
            this.NotesCard()
            Text(this.remoteMode
              ? '远程处理需要电脑运行 LumaCraft Studio 并开启「手机同步」；配对在「手机同步」中完成。'
              : '手机同步支持局域网直连或中继；电脑需运行 LumaCraft Studio 并开启「手机同步」。')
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

      if (this.albumOpen) {
        this.AlbumOverlay()
      }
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
  if (err instanceof P2pException) {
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

function albumTileFrom(item: PcMediaItem): AlbumTile {
  const tile = new AlbumTile();
  tile.kind = item.kind;
  tile.id = item.id;
  tile.name = item.name;
  tile.size = item.size;
  tile.isVideo = item.isVideo;
  tile.modifiedMs = item.modifiedMs;
  return tile;
}

/** 下载的 JPEG 缩略图字节 → PixelMap；失败返回 null，由网格显示占位。 */
async function decodeThumbPixelMap(bytes: Uint8Array): Promise<image.PixelMap | null> {
  if (bytes.length === 0) {
    return null;
  }
  try {
    const buffer = new ArrayBuffer(bytes.length);
    new Uint8Array(buffer).set(bytes);
    const source = image.createImageSource(buffer);
    try {
      return await source.createPixelMap();
    } finally {
      source.release().catch((err: Error): void => {
        // 已释放
      });
    }
  } catch (err) {
    return null;
  }
}
