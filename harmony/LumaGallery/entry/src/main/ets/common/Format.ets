function pad2(value: number): string {
  const v = Math.floor(Math.abs(value));
  return v < 10 ? `0${v}` : `${v}`;
}

/** 展示层格式化工具；全部对非法输入做兜底，不抛异常。 */
export class Format {
  static dateTime(ms: number): string {
    if (!Number.isFinite(ms) || ms <= 0) {
      return '未知时间';
    }
    try {
      const d = new Date(ms);
      return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
    } catch (err) {
      return '未知时间';
    }
  }

  static dateOnly(ms: number): string {
    if (!Number.isFinite(ms) || ms <= 0) {
      return '未知日期';
    }
    try {
      const d = new Date(ms);
      return `${d.getFullYear()}年${d.getMonth() + 1}月${d.getDate()}日`;
    } catch (err) {
      return '未知日期';
    }
  }

  static dateTimeShort(ms: number): string {
    if (!Number.isFinite(ms) || ms <= 0) {
      return '';
    }
    try {
      const d = new Date(ms);
      return `${d.getMonth() + 1}月${d.getDate()}日 ${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
    } catch (err) {
      return '';
    }
  }

  static bytes(value: number): string {
    if (!Number.isFinite(value) || value <= 0) {
      return '0 B';
    }
    if (value < 1024) {
      return `${Math.round(value)} B`;
    }
    if (value < 1024 * 1024) {
      return `${(value / 1024).toFixed(1)} KB`;
    }
    if (value < 1024 * 1024 * 1024) {
      return `${(value / 1024 / 1024).toFixed(1)} MB`;
    }
    return `${(value / 1024 / 1024 / 1024).toFixed(2)} GB`;
  }

  static duration(ms: number): string {
    if (!Number.isFinite(ms) || ms <= 0) {
      return '00:00';
    }
    const totalSeconds = Math.floor(ms / 1000);
    const seconds = totalSeconds % 60;
    const minutes = Math.floor(totalSeconds / 60) % 60;
    const hours = Math.floor(totalSeconds / 3600);
    if (hours > 0) {
      return `${hours}:${pad2(minutes)}:${pad2(seconds)}`;
    }
    return `${pad2(minutes)}:${pad2(seconds)}`;
  }

  /** 生成适合文件名的本地时间串，例如 20261201_183000。 */
  static fileNameStamp(ms: number): string {
    const safe = Number.isFinite(ms) && ms > 0 ? ms : Date.now();
    const d = new Date(safe);
    return `${d.getFullYear()}${pad2(d.getMonth() + 1)}${pad2(d.getDate())}_${pad2(d.getHours())}${pad2(d.getMinutes())}${pad2(d.getSeconds())}`;
  }

  static count(value: number): string {
    if (!Number.isFinite(value) || value <= 0) {
      return '0';
    }
    if (value >= 10000) {
      return `${(value / 10000).toFixed(1)} 万`;
    }
    return `${Math.floor(value)}`;
  }

  /** 简短错误：去掉右侧错误码，避免 UI 过于技术化；完整错误写入日志。 */
  static friendlyError(message: string): string {
    if (!message || message.length === 0) {
      return '操作失败，请重试';
    }
    const index = message.indexOf('（错误码');
    return index > 0 ? message.substring(0, index) : message;
  }
}
