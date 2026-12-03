import { common } from '@kit.AbilityKit';
import { fileIo, fileShare } from '@kit.CoreFileKit';
import { util } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';
import { describeError } from './Async';
import { Logger } from './Logger';

/**
 * 持久人物小类（与 Android FacePersonStore/FaceFeature 对齐）。
 *
 * HarmonyOS 不向应用暴露 MediaStore 的稳定数字 _ID，因此成员以媒体 URI 作为稳定标识；
 * 人物 id 仍为自增数字，重命名/改派不会改变。所有成员集合均为 URI 集合：
 * - mediaUris：媒体库自动/手动归属的照片；
 * - manualMediaUris：用户手动改派，后续扫描不能覆盖；
 * - excludedMediaUris：用户从该人物移出，后续匹配不能再加入；
 * - externalMediaUris：系统照片选择器加入、持久化 URI 权限的外部照片，扫描不清理。
 */

export const FACE_EMBEDDING_SIDE: number = 16;
export const FACE_EMBEDDING_SIZE: number = FACE_EMBEDDING_SIDE * FACE_EMBEDDING_SIDE;

const STORE_VERSION: number = 1;
const STORE_FILENAME: string = 'face_people.json';
const MAX_PERSONS: number = 100;
const MAX_REPRESENTATIVES: number = 12;
const MAX_MEDIA_URIS_PER_PERSON: number = 5000;
const MAX_EXCLUDED_URIS_PER_PERSON: number = 10000;
const MAX_EXTERNAL_URIS_PER_PERSON: number = 300;
const MAX_EXTERNAL_URI_LENGTH: number = 4096;
const MAX_ANALYZED_URIS: number = 60000;
const MAX_DETACHED_URIS: number = 20000;
const MAX_OBSERVATIONS: number = 50000;
const MAX_NAME_LENGTH: number = 40;
const MIN_FEATURE_QUALITY: number = 0.12;
const MIN_REP_QUALITY: number = 0.18;
const REP_DUPLICATE_DISTANCE: number = 0.06;
/** 自动合并重复人物组要求的高置信距离（与 Android FacePersonStore 对齐，比常规匹配更严格）。 */
const AUTO_MERGE_MAX_DISTANCE: number = 0.18;
const AUTO_MERGE_MAX_HASH_DISTANCE: number = 15;
const AUTO_MERGE_MAX_EMBEDDING_DISTANCE: number = 0.32;
// Harmony 成员以 URI 字符串存储，比 Android 数字 id 占用更大；上限放宽到 64MB。
const MAX_JSON_CHARS: number = 64 * 1024 * 1024;
const MAX_URI_LENGTH: number = 4096;

/** 单张人脸的轻量特征：8 字节 dHash + 256 字节光照归一化 embedding。 */
export interface FaceFeature {
  hash: Uint8Array;
  embedding: Uint8Array;
  quality: number;
  sizePx: number;
}

/** 一次扫描中检测到的一张人脸。 */
export interface ObservedFace {
  uri: string;
  feature: FaceFeature;
}

/** 持久人物快照。 */
export interface FacePerson {
  id: number;
  name: string;
  mediaUris: string[];
  manualMediaUris: string[];
  excludedMediaUris: string[];
  representatives: FaceFeature[];
  externalMediaUris: string[];
}

/** 增量扫描水位；Harmony 无数字媒体 id，用时间水位 + 已分析 URI 集合。 */
export interface FaceScanWatermark {
  addedAfterMs: number;
  modifiedAfterMs: number;
  completedAtMs: number;
}

export interface FacePersonSnapshot {
  persons: FacePerson[];
  watermark: FaceScanWatermark;
  fullScanCompleted: boolean;
  analyzedUris: string[];
  detachedUris: string[];
}

export interface FaceMergeResult {
  snapshot: FacePersonSnapshot;
  createdPersons: number;
  matchedFaces: number;
  ignoredFaces: number;
  /** 本次合并扫描结束后自动合并的高置信重复人物组数量。 */
  mergedPersons: number;
}

/** 人物照片总数（媒体成员 + 外部照片）。 */
export function facePersonPhotoCount(person: FacePerson): number {
  return person.mediaUris.length + person.externalMediaUris.length;
}

export function watermarkHasValue(watermark: FaceScanWatermark): boolean {
  return watermark.addedAfterMs > 0 || watermark.modifiedAfterMs > 0;
}

/**
 * 人脸匹配度量（与 Android FaceMatcher 完全一致）：
 * dHash 归一化 Hamming × 0.55 + embedding 归一化 RMS × 0.45；
 * 先做 dHash 硬门槛（>14 直接拒绝）与 embedding 硬门槛（>0.30 拒绝），
 * 综合距离 ≤0.18 才认为是同一人；在保守基础上适度放宽，减少同一人被拆组，
 * 同时仍由 FaceAnalyzer 的真人脸校验拒绝截图/贴纸。
 */
export class FaceMatcher {
  static readonly MAX_HASH_DISTANCE: number = 16;
  static readonly MAX_EMBEDDING_DISTANCE: number = 0.34;
  static readonly MAX_MATCH_DISTANCE: number = 0.21;
  static readonly HASH_WEIGHT: number = 0.55;
  static readonly EMBEDDING_WEIGHT: number = 0.45;

  static hammingDistance(a: Uint8Array, b: Uint8Array): number {
    if (a.length !== b.length || a.length === 0) {
      return 64;
    }
    let distance = 0;
    for (let i = 0; i < a.length; i++) {
      distance += FaceMatcher.popcount8(a[i] ^ b[i]);
    }
    return distance;
  }

  static normalizedHashDistance(a: Uint8Array, b: Uint8Array): number {
    return FaceMatcher.hammingDistance(a, b) / 64;
  }

  static embeddingDistance(first: Uint8Array, second: Uint8Array): number {
    if (first.length !== FACE_EMBEDDING_SIZE || second.length !== FACE_EMBEDDING_SIZE) {
      return 1;
    }
    let sum = 0;
    for (let i = 0; i < FACE_EMBEDDING_SIZE; i++) {
      const delta = first[i] - second[i];
      sum += delta * delta;
    }
    const rms = Math.sqrt(sum / FACE_EMBEDDING_SIZE);
    const normalized = rms / 255;
    return Math.min(1, Math.max(0, normalized));
  }

  static distance(first: FaceFeature, second: FaceFeature): number {
    return FaceMatcher.normalizedHashDistance(first.hash, second.hash) * FaceMatcher.HASH_WEIGHT +
      FaceMatcher.embeddingDistance(first.embedding, second.embedding) * FaceMatcher.EMBEDDING_WEIGHT;
  }

  static isAcceptableDistance(distance: number): boolean {
    return Number.isFinite(distance) && distance <= FaceMatcher.MAX_MATCH_DISTANCE;
  }

  static isSamePerson(first: FaceFeature, second: FaceFeature): boolean {
    if (FaceMatcher.hammingDistance(first.hash, second.hash) > FaceMatcher.MAX_HASH_DISTANCE) {
      return false;
    }
    if (FaceMatcher.embeddingDistance(first.embedding, second.embedding) >
      FaceMatcher.MAX_EMBEDDING_DISTANCE) {
      return false;
    }
    return FaceMatcher.isAcceptableDistance(FaceMatcher.distance(first, second));
  }

  private static popcount8(value: number): number {
    let v = value & 0xff;
    v = v - ((v >> 1) & 0x55);
    v = (v & 0x33) + ((v >> 2) & 0x33);
    return (v + (v >> 4)) & 0x0f;
  }
}

interface MutablePerson {
  id: number;
  name: string;
  mediaUris: Set<string>;
  manualMediaUris: Set<string>;
  excludedMediaUris: Set<string>;
  representatives: FaceFeature[];
  externalUris: Set<string>;
}

interface PersonMatch {
  person: MutablePerson;
  distance: number;
}

interface StoredFeature {
  hash: string;
  embedding: string;
  quality: number;
  sizePx: number;
}

interface StoredPerson {
  id: number;
  name: string;
  mediaUris: string[];
  manualMediaUris: string[];
  excludedMediaUris: string[];
  externalUris: string[];
  representatives: StoredFeature[];
}

interface StoredWatermark {
  addedAfterMs: number;
  modifiedAfterMs: number;
  completedAtMs: number;
}

interface StoredSnapshot {
  version: number;
  nextPersonId: number;
  fullScanCompleted: boolean;
  watermark: StoredWatermark;
  analyzedUris: string[];
  detachedUris: string[];
  persons: StoredPerson[];
}

function setToArray(source: Set<string>): string[] {
  const result: string[] = [];
  source.forEach((value: string) => {
    result.push(value);
  });
  return result;
}

function arrayToSet(source: string[], limit: number): Set<string> {
  const result: Set<string> = new Set<string>();
  if (!Array.isArray(source)) {
    return result;
  }
  for (let i = 0; i < source.length && result.size < limit; i++) {
    const value = source[i];
    if (typeof value === 'string' && value.length > 0 && value.length <= MAX_URI_LENGTH) {
      result.add(value);
    }
  }
  return result;
}

function retainExisting(target: Set<string>, allowed: Set<string>): void {
  const remove: string[] = [];
  target.forEach((value: string) => {
    if (!allowed.has(value)) {
      remove.push(value);
    }
  });
  for (let i = 0; i < remove.length; i++) {
    target.delete(remove[i]);
  }
}

function sanitizeName(raw: string): string | undefined {
  if (typeof raw !== 'string') {
    return undefined;
  }
  let cleaned = raw.replace(/\n/g, ' ').replace(/\r/g, ' ').trim();
  if (cleaned.length > MAX_NAME_LENGTH) {
    cleaned = cleaned.substring(0, MAX_NAME_LENGTH);
  }
  return cleaned.length > 0 ? cleaned : undefined;
}

function defaultNameForId(id: number): string {
  return `人物 ${id}`;
}

function isValidUri(uri: string): boolean {
  return typeof uri === 'string' && uri.length > 0 && uri.length <= MAX_URI_LENGTH;
}

function sanitizeExternalUris(raw: string[]): string[] {
  const seen: Set<string> = new Set<string>();
  const result: string[] = [];
  if (!Array.isArray(raw)) {
    return result;
  }
  for (let i = 0; i < raw.length && result.length < MAX_EXTERNAL_URIS_PER_PERSON; i++) {
    const uri = raw[i];
    if (!isValidUri(uri)) {
      continue;
    }
    const trimmed = uri.trim();
    if (seen.has(trimmed)) {
      continue;
    }
    seen.add(trimmed);
    result.push(trimmed);
  }
  return result;
}

/**
 * 人物库存储：JSON 原子写（临时文件 + rename），按文件路径共享单例，
 * 防止整理页与人物详情页互相覆盖。
 */
export class FacePersonStore {
  private static instances: Map<string, FacePersonStore> = new Map<string, FacePersonStore>();
  private static base64: util.Base64Helper = new util.Base64Helper();

  private readonly filePath: string;
  private loaded: boolean = false;
  private loading: Promise<void> | undefined = undefined;
  private nextPersonId: number = 1;
  private persons: MutablePerson[] = [];
  private watermark: FaceScanWatermark = { addedAfterMs: 0, modifiedAfterMs: 0, completedAtMs: 0 };
  private fullScanCompleted: boolean = false;
  private analyzedUris: Set<string> = new Set<string>();
  private detachedUris: Set<string> = new Set<string>();

  constructor(filePath: string) {
    this.filePath = filePath;
  }

  static forContext(context: common.UIAbilityContext): FacePersonStore {
    const path = `${context.filesDir}/${STORE_FILENAME}`;
    const existing = FacePersonStore.instances.get(path);
    if (existing !== undefined) {
      return existing;
    }
    const created = new FacePersonStore(path);
    FacePersonStore.instances.set(path, created);
    return created;
  }

  /**
   * 重新激活已持久化的外部照片 URI 权限。
   * persistPermission 让授权跨重启保留，但部分设备在进程重启后需要 activatePermission
   * 才会恢复访问；失败时只记录日志，已有归属记录不会被清理。
   */
  static async activateExternalUris(uris: string[]): Promise<void> {
    if (!Array.isArray(uris) || uris.length === 0) {
      return;
    }
    const validUris: string[] = [];
    const seen: Set<string> = new Set<string>();
    for (let i = 0; i < uris.length; i++) {
      const uri = uris[i];
      if (isValidUri(uri) && !seen.has(uri)) {
        seen.add(uri);
        validUris.push(uri);
      }
    }
    const chunkSize = 300;
    for (let start = 0; start < validUris.length; start += chunkSize) {
      const end = Math.min(validUris.length, start + chunkSize);
      const policies: fileShare.PolicyInfo[] = [];
      for (let i = start; i < end; i++) {
        policies.push({ uri: validUris[i], operationMode: fileShare.OperationMode.READ_MODE });
      }
      try {
        await fileShare.activatePermission(policies);
      } catch (err) {
        Logger.warn(`激活外部照片权限失败: ${describeError(err as Error)}`);
      }
    }
  }

  // ---------------- 读取 ----------------

  async snapshot(): Promise<FacePersonSnapshot> {
    await this.ensureLoaded();
    return this.buildSnapshot();
  }

  async allKnownUris(): Promise<Set<string>> {
    await this.ensureLoaded();
    const result: Set<string> = new Set<string>();
    for (let i = 0; i < this.persons.length; i++) {
      const person = this.persons[i];
      person.mediaUris.forEach((uri: string) => {
        result.add(uri);
      });
      person.manualMediaUris.forEach((uri: string) => {
        result.add(uri);
      });
      person.excludedMediaUris.forEach((uri: string) => {
        result.add(uri);
      });
    }
    this.detachedUris.forEach((uri: string) => {
      result.add(uri);
    });
    return result;
  }

  async analyzedUriSet(): Promise<Set<string>> {
    await this.ensureLoaded();
    return new Set<string>(setToArray(this.analyzedUris));
  }

  // ---------------- 扫描合并 ----------------

  /**
   * 合并一次扫描结果。
   *
   * @param observations 本次检测到的人脸（同一张照片可多张脸）
   * @param fullScan true=完整重扫：清空自动成员后按本次观测重建，保留名称/手动成员/外部照片
   * @param existingUris 扫描时仍存在的媒体 URI；传入后会清理已删除媒体的成员/改派记录
   * @param analyzedUris 本次分析的媒体 URI
   * @param replaceAnalyzed true=替换已分析集合（完整扫描），false=累加（增量）
   */
  async mergeScan(observations: ObservedFace[], fullScan: boolean,
    existingUris?: Set<string>, analyzedUris: string[] = [], replaceAnalyzed: boolean = false,
    observedMaxAddedMs: number = 0, observedMaxModifiedMs: number = 0,
    scanTimeMs: number = 0): Promise<FaceMergeResult> {
    await this.ensureLoaded();
    if (replaceAnalyzed) {
      this.analyzedUris = new Set<string>();
    }
    for (let i = 0; i < analyzedUris.length; i++) {
      if (isValidUri(analyzedUris[i])) {
        this.analyzedUris.add(analyzedUris[i]);
      }
    }
    this.trimAnalyzedUris();

    if (existingUris !== undefined) {
      this.pruneMissingMedia(existingUris);
    }
    if (fullScan) {
      // 完整重扫：清掉算法自动加入的成员，再由本次观测重建；手动成员与外部照片保留。
      for (let i = 0; i < this.persons.length; i++) {
        const person = this.persons[i];
        retainExisting(person.mediaUris, person.manualMediaUris);
      }
      this.fullScanCompleted = true;
    }

    // 手动指定的照片完全由用户控制，任何自动匹配都不能覆盖。
    const manualUris: Set<string> = new Set<string>();
    for (let i = 0; i < this.persons.length; i++) {
      this.persons[i].manualMediaUris.forEach((uri: string) => {
        manualUris.add(uri);
      });
    }

    let created = 0;
    let matched = 0;
    let ignored = 0;
    const limited = observations.length > MAX_OBSERVATIONS
      ? observations.slice(0, MAX_OBSERVATIONS)
      : observations;
    for (let i = 0; i < limited.length; i++) {
      const observation = limited[i];
      const uri = observation.uri;
      const feature = observation.feature;
      if (!isValidUri(uri)) {
        ignored++;
        continue;
      }
      if (existingUris !== undefined && !existingUris.has(uri)) {
        ignored++;
        continue;
      }
      if (!Number.isFinite(feature.quality) || feature.quality < MIN_FEATURE_QUALITY) {
        ignored++;
        continue;
      }
      if (manualUris.has(uri)) {
        ignored++;
        continue;
      }
      // 用户明确“移出人物”的照片保持未分组，不再自动创建新人或加入其他人物。
      if (this.detachedUris.has(uri)) {
        ignored++;
        continue;
      }
      const best = this.findBestPerson(uri, feature);
      if (best !== undefined) {
        const person = best.person;
        if (person.mediaUris.size < MAX_MEDIA_URIS_PER_PERSON || person.mediaUris.has(uri)) {
          person.mediaUris.add(uri);
          this.maybeAddRepresentative(person, feature);
          matched++;
        } else {
          ignored++;
        }
      } else if (this.persons.length < MAX_PERSONS) {
        const id = this.nextPersonId;
        this.nextPersonId++;
        const person: MutablePerson = {
          id: id,
          name: defaultNameForId(id),
          mediaUris: new Set<string>(),
          manualMediaUris: new Set<string>(),
          excludedMediaUris: new Set<string>(),
          representatives: [],
          externalUris: new Set<string>()
        };
        person.mediaUris.add(uri);
        person.representatives.push(feature);
        this.persons.push(person);
        created++;
      } else {
        ignored++;
      }
    }

    this.pruneEmptyPersons();
    // 阈值调整/历史扫描可能把同一人拆成多组；每次合并扫描结束时做一次高置信自动合并，
    // 保留名称、手动归属、排除集与外部照片（与 Android FacePersonStore 行为一致）。
    const mergedPersons = this.autoMergeDuplicatePersons();
    this.watermark = {
      addedAfterMs: Math.max(this.watermark.addedAfterMs, Math.max(0, observedMaxAddedMs)),
      modifiedAfterMs: Math.max(this.watermark.modifiedAfterMs, Math.max(0, observedMaxModifiedMs)),
      completedAtMs: scanTimeMs > 0 ? scanTimeMs : this.watermark.completedAtMs
    };
    const persisted = await this.persist();
    if (!persisted) {
      Logger.warn('写入人物库失败，内存结果保留但下次启动可能丢失');
    }
    const result: FaceMergeResult = {
      snapshot: this.buildSnapshot(),
      createdPersons: created,
      matchedFaces: matched,
      ignoredFaces: ignored,
      mergedPersons: mergedPersons
    };
    return result;
  }

  // ---------------- 手动调整 ----------------

  async rename(personId: number, newName: string): Promise<boolean> {
    await this.ensureLoaded();
    const person = this.findPerson(personId);
    if (person === undefined) {
      return false;
    }
    const safeName = sanitizeName(newName);
    if (safeName === undefined) {
      return false;
    }
    if (person.name === safeName) {
      return true;
    }
    const oldName = person.name;
    person.name = safeName;
    if (!(await this.persist())) {
      person.name = oldName;
      return false;
    }
    return true;
  }

  /** 把照片手动移动到另一个人物；原人物记录排除，目标记录手动归属。 */
  async moveMedia(uris: string[], fromPersonId: number, toPersonId: number): Promise<boolean> {
    await this.ensureLoaded();
    const ids = this.uniqueValidUris(uris, MAX_MEDIA_URIS_PER_PERSON);
    if (ids.length === 0) {
      return false;
    }
    const target = this.findPerson(toPersonId);
    if (target === undefined) {
      return false;
    }
    let source: MutablePerson | undefined = undefined;
    if (fromPersonId > 0) {
      source = this.findPerson(fromPersonId);
      if (source === undefined) {
        return false;
      }
    }
    if (source !== undefined && source.id !== target.id) {
      for (let i = 0; i < ids.length; i++) {
        source.mediaUris.delete(ids[i]);
        source.manualMediaUris.delete(ids[i]);
        this.addExcluded(source, ids[i]);
      }
    }
    for (let i = 0; i < ids.length; i++) {
      const uri = ids[i];
      if (target.mediaUris.size >= MAX_MEDIA_URIS_PER_PERSON && !target.mediaUris.has(uri)) {
        continue;
      }
      this.detachedUris.delete(uri);
      target.mediaUris.add(uri);
      target.manualMediaUris.add(uri);
      target.excludedMediaUris.delete(uri);
    }
    this.pruneEmptyPersons();
    return this.persist();
  }

  /** 把照片移出人物并记录排除，避免后续扫描自动加回。 */
  async removeMedia(uris: string[], personId: number): Promise<boolean> {
    await this.ensureLoaded();
    const person = this.findPerson(personId);
    if (person === undefined) {
      return false;
    }
    const ids = this.uniqueValidUris(uris, MAX_MEDIA_URIS_PER_PERSON);
    if (ids.length === 0) {
      return false;
    }
    for (let i = 0; i < ids.length; i++) {
      const uri = ids[i];
      person.mediaUris.delete(uri);
      person.manualMediaUris.delete(uri);
      this.addExcluded(person, uri);
      if (this.detachedUris.size < MAX_DETACHED_URIS || this.detachedUris.has(uri)) {
        this.detachedUris.add(uri);
      }
    }
    this.pruneEmptyPersons();
    return this.persist();
  }

  /** 新建人物并把照片/外部照片移入；新人物没有代表特征，后续自动匹配不会加入陌生人脸。 */
  async createPersonWithMedia(uris: string[], fromPersonId: number,
    name?: string, externalMediaUris: string[] = []): Promise<FacePerson | undefined> {
    await this.ensureLoaded();
    if (this.persons.length >= MAX_PERSONS) {
      return undefined;
    }
    const ids = this.uniqueValidUris(uris, MAX_MEDIA_URIS_PER_PERSON);
    const externalUris = sanitizeExternalUris(externalMediaUris);
    if (ids.length === 0 && externalUris.length === 0) {
      return undefined;
    }
    let source: MutablePerson | undefined = undefined;
    if (fromPersonId > 0) {
      source = this.findPerson(fromPersonId);
      if (source === undefined) {
        return undefined;
      }
    }
    const id = this.nextPersonId;
    this.nextPersonId++;
    let safeName = name === undefined ? undefined : sanitizeName(name);
    if (safeName === undefined) {
      safeName = defaultNameForId(id);
    }
    const created: MutablePerson = {
      id: id,
      name: safeName,
      mediaUris: new Set<string>(),
      manualMediaUris: new Set<string>(),
      excludedMediaUris: new Set<string>(),
      representatives: [],
      externalUris: new Set<string>()
    };
    for (let i = 0; i < ids.length; i++) {
      this.detachedUris.delete(ids[i]);
      created.mediaUris.add(ids[i]);
      created.manualMediaUris.add(ids[i]);
    }
    for (let i = 0; i < externalUris.length; i++) {
      // 同一张照片已经作为媒体库成员时，不再重复计入外部照片。
      if (!created.mediaUris.has(externalUris[i])) {
        created.externalUris.add(externalUris[i]);
      }
    }
    if (source !== undefined) {
      for (let i = 0; i < ids.length; i++) {
        source.mediaUris.delete(ids[i]);
        source.manualMediaUris.delete(ids[i]);
        this.addExcluded(source, ids[i]);
      }
    }
    // 外部照片同一时间只归属一个人物，避免多组重复。
    for (let i = 0; i < this.persons.length; i++) {
      for (let j = 0; j < externalUris.length; j++) {
        this.persons[i].externalUris.delete(externalUris[j]);
      }
    }
    this.persons.push(created);
    this.pruneEmptyPersons();
    if (!(await this.persist())) {
      return undefined;
    }
    return this.buildPerson(created);
  }

  async addExternalMedia(personId: number, uris: string[]): Promise<boolean> {
    await this.ensureLoaded();
    const target = this.findPerson(personId);
    if (target === undefined) {
      return false;
    }
    const safeUris = sanitizeExternalUris(uris);
    if (safeUris.length === 0) {
      return false;
    }
    for (let i = 0; i < this.persons.length; i++) {
      if (this.persons[i].id === target.id) {
        continue;
      }
      for (let j = 0; j < safeUris.length; j++) {
        this.persons[i].externalUris.delete(safeUris[j]);
      }
    }
    for (let i = 0; i < safeUris.length; i++) {
      if (target.mediaUris.has(safeUris[i])) {
        continue;
      }
      if (target.externalUris.size < MAX_EXTERNAL_URIS_PER_PERSON ||
        target.externalUris.has(safeUris[i])) {
        target.externalUris.add(safeUris[i]);
      }
    }
    return this.persist();
  }

  async moveExternalMedia(uris: string[], fromPersonId: number, toPersonId: number): Promise<boolean> {
    await this.ensureLoaded();
    const safeUris = sanitizeExternalUris(uris);
    if (safeUris.length === 0) {
      return false;
    }
    const target = this.findPerson(toPersonId);
    if (target === undefined) {
      return false;
    }
    if (fromPersonId > 0) {
      const source = this.findPerson(fromPersonId);
      if (source === undefined) {
        return false;
      }
      for (let i = 0; i < safeUris.length; i++) {
        source.externalUris.delete(safeUris[i]);
      }
    }
    for (let i = 0; i < this.persons.length; i++) {
      if (this.persons[i].id === target.id) {
        continue;
      }
      for (let j = 0; j < safeUris.length; j++) {
        this.persons[i].externalUris.delete(safeUris[j]);
      }
    }
    for (let i = 0; i < safeUris.length; i++) {
      if (target.mediaUris.has(safeUris[i])) {
        continue;
      }
      if (target.externalUris.size < MAX_EXTERNAL_URIS_PER_PERSON ||
        target.externalUris.has(safeUris[i])) {
        target.externalUris.add(safeUris[i]);
      }
    }
    this.pruneEmptyPersons();
    return this.persist();
  }

  async removeExternalMedia(uris: string[], personId: number): Promise<boolean> {
    await this.ensureLoaded();
    const person = this.findPerson(personId);
    if (person === undefined) {
      return false;
    }
    const safeUris = sanitizeExternalUris(uris);
    if (safeUris.length === 0) {
      return false;
    }
    for (let i = 0; i < safeUris.length; i++) {
      person.externalUris.delete(safeUris[i]);
    }
    this.pruneEmptyPersons();
    return this.persist();
  }

  // ---------------- 内部实现 ----------------

  private async ensureLoaded(): Promise<void> {
    if (this.loaded) {
      return;
    }
    if (this.loading !== undefined) {
      await this.loading;
      return;
    }
    this.loading = this.loadFromDisk();
    await this.loading;
    this.loaded = true;
    this.loading = undefined;
  }

  private async loadFromDisk(): Promise<void> {
    try {
      const stat = await fileIo.stat(this.filePath);
      if (stat.size <= 0 || stat.size > MAX_JSON_CHARS) {
        return;
      }
      const text = await fileIo.readText(this.filePath);
      const parsed = JSON.parse(text) as StoredSnapshot;
      if (parsed === null || parsed === undefined || parsed.version !== STORE_VERSION) {
        return;
      }
      this.fullScanCompleted = parsed.fullScanCompleted === true;
      if (parsed.watermark !== undefined && parsed.watermark !== null) {
        this.watermark = {
          addedAfterMs: this.safeNumber(parsed.watermark.addedAfterMs, 0),
          modifiedAfterMs: this.safeNumber(parsed.watermark.modifiedAfterMs, 0),
          completedAtMs: this.safeNumber(parsed.watermark.completedAtMs, 0)
        };
      }
      this.analyzedUris = arrayToSet(parsed.analyzedUris, MAX_ANALYZED_URIS);
      this.detachedUris = arrayToSet(parsed.detachedUris, MAX_DETACHED_URIS);
      let maxId = 0;
      if (Array.isArray(parsed.persons)) {
        const count = Math.min(parsed.persons.length, MAX_PERSONS);
        for (let i = 0; i < count; i++) {
          const person = this.parsePerson(parsed.persons[i]);
          if (person === undefined || this.findPerson(person.id) !== undefined) {
            continue;
          }
          this.persons.push(person);
          if (person.id > maxId) {
            maxId = person.id;
          }
        }
      }
      this.nextPersonId = Math.max(1, Math.max(this.safeNumber(parsed.nextPersonId, 1), maxId + 1));
    } catch (err) {
      // 文件损坏/被截断：保留空人物库，下一次写入覆盖为合法 JSON。
      this.persons = [];
      this.analyzedUris = new Set<string>();
      this.detachedUris = new Set<string>();
      this.watermark = { addedAfterMs: 0, modifiedAfterMs: 0, completedAtMs: 0 };
      this.fullScanCompleted = false;
      this.nextPersonId = 1;
    }
  }

  private parsePerson(raw: StoredPerson): MutablePerson | undefined {
    if (raw === undefined || raw === null) {
      return undefined;
    }
    const id = this.safeNumber(raw.id, -1);
    if (id <= 0) {
      return undefined;
    }
    const name = sanitizeName(raw.name) ?? defaultNameForId(id);
    const person: MutablePerson = {
      id: id,
      name: name,
      mediaUris: arrayToSet(raw.mediaUris, MAX_MEDIA_URIS_PER_PERSON),
      manualMediaUris: new Set<string>(),
      excludedMediaUris: arrayToSet(raw.excludedMediaUris, MAX_EXCLUDED_URIS_PER_PERSON),
      representatives: [],
      externalUris: arrayToSet(raw.externalUris, MAX_EXTERNAL_URIS_PER_PERSON)
    };
    const manual = arrayToSet(raw.manualMediaUris, MAX_MEDIA_URIS_PER_PERSON);
    manual.forEach((uri: string) => {
      if (person.mediaUris.has(uri)) {
        person.manualMediaUris.add(uri);
      }
    });
    if (Array.isArray(raw.representatives)) {
      const count = Math.min(raw.representatives.length, MAX_REPRESENTATIVES);
      for (let i = 0; i < count; i++) {
        const feature = this.parseFeature(raw.representatives[i]);
        if (feature !== undefined) {
          person.representatives.push(feature);
        }
      }
    }
    return person;
  }

  private parseFeature(raw: StoredFeature): FaceFeature | undefined {
    if (raw === undefined || raw === null || typeof raw.hash !== 'string' ||
      typeof raw.embedding !== 'string') {
      return undefined;
    }
    try {
      const hash = FacePersonStore.base64.decodeSync(raw.hash);
      const embedding = FacePersonStore.base64.decodeSync(raw.embedding);
      if (hash.length !== 8 || embedding.length !== FACE_EMBEDDING_SIZE) {
        return undefined;
      }
      const quality = this.safeNumber(raw.quality, 0);
      return {
        hash: hash,
        embedding: embedding,
        quality: Math.min(1, Math.max(0, quality)),
        sizePx: Math.max(0, Math.floor(this.safeNumber(raw.sizePx, 0)))
      };
    } catch (err) {
      return undefined;
    }
  }

  private findPerson(personId: number): MutablePerson | undefined {
    for (let i = 0; i < this.persons.length; i++) {
      if (this.persons[i].id === personId) {
        return this.persons[i];
      }
    }
    return undefined;
  }

  private findBestPerson(uri: string, feature: FaceFeature): PersonMatch | undefined {
    let best: MutablePerson | undefined = undefined;
    let bestDistance = Number.MAX_VALUE;
    for (let i = 0; i < this.persons.length; i++) {
      const person = this.persons[i];
      if (person.excludedMediaUris.has(uri)) {
        continue;
      }
      for (let r = 0; r < person.representatives.length; r++) {
        const representative = person.representatives[r];
        if (FaceMatcher.hammingDistance(representative.hash, feature.hash) >
          FaceMatcher.MAX_HASH_DISTANCE) {
          continue;
        }
        const distance = FaceMatcher.distance(representative, feature);
        if (distance < bestDistance) {
          bestDistance = distance;
          best = person;
        }
      }
    }
    if (best !== undefined && FaceMatcher.isAcceptableDistance(bestDistance)) {
      const match: PersonMatch = { person: best, distance: bestDistance };
      return match;
    }
    return undefined;
  }

  private maybeAddRepresentative(person: MutablePerson, feature: FaceFeature,
    minQuality: number = MIN_REP_QUALITY): void {
    if (feature.quality < minQuality) {
      return;
    }
    for (let i = 0; i < person.representatives.length; i++) {
      if (FaceMatcher.distance(person.representatives[i], feature) < REP_DUPLICATE_DISTANCE) {
        return;
      }
    }
    if (person.representatives.length < MAX_REPRESENTATIVES) {
      person.representatives.push(feature);
      return;
    }
    let worstIndex = -1;
    let worstQuality = Number.MAX_VALUE;
    for (let i = 0; i < person.representatives.length; i++) {
      if (person.representatives[i].quality < worstQuality) {
        worstQuality = person.representatives[i].quality;
        worstIndex = i;
      }
    }
    if (worstIndex >= 0 && feature.quality > worstQuality) {
      person.representatives[worstIndex] = feature;
    }
  }

  /**
   * 高置信自动合并重复人物组（与 Android FacePersonStore.autoMergeDuplicatePersonsLocked 对齐）。
   *
   * 触发条件（全部满足才合并）：
   * - 两组都有人脸代表特征（手动新建、没有代表特征的人物不自动合并）；
   * - 至少一对代表特征距离 <= AUTO_MERGE_MAX_DISTANCE，且 dHash/embedding 均通过更严格的硬门槛；
   * - 一组明确排除的照片不在另一组成员中（尊重用户“移出人物”操作）；
   * - 同一张照片没有被两组同时手动指定；
   * - 两组都已重命名且名称不同时不合并（无法同时保留两个自定义名称）；
   * - 合并后的成员/排除集/外部照片不超过持久化上限。
   *
   * 合并时保留目标人物的名称（优先自定义名称，其次较小 id），成员、手动归属、
   * 排除集与外部照片取并集，代表特征合并去重。返回成功合并的组数。
   */
  private autoMergeDuplicatePersons(): number {
    if (this.persons.length < 2) {
      return 0;
    }
    let merged = 0;
    let changed = true;
    while (changed) {
      changed = false;
      const ordered = this.persons.slice(0);
      ordered.sort((a: MutablePerson, b: MutablePerson): number => a.id - b.id);
      for (let i = 0; i < ordered.length && !changed; i++) {
        const first = ordered[i];
        if (this.persons.indexOf(first) < 0) {
          continue;
        }
        for (let j = i + 1; j < ordered.length; j++) {
          const second = ordered[j];
          if (this.persons.indexOf(second) < 0) {
            continue;
          }
          const target = this.autoMergeTarget(first, second);
          if (target === undefined) {
            continue;
          }
          const source = target === first ? second : first;
          this.mergePerson(target, source);
          const sourceIndex = this.persons.indexOf(source);
          if (sourceIndex >= 0) {
            this.persons.splice(sourceIndex, 1);
          }
          merged++;
          changed = true;
          break;
        }
      }
    }
    return merged;
  }

  /** 判断两组是否满足高置信合并条件；满足时返回应保留的目标人物。 */
  private autoMergeTarget(first: MutablePerson, second: MutablePerson): MutablePerson | undefined {
    if (first.representatives.length === 0 || second.representatives.length === 0) {
      return undefined;
    }
    if (!this.hasHighConfidenceMatch(first, second)) {
      return undefined;
    }
    if (this.hasMergeConflict(first, second)) {
      return undefined;
    }
    if (FacePersonStore.unionSize(first.mediaUris, second.mediaUris) > MAX_MEDIA_URIS_PER_PERSON) {
      return undefined;
    }
    if (FacePersonStore.unionSize(first.excludedMediaUris, second.excludedMediaUris) >
      MAX_EXCLUDED_URIS_PER_PERSON) {
      return undefined;
    }
    const unionExternal = FacePersonStore.unionSize(first.externalUris, second.externalUris);
    if (unionExternal > MAX_EXTERNAL_URIS_PER_PERSON) {
      return undefined;
    }

    const firstCustom = first.name !== defaultNameForId(first.id);
    const secondCustom = second.name !== defaultNameForId(second.id);
    if (firstCustom && secondCustom && first.name !== second.name) {
      return undefined;
    }
    if (firstCustom) {
      return first;
    }
    if (secondCustom) {
      return second;
    }
    return first.id <= second.id ? first : second;
  }

  /**
   * 排除/手动归属冲突时不合并：
   * - A 明确移出的照片属于 B，或 B 明确移出的照片属于 A；
   * - 同一张照片被两组同时手动指定（数据异常时保守跳过）。
   */
  private hasMergeConflict(first: MutablePerson, second: MutablePerson): boolean {
    let conflict = false;
    first.excludedMediaUris.forEach((uri: string) => {
      if (second.mediaUris.has(uri)) {
        conflict = true;
      }
    });
    if (conflict) {
      return true;
    }
    second.excludedMediaUris.forEach((uri: string) => {
      if (first.mediaUris.has(uri)) {
        conflict = true;
      }
    });
    if (conflict) {
      return true;
    }
    first.manualMediaUris.forEach((uri: string) => {
      if (second.manualMediaUris.has(uri)) {
        conflict = true;
      }
    });
    return conflict;
  }

  private hasHighConfidenceMatch(first: MutablePerson, second: MutablePerson): boolean {
    for (let a = 0; a < first.representatives.length; a++) {
      const left = first.representatives[a];
      for (let b = 0; b < second.representatives.length; b++) {
        const right = second.representatives[b];
        if (FaceMatcher.hammingDistance(left.hash, right.hash) > AUTO_MERGE_MAX_HASH_DISTANCE) {
          continue;
        }
        if (FaceMatcher.embeddingDistance(left.embedding, right.embedding) >
          AUTO_MERGE_MAX_EMBEDDING_DISTANCE) {
          continue;
        }
        if (FaceMatcher.distance(left, right) <= AUTO_MERGE_MAX_DISTANCE) {
          return true;
        }
      }
    }
    return false;
  }

  private mergePerson(target: MutablePerson, source: MutablePerson): void {
    source.mediaUris.forEach((uri: string) => {
      target.mediaUris.add(uri);
    });
    source.manualMediaUris.forEach((uri: string) => {
      target.manualMediaUris.add(uri);
    });
    source.excludedMediaUris.forEach((uri: string) => {
      target.excludedMediaUris.add(uri);
    });
    source.externalUris.forEach((uri: string) => {
      if (target.externalUris.size < MAX_EXTERNAL_URIS_PER_PERSON ||
        target.externalUris.has(uri)) {
        target.externalUris.add(uri);
      }
    });
    // 代表特征全部尝试并入；低质量代表也保留，避免合并后丢失唯一可匹配特征。
    for (let i = 0; i < source.representatives.length; i++) {
      this.maybeAddRepresentative(target, source.representatives[i], 0);
    }
  }

  private static unionSize(first: Set<string>, second: Set<string>): number {
    const union: Set<string> = new Set<string>();
    first.forEach((value: string) => {
      union.add(value);
    });
    second.forEach((value: string) => {
      union.add(value);
    });
    return union.size;
  }

  private addExcluded(person: MutablePerson, uri: string): void {
    if (person.excludedMediaUris.size < MAX_EXCLUDED_URIS_PER_PERSON ||
      person.excludedMediaUris.has(uri)) {
      person.excludedMediaUris.add(uri);
    }
  }

  private pruneMissingMedia(existingUris: Set<string>): void {
    for (let i = 0; i < this.persons.length; i++) {
      const person = this.persons[i];
      retainExisting(person.mediaUris, existingUris);
      retainExisting(person.manualMediaUris, existingUris);
      retainExisting(person.excludedMediaUris, existingUris);
      // 手动记录必须仍是该人物成员，避免损坏 JSON 造成“幽灵手动项”。
      retainExisting(person.manualMediaUris, person.mediaUris);
    }
    retainExisting(this.detachedUris, existingUris);
    this.pruneEmptyPersons();
  }

  private pruneEmptyPersons(): void {
    const kept: MutablePerson[] = [];
    for (let i = 0; i < this.persons.length; i++) {
      const person = this.persons[i];
      if (person.mediaUris.size > 0 || person.externalUris.size > 0) {
        kept.push(person);
      }
    }
    this.persons = kept;
  }

  private trimAnalyzedUris(): void {
    if (this.analyzedUris.size <= MAX_ANALYZED_URIS) {
      return;
    }
    const all = setToArray(this.analyzedUris);
    const kept = all.slice(all.length - MAX_ANALYZED_URIS);
    this.analyzedUris = new Set<string>(kept);
  }

  private uniqueValidUris(uris: string[], limit: number): string[] {
    const result: string[] = [];
    const seen: Set<string> = new Set<string>();
    if (!Array.isArray(uris)) {
      return result;
    }
    for (let i = 0; i < uris.length && result.length < limit; i++) {
      const uri = uris[i];
      if (isValidUri(uri) && !seen.has(uri)) {
        seen.add(uri);
        result.push(uri);
      }
    }
    return result;
  }

  private buildSnapshot(): FacePersonSnapshot {
    const persons: FacePerson[] = [];
    const sorted = this.persons.slice(0);
    sorted.sort((a: MutablePerson, b: MutablePerson): number => a.id - b.id);
    for (let i = 0; i < sorted.length; i++) {
      persons.push(this.buildPerson(sorted[i]));
    }
    const snapshot: FacePersonSnapshot = {
      persons: persons,
      watermark: {
        addedAfterMs: this.watermark.addedAfterMs,
        modifiedAfterMs: this.watermark.modifiedAfterMs,
        completedAtMs: this.watermark.completedAtMs
      },
      fullScanCompleted: this.fullScanCompleted,
      analyzedUris: setToArray(this.analyzedUris),
      detachedUris: setToArray(this.detachedUris)
    };
    return snapshot;
  }

  private buildPerson(person: MutablePerson): FacePerson {
    const result: FacePerson = {
      id: person.id,
      name: person.name,
      mediaUris: setToArray(person.mediaUris),
      manualMediaUris: setToArray(person.manualMediaUris),
      excludedMediaUris: setToArray(person.excludedMediaUris),
      representatives: person.representatives.slice(0),
      externalMediaUris: setToArray(person.externalUris)
    };
    return result;
  }

  private serialize(): StoredSnapshot {
    const persons: StoredPerson[] = [];
    const sorted = this.persons.slice(0);
    sorted.sort((a: MutablePerson, b: MutablePerson): number => a.id - b.id);
    for (let i = 0; i < sorted.length; i++) {
      const person = sorted[i];
      const features: StoredFeature[] = [];
      for (let f = 0; f < person.representatives.length; f++) {
        const feature = person.representatives[f];
        features.push({
          hash: FacePersonStore.base64.encodeToStringSync(feature.hash),
          embedding: FacePersonStore.base64.encodeToStringSync(feature.embedding),
          quality: feature.quality,
          sizePx: feature.sizePx
        });
      }
      persons.push({
        id: person.id,
        name: person.name,
        mediaUris: setToArray(person.mediaUris),
        manualMediaUris: setToArray(person.manualMediaUris),
        excludedMediaUris: setToArray(person.excludedMediaUris),
        externalUris: setToArray(person.externalUris),
        representatives: features
      });
    }
    const stored: StoredSnapshot = {
      version: STORE_VERSION,
      nextPersonId: this.nextPersonId,
      fullScanCompleted: this.fullScanCompleted,
      watermark: {
        addedAfterMs: this.watermark.addedAfterMs,
        modifiedAfterMs: this.watermark.modifiedAfterMs,
        completedAtMs: this.watermark.completedAtMs
      },
      analyzedUris: setToArray(this.analyzedUris),
      detachedUris: setToArray(this.detachedUris),
      persons: persons
    };
    return stored;
  }

  private async persist(): Promise<boolean> {
    const tempPath = `${this.filePath}.tmp`;
    try {
      const text = JSON.stringify(this.serialize());
      if (!text || text.length > MAX_JSON_CHARS) {
        Logger.warn('人物库序列化过大，跳过写入');
        return false;
      }
      const file = await fileIo.open(
        tempPath,
        fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE | fileIo.OpenMode.TRUNC
      );
      try {
        await fileIo.write(file.fd, text);
      } finally {
        try {
          await fileIo.close(file);
        } catch (err) {
          // 已关闭
        }
      }
      try {
        await fileIo.unlink(this.filePath);
      } catch (err) {
        // 首次写入没有旧文件
      }
      await fileIo.rename(tempPath, this.filePath);
      return true;
    } catch (err) {
      const e = err as BusinessError;
      Logger.warn(`写入人物库失败: ${describeError(e)}`);
      try {
        await fileIo.unlink(tempPath);
      } catch (cleanupErr) {
        // 临时文件可能不存在
      }
      return false;
    }
  }

  private safeNumber(value: number, fallback: number): number {
    return typeof value === 'number' && Number.isFinite(value) ? value : fallback;
  }
}
