import { sensor } from '@kit.SensorServiceKit';
import { common } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { formatError, withTimeout } from './SafeAsync';
import { Logger } from './Log';

const TAG: string = 'GyroRecorder';
/** 约 50Hz，与 Android GyroRecorder 的 SENSOR_DELAY_GAME 对齐。 */
const SAMPLE_INTERVAL_NS: number = 20000000;
/** 累积 25 行（约 0.5 秒）批量写盘，避免每个传感器回调都触发一次 IO。 */
const FLUSH_SAMPLES: number = 25;
/** 低频兜底刷新，保证采样稀疏时也能及时落盘。 */
const FLUSH_INTERVAL_MS: number = 1000;
/** 约 300k 行 ≈ 20MB，防止长时间记录写满沙箱；达到上限后停止追加但保留已有数据。 */
const MAX_SAMPLES: number = 300000;

export class GyroProbeReport {
  readonly supported: boolean;
  readonly rotationVectorSupported: boolean;
  readonly note: string;

  constructor(supported: boolean, rotationVectorSupported: boolean, note: string) {
    this.supported = supported;
    this.rotationVectorSupported = rotationVectorSupported;
    this.note = note;
  }
}

/**
 * 陀螺仪 / 旋转矢量 CSV 记录器（专家功能，可选）。
 *
 * 输出列与 Android 端一致：`t_ns,gx,gy,gz,qx,qy,qz,qw`
 * - 陀螺仪回调只入有界内存队列，异步批量写文件，不阻塞相机与 UI；
 * - 旋转矢量提供最近四元数；无旋转矢量时四元数列固定 0,0,0,1；
 * - 文件保存在应用沙箱 `${filesDir}/LumaCraft/gyro/<baseName>.gyro.csv`，
 *   与照片同名关联；系统相册/其他应用无法直接访问，这是已知限制；
 * - 无传感器、权限拒绝、IO 失败均安全降级：停止记录并返回空字符串，不影响拍照。
 *
 * 已知限制：ArkTS 侧没有 Android HandlerThread 那样的独立线程，这里用异步 fileIo
 * + 有界队列避免主线程 IO；若后续需要更高采样率，需评估 Worker/TaskPool。
 */
export class GyroRecorder {
  private context: common.Context;
  private file: fileIo.File | undefined = undefined;
  private filePath: string = '';
  private fileName: string = '';
  private recording: boolean = false;
  private rotationVectorSupported: boolean = false;
  private pending: Array<string> = [];
  private writeChain: Promise<void> = Promise.resolve();
  private flushTimer: number = -1;
  private sampleCount: number = 0;
  private writeFailed: boolean = false;
  private latestQuaternion: Array<number> = [0, 0, 0, 1];
  private stopTask: Promise<string> | undefined = undefined;
  private lastFile: string = '';
  private lastFilePath: string = '';

  constructor(context: common.Context) {
    this.context = context;
  }

  /** 保存传感器探测结果（旋转矢量是否可用），start() 时据此决定是否订阅。 */
  configure(report: GyroProbeReport): void {
    this.rotationVectorSupported = report.rotationVectorSupported;
  }

  /** 探测陀螺仪与旋转矢量；任何异常都返回不可用，不向 UI 抛错。 */
  static async probe(): Promise<GyroProbeReport> {
    let gyroSupported: boolean = false;
    let rotationSupported: boolean = false;
    try {
      const list: Array<sensor.Sensor> =
        await withTimeout(sensor.getSensorList(), 3000, '读取传感器列表');
      if (list) {
        for (let i = 0; i < list.length; i++) {
          const id: number = list[i].sensorId;
          if (id === sensor.SensorId.GYROSCOPE) {
            gyroSupported = true;
          }
          if (id === sensor.SensorId.ROTATION_VECTOR) {
            rotationSupported = true;
          }
        }
      }
    } catch (error) {
      Logger.warn(TAG, `读取传感器列表失败：${formatError(error as Object)}`);
      return new GyroProbeReport(false, false, '无法读取传感器列表，陀螺仪记录不可用');
    }
    if (!gyroSupported) {
      return new GyroProbeReport(false, rotationSupported, '本机未检测到陀螺仪传感器，记录功能已禁用');
    }
    const note: string = rotationSupported ?
      '陀螺仪可用（约 50Hz），CSV 记录到应用沙箱' :
      '陀螺仪可用；无旋转矢量，四元数列以 0,0,0,1 填充';
    return new GyroProbeReport(true, rotationSupported, note);
  }

  isActive(): boolean {
    return this.recording;
  }

  /**
   * 开始记录。返回 CSV 文件名（不含路径）；失败返回空字符串。
   * 调用方负责在拍照结束/页面隐藏时 stop()。
   */
  async start(baseName: string): Promise<string> {
    if (this.recording) {
      return this.fileName;
    }
    this.lastFile = '';
    this.lastFilePath = '';
    const safeName: string = GyroRecorder.sanitizeName(baseName);
    const directory: string = `${this.context.filesDir}/LumaCraft/gyro`;
    try {
      await GyroRecorder.ensureDir(`${this.context.filesDir}/LumaCraft`);
      await GyroRecorder.ensureDir(directory);
      this.fileName = `${safeName}.gyro.csv`;
      this.filePath = `${directory}/${this.fileName}`;
      const file: fileIo.File = await fileIo.open(this.filePath,
        fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC);
      this.file = file;
      this.pending = [];
      this.writeChain = Promise.resolve();
      this.sampleCount = 0;
      this.writeFailed = false;
      this.latestQuaternion = [0, 0, 0, 1];
      const header: string = 't_ns,gx,gy,gz,qx,qy,qz,qw\n';
      const headerWritten: number = await fileIo.write(file.fd, header);
      if (headerWritten < header.length) {
        throw new Error('陀螺仪 CSV 表头写入不完整');
      }

      this.recording = true;
      sensor.on(sensor.SensorId.GYROSCOPE, this.onGyro, { interval: SAMPLE_INTERVAL_NS });
      if (this.rotationVectorSupported) {
        try {
          sensor.on(sensor.SensorId.ROTATION_VECTOR, this.onRotationVector, {
            interval: SAMPLE_INTERVAL_NS
          });
        } catch (error) {
          // 旋转矢量是可选增强；失败不影响陀螺仪列。
          Logger.warn(TAG, `订阅旋转矢量失败：${formatError(error as Object)}`);
        }
      }
      this.flushTimer = setInterval(() => {
        this.flush();
      }, FLUSH_INTERVAL_MS);
      return this.fileName;
    } catch (error) {
      Logger.warn(TAG, `启动陀螺仪记录失败：${formatError(error as Object)}`);
      this.recording = false;
      try {
        await this.stopInternal(false);
      } catch (inner) {
        Logger.warn(TAG, `清理陀螺仪记录失败：${formatError(inner as Object)}`);
      }
      return '';
    }
  }

  /**
   * 停止记录并关闭文件。
   * @param keep true=保留 CSV（拍照成功）；false=丢弃（拍照失败/页面隐藏）
   * @returns 保留时返回文件名，否则空字符串。
   */
  async stop(keep: boolean): Promise<string> {
    if (this.stopTask === undefined) {
      this.stopTask = this.stopInternal(keep);
    }
    const task: Promise<string> = this.stopTask;
    const result: string = await task;
    if (this.stopTask === task) {
      this.stopTask = undefined;
    }
    return result;
  }

  /** 页面销毁时调用：仍在记录则丢弃不完整数据，已完成的 CSV 保持不动。 */
  async release(): Promise<void> {
    if (this.recording || this.file !== undefined) {
      try {
        await this.stop(false);
      } catch (error) {
        Logger.warn(TAG, `释放陀螺仪记录失败：${formatError(error as Object)}`);
      }
    }
  }

  private async stopInternal(keep: boolean): Promise<string> {
    if (!this.recording && this.file === undefined) {
      if (!keep && this.lastFilePath.length > 0) {
        try {
          await fileIo.unlink(this.lastFilePath);
        } catch (error) {
        }
        this.lastFile = '';
        this.lastFilePath = '';
      }
      return keep ? this.lastFile : '';
    }
    this.recording = false;
    if (this.flushTimer >= 0) {
      clearInterval(this.flushTimer);
      this.flushTimer = -1;
    }
    try {
      sensor.off(sensor.SensorId.GYROSCOPE, this.onGyro);
    } catch (error) {
    }
    try {
      sensor.off(sensor.SensorId.ROTATION_VECTOR, this.onRotationVector);
    } catch (error) {
    }
    this.flush();
    try {
      await this.writeChain;
    } catch (error) {
    }

    const samples: number = this.sampleCount;
    const failed: boolean = this.writeFailed;
    const keptName: string = this.fileName;
    const keptPath: string = this.filePath;
    const file: fileIo.File | undefined = this.file;
    this.file = undefined;
    this.fileName = '';
    this.filePath = '';
    this.pending = [];
    this.sampleCount = 0;
    if (file !== undefined) {
      try {
        await fileIo.close(file);
      } catch (error) {
        Logger.warn(TAG, `关闭陀螺仪 CSV 失败：${formatError(error as Object)}`);
      }
    }
    if (!keep || samples <= 0 || failed) {
      if (keptPath.length > 0) {
        try {
          await fileIo.unlink(keptPath);
        } catch (error) {
        }
      }
      this.lastFile = '';
      this.lastFilePath = '';
      return '';
    }
    this.lastFile = keptName;
    this.lastFilePath = keptPath;
    return keptName;
  }

  private onGyro = (data: sensor.GyroscopeResponse): void => {
    if (!this.recording || this.writeFailed) {
      return;
    }
    if (this.sampleCount >= MAX_SAMPLES) {
      // 达到上限后停止追加，但保留订阅直到 stop()，避免丢文件。
      this.recording = false;
      this.flush();
      return;
    }
    const timestamp: number = data.timestamp ? data.timestamp : 0;
    const q0: number = this.latestQuaternion[0];
    const q1: number = this.latestQuaternion[1];
    const q2: number = this.latestQuaternion[2];
    const q3: number = this.latestQuaternion[3];
    this.pending.push(`${timestamp},${GyroRecorder.fixed(data.x)},${GyroRecorder.fixed(data.y)},` +
      `${GyroRecorder.fixed(data.z)},${GyroRecorder.fixed(q0)},${GyroRecorder.fixed(q1)},` +
      `${GyroRecorder.fixed(q2)},${GyroRecorder.fixed(q3)}\n`);
    this.sampleCount++;
    if (this.pending.length >= FLUSH_SAMPLES) {
      this.flush();
    }
  };

  private onRotationVector = (data: sensor.RotationVectorResponse): void => {
    if (!this.recording) {
      return;
    }
    const quaternion: Array<number> = [data.x, data.y, data.z, data.w];
    for (let i = 0; i < quaternion.length; i++) {
      if (!Number.isFinite(quaternion[i])) {
        return;
      }
    }
    this.latestQuaternion = quaternion;
  };

  private flush(): void {
    if (this.pending.length === 0) {
      return;
    }
    const chunk: string = this.pending.join('');
    this.pending = [];
    this.writeChain = this.writeChain.then(() => {
      return this.writeChunk(chunk);
    }).catch((error: Error) => {
      Logger.warn(TAG, `陀螺仪 CSV 写入队列异常：${formatError(error as Object)}`);
    });
  }

  private async writeChunk(chunk: string): Promise<void> {
    const file: fileIo.File | undefined = this.file;
    if (file === undefined || this.writeFailed) {
      return;
    }
    try {
      const written: number = await fileIo.write(file.fd, chunk);
      if (written < chunk.length) {
        throw new Error('陀螺仪 CSV 写入不完整');
      }
    } catch (error) {
      this.writeFailed = true;
      this.recording = false;
      Logger.warn(TAG, `写入陀螺仪 CSV 失败，停止记录：${formatError(error as Object)}`);
    }
  }

  private static fixed(value: number): string {
    return Number.isFinite(value) ? value.toFixed(6) : '0';
  }

  private static async ensureDir(dir: string): Promise<void> {
    try {
      if (await fileIo.access(dir)) {
        return;
      }
    } catch (error) {
    }
    try {
      await fileIo.mkdir(dir);
    } catch (error) {
      try {
        if (await fileIo.access(dir)) {
          return;
        }
      } catch (inner) {
      }
      throw error as Error;
    }
  }

  /** 与 Android 一致：去掉扩展名，非 [A-Za-z0-9_-] 替换为下划线，修剪首尾并限长。 */
  private static sanitizeName(raw: string): string {
    let source: string = raw !== undefined ? raw : '';
    const dot: number = source.lastIndexOf('.');
    if (dot > 0) {
      source = source.substring(0, dot);
    }
    let replaced: string = '';
    for (let i = 0; i < source.length; i++) {
      const ch: string = source.charAt(i);
      if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') ||
        ch === '_' || ch === '-') {
        replaced += ch;
      } else {
        replaced += '_';
      }
      if (replaced.length >= 80) {
        break;
      }
    }
    let start: number = 0;
    while (start < replaced.length && replaced.charAt(start) === '_') {
      start++;
    }
    let end: number = replaced.length;
    while (end > start && replaced.charAt(end - 1) === '_') {
      end--;
    }
    const result: string = replaced.substring(start, end);
    return result.length > 0 ? result : `LumaCraft_${Date.now()}`;
  }
}
