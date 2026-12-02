import { abilityAccessCtrl, common, Permissions } from '@kit.AbilityKit';
import { access, ble } from '@kit.ConnectivityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { delay } from './Async';
import { Logger } from './Logger';
import {
  BleDevice,
  BLE_SCAN_WINDOW_MS,
  isValidBleTicket,
  parseBleManufacturerData
} from './P2pProtocol';
import { SyncEndpoint } from './SyncProtocol';

/**
 * BLE 辅助配对发现（docs/p2p-v2.md 2.2）。
 *
 * 电脑广播 Manufacturer Data（Company ID 0xFFFF）：
 * `"L2B1" || IPv4(4) || port u16 BE || ticket(8)`。
 * 手机扫描到后把 ticket 附带在 SyncEndpoint 上，配对时发送 bleTicket，
 * 用户无需输入 6 位码。蓝牙只用于发现/配对，不传照片。
 *
 * 权限：ohos.permission.ACCESS_BLUETOOTH（user_grant）。
 * 无权限/蓝牙关闭/不支持时返回 available=false，由调用方回退 UDP/手动 IP。
 */
export class BleScanOutcome {
  available: boolean = false;
  message: string = '';
  devices: SyncEndpoint[] = [];
}

export class BleDiscovery {
  private readonly context: common.UIAbilityContext;
  private permissionDenied: boolean = false;

  constructor(context: common.UIAbilityContext) {
    this.context = context;
  }

  /**
   * 扫描附近电脑；任何系统限制都以可读结果返回，不抛异常。
   * @param requestPermission 用户主动点击扫描时为 true（可弹权限框）；
   *   页面自动扫描传 false，避免刚进入页面就弹窗。
   */
  async discover(requestPermission: boolean = true): Promise<BleScanOutcome> {
    const outcome = new BleScanOutcome();
    if (requestPermission) {
      const granted = await this.requestPermission();
      if (!granted) {
        outcome.message = '蓝牙不可用或未授权，已改用局域网扫描';
        return outcome;
      }
    } else if (this.permissionDenied) {
      outcome.message = '蓝牙不可用或未授权，已改用局域网扫描';
      return outcome;
    }
    let state: access.BluetoothState = access.BluetoothState.STATE_OFF;
    try {
      state = access.getState();
    } catch (err) {
      outcome.message = '无法读取蓝牙状态，已改用局域网扫描';
      return outcome;
    }
    if (state !== access.BluetoothState.STATE_ON) {
      outcome.message = '蓝牙未开启，已改用局域网扫描';
      return outcome;
    }

    const found = new Map<string, SyncEndpoint>();
    const handler = (results: Array<ble.ScanResult>): void => {
      if (results === undefined || results === null) {
        return;
      }
      for (let i = 0; i < results.length; i++) {
        try {
          const result = results[i];
          if (result === undefined || result === null || result.data === undefined) {
            continue;
          }
          const device: BleDevice | null = parseBleManufacturerData(
            result.data,
            typeof result.deviceName === 'string' ? result.deviceName : '',
            typeof result.rssi === 'number' ? result.rssi : 0
          );
          if (device === null) {
            continue;
          }
          const endpoint = new SyncEndpoint(device.name, device.ip, device.port,
            device.ticket);
          if (!isValidBleTicket(endpoint.ticket)) {
            continue;
          }
          const key = `${endpoint.ip}:${endpoint.port}`;
          if (!found.has(key)) {
            found.set(key, endpoint);
          }
        } catch (err) {
          // 单条广播解析失败不影响其他设备
        }
      }
    };

    try {
      ble.on('BLEDeviceFind', handler);
      ble.startBLEScan([], {
        dutyMode: ble.ScanDuty.SCAN_MODE_LOW_LATENCY,
        matchMode: ble.MatchMode.MATCH_MODE_AGGRESSIVE
      });
      outcome.available = true;
      await delay(BLE_SCAN_WINDOW_MS);
    } catch (err) {
      const be = err as BusinessError;
      const message = be !== undefined && be !== null && typeof be.message === 'string'
        ? be.message : '';
      Logger.warn(`BLE 扫描不可用${message.length > 0 ? `：${message}` : ''}`);
      outcome.message = '蓝牙扫描不可用，已改用局域网扫描';
    } finally {
      try {
        ble.stopBLEScan();
      } catch (err) {
        // 未启动或已停止
      }
      try {
        ble.off('BLEDeviceFind', handler);
      } catch (err) {
        // 监听已移除
      }
    }

    const devices: SyncEndpoint[] = [];
    found.forEach((endpoint: SyncEndpoint) => {
      devices.push(endpoint);
    });
    outcome.devices = devices;
    if (devices.length === 0 && outcome.message.length === 0) {
      outcome.message = '未发现蓝牙配对广播，可使用局域网扫描或手动 IP';
    }
    return outcome;
  }

  /** 请求蓝牙权限；一旦用户拒绝，本次应用运行期间不再反复弹窗。 */
  private async requestPermission(): Promise<boolean> {
    if (this.permissionDenied) {
      return false;
    }
    try {
      const atManager = abilityAccessCtrl.createAtManager();
      const permission: Permissions = 'ohos.permission.ACCESS_BLUETOOTH';
      const result = await atManager.requestPermissionsFromUser(this.context, [permission]);
      if (result === undefined || result === null || result.authResults === undefined ||
        result.authResults.length === 0) {
        this.permissionDenied = true;
        return false;
      }
      const granted = result.authResults[0] === 0;
      if (!granted) {
        this.permissionDenied = true;
      }
      return granted;
    } catch (err) {
      Logger.warn('请求蓝牙权限失败，回退局域网扫描');
      this.permissionDenied = true;
      return false;
    }
  }
}
