import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo } from '@kit.CoreFileKit';
import { http } from '@kit.NetworkKit';
import {
  decodeUtf8,
  encodePairRequest,
  isValidIpv4,
  isValidPort,
  isValidToken,
  parseErrorCode,
  parsePairResponse,
  parsePingResponse,
  parseStatusResponse,
  parseUploadResponse,
  percentEncode,
  sanitizeUploadFilename,
  SyncAuthError,
  SyncFileError,
  SyncHttpError,
  SyncNetworkError,
  SyncPairCredentials,
  SyncPingInfo,
  SyncProtocolError,
  SyncRemoteStatus,
  SyncUploadReceipt,
  SYNC_MAX_UPLOAD_BYTES
} from './SyncProtocol';

/**
 * 电脑端 HTTP API 客户端（@kit.NetworkKit http）。
 *
 * - /api/ping、/api/pair、/api/status 返回 JSON；
 * - /api/upload 发送照片原始字节：X-Luma-Filename 为 percent-encoded UTF-8；
 * - 401 → SyncAuthError（token 失效或配对码错误），其他非 2xx → SyncHttpError；
 * - 网络不可达/超时 → SyncNetworkError，便于 UI 分别提示；
 * - token 只出现在请求头，不写入日志、不拼接到 URL。
 */

const CONNECT_TIMEOUT_MS: number = 10000;
const JSON_READ_TIMEOUT_MS: number = 10000;
const UPLOAD_READ_TIMEOUT_MS: number = 300000;
const READ_CHUNK_BYTES: number = 1024 * 1024;
const USER_AGENT: string = 'LumaGallery-Harmony/1.0';

class SyncRawResponse {
  statusCode: number;
  body: string;

  constructor(statusCode: number, body: string) {
    this.statusCode = statusCode;
    this.body = body;
  }
}

export class SyncHttpClient {
  async ping(host: string, port: number): Promise<SyncPingInfo> {
    this.validateTarget(host, port);
    const raw = await this.send(
      http.RequestMethod.GET,
      this.url(host, port, '/api/ping'),
      this.baseHeaders('', ''),
      null,
      JSON_READ_TIMEOUT_MS
    );
    this.ensureSuccess(raw);
    return parsePingResponse(raw.body);
  }

  async pair(host: string, port: number, code: string,
    deviceName: string, clientKey: string = '',
    bleTicket: string = '', deviceId: string = ''): Promise<SyncPairCredentials> {
    this.validateTarget(host, port);
    const body = encodePairRequest(code, deviceName, clientKey, bleTicket, deviceId);
    const headers = this.baseHeaders('', '');
    headers['Content-Type'] = 'application/json; charset=utf-8';
    const raw = await this.send(
      http.RequestMethod.POST,
      this.url(host, port, '/api/pair'),
      headers,
      body,
      JSON_READ_TIMEOUT_MS
    );
    this.ensureSuccess(raw);
    return parsePairResponse(raw.body);
  }

  async status(host: string, port: number, token: string): Promise<SyncRemoteStatus> {
    this.validateTarget(host, port);
    if (!isValidToken(token)) {
      throw new SyncAuthError('invalid_token');
    }
    const raw = await this.send(
      http.RequestMethod.GET,
      this.url(host, port, '/api/status'),
      this.baseHeaders(token, ''),
      null,
      JSON_READ_TIMEOUT_MS
    );
    this.ensureSuccess(raw);
    return parseStatusResponse(raw.body);
  }

  /**
   * 上传一张照片。读取原始字节后一次性 POST；
   * 单文件上限 512 MB（与电脑端一致），超大/空文件提前拦截。
   */
  async upload(host: string, port: number, token: string, fileName: string,
    uri: string): Promise<SyncUploadReceipt> {
    this.validateTarget(host, port);
    if (!isValidToken(token)) {
      throw new SyncAuthError('invalid_token');
    }
    const safeName = sanitizeUploadFilename(fileName);
    const data = await this.readFileBytes(uri);
    const headers = this.baseHeaders(token, percentEncode(safeName));
    headers['Content-Type'] = 'application/octet-stream';
    const raw = await this.send(
      http.RequestMethod.POST,
      this.url(host, port, '/api/upload'),
      headers,
      data,
      UPLOAD_READ_TIMEOUT_MS
    );
    this.ensureSuccess(raw);
    return parseUploadResponse(raw.body);
  }

  // ---------------------------------------------------------------------
  // HTTP 内部实现
  // ---------------------------------------------------------------------

  private async send(method: http.RequestMethod, url: string,
    headers: Record<string, string>, body: string | ArrayBuffer | null,
    timeoutMs: number): Promise<SyncRawResponse> {
    const request = http.createHttp();
    try {
      const options: http.HttpRequestOptions = {
        method: method,
        header: headers,
        expectDataType: http.HttpDataType.STRING,
        connectTimeout: CONNECT_TIMEOUT_MS,
        readTimeout: timeoutMs,
        usingCache: false
      };
      if (body !== null) {
        options.extraData = body;
      }
      let response: http.HttpResponse;
      try {
        response = await request.request(url, options);
      } catch (err) {
        throw new SyncNetworkError(this.networkMessage(err));
      }
      const statusCode = typeof response.responseCode === 'number'
        ? Math.floor(response.responseCode) : 0;
      return new SyncRawResponse(statusCode, responseText(response));
    } finally {
      try {
        request.destroy();
      } catch (err) {
        // 已销毁或系统忙时忽略
      }
    }
  }

  private ensureSuccess(response: SyncRawResponse): void {
    if (response.statusCode >= 200 && response.statusCode <= 299) {
      return;
    }
    const errorCode = parseErrorCode(response.body);
    if (response.statusCode === 401) {
      throw new SyncAuthError(errorCode);
    }
    throw new SyncHttpError(response.statusCode, errorCode);
  }

  private baseHeaders(token: string, encodedFilename: string): Record<string, string> {
    const headers: Record<string, string> = {};
    headers['Accept'] = 'application/json';
    headers['Connection'] = 'close';
    headers['User-Agent'] = USER_AGENT;
    if (token.length > 0) {
      headers['X-Luma-Token'] = token;
    }
    if (encodedFilename.length > 0) {
      headers['X-Luma-Filename'] = encodedFilename;
    }
    return headers;
  }

  private url(host: string, port: number, path: string): string {
    return `http://${host}:${port}${path}`;
  }

  private validateTarget(host: string, port: number): void {
    if (!isValidIpv4(host)) {
      throw new SyncProtocolError(`电脑 IP 无效：${host}`);
    }
    if (!isValidPort(port)) {
      throw new SyncProtocolError(`电脑端口无效：${port}`);
    }
  }

  private networkMessage(err: Error): string {
    const be = err as BusinessError;
    if (be !== undefined && be !== null && typeof be.message === 'string' &&
      be.message.length > 0) {
      if (be.code > 0) {
        return `无法连接电脑：${be.message}（错误码 ${be.code}）`;
      }
      return `无法连接电脑：${be.message}`;
    }
    return '无法连接电脑，请检查 Wi-Fi 与电脑端防火墙设置';
  }

  /**
   * 读取照片原始字节。分块读取并复制到目标缓冲，避免依赖单次 read 返回全部数据；
   * 任何失败都转成可读的 SyncFileError，不泄露本地路径。
   */
  private async readFileBytes(uri: string): Promise<ArrayBuffer> {
    let file: fileIo.File;
    try {
      file = await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
    } catch (err) {
      throw new SyncFileError('无法读取照片（可能缺少访问权限或照片已被移动）');
    }
    try {
      let size = 0;
      try {
        const stat = await fileIo.stat(file.fd);
        size = Math.floor(stat.size);
      } catch (err) {
        throw new SyncFileError('无法读取照片大小');
      }
      if (!Number.isFinite(size) || size <= 0) {
        throw new SyncFileError('照片为空或无法读取大小');
      }
      if (size > SYNC_MAX_UPLOAD_BYTES) {
        throw new SyncFileError('照片超过 512 MB，无法上传');
      }
      let targetBuffer: ArrayBuffer;
      try {
        targetBuffer = new ArrayBuffer(size);
      } catch (err) {
        throw new SyncFileError('照片过大，设备内存不足，无法上传');
      }
      const target = new Uint8Array(targetBuffer);
      let offset = 0;
      while (offset < size) {
        const remaining = size - offset;
        const chunkSize = remaining < READ_CHUNK_BYTES ? remaining : READ_CHUNK_BYTES;
        const chunk = new ArrayBuffer(chunkSize);
        let read = 0;
        try {
          read = await fileIo.read(file.fd, chunk);
        } catch (err) {
          throw new SyncFileError('读取照片失败，请重试');
        }
        if (!Number.isFinite(read) || read <= 0) {
          throw new SyncFileError('照片读取不完整，请重试');
        }
        const readBytes = new Uint8Array(chunk);
        target.set(readBytes.subarray(0, read), offset);
        offset += read;
        if (offset > size) {
          throw new SyncFileError('照片在同步过程中发生变化，请重试');
        }
      }
      return targetBuffer;
    } finally {
      try {
        await fileIo.close(file);
      } catch (err) {
        // 句柄可能已被系统关闭
      }
    }
  }
}

function responseText(response: http.HttpResponse): string {
  const result = response.result;
  if (typeof result === 'string') {
    return result;
  }
  if (result instanceof ArrayBuffer) {
    try {
      return decodeUtf8(result);
    } catch (err) {
      return '';
    }
  }
  try {
    return JSON.stringify(result);
  } catch (err) {
    return '';
  }
}
