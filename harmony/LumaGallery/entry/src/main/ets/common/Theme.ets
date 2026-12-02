import { common } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { BusinessError } from '@kit.BasicServicesKit';
import { Logger } from './Logger';
import { Settings } from './Settings';

/**
 * 主题与语义色令牌（五主题 + 六强调色）。
 *
 * 迁移说明：旧版 Theme 是静态深色常量；这里保留同名静态字段以兼容既有页面，
 * 但值由 ThemeService 在启动/切换主题时统一刷新。页面通过 @StorageProp('themeVersion')
 * 观察 themeVersion 变化触发重绘，从而实现“切换即时生效、不重建页面”。
 */
export const THEME_MODE_SYSTEM: string = 'system';
export const THEME_MODE_DARK: string = 'dark';
export const THEME_MODE_LIGHT: string = 'light';
export const THEME_MODE_AMOLED: string = 'amoled';
export const THEME_MODE_WARM_PAPER: string = 'warm-paper';

export interface ThemeModeOption {
  id: string;
  name: string;
  subtitle: string;
}

export const THEME_MODE_OPTIONS: ThemeModeOption[] = [
  { id: THEME_MODE_SYSTEM, name: '跟随系统', subtitle: '随系统深色/浅色切换' },
  { id: THEME_MODE_DARK, name: '深色', subtitle: '石墨深色' },
  { id: THEME_MODE_LIGHT, name: '浅色', subtitle: '明亮界面' },
  { id: THEME_MODE_AMOLED, name: 'AMOLED 纯黑', subtitle: '纯黑省电' },
  { id: THEME_MODE_WARM_PAPER, name: '暖纸', subtitle: '米白纸感' }
];

export interface AccentOption {
  id: string;
  name: string;
  dark: string;
  light: string;
  onDark: string;
  onLight: string;
}

export const ACCENT_OPTIONS: AccentOption[] = [
  { id: 'cyan', name: '流光青', dark: '#22D3EE', light: '#0E7490', onDark: '#04191E', onLight: '#FFFFFF' },
  { id: 'violet', name: '星云紫', dark: '#A78BFA', light: '#6D28D9', onDark: '#160B33', onLight: '#FFFFFF' },
  { id: 'amber', name: '琥珀', dark: '#FBBF24', light: '#B45309', onDark: '#241500', onLight: '#FFFFFF' },
  { id: 'emerald', name: '翡翠', dark: '#34D399', light: '#047857', onDark: '#03231A', onLight: '#FFFFFF' },
  { id: 'sky', name: '天穹蓝', dark: '#38BDF8', light: '#0369A1', onDark: '#031C2B', onLight: '#FFFFFF' },
  { id: 'rose', name: '玫瑰', dark: '#FB7185', light: '#BE123C', onDark: '#2B0710', onLight: '#FFFFFF' }
];

export interface ThemePalette {
  bg: string;
  bgDeep: string;
  surface: string;
  surfaceHigh: string;
  outline: string;
  outlineStrong: string;
  textPrimary: string;
  textSecondary: string;
  textDisabled: string;
  accent: string;
  onAccent: string;
  accentContainer: string;
  accentSecondary: string;
  error: string;
  warning: string;
  success: string;
  record: string;
  scrim: string;
  skeleton: string;
  focusRing: string;
  dark: boolean;
}

function accentById(id: string): AccentOption {
  for (let i = 0; i < ACCENT_OPTIONS.length; i++) {
    if (ACCENT_OPTIONS[i].id === id) {
      return ACCENT_OPTIONS[i];
    }
  }
  return ACCENT_OPTIONS[0];
}

function hexChannel(hex: string, offset: number): number {
  const value = parseInt(hex.substring(offset, offset + 2), 16);
  return Number.isFinite(value) ? value : 0;
}

function channelHex(value: number): string {
  const clamped = Math.max(0, Math.min(255, Math.round(value)));
  const text = clamped.toString(16);
  return text.length === 1 ? `0${text}` : text;
}

/**
 * 强调色 14% 叠加到 surface 上生成 accentContainer（规范 2.2）。
 * 用程序混合而不是四套固定青色，确保切换强调色后选中底同步变化。
 */
function mixAccentContainer(surface: string, accent: string): string {
  const alpha: number = 0.14;
  const r = hexChannel(surface, 1) * (1 - alpha) + hexChannel(accent, 1) * alpha;
  const g = hexChannel(surface, 3) * (1 - alpha) + hexChannel(accent, 3) * alpha;
  const b = hexChannel(surface, 5) * (1 - alpha) + hexChannel(accent, 5) * alpha;
  return `#${channelHex(r)}${channelHex(g)}${channelHex(b)}`;
}

/** 根据主题模式、强调色与系统明暗生成完整语义色板。 */
export function buildPalette(mode: string, accentId: string, systemDark: boolean): ThemePalette {
  let dark = true;
  let amoled = false;
  let warm = false;
  if (mode === THEME_MODE_LIGHT) {
    dark = false;
  } else if (mode === THEME_MODE_WARM_PAPER) {
    dark = false;
    warm = true;
  } else if (mode === THEME_MODE_AMOLED) {
    dark = true;
    amoled = true;
  } else if (mode === THEME_MODE_SYSTEM) {
    dark = systemDark;
  }
  const accent = accentById(accentId);
  const accentColor = dark ? accent.dark : accent.light;
  const onAccent = dark ? accent.onDark : accent.onLight;

  if (warm) {
    return {
      bg: '#F3EBDD', bgDeep: '#EDE3D2', surface: '#FBF5E9', surfaceHigh: '#EDE2CF',
      outline: '#D9C8AD', outlineStrong: '#C2AE90', textPrimary: '#2B241A',
      textSecondary: '#665845', textDisabled: '#978873', accent: accentColor, onAccent: onAccent,
      accentContainer: mixAccentContainer('#FBF5E9', accentColor), accentSecondary: '#7C3AED',
      error: '#B91C1C',
      warning: '#92400E', success: '#047857', record: '#BE123C', scrim: '#66000000',
      skeleton: '#E9DFCE', focusRing: accentColor, dark: false
    };
  }
  if (!dark) {
    return {
      bg: '#F5F7FB', bgDeep: '#E9EDF4', surface: '#FFFFFF', surfaceHigh: '#EDF1F7',
      outline: '#D8DEE9', outlineStrong: '#B8C2D1', textPrimary: '#11151C',
      textSecondary: '#556070', textDisabled: '#8C96A5', accent: accentColor, onAccent: onAccent,
      accentContainer: mixAccentContainer('#FFFFFF', accentColor), accentSecondary: '#7E22CE',
      error: '#B91C1C',
      warning: '#B45309', success: '#047857', record: '#E11D48', scrim: '#66000000',
      skeleton: '#E7ECF3', focusRing: accentColor, dark: false
    };
  }
  if (amoled) {
    return {
      bg: '#000000', bgDeep: '#000000', surface: '#07090C', surfaceHigh: '#0F1217',
      outline: '#1C212A', outlineStrong: '#2A303A', textPrimary: '#F5F7FA',
      textSecondary: '#A8B0BF', textDisabled: '#59616D', accent: accentColor, onAccent: onAccent,
      accentContainer: mixAccentContainer('#07090C', accentColor), accentSecondary: '#A855F7',
      error: '#FF7A7A',
      warning: '#FBBF24', success: '#34D399', record: '#F43F5E', scrim: '#CC000000',
      skeleton: '#101318', focusRing: accentColor, dark: true
    };
  }
  return {
    bg: '#0F1115', bgDeep: '#08090C', surface: '#171A21', surfaceHigh: '#1F2430',
    outline: '#2A3140', outlineStrong: '#3A4354', textPrimary: '#F4F6FB',
    textSecondary: '#A7B0C0', textDisabled: '#5E6675', accent: accentColor, onAccent: onAccent,
    accentContainer: mixAccentContainer('#171A21', accentColor), accentSecondary: '#A855F7',
    error: '#FF6B6B',
    warning: '#FBBF24', success: '#34D399', record: '#F43F5E', scrim: '#B3000000',
    skeleton: '#232936', focusRing: accentColor, dark: true
  };
}

/**
 * 兼容层：既有页面读取 Theme.BG 等静态字段。
 * 注意：静态字段不是唯一数据源，ThemeService.apply() 会刷新它们；新代码可读 ThemeService.palette()。
 */
export class Theme {
  static BG: string = '#0F1115';
  static BG_DEEP: string = '#08090C';
  static SURFACE: string = '#171A21';
  static SURFACE_HIGH: string = '#1F2430';
  static BORDER: string = '#2A3140';
  static BORDER_STRONG: string = '#3A4354';
  static TEXT: string = '#F4F6FB';
  static TEXT_SECONDARY: string = '#A7B0C0';
  static TEXT_MUTED: string = '#5E6675';
  static ACCENT_CYAN: string = '#22D3EE';
  static ACCENT_PURPLE: string = '#A855F7';
  static ON_ACCENT: string = '#04191E';
  static ACCENT_CONTAINER: string = '#12343A';
  static DANGER: string = '#FF6B6B';
  static SUCCESS: string = '#34D399';
  static WARNING: string = '#FBBF24';
  static RECORD: string = '#F43F5E';
  static OVERLAY: string = '#B3000000';
  static SKELETON: string = '#232936';
  static FOCUS_RING: string = '#22D3EE';
  static RADIUS_CARD: number = 16;
  static RADIUS_SMALL: number = 10;
  static PAGE_PADDING: number = 16;

  static applyPalette(palette: ThemePalette): void {
    Theme.BG = palette.bg;
    Theme.BG_DEEP = palette.bgDeep;
    Theme.SURFACE = palette.surface;
    Theme.SURFACE_HIGH = palette.surfaceHigh;
    Theme.BORDER = palette.outline;
    Theme.BORDER_STRONG = palette.outlineStrong;
    Theme.TEXT = palette.textPrimary;
    Theme.TEXT_SECONDARY = palette.textSecondary;
    Theme.TEXT_MUTED = palette.textDisabled;
    Theme.ACCENT_CYAN = palette.accent;
    Theme.ACCENT_PURPLE = palette.accentSecondary;
    Theme.ON_ACCENT = palette.onAccent;
    Theme.ACCENT_CONTAINER = palette.accentContainer;
    Theme.DANGER = palette.error;
    Theme.SUCCESS = palette.success;
    Theme.WARNING = palette.warning;
    Theme.RECORD = palette.record;
    Theme.OVERLAY = palette.scrim;
    Theme.SKELETON = palette.skeleton;
    Theme.FOCUS_RING = palette.focusRing;
  }
}

/** 主题服务：读取/保存设置并刷新静态令牌 + themeVersion。 */
export class ThemeService {
  private static systemDark: boolean = true;
  private static current: ThemePalette = buildPalette(THEME_MODE_DARK, 'cyan', true);
  private static version: number = 0;

  static init(systemDark: boolean): void {
    ThemeService.systemDark = systemDark;
    ThemeService.apply();
  }

  static setSystemDark(dark: boolean): void {
    if (ThemeService.systemDark === dark) {
      return;
    }
    ThemeService.systemDark = dark;
    if (Settings.getThemeMode() === THEME_MODE_SYSTEM) {
      ThemeService.apply();
    }
  }

  static apply(): void {
    const mode = Settings.getThemeMode();
    const accent = Settings.getAccentId();
    ThemeService.current = buildPalette(mode, accent, ThemeService.systemDark);
    Theme.applyPalette(ThemeService.current);
    ThemeService.version++;
    try {
      AppStorage.setOrCreate<number>('themeVersion', ThemeService.version);
    } catch (err) {
      // AppStorage 在纯逻辑环境可能不可用，忽略
    }
  }

  static palette(): ThemePalette {
    return ThemeService.current;
  }

  static isDark(): boolean {
    return ThemeService.current.dark;
  }

  static currentMode(): string {
    return Settings.getThemeMode();
  }

  static currentAccent(): string {
    return Settings.getAccentId();
  }

  static setMode(mode: string): void {
    let valid = mode === THEME_MODE_SYSTEM;
    for (let i = 0; i < THEME_MODE_OPTIONS.length; i++) {
      if (THEME_MODE_OPTIONS[i].id === mode) {
        valid = true;
      }
    }
    if (!valid) {
      return;
    }
    Settings.setThemeMode(mode);
    ThemeService.apply();
  }

  static setAccent(id: string): void {
    for (let i = 0; i < ACCENT_OPTIONS.length; i++) {
      if (ACCENT_OPTIONS[i].id === id) {
        Settings.setAccentId(id);
        ThemeService.apply();
        return;
      }
    }
  }

  static accentName(id: string): string {
    return accentById(id).name;
  }

  static modeName(id: string): string {
    for (let i = 0; i < THEME_MODE_OPTIONS.length; i++) {
      if (THEME_MODE_OPTIONS[i].id === id) {
        return THEME_MODE_OPTIONS[i].name;
      }
    }
    return id;
  }

  /** 同步窗口背景与状态栏图标明暗；失败不影响主题令牌。 */
  static applyWindow(context: common.UIAbilityContext): void {
    try {
      window.getLastWindow(context).then((win: window.Window) => {
        try {
          win.setWindowBackgroundColor(ThemeService.current.bg);
        } catch (err) {
          // 窗口背景同步失败可忽略
        }
        try {
          const props: window.SystemBarProperties = {
            statusBarContentColor: ThemeService.current.dark ? '#FFFFFF' : '#000000',
            navigationBarContentColor: ThemeService.current.dark ? '#FFFFFF' : '#000000'
          };
          win.setWindowSystemBarProperties(props).catch((err: BusinessError) => {
            // 部分设备不支持动态状态栏
          });
        } catch (err) {
          // 忽略不支持的设备
        }
      }).catch((err: BusinessError) => {
        Logger.warn('获取窗口失败，主题窗口同步跳过');
      });
    } catch (err) {
      Logger.warn('主题窗口同步异常');
    }
  }
}
