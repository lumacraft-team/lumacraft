import { image } from '@kit.ImageKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { CancelToken, delay, describeError } from './Async';
import { AutoGrade, AutoSuggestion } from './AutoGrade';
import { Format } from './Format';
import { EditState, RenderContext } from './Grading';
import { Logger } from './Logger';
import { Lut3D, LutPresets } from './Lut';
import { MediaLib } from './MediaLib';

/** 单张图片渲染请求。 */
export interface RenderRequest {
  /** 解码最长边（会按内存预算钳制到 512..4096） */
  maxDim: number;
  /** jpeg | png | webp */
  format: string;
  quality: number;
  /** 是否逐张端侧分析并应用第一条建议 */
  autoGrade: boolean;
  /** 输出文件基础名（不含扩展名） */
  baseName: string;
  /** 临时输出目录；空串表示应用 filesDir */
  outputDir: string;
  /** 原始尺寸（用于“已降采样”提示）；0 表示未知 */
  originalWidth: number;
  originalHeight: number;
}

export interface RenderResult {
  path: string;
  fileName: string;
  width: number;
  height: number;
  sourceWidth: number;
  sourceHeight: number;
  downsampled: boolean;
  autoLabel: string;
}

/**
 * 单张图片的“解码 → 调色/LUT/局部/美化 → 编码 → 写临时文件”任务。
 *
 * - 预览与批量共用同一管线，保证所见即所得；
 * - 每 64 行检查取消令牌并 await 让出 UI；
 * - PixelMap 与中间缓冲在 finally 释放，避免批量导出内存堆积。
 */
export class Renderer {
  private static readonly ROWS_PER_CHUNK: number = 64;

  static async render(lib: MediaLib, uri: string, state: EditState, request: RenderRequest,
    token: CancelToken, onProgress: (percent: number) => void): Promise<RenderResult> {
    const maxDim = Math.max(512, Math.min(4096, Math.floor(
      Number.isFinite(request.maxDim) ? request.maxDim : 2048)));
    const format = request.format === 'png' || request.format === 'webp' ? request.format : 'jpeg';
    const extension = format === 'png' ? 'png' : (format === 'webp' ? 'webp' : 'jpg');
    let sourceMap: image.PixelMap | null = null;
    let outputMap: image.PixelMap | null = null;
    try {
      token.throwIfCancelled();
      onProgress(2);
      sourceMap = await lib.loadSampledPixelMap(uri, maxDim);
      token.throwIfCancelled();
      const info = await sourceMap.getImageInfo();
      const width = Math.floor(info.size.width);
      const height = Math.floor(info.size.height);
      if (!Number.isFinite(width) || !Number.isFinite(height) || width < 2 || height < 2) {
        throw new Error('图片尺寸无效');
      }
      const originalWidth = request.originalWidth > 0 ? Math.floor(request.originalWidth) : width;
      const originalHeight = request.originalHeight > 0 ? Math.floor(request.originalHeight) : height;
      const buffer = new ArrayBuffer(width * height * 4);
      await sourceMap.readPixelsToBuffer(buffer);
      sourceMap.release().catch((releaseErr: BusinessError) => {
        // 已释放
      });
      sourceMap = null;
      token.throwIfCancelled();
      onProgress(8);

      let effective = state;
      let autoLabel = '';
      if (request.autoGrade) {
        const suggestions: AutoSuggestion[] = AutoGrade.analyze(buffer, width, height);
        if (suggestions.length > 0) {
          effective = AutoGrade.applySuggestion(state, suggestions[0]);
          autoLabel = suggestions[0].name;
        }
      }
      token.throwIfCancelled();

      let lut: Lut3D | null = null;
      if (effective.presetId !== 'identity' && effective.strength > 0) {
        lut = LutPresets.get(effective.presetId);
      }
      const context = new RenderContext(width, height, effective, lut);
      const output = new Uint8Array(buffer.slice(0));
      const rows = Renderer.ROWS_PER_CHUNK;
      for (let start = 0; start < height; start += rows) {
        token.throwIfCancelled();
        const end = Math.min(height, start + rows);
        context.applyRows(output, start, end);
        const percent = 10 + Math.round((end / height) * 78);
        onProgress(percent);
        await delay(0);
      }
      token.throwIfCancelled();
      onProgress(90);

      const options: image.InitializationOptions = {
        size: { width: width, height: height },
        pixelFormat: image.PixelMapFormat.RGBA_8888,
        editable: false
      };
      outputMap = await image.createPixelMap(output.buffer, options);
      token.throwIfCancelled();
      const packed = await lib.encodePixelMapToFormat(outputMap, format, request.quality);
      token.throwIfCancelled();
      onProgress(96);

      const base = Renderer.safeBaseName(request.baseName);
      const fileName = `LumaCraft_${base}_${Format.fileNameStamp(Date.now())}.${extension}`;
      const path = await lib.writeTempFile(packed, fileName, request.outputDir);
      onProgress(100);
      const result: RenderResult = {
        path: path,
        fileName: fileName,
        width: width,
        height: height,
        sourceWidth: originalWidth,
        sourceHeight: originalHeight,
        downsampled: width < originalWidth || height < originalHeight,
        autoLabel: autoLabel
      };
      return result;
    } finally {
      if (outputMap !== null) {
        try {
          outputMap.release().catch((releaseErr: BusinessError) => {
            // 已释放
          });
        } catch (err) {
          // 已释放
        }
      }
      if (sourceMap !== null) {
        try {
          sourceMap.release().catch((releaseErr: BusinessError) => {
            // 已释放
          });
        } catch (err) {
          // 已释放
        }
      }
    }
  }

  private static safeBaseName(input: string): string {
    let name = input && input.length > 0 ? input : 'Photo';
    const dot = name.lastIndexOf('.');
    if (dot > 0) {
      name = name.substring(0, dot);
    }
    let result = '';
    for (let i = 0; i < name.length && result.length < 40; i++) {
      const ch = name.charAt(i);
      if (ch === '\\' || ch === '/' || ch === ':' || ch === '*' || ch === '?' ||
        ch === '"' || ch === '<' || ch === '>' || ch === '|' || ch === '\n' || ch === '\r') {
        result += '_';
      } else {
        result += ch;
      }
    }
    return result.length > 0 ? result : 'Photo';
  }

  /** 清理批量导出目录中的临时文件（失败忽略）。 */
  static async removeTempFile(lib: MediaLib, path: string): Promise<void> {
    try {
      await lib.removeFileIfExists(path);
    } catch (err) {
      Logger.warn(`清理临时文件失败: ${describeError(err as Error)}`);
    }
  }
}
