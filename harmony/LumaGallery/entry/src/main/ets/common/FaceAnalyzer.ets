import { image } from '@kit.ImageKit';
import { faceDetector } from '@kit.CoreVisionKit';
import {
  FaceFeature,
  FACE_EMBEDDING_SIDE,
  FACE_EMBEDDING_SIZE
} from './FacePersonStore';

/**
 * 端侧人脸检测与轻量特征提取（Harmony CoreVisionKit faceDetector + 自有统计）。
 *
 * 每张脸输出：
 * - 9×8 dHash（8 字节）；
 * - 16×16 光照归一化灰度 embedding（256 字节）；
 * - quality（人脸尺寸/肤色/置信度/饱和度启发式）。
 *
 * 为防止聊天截图、卡通贴纸、零食包装被误判为人物，检测后做严格校验：
 * 人脸框绝对/相对尺寸、置信度、肤色占比、颜色丰富度、肤色区域宽高比、
 * 高饱和像素比例、平均饱和度与亮度；任一硬条件不满足直接丢弃。
 */

const MAX_FACES: number = 5;
const HASH_WIDTH: number = 9;
const HASH_HEIGHT: number = 8;
/**
 * 与 Android FaceAnalyzer 对齐（适度放宽以降低同一人被拆组，但仍严格拒绝截图/贴纸）：
 * 人脸框 40px/0.6%、肤色 12%、色桶 9、肤色宽高比 0.40–2.4、
 * 高饱和 72%、平均饱和 85%、置信度 0.08、embedding std 2.5。
 */
const MIN_FACE_CROP: number = 40;
const MIN_FACE_RELATIVE_AREA: number = 0.006;
const MIN_SKIN_RATIO: number = 0.12;
const MIN_COLOR_BUCKETS: number = 9;
const MIN_SKIN_ASPECT: number = 0.40;
const MAX_SKIN_ASPECT: number = 2.4;
const MAX_HIGH_SATURATION_RATIO: number = 0.72;
const MAX_MEAN_SATURATION: number = 0.85;
const MIN_FACE_CONFIDENCE: number = 0.08;
const MIN_EMBEDDING_STD: number = 2.5;
const STATS_SIDE: number = 32;

interface CropStats {
  valid: boolean;
  skinRatio: number;
  colorBuckets: number;
  highSaturationRatio: number;
  meanSaturation: number;
  meanLuma: number;
  skinAspect: number;
}

function emptyStats(): CropStats {
  const stats: CropStats = {
    valid: false,
    skinRatio: 0,
    colorBuckets: 0,
    highSaturationRatio: 0,
    meanSaturation: 0,
    meanLuma: 0,
    skinAspect: 0
  };
  return stats;
}

function lumaByte(r: number, g: number, b: number): number {
  return (r * 299 + g * 587 + b * 114) / 1000;
}

export class FaceAnalyzer {
  /** 对采样后的 PixelMap 检测人脸并提取特征；检测服务异常会抛出，由调用方降级。 */
  static async detectFeatures(pixelMap: image.PixelMap): Promise<FaceFeature[]> {
    const info = await pixelMap.getImageInfo();
    const width = Math.floor(info.size.width);
    const height = Math.floor(info.size.height);
    if (!Number.isFinite(width) || !Number.isFinite(height) || width < MIN_FACE_CROP ||
      height < MIN_FACE_CROP) {
      return [];
    }
    const buffer = new ArrayBuffer(width * height * 4);
    await pixelMap.readPixelsToBuffer(buffer);
    const faces = await faceDetector.detect({ pixelMap: pixelMap });
    return FaceAnalyzer.featuresFromBuffer(buffer, width, height, faces);
  }

  /** 纯函数版本，便于复用/验证。 */
  static featuresFromBuffer(buffer: ArrayBuffer, width: number, height: number,
    faces: faceDetector.Face[]): FaceFeature[] {
    const features: FaceFeature[] = [];
    if (!Array.isArray(faces) || faces.length === 0 || width <= 0 || height <= 0) {
      return features;
    }
    const bytes = new Uint8Array(buffer);
    if (bytes.length < width * height * 4) {
      return features;
    }
    const imageArea = width * height;
    const limit = Math.min(faces.length, MAX_FACES);
    for (let i = 0; i < limit; i++) {
      const face = faces[i];
      if (face === undefined || face === null || face.rect === undefined ||
        face.rect === null) {
        continue;
      }
      const probability = Number.isFinite(face.probability) ? face.probability : 0;
      if (probability > 0 && probability < MIN_FACE_CONFIDENCE) {
        continue;
      }
      const rect = face.rect;
      const left = Math.max(0, Math.min(width - 1, Math.floor(rect.left)));
      const top = Math.max(0, Math.min(height - 1, Math.floor(rect.top)));
      const right = Math.max(left + 1, Math.min(width, Math.floor(rect.left + rect.width)));
      const bottom = Math.max(top + 1, Math.min(height, Math.floor(rect.top + rect.height)));
      const cropWidth = right - left;
      const cropHeight = bottom - top;
      if (cropWidth < MIN_FACE_CROP || cropHeight < MIN_FACE_CROP) {
        continue;
      }
      if ((cropWidth * cropHeight) / Math.max(1, imageArea) < MIN_FACE_RELATIVE_AREA) {
        continue;
      }
      const stats = FaceAnalyzer.sampleCropStats(
        bytes, width, height, left, top, cropWidth, cropHeight
      );
      if (!FaceAnalyzer.isLikelyRealFace(stats)) {
        continue;
      }
      const hash = FaceAnalyzer.dHashFromCrop(
        bytes, width, height, left, top, cropWidth, cropHeight
      );
      if (FaceAnalyzer.isZeroHash(hash)) {
        continue;
      }
      const embedding = FaceAnalyzer.buildEmbedding(
        bytes, width, height, left, top, cropWidth, cropHeight
      );
      if (embedding === undefined) {
        continue;
      }
      const shortSide = Math.min(cropWidth, cropHeight);
      const sizeScore = Math.min(1, Math.max(0, shortSide / 320));
      const safeProb = Math.min(1, Math.max(0, probability));
      const quality = Math.min(1, Math.max(0,
        sizeScore * 0.45 +
        Math.min(1, stats.skinRatio) * 0.25 +
        safeProb * 0.20 +
        (1 - Math.min(1, stats.highSaturationRatio)) * 0.10
      ));
      const feature: FaceFeature = {
        hash: hash,
        embedding: embedding,
        quality: quality,
        sizePx: shortSide
      };
      features.push(feature);
    }
    return features;
  }

  /** 32×32 盒式采样，估计肤色、颜色丰富度、饱和度与肤色区域宽高比。 */
  private static sampleCropStats(bytes: Uint8Array, fullWidth: number, fullHeight: number,
    left: number, top: number, cropWidth: number, cropHeight: number): CropStats {
    if (cropWidth < 8 || cropHeight < 8) {
      return emptyStats();
    }
    let skinCount = 0;
    let highSaturationCount = 0;
    let saturationSum = 0;
    let lumaSum = 0;
    let minX = STATS_SIDE;
    let maxX = -1;
    let minY = STATS_SIDE;
    let maxY = -1;
    const buckets: Set<number> = new Set<number>();
    let samples = 0;
    for (let gy = 0; gy < STATS_SIDE; gy++) {
      const y0 = top + Math.floor(gy * cropHeight / STATS_SIDE);
      const y1 = top + Math.max(Math.floor((gy + 1) * cropHeight / STATS_SIDE), Math.floor(gy * cropHeight / STATS_SIDE) + 1);
      const stepY = Math.max(1, Math.floor((y1 - y0) / 3));
      for (let gx = 0; gx < STATS_SIDE; gx++) {
        const x0 = left + Math.floor(gx * cropWidth / STATS_SIDE);
        const x1 = left + Math.max(Math.floor((gx + 1) * cropWidth / STATS_SIDE), Math.floor(gx * cropWidth / STATS_SIDE) + 1);
        const stepX = Math.max(1, Math.floor((x1 - x0) / 3));
        let rSum = 0;
        let gSum = 0;
        let bSum = 0;
        let count = 0;
        for (let sy = y0; sy < y1 && sy < fullHeight; sy += stepY) {
          for (let sx = x0; sx < x1 && sx < fullWidth; sx += stepX) {
            const offset = (sy * fullWidth + sx) * 4;
            if (offset + 2 >= bytes.length) {
              continue;
            }
            rSum += bytes[offset];
            gSum += bytes[offset + 1];
            bSum += bytes[offset + 2];
            count++;
          }
        }
        if (count === 0) {
          continue;
        }
        const r = rSum / count / 255;
        const g = gSum / count / 255;
        const b = bSum / count / 255;
        const maxChannel = Math.max(r, Math.max(g, b));
        const minChannel = Math.min(r, Math.min(g, b));
        const saturation = maxChannel <= 0 ? 0 : (maxChannel - minChannel) / maxChannel;
        const luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        saturationSum += saturation;
        lumaSum += luma;
        if (saturation > 0.72) {
          highSaturationCount++;
        }
        if (FaceAnalyzer.isSkinPixel(r, g, b, saturation)) {
          skinCount++;
          if (gx < minX) {
            minX = gx;
          }
          if (gx > maxX) {
            maxX = gx;
          }
          if (gy < minY) {
            minY = gy;
          }
          if (gy > maxY) {
            maxY = gy;
          }
        }
        const rq = Math.min(15, Math.max(0, Math.floor(r * 15)));
        const gq = Math.min(15, Math.max(0, Math.floor(g * 15)));
        const bq = Math.min(15, Math.max(0, Math.floor(b * 15)));
        buckets.add((rq << 8) | (gq << 4) | bq);
        samples++;
      }
    }
    if (samples === 0) {
      return emptyStats();
    }
    const skinAspect = skinCount > 0
      ? (maxX - minX + 1) / (maxY - minY + 1)
      : 0;
    const stats: CropStats = {
      valid: true,
      skinRatio: skinCount / samples,
      colorBuckets: buckets.size,
      highSaturationRatio: highSaturationCount / samples,
      meanSaturation: saturationSum / samples,
      meanLuma: lumaSum / samples,
      skinAspect: skinAspect
    };
    return stats;
  }

  private static isLikelyRealFace(stats: CropStats): boolean {
    if (!stats.valid) {
      return false;
    }
    if (stats.skinRatio < MIN_SKIN_RATIO) {
      return false;
    }
    if (stats.colorBuckets < MIN_COLOR_BUCKETS) {
      return false;
    }
    if (stats.meanSaturation > MAX_MEAN_SATURATION) {
      return false;
    }
    if (stats.highSaturationRatio > MAX_HIGH_SATURATION_RATIO &&
      stats.skinRatio < 0.26) {
      return false;
    }
    if (stats.skinAspect < MIN_SKIN_ASPECT || stats.skinAspect > MAX_SKIN_ASPECT) {
      return false;
    }
    // 近乎纯白/纯黑且缺少肤色的区域通常是聊天气泡、白纸或误检。
    if (stats.meanLuma > 0.95 && stats.skinRatio < 0.20) {
      return false;
    }
    if (stats.meanLuma < 0.05) {
      return false;
    }
    return true;
  }

  /** YCbCr + RGB 双规则肤色判定，兼容不同肤色与光照（阈值与 Android FaceAnalyzer 一致）。 */
  private static isSkinPixel(r: number, g: number, b: number, saturation: number): boolean {
    const y = 0.299 * r + 0.587 * g + 0.114 * b;
    const cb = -0.168736 * r - 0.331264 * g + 0.5 * b + 0.5;
    const cr = 0.5 * r - 0.418688 * g - 0.081312 * b + 0.5;
    const ycbcrRule = y >= 0.14 && y <= 0.96 && cb >= 0.28 && cb <= 0.54 &&
      cr >= 0.50 && cr <= 0.74;
    const rgbRule = r > 0.18 && r > g && g >= b && (r - b) > 0.04 &&
      saturation >= 0.06 && saturation <= 0.78;
    return ycbcrRule || rgbRule;
  }

  private static dHashFromCrop(bytes: Uint8Array, fullWidth: number, fullHeight: number,
    left: number, top: number, cropWidth: number, cropHeight: number): Uint8Array {
    const small = FaceAnalyzer.resizeGray(
      bytes, fullWidth, fullHeight, left, top, cropWidth, cropHeight, HASH_WIDTH, HASH_HEIGHT
    );
    const hash = new Uint8Array(8);
    for (let y = 0; y < HASH_HEIGHT; y++) {
      for (let x = 0; x < HASH_WIDTH - 1; x++) {
        const leftValue = small[y * HASH_WIDTH + x];
        const rightValue = small[y * HASH_WIDTH + x + 1];
        if (leftValue > rightValue) {
          const bitIndex = y * (HASH_WIDTH - 1) + x;
          hash[bitIndex >> 3] = hash[bitIndex >> 3] | (1 << (bitIndex & 7));
        }
      }
    }
    return hash;
  }

  /**
   * 16×16 光照归一化 embedding：
   * byte = (gray - mean) / std * 32 + 128；纯色区域（std 太低）视为低质量误检。
   */
  private static buildEmbedding(bytes: Uint8Array, fullWidth: number, fullHeight: number,
    left: number, top: number, cropWidth: number, cropHeight: number): Uint8Array | undefined {
    const gray = FaceAnalyzer.resizeGray(
      bytes, fullWidth, fullHeight, left, top, cropWidth, cropHeight,
      FACE_EMBEDDING_SIDE, FACE_EMBEDDING_SIDE
    );
    let sum = 0;
    for (let i = 0; i < gray.length; i++) {
      sum += gray[i];
    }
    const mean = sum / gray.length;
    let variance = 0;
    for (let i = 0; i < gray.length; i++) {
      const delta = gray[i] - mean;
      variance += delta * delta;
    }
    const std = Math.sqrt(variance / gray.length);
    if (!Number.isFinite(std) || std < MIN_EMBEDDING_STD) {
      return undefined;
    }
    const scale = 32 / std;
    const embedding = new Uint8Array(FACE_EMBEDDING_SIZE);
    for (let i = 0; i < gray.length; i++) {
      const normalized = Math.min(255, Math.max(0, Math.round((gray[i] - mean) * scale + 128)));
      embedding[i] = normalized;
    }
    return embedding;
  }

  /** 从 RGBA 缓冲区对指定区域做盒式灰度重采样。 */
  private static resizeGray(bytes: Uint8Array, fullWidth: number, fullHeight: number,
    left: number, top: number, cropWidth: number, cropHeight: number,
    dstWidth: number, dstHeight: number): Uint8Array {
    const out = new Uint8Array(dstWidth * dstHeight);
    for (let dy = 0; dy < dstHeight; dy++) {
      const y0 = top + Math.floor(dy * cropHeight / dstHeight);
      let y1 = top + Math.floor((dy + 1) * cropHeight / dstHeight);
      if (y1 <= y0) {
        y1 = y0 + 1;
      }
      for (let dx = 0; dx < dstWidth; dx++) {
        const x0 = left + Math.floor(dx * cropWidth / dstWidth);
        let x1 = left + Math.floor((dx + 1) * cropWidth / dstWidth);
        if (x1 <= x0) {
          x1 = x0 + 1;
        }
        let sum = 0;
        let count = 0;
        for (let sy = y0; sy < y1 && sy < fullHeight; sy++) {
          for (let sx = x0; sx < x1 && sx < fullWidth; sx++) {
            const offset = (sy * fullWidth + sx) * 4;
            if (offset + 2 >= bytes.length) {
              continue;
            }
            sum += lumaByte(bytes[offset], bytes[offset + 1], bytes[offset + 2]);
            count++;
          }
        }
        out[dy * dstWidth + dx] = count > 0 ? Math.round(sum / count) : 0;
      }
    }
    return out;
  }

  private static isZeroHash(hash: Uint8Array): boolean {
    for (let i = 0; i < hash.length; i++) {
      if (hash[i] !== 0) {
        return false;
      }
    }
    return true;
  }
}
