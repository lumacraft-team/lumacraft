using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LumaCraft.Studio.Themes;
using Microsoft.Win32;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 主题应用服务（骨架实现）：
/// - 12 套语义色板来自 <see cref="ThemePalettes"/>；“跟随系统”按注册表 AppsUseLightTheme 解析；
/// - 新壳层全部使用 DynamicResource Token.*，切换主题即时生效；
/// - 同时尽力原地更新旧版 Colors.xaml 的画笔（未冻结时），让既有控件也能跟随；
/// - 不重建视图树、不改动图像处理结果。
/// 已知限制：旧页面中大量 StaticResource 画笔在不重启时可能保持旧色，
/// 本次骨架先保证新壳层/页面动态换肤，后续再逐页迁移到 Token。
/// </summary>
public static class ThemeService
{
    private const string TokenPrefix = "Token.";

    private static readonly Dictionary<string, Brush> ThemeBrushes = new(StringComparer.Ordinal);
    private static ResourceDictionary? _themeDictionary;
    private static bool _initialized;

    private static string _backgroundPath = string.Empty;
    private static double _backgroundDim = 0.40;
    private static double _backgroundBlur;
    private static string? _backgroundImageCacheKey;
    private static ImageSource? _backgroundImageCache;
    private static DispatcherTimer? _backgroundRefreshTimer;

    /// <summary>当前选择的主题 ID（可能是 system）。</summary>
    public static string CurrentThemeId { get; private set; } = ThemePalettes.DefaultThemeId;

    /// <summary>实际应用的主题 ID（system 解析后的 dark/light）。</summary>
    public static string ResolvedThemeId { get; private set; } = ThemePalettes.DefaultThemeId;

    public static bool IsLight { get; private set; }

    public static IReadOnlyList<ThemePalette> Presets => ThemePalettes.All;

    /// <summary>主题切换完成（供状态栏/设置页提示）。</summary>
    public static event Action<ThemePalette>? ThemeChanged;

    /// <summary>
    /// 设置/清除自定义背景。背景图会以窗口画刷形式覆盖所有 Window；
    /// 设置非空时表面 Token 自动带透明度，让图片贯穿壳层、面板与卡片。
    /// 模糊参数变化会做 180ms 防抖，避免拖动滑块时重复重绘。
    /// </summary>
    public static void ConfigureBackground(string? imagePath, double dim, double blur)
    {
        string nextPath = string.IsNullOrWhiteSpace(imagePath) ? string.Empty : imagePath.Trim();
        double nextDim = double.IsFinite(dim) ? Math.Clamp(dim, 0, 0.85) : 0.40;
        double nextBlur = double.IsFinite(blur) ? Math.Clamp(blur, 0, 40) : 0;

        bool pathChanged = !string.Equals(_backgroundPath, nextPath, StringComparison.OrdinalIgnoreCase);
        bool blurChanged = Math.Abs(_backgroundBlur - nextBlur) > 0.01;

        _backgroundPath = nextPath;
        _backgroundDim = nextDim;
        _backgroundBlur = nextBlur;

        if (pathChanged || blurChanged)
        {
            _backgroundImageCacheKey = null;
            _backgroundImageCache = null;
        }

        if (!_initialized)
        {
            // 启动阶段只保存状态，随后由 Apply(themeId) 一次性构建。
            return;
        }

        if (blurChanged && !pathChanged)
        {
            ScheduleBackgroundRefresh();
        }
        else
        {
            CancelScheduledBackgroundRefresh();
            Apply(CurrentThemeId);
        }
    }

    /// <summary>
    /// 把用户选择的图片复制到 %LOCALAPPDATA%/LumaCraft/backgrounds（按内容哈希命名），
    /// 防止原图被移动/删除后主题失效。返回 false 时 error 为可直接展示的原因。
    /// </summary>
    public static bool TryImportBackgroundImage(string sourcePath, out string storedPath, out string error)
    {
        storedPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            error = "请选择一张背景图片。";
            return false;
        }

        string extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp"))
        {
            error = "仅支持 JPG / PNG / WebP / BMP 背景图。";
            return false;
        }

        if (!File.Exists(sourcePath))
        {
            error = "所选图片文件不存在或无法访问。";
            return false;
        }

        try
        {
            // 先用小尺寸解码验证格式（WebP 需要系统 WIC 编解码器）。
            _ = LoadBackgroundBitmap(sourcePath, 64);

            Directory.CreateDirectory(AppPaths.BackgroundsDirectory);
            string hash;
            using (FileStream stream = File.OpenRead(sourcePath))
            {
                hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant()[..16];
            }

            string destination = Path.Combine(AppPaths.BackgroundsDirectory, $"background-{hash}{extension}");
            if (!File.Exists(destination))
            {
                File.Copy(sourcePath, destination, overwrite: true);
            }

            storedPath = destination;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or FileFormatException or InvalidOperationException)
        {
            error = $"无法读取该图片：{ex.Message}";
            AppLog.Warn($"导入背景图失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 应用主题。必须在 UI 线程调用；启动时应在创建主窗口前调用，避免先以旧色构建视图树。
    /// 非法/缺失 ID 回退 dark。
    /// </summary>
    public static void Apply(string? themeId)
    {
        try
        {
            _backgroundRefreshTimer?.Stop();

            Application? app = Application.Current;
            if (app is null)
            {
                return;
            }

            bool systemLight = ReadSystemPrefersLight();
            ThemePalette palette = ThemePalettes.Resolve(themeId, systemLight);
            CurrentThemeId = ThemePalettes.IsKnown(themeId) ? themeId! : ThemePalettes.DefaultThemeId;
            ResolvedThemeId = palette.Id;
            IsLight = palette.IsLight;

            ResourceDictionary dictionary = BuildDictionary(palette);
            if (_themeDictionary is null)
            {
                _themeDictionary = dictionary;
                app.Resources.MergedDictionaries.Add(dictionary);
            }
            else
            {
                // 替换同一位置的字典，避免合并字典无限增长
                int index = app.Resources.MergedDictionaries.IndexOf(_themeDictionary);
                if (index >= 0)
                {
                    app.Resources.MergedDictionaries[index] = dictionary;
                }
                else
                {
                    app.Resources.MergedDictionaries.Add(dictionary);
                }

                _themeDictionary = dictionary;
            }

            UpdateLegacyBrushes(palette);
            _initialized = true;

            try
            {
                ThemeChanged?.Invoke(palette);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"主题切换回调失败：{ex.Message}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("应用主题失败，保留当前配色", ex);
        }
    }

    /// <summary>取画笔；DynamicResource 缺失时的安全回退。</summary>
    public static Brush Brush(string tokenKey)
    {
        if (Application.Current?.TryFindResource(TokenPrefix + tokenKey) is Brush brush)
        {
            return brush;
        }

        if (_initialized && ThemeBrushes.TryGetValue(tokenKey, out Brush? cached))
        {
            return cached;
        }

        return Brushes.Transparent;
    }

    /// <summary>读取 Windows 应用主题偏好；读取失败按深色处理。</summary>
    public static bool ReadSystemPrefersLight()
    {
        try
        {
            object? value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                null);
            return value is int intValue && intValue == 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取系统主题失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>把 12 套色板导出为纯数据（供测试/诊断，不依赖 WPF 资源）。</summary>
    public static IReadOnlyList<(string Id, string Name)> GetThemeList()
    {
        return ThemePalettes.All.Select(palette => (palette.Id, palette.DisplayName)).ToList();
    }

    private static ResourceDictionary BuildDictionary(ThemePalette palette)
    {
        Color bgBase = Parse(palette.BgBase);
        Color bgSurface = Parse(palette.BgSurface);
        Color bgElevated = Parse(palette.BgElevated);
        Color bgInset = Parse(palette.BgInset);
        Color borderSubtle = Parse(palette.BorderSubtle);
        Color borderStrong = Parse(palette.BorderStrong);
        Color textPrimary = Parse(palette.TextPrimary);
        Color textSecondary = Parse(palette.TextSecondary);
        Color textTertiary = Parse(palette.TextTertiary);
        Color accent = Parse(palette.AccentPrimary);
        Color accentSecondary = Parse(palette.AccentSecondary);
        Color success = Parse(palette.Success);
        Color warning = Parse(palette.Warning);
        Color danger = Parse(palette.Danger);
        Color info = Parse(palette.Info);

        double hoverFactor = palette.IsLight ? 0.04 : 0.06;
        double pressedFactor = palette.IsLight ? 0.09 : 0.12;

        // 有自定义背景时表面带透明度，让图片贯穿壳层/面板/卡片；无背景时保持完全不透明。
        bool hasBackground = HasUsableBackground();
        double baseAlpha = hasBackground ? (palette.IsLight ? 0.34 : 0.26) : 1.0;
        double elevatedAlpha = hasBackground ? (palette.IsLight ? 0.82 : 0.78) : 1.0;
        double surfaceAlpha = hasBackground ? (palette.IsLight ? 0.86 : 0.83) : 1.0;
        double insetAlpha = hasBackground ? (palette.IsLight ? 0.74 : 0.70) : 1.0;
        double interactiveAlpha = Math.Min(1.0, surfaceAlpha + 0.03);
        double panelAlpha = hasBackground ? (palette.IsLight ? 0.74 : 0.68) : 1.0;
        double canvasAlpha = hasBackground ? (palette.IsLight ? 0.58 : 0.52) : 1.0;

        var dictionary = new ResourceDictionary();
        ThemeBrushes.Clear();

        Add(dictionary, "BgBaseBrush", Surface(bgBase, baseAlpha));
        Add(dictionary, "BgSurfaceBrush", Surface(bgSurface, surfaceAlpha));
        Add(dictionary, "BgElevatedBrush", Surface(bgElevated, elevatedAlpha));
        Add(dictionary, "BgInsetBrush", Surface(bgInset, insetAlpha));
        Add(dictionary, "BgHoverBrush", Surface(Mix(bgSurface, textPrimary, hoverFactor), interactiveAlpha));
        Add(dictionary, "BgPressedBrush", Surface(Mix(bgSurface, textPrimary, pressedFactor), Math.Min(1.0, surfaceAlpha + 0.07)));
        Add(dictionary, "BgSelectedBrush", Surface(Mix(bgSurface, accent, 0.14), Math.Min(1.0, surfaceAlpha + 0.04)));
        Add(dictionary, "BgDisabledBrush", Surface(Mix(bgBase, bgSurface, 0.60), Math.Min(1.0, baseAlpha + 0.30)));
        Add(dictionary, "BorderSubtleBrush", borderSubtle);
        Add(dictionary, "BorderStrongBrush", borderStrong);
        Add(dictionary, "TextPrimaryBrush", textPrimary);
        Add(dictionary, "TextSecondaryBrush", textSecondary);
        Add(dictionary, "TextTertiaryBrush", textTertiary);
        Add(dictionary, "AccentBrush", accent);
        Add(dictionary, "AccentOnBrush", Parse(palette.AccentOn));
        Add(dictionary, "AccentSecondaryBrush", accentSecondary);
        Add(dictionary, "AccentSoftBrush", WithAlpha(accent, 0.14));
        Add(dictionary, "AccentSoftBorderBrush", WithAlpha(accent, palette.IsLight ? 0.34 : 0.42));
        Add(dictionary, "AccentSecondarySoftBrush", WithAlpha(accentSecondary, 0.14));
        Add(dictionary, "AccentSecondarySoftBorderBrush", WithAlpha(accentSecondary, palette.IsLight ? 0.32 : 0.40));
        Add(dictionary, "SuccessBrush", success);
        Add(dictionary, "WarningBrush", warning);
        Add(dictionary, "DangerBrush", danger);
        Add(dictionary, "InfoBrush", info);

        // 状态胶囊：浅色主题用低透明度底色 + 深色状态文字，深色主题维持原有暗色微染。
        Add(dictionary, "SuccessSoftBrush", WithAlpha(success, palette.IsLight ? 0.12 : 0.14));
        Add(dictionary, "SuccessSoftBorderBrush", WithAlpha(success, palette.IsLight ? 0.30 : 0.40));
        Add(dictionary, "WarningSoftBrush", WithAlpha(warning, palette.IsLight ? 0.12 : 0.14));
        Add(dictionary, "WarningSoftBorderBrush", WithAlpha(warning, palette.IsLight ? 0.30 : 0.40));
        Add(dictionary, "DangerSoftBrush", WithAlpha(danger, palette.IsLight ? 0.12 : 0.14));
        Add(dictionary, "DangerSoftBorderBrush", WithAlpha(danger, palette.IsLight ? 0.30 : 0.40));

        // 危险按钮表面：沿用深色版 #2A1720 的视觉效果，浅色主题派生浅红底。
        Add(dictionary, "DangerSurfaceBrush", Surface(Mix(bgSurface, danger, palette.IsLight ? 0.08 : 0.14), surfaceAlpha));
        Add(dictionary, "DangerSurfaceBorderBrush", Mix(bgSurface, danger, palette.IsLight ? 0.26 : 0.36));
        Add(dictionary, "ButtonSurfaceBrush", Surface(Mix(bgSurface, textPrimary, palette.IsLight ? 0.0 : 0.035), surfaceAlpha));

        Add(dictionary, "ProgressTrackBrush", Surface(
            palette.IsLight ? Mix(bgSurface, borderSubtle, 0.70) : Mix(bgSurface, textPrimary, 0.06),
            insetAlpha));
        Add(dictionary, "ScrollBarThumbBrush", Mix(bgSurface, textTertiary, palette.IsLight ? 0.45 : 0.35));

        // 悬停/蒙层：深色主题提亮，浅色主题改用低透明度黑，避免白上加白。
        Add(dictionary, "HoverOverlayBrush", palette.IsLight
            ? Color.FromArgb(0x14, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
        Add(dictionary, "OverlayChipBrush", palette.IsLight
            ? Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xB3, 0x10, 0x14, 0x1C));
        Add(dictionary, "OverlayChipBorderBrush", palette.IsLight
            ? Color.FromArgb(0x33, 0x11, 0x18, 0x27)
            : Color.FromArgb(0x33, 0x26, 0x32, 0x44));
        Add(dictionary, "OverlayPanelBrush", palette.IsLight
            ? Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xCC, 0x0B, 0x0E, 0x14));
        Add(dictionary, "OverlayPanelBorderBrush", palette.IsLight
            ? Color.FromArgb(0x40, 0x11, 0x18, 0x27)
            : Color.FromArgb(0x40, 0x2E, 0x37, 0x48));
        Add(dictionary, "CompareDividerBrush", palette.IsLight
            ? Color.FromArgb(0xE6, 0x11, 0x18, 0x27)
            : Color.FromArgb(0xD9, 0xF4, 0xF8, 0xFF));
        Add(dictionary, "WindowCloseHoverBrush", palette.IsLight
            ? Color.FromRgb(0xDC, 0x26, 0x26)
            : Color.FromRgb(0xE5, 0x48, 0x4D));
        Add(dictionary, "ScrimBrush", palette.IsLight
            ? Color.FromArgb(97, 15, 23, 42)
            : Color.FromArgb(158, 0, 0, 0));

        // 所有 Window 的根背景：无自定义图时为纯色，有图时为“图片 + 可调蒙层”。
        double scrimAlpha = 0.15 + 0.65 * _backgroundDim;
        Add(dictionary, "WindowScrimBrush", WithAlpha(bgBase, hasBackground ? scrimAlpha : 0.0));
        AddBrush(dictionary, "WindowBackgroundBrush", hasBackground
            ? CreateBackgroundBrush(palette, scrimAlpha)
            : new SolidColorBrush(bgBase));

        // 品牌渐变上的前景始终为深色；红色前景始终为白色，均与明暗主题无关。
        Add(dictionary, "BrandOnBrush", Color.FromRgb(0x07, 0x10, 0x19));
        Add(dictionary, "OnDangerBrush", Colors.White);

        // 卡片/面板/画布渐变：由当前色板派生，保证浅色主题不会出现深色卡片。
        Color cardTop = palette.IsLight ? Mix(bgSurface, Colors.White, 0.0) : Mix(bgSurface, textPrimary, 0.03);
        Color cardBottom = Mix(bgSurface, bgElevated, palette.IsLight ? 0.65 : 0.40);
        AddBrush(dictionary, "CardGradientBrush",
            VerticalGradient(Surface(cardTop, surfaceAlpha), Surface(cardBottom, surfaceAlpha)));

        Color panelTop = Mix(bgElevated, bgSurface, palette.IsLight ? 0.55 : 0.25);
        Color panelBottom = Mix(bgBase, bgElevated, palette.IsLight ? 0.35 : 0.45);
        AddBrush(dictionary, "PanelGradientBrush",
            VerticalGradient(Surface(panelTop, panelAlpha), Surface(panelBottom, panelAlpha)));

        Color canvasCenter = Mix(bgSurface, bgBase, palette.IsLight ? 0.15 : 0.35);
        AddBrush(dictionary, "CanvasRadialBrush", CanvasGradient(
            Surface(canvasCenter, canvasAlpha),
            Surface(bgInset, Math.Max(0.35, canvasAlpha - 0.12))));
        AddBrush(dictionary, "CanvasDotGridBrush", DotGrid(palette.IsLight));
        // 品牌渐变固定为青→紫，不随主题色板变化；同时提供 Token 版本便于动态引用。
        AddBrush(dictionary, "AccentGradientBrush", BrandGradient(new Point(0, 0), new Point(1, 1)));
        AddBrush(dictionary, "AccentGradientHorizontalBrush", BrandGradientHorizontal());
        AddBrush(dictionary, "AccentGradientSoftBrush", SoftAccentGradient(accent, accentSecondary));
        AddBrush(dictionary, "AccentGlowBrush", AccentGlow(accent));

        return dictionary;
    }

    private static void Add(ResourceDictionary dictionary, string name, Color color)
    {
        AddBrush(dictionary, name, new SolidColorBrush(color));
    }

    private static void AddBrush(ResourceDictionary dictionary, string name, Brush brush)
    {
        if (brush.CanFreeze)
        {
            brush.Freeze();
        }

        ThemeBrushes[name] = brush;
        dictionary["Token." + name] = brush;
    }

    private static LinearGradientBrush VerticalGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        brush.GradientStops.Add(new GradientStop(top, 0));
        brush.GradientStops.Add(new GradientStop(bottom, 1));
        return brush;
    }

    private static RadialGradientBrush CanvasGradient(Color center, Color edge)
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.38),
            Center = new Point(0.5, 0.38),
            RadiusX = 0.9,
            RadiusY = 0.9,
        };
        brush.GradientStops.Add(new GradientStop(center, 0));
        brush.GradientStops.Add(new GradientStop(edge, 1));
        return brush;
    }

    private static RadialGradientBrush AccentGlow(Color accent)
    {
        var brush = new RadialGradientBrush(WithAlpha(accent, 0.30), WithAlpha(accent, 0));
        return brush;
    }

    private static LinearGradientBrush BrandGradient(Point start, Point end)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = start,
            EndPoint = end,
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x22, 0xD3, 0xEE), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x8B, 0x5C, 0xF6), 1));
        return brush;
    }

    private static LinearGradientBrush BrandGradientHorizontal()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x22, 0xD3, 0xEE), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x38, 0xBD, 0xF8), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x8B, 0x5C, 0xF6), 1));
        return brush;
    }

    private static LinearGradientBrush SoftAccentGradient(Color accent, Color accentSecondary)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop(WithAlpha(accent, 0.20), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(accentSecondary, 0.16), 1));
        return brush;
    }

    private static DrawingBrush DotGrid(bool isLight)
    {
        Color dotColor = isLight
            ? Color.FromArgb(0x26, 0x00, 0x00, 0x00)
            : Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
        var drawing = new GeometryDrawing(
            new SolidColorBrush(dotColor),
            null,
            new EllipseGeometry(new Point(1.5, 1.5), 1.1, 1.1));
        return new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 26, 26),
            ViewportUnits = BrushMappingMode.Absolute,
        };
    }

    private static bool HasUsableBackground()
    {
        if (_backgroundPath.Length == 0)
        {
            return false;
        }

        try
        {
            return File.Exists(_backgroundPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static Color Surface(Color color, double alpha)
    {
        return alpha >= 0.999 ? color : WithAlpha(color, alpha);
    }

    /// <summary>把背景图绘制为“图片 + 蒙层”的 ImageBrush；窗口尺寸变化时自动等比铺满。</summary>
    private static Brush CreateBackgroundBrush(ThemePalette palette, double scrimAlpha)
    {
        ImageSource? source = ResolveBackgroundImage();
        if (source is null)
        {
            return new SolidColorBrush(Parse(palette.BgBase));
        }

        var drawing = new DrawingGroup();
        drawing.Children.Add(new ImageDrawing(source, new Rect(0, 0, source.Width, source.Height)));
        drawing.Children.Add(new GeometryDrawing(
            new SolidColorBrush(WithAlpha(Parse(palette.BgBase), scrimAlpha)),
            null,
            new RectangleGeometry(new Rect(0, 0, source.Width, source.Height))));
        drawing.Freeze();

        var image = new DrawingImage(drawing);
        image.Freeze();

        var brush = new ImageBrush(image)
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center,
            TileMode = TileMode.None,
        };
        brush.Freeze();
        return brush;
    }

    private static ImageSource? ResolveBackgroundImage()
    {
        if (!HasUsableBackground())
        {
            return null;
        }

        long ticks;
        try
        {
            ticks = File.GetLastWriteTimeUtc(_backgroundPath).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ticks = 0;
        }

        string key = $"{_backgroundPath}|{_backgroundBlur:0.#}|{ticks}";
        if (string.Equals(key, _backgroundImageCacheKey, StringComparison.Ordinal) && _backgroundImageCache is not null)
        {
            return _backgroundImageCache;
        }

        try
        {
            BitmapImage bitmap = LoadBackgroundBitmap(_backgroundPath, 1920);
            ImageSource source = _backgroundBlur >= 0.5
                ? RenderBlurred(bitmap, _backgroundBlur)
                : bitmap;
            source.Freeze();
            _backgroundImageCacheKey = key;
            _backgroundImageCache = source;
            return source;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or FileFormatException or InvalidOperationException)
        {
            AppLog.Warn($"加载背景图失败：{ex.Message}");
            _backgroundImageCacheKey = key;
            _backgroundImageCache = null;
            return null;
        }
    }

    private static BitmapImage LoadBackgroundBitmap(string path, int decodePixelWidth)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.DecodePixelWidth = decodePixelWidth;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>用离屏 Image + BlurEffect 预渲染模糊图，避免每个窗口重复实时模糊。</summary>
    private static BitmapSource RenderBlurred(BitmapSource source, double radius)
    {
        const int maxWidth = 1600;
        double scale = Math.Min(1.0, maxWidth / (double)Math.Max(1, source.PixelWidth));
        int width = Math.Max(1, (int)Math.Round(source.PixelWidth * scale));
        int height = Math.Max(1, (int)Math.Round(source.PixelHeight * scale));

        var host = new Grid
        {
            Width = width,
            Height = height,
            ClipToBounds = true,
            Background = Brushes.Black,
        };
        var image = new Image
        {
            Source = source,
            Stretch = Stretch.UniformToFill,
            Width = width,
            Height = height,
            Effect = new BlurEffect
            {
                Radius = Math.Clamp(radius, 0.5, 40),
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Performance,
            },
        };
        host.Children.Add(image);
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(host);
        target.Freeze();
        return target;
    }

    private static void ScheduleBackgroundRefresh()
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Apply(CurrentThemeId);
            return;
        }

        if (_backgroundRefreshTimer is null)
        {
            _backgroundRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(180),
            };
            _backgroundRefreshTimer.Tick += (_, _) =>
            {
                CancelScheduledBackgroundRefresh();
                Apply(CurrentThemeId);
            };
        }

        _backgroundRefreshTimer.Stop();
        _backgroundRefreshTimer.Start();
    }

    private static void CancelScheduledBackgroundRefresh()
    {
        _backgroundRefreshTimer?.Stop();
    }

    /// <summary>
    /// 旧版 Colors.xaml 的画笔若未冻结，原地改色即可让已加载控件立即换肤；
    /// 同时在应用根资源写入同名新画笔，保证之后新建的窗口/对话框也能取到主题色。
    /// </summary>
    private static void UpdateLegacyBrushes(ThemePalette palette)
    {
        Application? app = Application.Current;
        if (app is null)
        {
            return;
        }

        var mapping = new Dictionary<string, Color>(StringComparer.Ordinal)
        {
            ["BgBaseBrush"] = Parse(palette.BgBase),
            ["BgElevatedBrush"] = Parse(palette.BgElevated),
            ["BgSurfaceBrush"] = Parse(palette.BgSurface),
            ["BgSurfaceHoverBrush"] = Mix(Parse(palette.BgSurface), Parse(palette.TextPrimary), palette.IsLight ? 0.04 : 0.06),
            ["BgInsetBrush"] = Parse(palette.BgInset),
            ["BorderSubtleBrush"] = Parse(palette.BorderSubtle),
            ["BorderStrongBrush"] = Parse(palette.BorderStrong),
            ["TextPrimaryBrush"] = Parse(palette.TextPrimary),
            ["TextSecondaryBrush"] = Parse(palette.TextSecondary),
            ["TextTertiaryBrush"] = Parse(palette.TextTertiary),
            ["BrandCyanBrush"] = Parse(palette.AccentPrimary),
            ["BrandPurpleBrush"] = Parse(palette.AccentSecondary),
            ["BrandBlueBrush"] = Parse(palette.Info),
            ["DangerBrush"] = Parse(palette.Danger),
            ["SuccessBrush"] = Parse(palette.Success),
            ["WarningBrush"] = Parse(palette.Warning),
            ["InfoBrush"] = Parse(palette.Info),
        };

        foreach ((string key, Color color) in mapping)
        {
            try
            {
                // 旧画笔若未冻结，原地改色可让已加载控件立即换肤；
                // 根资源同时替换，保证后续新建的窗口/对话框取到最新主题色。
                if (FindInMerged(app.Resources, key) is SolidColorBrush oldBrush && !oldBrush.IsFrozen)
                {
                    oldBrush.Color = color;
                }

                app.Resources[key] = new SolidColorBrush(color);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"更新旧画笔 {key} 失败：{ex.Message}");
            }
        }

        // 旧版渐变/画布画笔：替换根资源后，之后新建的窗口/对话框即使仍用
        // StaticResource 也能取到当前主题的渐变；已加载的旧视图无法回溯更新。
        string[] legacyBrushes =
        {
            "CardGradientBrush",
            "PanelGradientBrush",
            "CanvasRadialBrush",
            "CanvasDotGridBrush",
            "AccentGradientBrush",
            "AccentGradientHorizontalBrush",
            "AccentGradientSoftBrush",
        };

        foreach (string key in legacyBrushes)
        {
            if (!ThemeBrushes.TryGetValue(key, out Brush? brush))
            {
                continue;
            }

            try
            {
                app.Resources[key] = brush;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"更新旧画笔 {key} 失败：{ex.Message}");
            }
        }
    }

    private static object? FindInMerged(ResourceDictionary root, string key)
    {
        foreach (ResourceDictionary dictionary in root.MergedDictionaries)
        {
            if (dictionary.Contains(key))
            {
                return dictionary[key];
            }

            object? nested = FindInMerged(dictionary, key);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static Color Parse(string value)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(value);
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException)
        {
            AppLog.Warn($"主题色值非法：{value}，回退深色底。");
            return Color.FromRgb(0x0F, 0x11, 0x15);
        }
    }

    private static Color Mix(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(from.A + (to.A - from.A) * amount),
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static Color WithAlpha(Color color, double alpha)
    {
        return Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B);
    }
}
