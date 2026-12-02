using System.IO;
using System.Windows.Input;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.Themes;

namespace LumaCraft.Studio.ViewModels;

/// <summary>
/// 设置窗口：剪映衔接目录、推理参数、存储路径。
/// 编辑在本地副本字段上进行，只有点击“保存”才写入 settings.json 并生效，取消不产生副作用。
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly StudioContext _context;
    private string _exportDirectory;
    private string _jianyingExePath;
    private bool _preferCuda;
    private string _tileSizeText;
    private string _tileOverlapText;
    private string _themeId;
    private string _savedThemeId;
    private string _backgroundImagePath;
    private string _savedBackgroundImagePath;
    private double _backgroundDimPercent;
    private double _savedBackgroundDimPercent;
    private double _backgroundBlur;
    private double _savedBackgroundBlur;
    private string _unsavedWorkflowPolicy;
    private bool _isDirty;

    public SettingsViewModel(StudioContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        StudioSettings settings = context.Settings;

        _exportDirectory = settings.ExportDirectory;
        _jianyingExePath = settings.JianyingExePath;
        _preferCuda = settings.PreferCuda;
        _tileSizeText = settings.TileSize.ToString();
        _tileOverlapText = settings.TileOverlap.ToString();
        _themeId = ThemePalettes.IsKnown(settings.ThemeId) ? settings.ThemeId : ThemePalettes.DefaultThemeId;
        _savedThemeId = _themeId;
        _backgroundImagePath = settings.BackgroundImagePath ?? string.Empty;
        _savedBackgroundImagePath = _backgroundImagePath;
        _backgroundDimPercent = Math.Clamp(settings.BackgroundDim * 100, 0, 85);
        _savedBackgroundDimPercent = _backgroundDimPercent;
        _backgroundBlur = Math.Clamp(settings.BackgroundBlur, 0, 40);
        _savedBackgroundBlur = _backgroundBlur;
        _unsavedWorkflowPolicy = UnsavedWorkflowPolicies.Normalize(settings.UnsavedWorkflowPolicy);

        Banner = new BannerViewModel();
        SaveCommand = new RelayCommand(() => Save(), () => !IsSaving);
        ClearBackgroundCommand = new RelayCommand(ClearBackgroundImage, () => HasBackground);
        OpenExportCommand = new RelayCommand(OpenExportDirectory);
        CopyExportCommand = new RelayCommand(CopyExportPath);
        LaunchJianyingCommand = new RelayCommand(LaunchJianying);
        OpenModelsFolderCommand = new RelayCommand(() => OpenDirectory(AppPaths.ModelsDirectory));
        OpenWorkflowsFolderCommand = new RelayCommand(() => OpenDirectory(AppPaths.WorkflowsDirectory));
        OpenLogsFolderCommand = new RelayCommand(() => OpenDirectory(AppPaths.LogsDirectory));
        CopyLogPathCommand = new RelayCommand(() => CopyPath(AppLog.CurrentLogPath));
    }

    /// <summary>设置已保存（主窗口据此刷新导出目录文案）。</summary>
    public event Action? Saved;

    public BannerViewModel Banner { get; }

    public ICommand SaveCommand { get; }
    public ICommand ClearBackgroundCommand { get; }
    public ICommand OpenExportCommand { get; }
    public ICommand CopyExportCommand { get; }
    public ICommand LaunchJianyingCommand { get; }
    public ICommand OpenModelsFolderCommand { get; }
    public ICommand OpenWorkflowsFolderCommand { get; }
    public ICommand OpenLogsFolderCommand { get; }
    public ICommand CopyLogPathCommand { get; }

    public bool IsSaving { get; private set; }

    /// <summary>存在尚未保存的编辑；窗口关闭前据此提示，保存失败时保持为 true。</summary>
    public bool IsDirty
    {
        get => _isDirty;
        private set => SetProperty(ref _isDirty, value);
    }

    /// <summary>12 套主题（含“跟随系统”）；选择时实时预览，取消或放弃时回滚到打开前主题。</summary>
    public IReadOnlyList<ThemePalette> ThemeOptions => ThemePalettes.All;

    /// <summary>未保存工作流退出策略（设置页可恢复为“每次询问”）。</summary>
    public IReadOnlyList<ExitPolicyOption> ExitPolicyOptions => UnsavedWorkflowPolicies.All;

    public string ThemeId
    {
        get => _themeId;
        set
        {
            string normalized = ThemePalettes.IsKnown(value) ? value : ThemePalettes.DefaultThemeId;
            if (SetProperty(ref _themeId, normalized))
            {
                IsDirty = true;
                // 规范 1.4/3.10：主题在设置内实时预览；关闭时由 CancelPreview 精确回滚。
                ThemeService.Apply(normalized);
            }
        }
    }

    public string UnsavedWorkflowPolicy
    {
        get => _unsavedWorkflowPolicy;
        set
        {
            string normalized = UnsavedWorkflowPolicies.Normalize(value);
            if (SetProperty(ref _unsavedWorkflowPolicy, normalized))
            {
                IsDirty = true;
            }
        }
    }

    /// <summary>已复制到应用数据目录的背景图路径；空字符串表示无背景图。</summary>
    public string BackgroundImagePath => _backgroundImagePath;

    public bool HasBackground
    {
        get
        {
            if (_backgroundImagePath.Length == 0)
            {
                return false;
            }

            try
            {
                return File.Exists(_backgroundImagePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }
    }

    public string BackgroundImageName => HasBackground
        ? Path.GetFileName(_backgroundImagePath)
        : "未选择背景图";

    public string BackgroundDimText => $"{_backgroundDimPercent:0}%";

    public string BackgroundBlurText => $"{_backgroundBlur:0} px";

    /// <summary>背景暗化蒙层强度（0–85%），拖动时实时预览。</summary>
    public double BackgroundDimPercent
    {
        get => _backgroundDimPercent;
        set
        {
            double normalized = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 85);
            if (SetProperty(ref _backgroundDimPercent, normalized))
            {
                IsDirty = true;
                OnPropertyChanged(nameof(BackgroundDimText));
                ApplyBackgroundPreview();
            }
        }
    }

    /// <summary>背景模糊半径（0–40 DIP）；ThemeService 内部做 180ms 防抖。</summary>
    public double BackgroundBlur
    {
        get => _backgroundBlur;
        set
        {
            double normalized = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 40);
            if (SetProperty(ref _backgroundBlur, normalized))
            {
                IsDirty = true;
                OnPropertyChanged(nameof(BackgroundBlurText));
                ApplyBackgroundPreview();
            }
        }
    }

    /// <summary>导入并实时预览背景图；失败时显示可读原因且不改变当前背景。</summary>
    public bool SetBackgroundImage(string sourcePath)
    {
        if (!ThemeService.TryImportBackgroundImage(sourcePath, out string storedPath, out string error))
        {
            Banner.Show("无法使用该背景图", error, null, true);
            return false;
        }

        SetBackgroundPath(storedPath);
        return true;
    }

    /// <summary>清除背景图并实时恢复主题底色；保存前取消会由 CancelPreview 回滚。</summary>
    public void ClearBackgroundImage()
    {
        SetBackgroundPath(string.Empty);
    }

    private void SetBackgroundPath(string path)
    {
        bool changed = !string.Equals(_backgroundImagePath, path, StringComparison.OrdinalIgnoreCase);
        _backgroundImagePath = path;

        OnPropertyChanged(nameof(BackgroundImagePath));
        OnPropertyChanged(nameof(BackgroundImageName));
        OnPropertyChanged(nameof(HasBackground));
        (ClearBackgroundCommand as RelayCommand)?.RaiseCanExecuteChanged();

        if (changed)
        {
            IsDirty = true;
        }

        ApplyBackgroundPreview();
    }

    private void ApplyBackgroundPreview()
    {
        ThemeService.ConfigureBackground(
            _backgroundImagePath,
            _backgroundDimPercent / 100.0,
            _backgroundBlur);
    }

    public string ExportDirectory
    {
        get => _exportDirectory;
        set
        {
            if (SetProperty(ref _exportDirectory, value ?? string.Empty))
            {
                IsDirty = true;
            }
        }
    }

    public string JianyingExePath
    {
        get => _jianyingExePath;
        set
        {
            if (SetProperty(ref _jianyingExePath, value ?? string.Empty))
            {
                IsDirty = true;
            }
        }
    }

    public bool PreferCuda
    {
        get => _preferCuda;
        set
        {
            if (SetProperty(ref _preferCuda, value))
            {
                IsDirty = true;
            }
        }
    }

    public string TileSizeText
    {
        get => _tileSizeText;
        set
        {
            if (SetProperty(ref _tileSizeText, value ?? string.Empty))
            {
                IsDirty = true;
            }
        }
    }

    public string TileOverlapText
    {
        get => _tileOverlapText;
        set
        {
            if (SetProperty(ref _tileOverlapText, value ?? string.Empty))
            {
                IsDirty = true;
            }
        }
    }

    public string ModelsDirectory => AppPaths.ModelsDirectory;
    public string WorkflowsDirectory => AppPaths.WorkflowsDirectory;
    public string LogsDirectory => AppPaths.LogsDirectory;
    public string LogFile => AppLog.CurrentLogPath;

    /// <summary>
    /// 校验并保存；任何一项非法或写盘失败都不关闭窗口、不提示成功。
    /// 返回 true 表示设置已原子落盘并生效。
    /// </summary>
    public bool Save()
    {
        if (!int.TryParse(TileSizeText.Trim(), out int tileSize) || tileSize is < 32 or > 4096)
        {
            Banner.Show("分块尺寸无效", "分块尺寸必须是 32–4096 之间的整数。", null, true);
            return false;
        }

        if (!int.TryParse(TileOverlapText.Trim(), out int tileOverlap) ||
            tileOverlap < 0 || tileOverlap * 2 >= tileSize)
        {
            Banner.Show("分块重叠无效", "分块重叠必须 ≥0 且小于分块尺寸的一半。", null, true);
            return false;
        }

        string exportDirectory = ExportDirectory.Trim();
        if (exportDirectory.Length > 0)
        {
            try
            {
                exportDirectory = Path.GetFullPath(exportDirectory);
                Directory.CreateDirectory(exportDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or NotSupportedException or PathTooLongException)
            {
                Banner.Show("导出目录无效", ex.Message, null, true);
                return false;
            }
        }

        string exePath = JianyingExePath.Trim();
        if (exePath.Length > 0)
        {
            try
            {
                exePath = Path.GetFullPath(exePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Banner.Show("剪映路径无效", ex.Message, null, true);
                return false;
            }

            if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exePath))
            {
                Banner.Show("剪映路径无效", $"必须指向存在的 .exe 文件：{exePath}", null, true);
                return false;
            }
        }

        IsSaving = true;
        try
        {
            StudioSettings settings = _context.Settings;
            settings.ExportDirectory = exportDirectory;
            settings.JianyingExePath = exePath;
            settings.PreferCuda = PreferCuda;
            settings.TileSize = tileSize;
            settings.TileOverlap = tileOverlap;
            settings.ThemeId = ThemeId;
            settings.BackgroundImagePath = _backgroundImagePath;
            settings.BackgroundDim = Math.Clamp(_backgroundDimPercent / 100.0, 0, 0.85);
            settings.BackgroundBlur = _backgroundBlur;
            settings.UnsavedWorkflowPolicy = UnsavedWorkflowPolicies.Normalize(UnsavedWorkflowPolicy);

            // 写盘失败必须保持窗口打开，并明确告知路径/权限/磁盘问题，不能假报“已保存”。
            if (!_context.SettingsStore.Save(settings))
            {
                Banner.Show(
                    "保存设置失败",
                    $"无法写入 {AppPaths.SettingsPath}。请检查目录权限、磁盘空间或文件占用后重试。",
                    null,
                    true);
                return false;
            }

            ThemeService.ConfigureBackground(
                settings.BackgroundImagePath,
                settings.BackgroundDim,
                settings.BackgroundBlur);
            ThemeService.Apply(ThemeId);
            _savedThemeId = ThemeId;
            _savedBackgroundImagePath = _backgroundImagePath;
            _savedBackgroundDimPercent = _backgroundDimPercent;
            _savedBackgroundBlur = _backgroundBlur;

            ExportDirectory = exportDirectory;
            JianyingExePath = exePath;
            IsDirty = false;

            Banner.Show(
                "设置已保存",
                "推理参数与剪映衔接设置已生效。工作流保存节点会默认输出到剪映导出目录。",
                null,
                false);
            UiLog.Info("设置已更新（外观 / 推理参数 / 剪映目录）。", "设置");
            try
            {
                Saved?.Invoke();
            }
            catch (Exception ex)
            {
                AppLog.Error("设置保存回调失败", ex);
            }

            return true;
        }
        finally
        {
            IsSaving = false;
            (SaveCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 放弃未保存编辑时调用：把实时预览的主题恢复到打开设置前的状态。
    /// 其余字段只存在本地副本中，未写盘即自然丢弃。
    /// </summary>
    public void CancelPreview()
    {
        try
        {
            _backgroundImagePath = _savedBackgroundImagePath;
            _backgroundDimPercent = _savedBackgroundDimPercent;
            _backgroundBlur = _savedBackgroundBlur;
            OnPropertyChanged(nameof(BackgroundImagePath));
            OnPropertyChanged(nameof(BackgroundImageName));
            OnPropertyChanged(nameof(HasBackground));
            OnPropertyChanged(nameof(BackgroundDimPercent));
            OnPropertyChanged(nameof(BackgroundDimText));
            OnPropertyChanged(nameof(BackgroundBlur));
            OnPropertyChanged(nameof(BackgroundBlurText));
            (ClearBackgroundCommand as RelayCommand)?.RaiseCanExecuteChanged();

            ThemeService.ConfigureBackground(
                _savedBackgroundImagePath,
                _savedBackgroundDimPercent / 100.0,
                _savedBackgroundBlur);
            ThemeService.Apply(_savedThemeId);
        }
        catch (Exception ex)
        {
            AppLog.Error("回滚主题预览失败", ex);
        }

        IsDirty = false;
    }

    private void OpenExportDirectory()
    {
        var result = JianyingService.OpenDirectory(ExportDirectory);
        Report(result, "导出目录尚未设置或不存在。");
    }

    private void CopyExportPath()
    {
        if (string.IsNullOrWhiteSpace(ExportDirectory))
        {
            Banner.Show("尚未设置导出目录", "请先选择剪映导出目录并保存。", null, true);
            return;
        }

        var result = JianyingService.CopyPath(ExportDirectory.Trim());
        if (result.Ok)
        {
            Banner.Show("已复制导出目录", ExportDirectory.Trim(), null, false);
        }
        else
        {
            Banner.Show("复制失败", result.Message, null, true);
        }
    }

    private void LaunchJianying()
    {
        var result = JianyingService.Launch(JianyingExePath);
        if (result.Ok)
        {
            Banner.Show("已启动剪映", "仅启动应用，不注入剪映进程。", null, false);
        }
        else
        {
            Banner.Show("启动剪映失败", result.Message, null, true);
        }
    }

    private void OpenDirectory(string directory)
    {
        var result = JianyingService.OpenDirectory(directory);
        if (!result.Ok)
        {
            Banner.Show("无法打开目录", result.Message, null, true);
        }
    }

    private void CopyPath(string path)
    {
        var result = JianyingService.CopyPath(path);
        if (result.Ok)
        {
            Banner.Show("路径已复制", path, null, false);
        }
        else
        {
            Banner.Show("复制失败", result.Message, null, true);
        }
    }

    private void Report((bool Ok, string Message) result, string fallback)
    {
        Banner.Show(result.Ok ? "操作完成" : "操作失败", result.Ok ? result.Message : $"{fallback}{result.Message}", null, !result.Ok);
    }
}
