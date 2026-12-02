import { Lut3D } from './Lut';

/**
 * 端侧调色管线（ArkTS）。
 *
 * 顺序：Log 近似还原 → 白平衡/曝光/对比/高光阴影/饱和度/自然饱和度 → 三向色轮
 * → 曲线（亮度/RGB/R/G/B）→ LUT → 局部遮罩 → 人像美化 → 暗角/颗粒。
 *
 * 性能约定：
 * - 预览按最长边 1280 采样，渲染按 64 行分块，调用方在块间 await 让出主线程；
 * - 所有查表在 RenderContext 构造时预计算，逐像素只做数组访问与算术；
 * - 不持有 PixelMap/Bitmap；调用方负责释放解码资源。
 */
export enum LogKind {
  OFF = 'off',
  SLOG3 = 'slog3',
  VLOG = 'vlog',
  LOGC = 'logc',
  HLG = 'hlg'
}

export enum MaskKind {
  RADIAL = 'radial',
  LINEAR = 'linear',
  RANGE = 'range'
}

export interface GradeParams {
  /** -2.0 .. +2.0 EV */
  exposure: number;
  /** -100 .. 100 */
  contrast: number;
  highlights: number;
  shadows: number;
  /** -100 .. 100，暖正冷负 */
  temperature: number;
  /** -100 .. 100，洋红正绿负 */
  tint: number;
  saturation: number;
  vibrance: number;
  /** 0 .. 100 */
  clarity: number;
  vignette: number;
  grain: number;
}

export interface WheelValue {
  /** 0..360 度；仅用于决定色相方向 */
  hue: number;
  /** -100..100 */
  strength: number;
}

export interface WheelGroup {
  master: WheelValue;
  r: WheelValue;
  g: WheelValue;
  b: WheelValue;
}

export interface Wheels {
  lift: WheelGroup;
  gamma: WheelGroup;
  gain: WheelGroup;
}

export interface CurvePoint {
  x: number;
  y: number;
}

export interface CurveSet {
  luma: CurvePoint[];
  rgb: CurvePoint[];
  r: CurvePoint[];
  g: CurvePoint[];
  b: CurvePoint[];
}

export interface LogParams {
  kind: LogKind;
  /** 0..100，默认 80 */
  strength: number;
}

export interface LocalMask {
  id: string;
  kind: MaskKind;
  enabled: boolean;
  /** 径向：归一化中心与半径（0..1） */
  centerX: number;
  centerY: number;
  radiusX: number;
  radiusY: number;
  feather: number;
  /** 线性：角度（度）、位置（0..100）、宽度（0..100） */
  angle: number;
  position: number;
  width: number;
  /** 范围：亮度区间（0..100）与目标颜色（0..255） */
  lumaMin: number;
  lumaMax: number;
  colorR: number;
  colorG: number;
  colorB: number;
  colorTolerance: number;
  /** 局部调整量 */
  exposure: number;
  contrast: number;
  saturation: number;
  temperature: number;
  /** 0..100 整体强度 */
  strength: number;
}

export interface BeautifyParams {
  enabled: boolean;
  /** 0..100 */
  smooth: number;
  brighten: number;
  warm: number;
}

export interface EditState {
  presetId: string;
  /** LUT 强度 0..100 */
  strength: number;
  grade: GradeParams;
  wheels: Wheels;
  curves: CurveSet;
  log: LogParams;
  locals: LocalMask[];
  beautify: BeautifyParams;
  /** 最近一次应用的智能建议名；空串表示未应用 */
  autoLabel: string;
}

function clamp01(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  if (value <= 0) {
    return 0;
  }
  if (value >= 1) {
    return 1;
  }
  return value;
}

function clampNumber(value: number, min: number, max: number, fallback: number): number {
  if (!Number.isFinite(value)) {
    return fallback;
  }
  return Math.min(max, Math.max(min, value));
}

function byteValue(value: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  if (value <= 0) {
    return 0;
  }
  if (value >= 255) {
    return 255;
  }
  return Math.round(value);
}

function lumaOf(r: number, g: number, b: number): number {
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function smoothstep(edge0: number, edge1: number, x: number): number {
  if (edge1 <= edge0) {
    return x >= edge1 ? 1 : 0;
  }
  const t = clamp01((x - edge0) / (edge1 - edge0));
  return t * t * (3 - 2 * t);
}

export function defaultGrade(): GradeParams {
  return {
    exposure: 0, contrast: 0, highlights: 0, shadows: 0,
    temperature: 0, tint: 0, saturation: 0, vibrance: 0,
    clarity: 0, vignette: 0, grain: 0
  };
}

export function defaultWheelValue(): WheelValue {
  return { hue: 0, strength: 0 };
}

export function defaultWheelGroup(): WheelGroup {
  return {
    master: defaultWheelValue(),
    r: defaultWheelValue(),
    g: defaultWheelValue(),
    b: defaultWheelValue()
  };
}

export function defaultWheels(): Wheels {
  return {
    lift: defaultWheelGroup(),
    gamma: defaultWheelGroup(),
    gain: defaultWheelGroup()
  };
}

export function defaultCurvePoints(): CurvePoint[] {
  return [{ x: 0, y: 0 }, { x: 1, y: 1 }];
}

export function defaultCurves(): CurveSet {
  return {
    luma: defaultCurvePoints(),
    rgb: defaultCurvePoints(),
    r: defaultCurvePoints(),
    g: defaultCurvePoints(),
    b: defaultCurvePoints()
  };
}

export function defaultLog(): LogParams {
  return { kind: LogKind.OFF, strength: 80 };
}

export function defaultBeautify(): BeautifyParams {
  return { enabled: false, smooth: 0, brighten: 0, warm: 0 };
}

export function defaultEditState(): EditState {
  return {
    presetId: 'identity',
    strength: 100,
    grade: defaultGrade(),
    wheels: defaultWheels(),
    curves: defaultCurves(),
    log: defaultLog(),
    locals: [],
    beautify: defaultBeautify(),
    autoLabel: ''
  };
}

function cloneWheelValue(value: WheelValue): WheelValue {
  return { hue: value.hue, strength: value.strength };
}

function cloneWheelGroup(group: WheelGroup): WheelGroup {
  return {
    master: cloneWheelValue(group.master),
    r: cloneWheelValue(group.r),
    g: cloneWheelValue(group.g),
    b: cloneWheelValue(group.b)
  };
}

function cloneCurvePoints(points: CurvePoint[]): CurvePoint[] {
  const copy: CurvePoint[] = [];
  for (let i = 0; i < points.length; i++) {
    copy.push({ x: points[i].x, y: points[i].y });
  }
  return copy;
}

export function cloneGradeParams(grade: GradeParams): GradeParams {
  return {
    exposure: grade.exposure, contrast: grade.contrast,
    highlights: grade.highlights, shadows: grade.shadows,
    temperature: grade.temperature, tint: grade.tint,
    saturation: grade.saturation, vibrance: grade.vibrance,
    clarity: grade.clarity, vignette: grade.vignette, grain: grade.grain
  };
}

export function cloneWheels(wheels: Wheels): Wheels {
  return {
    lift: cloneWheelGroup(wheels.lift),
    gamma: cloneWheelGroup(wheels.gamma),
    gain: cloneWheelGroup(wheels.gain)
  };
}

export function cloneCurveSet(curves: CurveSet): CurveSet {
  return {
    luma: cloneCurvePoints(curves.luma),
    rgb: cloneCurvePoints(curves.rgb),
    r: cloneCurvePoints(curves.r),
    g: cloneCurvePoints(curves.g),
    b: cloneCurvePoints(curves.b)
  };
}

export function cloneLogParams(log: LogParams): LogParams {
  return { kind: log.kind, strength: log.strength };
}

export function cloneBeautifyParams(beautify: BeautifyParams): BeautifyParams {
  return {
    enabled: beautify.enabled,
    smooth: beautify.smooth,
    brighten: beautify.brighten,
    warm: beautify.warm
  };
}

export function cloneLocalMask(mask: LocalMask): LocalMask {
  return {
    id: mask.id, kind: mask.kind, enabled: mask.enabled,
    centerX: mask.centerX, centerY: mask.centerY, radiusX: mask.radiusX, radiusY: mask.radiusY,
    feather: mask.feather, angle: mask.angle, position: mask.position, width: mask.width,
    lumaMin: mask.lumaMin, lumaMax: mask.lumaMax,
    colorR: mask.colorR, colorG: mask.colorG, colorB: mask.colorB, colorTolerance: mask.colorTolerance,
    exposure: mask.exposure, contrast: mask.contrast, saturation: mask.saturation,
    temperature: mask.temperature, strength: mask.strength
  };
}

export function cloneEditState(state: EditState): EditState {
  const locals: LocalMask[] = [];
  for (let i = 0; i < state.locals.length; i++) {
    locals.push(cloneLocalMask(state.locals[i]));
  }
  return {
    presetId: state.presetId,
    strength: state.strength,
    grade: {
      exposure: state.grade.exposure, contrast: state.grade.contrast,
      highlights: state.grade.highlights, shadows: state.grade.shadows,
      temperature: state.grade.temperature, tint: state.grade.tint,
      saturation: state.grade.saturation, vibrance: state.grade.vibrance,
      clarity: state.grade.clarity, vignette: state.grade.vignette, grain: state.grade.grain
    },
    wheels: {
      lift: cloneWheelGroup(state.wheels.lift),
      gamma: cloneWheelGroup(state.wheels.gamma),
      gain: cloneWheelGroup(state.wheels.gain)
    },
    curves: {
      luma: cloneCurvePoints(state.curves.luma),
      rgb: cloneCurvePoints(state.curves.rgb),
      r: cloneCurvePoints(state.curves.r),
      g: cloneCurvePoints(state.curves.g),
      b: cloneCurvePoints(state.curves.b)
    },
    log: { kind: state.log.kind, strength: state.log.strength },
    locals: locals,
    beautify: {
      enabled: state.beautify.enabled,
      smooth: state.beautify.smooth,
      brighten: state.beautify.brighten,
      warm: state.beautify.warm
    },
    autoLabel: state.autoLabel
  };
}

export function createRadialMask(index: number): LocalMask {
  return {
    id: `mask_${Date.now()}_${index}`,
    kind: MaskKind.RADIAL,
    enabled: true,
    centerX: 0.5, centerY: 0.5, radiusX: 0.35, radiusY: 0.35, feather: 60,
    angle: 0, position: 50, width: 30,
    lumaMin: 20, lumaMax: 80, colorR: 200, colorG: 160, colorB: 120, colorTolerance: 25,
    exposure: 0.2, contrast: 0, saturation: 10, temperature: 0, strength: 70
  };
}

export function createLinearMask(index: number): LocalMask {
  const mask = createRadialMask(index);
  mask.kind = MaskKind.LINEAR;
  mask.angle = 0;
  mask.position = 50;
  mask.width = 30;
  return mask;
}

export function createRangeMask(index: number): LocalMask {
  const mask = createRadialMask(index);
  mask.kind = MaskKind.RANGE;
  return mask;
}

export class CurveMath {
  /** 归一化：限制 16 点、排序、保证端点、修正非法值。 */
  static normalize(points: CurvePoint[]): CurvePoint[] {
    const valid: CurvePoint[] = [];
    if (points !== undefined && points !== null) {
      for (let i = 0; i < points.length && valid.length < 16; i++) {
        const x = clamp01(points[i].x);
        const y = clamp01(points[i].y);
        valid.push({ x: x, y: y });
      }
    }
    if (valid.length === 0) {
      return defaultCurvePoints();
    }
    // 插入排序（最多 16 点，开销可忽略）
    for (let i = 1; i < valid.length; i++) {
      const current = valid[i];
      let j = i - 1;
      while (j >= 0 && valid[j].x > current.x) {
        valid[j + 1] = valid[j];
        j--;
      }
      valid[j + 1] = current;
    }
    const result: CurvePoint[] = [];
    for (let i = 0; i < valid.length; i++) {
      if (result.length === 0 || valid[i].x - result[result.length - 1].x > 0.004) {
        result.push(valid[i]);
      }
    }
    if (result.length === 0) {
      return defaultCurvePoints();
    }
    result[0].x = 0;
    result[result.length - 1].x = 1;
    if (result.length === 1) {
      result.push({ x: 1, y: 1 });
    }
    return result;
  }

  static sample(points: CurvePoint[], x: number): number {
    const input = clamp01(x);
    if (points.length < 2) {
      return input;
    }
    if (input <= points[0].x) {
      return points[0].y;
    }
    for (let i = 1; i < points.length; i++) {
      if (input <= points[i].x) {
        const span = points[i].x - points[i - 1].x;
        if (span <= 0.0001) {
          return points[i].y;
        }
        let t = (input - points[i - 1].x) / span;
        t = t * t * (3 - 2 * t);
        return points[i - 1].y + (points[i].y - points[i - 1].y) * t;
      }
    }
    return points[points.length - 1].y;
  }

  static buildTable(points: CurvePoint[]): Uint8Array {
    const normalized = CurveMath.normalize(points);
    const table = new Uint8Array(256);
    for (let i = 0; i < 256; i++) {
      table[i] = byteValue(CurveMath.sample(normalized, i / 255) * 255);
    }
    return table;
  }

  static addPoint(points: CurvePoint[], x: number, y: number): CurvePoint[] {
    const copy = CurveMath.normalize(points);
    if (copy.length >= 16) {
      return copy;
    }
    copy.push({ x: clamp01(x), y: clamp01(y) });
    return CurveMath.normalize(copy);
  }

  static removePoint(points: CurvePoint[], index: number): CurvePoint[] {
    const copy = CurveMath.normalize(points);
    if (index <= 0 || index >= copy.length - 1 || copy.length <= 2) {
      return copy;
    }
    copy.splice(index, 1);
    return copy;
  }

  static movePoint(points: CurvePoint[], index: number, x: number, y: number): CurvePoint[] {
    const copy = CurveMath.normalize(points);
    if (index < 0 || index >= copy.length) {
      return copy;
    }
    if (index === 0) {
      copy[0].y = clamp01(y);
      copy[0].x = 0;
      return copy;
    }
    if (index === copy.length - 1) {
      copy[index].y = clamp01(y);
      copy[index].x = 1;
      return copy;
    }
    const minX = copy[index - 1].x + 0.01;
    const maxX = copy[index + 1].x - 0.01;
    copy[index].x = clampNumber(x, minX, Math.max(minX, maxX), copy[index].x);
    copy[index].y = clamp01(y);
    return copy;
  }
}

function logDecode(kind: LogKind, x: number): number {
  const v = clamp01(x);
  if (kind === LogKind.SLOG3) {
    if (v >= 0.171) {
      return Math.max(0, 0.18 * Math.pow(10, (v - 0.410557) / 0.3));
    }
    return Math.max(0, (v - 0.085) / 3.36);
  }
  if (kind === LogKind.VLOG) {
    return Math.max(0, (Math.pow(10, (v - 0.598206) / 0.241514) - 0.00873) / 0.6456);
  }
  if (kind === LogKind.LOGC) {
    return Math.max(0, (Math.pow(10, (v - 0.385537) / 0.247189) - 0.052272) / 5.555556);
  }
  if (kind === LogKind.HLG) {
    if (v <= 0.5) {
      return v * v / 3;
    }
    return (Math.exp((v - 0.55991073) / 0.17883277) + 0.28466892) / 12;
  }
  return v;
}

function encodeRec709(linear: number): number {
  const v = Math.max(0, linear);
  if (v <= 0.018) {
    return clamp01(4.5 * v);
  }
  return clamp01(1.099 * Math.pow(v, 0.45) - 0.099);
}

function buildLogTable(log: LogParams): Uint8Array | null {
  if (log.kind === LogKind.OFF) {
    return null;
  }
  const strength = clamp01(log.strength / 100);
  if (strength <= 0.0001) {
    return null;
  }
  const table = new Uint8Array(256);
  for (let i = 0; i < 256; i++) {
    const input = i / 255;
    const restored = encodeRec709(logDecode(log.kind, input));
    table[i] = byteValue((input * (1 - strength) + restored * strength) * 255);
  }
  return table;
}

function combineCurveTables(lumaTable: Uint8Array, rgbTable: Uint8Array,
  channelTable: Uint8Array): Uint8Array {
  const table = new Uint8Array(256);
  for (let i = 0; i < 256; i++) {
    const a = lumaTable[i];
    const b = rgbTable[a];
    table[i] = channelTable[b];
  }
  return table;
}

function wheelDirection(hue: number): number[] {
  const rad = hue * Math.PI / 180;
  const result: number[] = [0, 0, 0];
  result[0] = Math.cos(rad);
  result[1] = Math.cos(rad - 2.0943951);
  result[2] = Math.cos(rad - 4.1887902);
  return result;
}

function addWheelValue(target: number[], value: WheelValue, channel: number): void {
  const strength = clampNumber(value.strength, -100, 100, 0) / 100;
  if (Math.abs(strength) < 0.0001) {
    return;
  }
  const dir = wheelDirection(value.hue);
  if (channel < 0) {
    target[0] += dir[0] * strength;
    target[1] += dir[1] * strength;
    target[2] += dir[2] * strength;
  } else {
    target[channel] += dir[channel] * strength;
  }
}

function groupOffsets(group: WheelGroup): number[] {
  const offsets: number[] = [0, 0, 0];
  addWheelValue(offsets, group.master, -1);
  addWheelValue(offsets, group.r, 0);
  addWheelValue(offsets, group.g, 1);
  addWheelValue(offsets, group.b, 2);
  return offsets;
}

/** 一次渲染任务的重用上下文；预计算查表，逐块调用 applyRows。 */
export class RenderContext {
  private readonly width: number;
  private readonly height: number;
  private readonly grade: GradeParams;
  private readonly logTable: Uint8Array | null;
  private readonly curveR: Uint8Array;
  private readonly curveG: Uint8Array;
  private readonly curveB: Uint8Array;
  private readonly liftOffsets: number[];
  private readonly gammaOffsets: number[];
  private readonly gainOffsets: number[];
  private readonly lut: Lut3D | null;
  private readonly lutStrength: number;
  private readonly locals: LocalMask[];
  private readonly beautify: BeautifyParams;
  private readonly seed: number;

  constructor(width: number, height: number, state: EditState, lut: Lut3D | null) {
    this.width = Math.max(1, Math.floor(width));
    this.height = Math.max(1, Math.floor(height));
    this.grade = state.grade;
    this.logTable = buildLogTable(state.log);
    const lumaTable = CurveMath.buildTable(state.curves.luma);
    const rgbTable = CurveMath.buildTable(state.curves.rgb);
    this.curveR = combineCurveTables(lumaTable, rgbTable, CurveMath.buildTable(state.curves.r));
    this.curveG = combineCurveTables(lumaTable, rgbTable, CurveMath.buildTable(state.curves.g));
    this.curveB = combineCurveTables(lumaTable, rgbTable, CurveMath.buildTable(state.curves.b));
    this.liftOffsets = groupOffsets(state.wheels.lift);
    this.gammaOffsets = groupOffsets(state.wheels.gamma);
    this.gainOffsets = groupOffsets(state.wheels.gain);
    this.lut = state.presetId !== 'identity' && state.strength > 0 ? lut : null;
    this.lutStrength = clamp01(state.strength / 100);
    this.locals = state.locals;
    this.beautify = state.beautify;
    this.seed = (this.width * 31 + this.height * 17) >>> 0;
  }

  applyRows(bytes: Uint8Array, startRow: number, endRow: number): void {
    this.applyColorRows(bytes, startRow, endRow);
    if (this.grade.clarity > 0.0001) {
      this.applyClarityRows(bytes, startRow, endRow);
    }
    if (this.lut !== null) {
      this.lut.applyToRgbaRows(bytes, this.width, this.height, this.lutStrength, startRow, endRow);
    }
    if (this.locals.length > 0) {
      this.applyLocalRows(bytes, startRow, endRow);
    }
    if (this.beautify.enabled &&
      (this.beautify.smooth > 0.0001 || this.beautify.brighten > 0.0001 || this.beautify.warm > 0.0001)) {
      this.applyBeautifyRows(bytes, startRow, endRow);
    }
    this.applyFinishRows(bytes, startRow, endRow);
  }

  private applyColorRows(bytes: Uint8Array, startRow: number, endRow: number): void {
    const width = this.width;
    const height = this.height;
    const start = Math.max(0, Math.floor(startRow));
    const end = Math.min(height, Math.floor(endRow));
    if (start >= end) {
      return;
    }
    const logTable = this.logTable;
    const curveR = this.curveR;
    const curveG = this.curveG;
    const curveB = this.curveB;
    const lift = this.liftOffsets;
    const gammaOff = this.gammaOffsets;
    const gainOff = this.gainOffsets;
    const g = this.grade;
    const exposureGain = Math.pow(2, clampNumber(g.exposure, -2, 2, 0));
    const contrast = 1 + clampNumber(g.contrast, -100, 100, 0) / 100;
    const highlights = clampNumber(g.highlights, -100, 100, 0) / 100;
    const shadows = clampNumber(g.shadows, -100, 100, 0) / 100;
    const temperature = clampNumber(g.temperature, -100, 100, 0) / 100;
    const tint = clampNumber(g.tint, -100, 100, 0) / 100;
    const saturation = 1 + clampNumber(g.saturation, -100, 100, 0) / 100;
    const vibrance = clampNumber(g.vibrance, -100, 100, 0) / 100;

    for (let y = start; y < end; y++) {
      let offset = y * width * 4;
      for (let x = 0; x < width; x++) {
        let rr = bytes[offset] / 255;
        let gg = bytes[offset + 1] / 255;
        let bb = bytes[offset + 2] / 255;

        if (logTable !== null) {
          rr = logTable[byteValue(rr * 255)] / 255;
          gg = logTable[byteValue(gg * 255)] / 255;
          bb = logTable[byteValue(bb * 255)] / 255;
        }

        // 白平衡（近似，不逐机型标定）
        rr *= 1 + temperature * 0.22;
        bb *= 1 - temperature * 0.22;
        gg *= 1 + tint * 0.12;
        rr *= 1 - tint * 0.05;
        bb *= 1 - tint * 0.05;

        rr *= exposureGain;
        gg *= exposureGain;
        bb *= exposureGain;

        let l = lumaOf(rr, gg, bb);
        rr = (rr - 0.5) * contrast + 0.5;
        gg = (gg - 0.5) * contrast + 0.5;
        bb = (bb - 0.5) * contrast + 0.5;

        l = lumaOf(rr, gg, bb);
        const highlightWeight = smoothstep(0.5, 1, l);
        const shadowWeight = 1 - smoothstep(0, 0.5, l);
        const hl = highlights * 0.25 * highlightWeight;
        const sh = shadows * 0.25 * shadowWeight;
        rr += hl + sh;
        gg += hl + sh;
        bb += hl + sh;

        l = lumaOf(rr, gg, bb);
        rr = l + (rr - l) * saturation;
        gg = l + (gg - l) * saturation;
        bb = l + (bb - l) * saturation;

        const maxChannel = Math.max(rr, Math.max(gg, bb));
        const minChannel = Math.min(rr, Math.min(gg, bb));
        const currentSat = maxChannel - minChannel;
        const vibAmount = vibrance * 0.6 * (1 - currentSat);
        l = lumaOf(rr, gg, bb);
        rr = l + (rr - l) * (1 + vibAmount);
        gg = l + (gg - l) * (1 + vibAmount);
        bb = l + (bb - l) * (1 + vibAmount);

        // 三向色轮：Lift 加法、Gamma 幂次、Gain 乘法
        rr = Math.pow(clamp01(rr), 1 + gammaOff[0] * 0.6) * (1 + gainOff[0] * 0.5) + lift[0] * 0.25;
        gg = Math.pow(clamp01(gg), 1 + gammaOff[1] * 0.6) * (1 + gainOff[1] * 0.5) + lift[1] * 0.25;
        bb = Math.pow(clamp01(bb), 1 + gammaOff[2] * 0.6) * (1 + gainOff[2] * 0.5) + lift[2] * 0.25;

        rr = curveR[byteValue(rr * 255)] / 255;
        gg = curveG[byteValue(gg * 255)] / 255;
        bb = curveB[byteValue(bb * 255)] / 255;

        bytes[offset] = byteValue(rr * 255);
        bytes[offset + 1] = byteValue(gg * 255);
        bytes[offset + 2] = byteValue(bb * 255);
        offset += 4;
      }
    }
  }

  /** 清晰度：3×3 邻域亮度的反锐化掩模，按行块局部计算。 */
  private applyClarityRows(bytes: Uint8Array, startRow: number, endRow: number): void {
    const width = this.width;
    const height = this.height;
    const start = Math.max(0, Math.floor(startRow));
    const end = Math.min(height, Math.floor(endRow));
    if (start >= end || width < 3) {
      return;
    }
    const from = Math.max(0, start - 1);
    const to = Math.min(height, end + 1);
    const rowBytes = width * 4;
    const temp = new Uint8Array((to - from) * rowBytes);
    temp.set(bytes.subarray(from * rowBytes, to * rowBytes));
    const amount = clampNumber(this.grade.clarity, 0, 100, 0) / 100 * 0.55;

    for (let y = start; y < end; y++) {
      for (let x = 0; x < width; x++) {
        const index = (y * width + x) * 4;
        const centerLuma = lumaOf(temp[index] / 255, temp[index + 1] / 255, temp[index + 2] / 255);
        let sum = 0;
        let count = 0;
        if (x > 0) {
          const i = index - 4;
          sum += lumaOf(temp[i] / 255, temp[i + 1] / 255, temp[i + 2] / 255);
          count++;
        }
        if (x < width - 1) {
          const i = index + 4;
          sum += lumaOf(temp[i] / 255, temp[i + 1] / 255, temp[i + 2] / 255);
          count++;
        }
        if (y > from) {
          const i = index - rowBytes;
          sum += lumaOf(temp[i] / 255, temp[i + 1] / 255, temp[i + 2] / 255);
          count++;
        }
        if (y < to - 1) {
          const i = index + rowBytes;
          sum += lumaOf(temp[i] / 255, temp[i + 1] / 255, temp[i + 2] / 255);
          count++;
        }
        if (count === 0) {
          continue;
        }
        const detail = (centerLuma - sum / count) * amount;
        bytes[index] = byteValue(bytes[index] + detail * 255);
        bytes[index + 1] = byteValue(bytes[index + 1] + detail * 255);
        bytes[index + 2] = byteValue(bytes[index + 2] + detail * 255);
      }
    }
  }

  private applyLocalRows(bytes: Uint8Array, startRow: number, endRow: number): void {
    const width = this.width;
    const height = this.height;
    const start = Math.max(0, Math.floor(startRow));
    const end = Math.min(height, Math.floor(endRow));
    for (let y = start; y < end; y++) {
      const ny = (y + 0.5) / height;
      for (let x = 0; x < width; x++) {
        const index = (y * width + x) * 4;
        let rr = bytes[index] / 255;
        let gg = bytes[index + 1] / 255;
        let bb = bytes[index + 2] / 255;
        const l = lumaOf(rr, gg, bb);
        const nx = (x + 0.5) / width;
        for (let m = 0; m < this.locals.length; m++) {
          const mask = this.locals[m];
          if (!mask.enabled || mask.strength <= 0) {
            continue;
          }
          const weight = this.maskWeight(mask, nx, ny, l, rr, gg, bb);
          if (weight <= 0.0001) {
            continue;
          }
          const amount = clamp01(mask.strength / 100) * weight;
          const expo = Math.pow(2, clampNumber(mask.exposure, -2, 2, 0) * amount);
          rr *= expo;
          gg *= expo;
          bb *= expo;
          const contrast = 1 + clampNumber(mask.contrast, -100, 100, 0) / 100 * amount;
          rr = (rr - 0.5) * contrast + 0.5;
          gg = (gg - 0.5) * contrast + 0.5;
          bb = (bb - 0.5) * contrast + 0.5;
          const sat = 1 + clampNumber(mask.saturation, -100, 100, 0) / 100 * amount;
          const l2 = lumaOf(rr, gg, bb);
          rr = l2 + (rr - l2) * sat;
          gg = l2 + (gg - l2) * sat;
          bb = l2 + (bb - l2) * sat;
          const temp = clampNumber(mask.temperature, -100, 100, 0) / 100 * amount;
          rr *= 1 + temp * 0.22;
          bb *= 1 - temp * 0.22;
        }
        bytes[index] = byteValue(rr * 255);
        bytes[index + 1] = byteValue(gg * 255);
        bytes[index + 2] = byteValue(bb * 255);
      }
    }
  }

  private maskWeight(mask: LocalMask, nx: number, ny: number, luma: number,
    r: number, g: number, b: number): number {
    const feather = clampNumber(mask.feather, 1, 100, 60) / 100;
    if (mask.kind === MaskKind.RADIAL) {
      const rx = Math.max(0.02, mask.radiusX);
      const ry = Math.max(0.02, mask.radiusY);
      const dx = (nx - mask.centerX) / rx;
      const dy = (ny - mask.centerY) / ry;
      const distance = Math.sqrt(dx * dx + dy * dy);
      if (distance <= 1 - feather) {
        return 1;
      }
      if (distance >= 1) {
        return 0;
      }
      return 1 - smoothstep(1 - feather, 1, distance);
    }
    if (mask.kind === MaskKind.LINEAR) {
      const rad = clampNumber(mask.angle, 0, 360, 0) * Math.PI / 180;
      const d = (nx - 0.5) * Math.cos(rad) + (ny - 0.5) * Math.sin(rad);
      const center = clampNumber(mask.position, 0, 100, 50) / 100 - 0.5;
      const half = Math.max(0.01, clampNumber(mask.width, 1, 100, 30) / 200);
      const t = (d - (center - half)) / (2 * half);
      return clamp01(t);
    }
    // 范围遮罩：亮度区间 + 目标颜色距离
    const minLuma = clampNumber(mask.lumaMin, 0, 100, 0) / 100;
    const maxLuma = clampNumber(mask.lumaMax, 0, 100, 100) / 100;
    const low = minLuma <= maxLuma ? minLuma : maxLuma;
    const high = minLuma <= maxLuma ? maxLuma : minLuma;
    let weight = 0;
    if (luma >= low && luma <= high) {
      weight = 1;
    } else if (luma < low) {
      weight = 1 - smoothstep(Math.max(0, low - 0.08), low, luma);
    } else {
      weight = 1 - smoothstep(high, Math.min(1, high + 0.08), luma);
    }
    if (weight <= 0) {
      return 0;
    }
    const tolerance = clampNumber(mask.colorTolerance, 0, 100, 25) / 100;
    if (tolerance > 0.001) {
      const dr = (r * 255 - mask.colorR) / 255;
      const dg = (g * 255 - mask.colorG) / 255;
      const db = (b * 255 - mask.colorB) / 255;
      const distance = Math.sqrt(dr * dr + dg * dg + db * db) / 1.732;
      if (distance > tolerance) {
        weight *= Math.max(0, 1 - (distance - tolerance) / 0.12);
      }
    }
    return weight * feather;
  }

  /** 人像美化：肤色启发式掩膜 + 邻域柔肤 + 提亮/暖肤。 */
  private applyBeautifyRows(bytes: Uint8Array, startRow: number, endRow: number): void {
    const width = this.width;
    const height = this.height;
    const start = Math.max(0, Math.floor(startRow));
    const end = Math.min(height, Math.floor(endRow));
    if (start >= end || width < 2) {
      return;
    }
    const rowBytes = width * 4;
    const from = Math.max(0, start - 1);
    const to = Math.min(height, end + 1);
    const temp = new Uint8Array((to - from) * rowBytes);
    temp.set(bytes.subarray(from * rowBytes, to * rowBytes));
    const smoothAmount = clampNumber(this.beautify.smooth, 0, 100, 0) / 100 * 0.6;
    const brighten = clampNumber(this.beautify.brighten, 0, 100, 0) / 100;
    const warm = clampNumber(this.beautify.warm, 0, 100, 0) / 100;

    for (let y = start; y < end; y++) {
      for (let x = 0; x < width; x++) {
        const index = (y * width + x) * 4;
        const rr = bytes[index] / 255;
        const gg = bytes[index + 1] / 255;
        const bb = bytes[index + 2] / 255;
        const skin = RenderContext.skinConfidence(rr * 255, gg * 255, bb * 255);
        if (skin <= 0) {
          continue;
        }
        let outR = rr;
        let outG = gg;
        let outB = bb;
        if (smoothAmount > 0.0001) {
          let sumR = 0;
          let sumG = 0;
          let sumB = 0;
          let count = 0;
          if (x > 0) {
            const i = index - 4;
            sumR += temp[i];
            sumG += temp[i + 1];
            sumB += temp[i + 2];
            count++;
          }
          if (x < width - 1) {
            const i = index + 4;
            sumR += temp[i];
            sumG += temp[i + 1];
            sumB += temp[i + 2];
            count++;
          }
          if (y > from) {
            const i = index - rowBytes;
            sumR += temp[i];
            sumG += temp[i + 1];
            sumB += temp[i + 2];
            count++;
          }
          if (y < to - 1) {
            const i = index + rowBytes;
            sumR += temp[i];
            sumG += temp[i + 1];
            sumB += temp[i + 2];
            count++;
          }
          if (count > 0) {
            const mix = smoothAmount * skin;
            outR = outR * (1 - mix) + (sumR / count / 255) * mix;
            outG = outG * (1 - mix) + (sumG / count / 255) * mix;
            outB = outB * (1 - mix) + (sumB / count / 255) * mix;
          }
        }
        const lift = brighten * 0.06 * skin;
        outR += lift + warm * 0.04 * skin;
        outG += lift * 0.9;
        outB += lift * 0.8 - warm * 0.03 * skin;
        bytes[index] = byteValue(outR * 255);
        bytes[index + 1] = byteValue(outG * 255);
        bytes[index + 2] = byteValue(outB * 255);
      }
    }
  }

  private static skinConfidence(r: number, g: number, b: number): number {
    const y = 0.299 * r + 0.587 * g + 0.114 * b;
    if (y < 40 || y > 245) {
      return 0;
    }
    const cb = 128 - 0.168736 * r - 0.331264 * g + 0.5 * b;
    const cr = 128 + 0.5 * r - 0.418688 * g - 0.081312 * b;
    if (cb < 77 || cb > 127 || cr < 133 || cr > 173) {
      return 0;
    }
    if (r <= g || r <= b) {
      return 0;
    }
    // 边缘柔化：偏离中心越远置信度越低
    const cbCenter = Math.abs(cb - 102) / 25;
    const crCenter = Math.abs(cr - 153) / 20;
    return clamp01(1 - Math.max(cbCenter, crCenter) * 0.5);
  }

  private applyFinishRows(bytes: Uint8Array, startRow: number, endRow: number): void {
    const width = this.width;
    const height = this.height;
    const start = Math.max(0, Math.floor(startRow));
    const end = Math.min(height, Math.floor(endRow));
    const vignette = clampNumber(this.grade.vignette, 0, 100, 0) / 100;
    const grain = clampNumber(this.grade.grain, 0, 100, 0) / 100;
    if (vignette <= 0.0001 && grain <= 0.0001) {
      return;
    }
    const maxRadius = Math.sqrt(0.5 * 0.5 + 0.5 * 0.5);
    for (let y = start; y < end; y++) {
      const ny = (y + 0.5) / height - 0.5;
      for (let x = 0; x < width; x++) {
        const index = (y * width + x) * 4;
        let rr = bytes[index] / 255;
        let gg = bytes[index + 1] / 255;
        let bb = bytes[index + 2] / 255;
        if (vignette > 0.0001) {
          const nx = (x + 0.5) / width - 0.5;
          const distance = Math.sqrt(nx * nx + ny * ny) / maxRadius;
          const factor = 1 - vignette * smoothstep(0.35, 1, distance) * 0.8;
          rr *= factor;
          gg *= factor;
          bb *= factor;
        }
        if (grain > 0.0001) {
          const hash = ((x * 73856093) ^ (y * 19349663) ^ this.seed) >>> 0;
          const noise = ((hash & 255) - 128) / 128 * grain * 0.06;
          rr += noise;
          gg += noise;
          bb += noise;
        }
        bytes[index] = byteValue(rr * 255);
        bytes[index + 1] = byteValue(gg * 255);
        bytes[index + 2] = byteValue(bb * 255);
      }
    }
  }
}
