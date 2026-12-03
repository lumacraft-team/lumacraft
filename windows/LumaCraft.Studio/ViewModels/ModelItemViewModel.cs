using System.IO;
using System.Windows.Input;
using LumaCraft.Core.Models;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.ViewModels;

/// <summary>
/// 模型管理卡片：展示大小/许可证/状态，支持安装（断点续传）、取消、删除、本地导入、SHA256 校验。
/// 所有耗时操作都带取消令牌；取消下载保留 .part 供下次续传。
/// </summary>
public sealed class ModelItemViewModel : ObservableObject
{
    private readonly ModelManager? _manager;
    private readonly Func<string, bool> _confirm;
    private readonly Action<string, string, bool> _report;
    private CancellationTokenSource? _cts;

    private bool _isInstalled;
    private bool _isBusy;
    private bool _isError;
    private double _progressPercent;
    private string _speedText = string.Empty;
    private string _statusText = "未安装";
    private string _detailText = string.Empty;
    private string _progressBytesText = string.Empty;
    private string _shaText = string.Empty;
    private string _errorText = string.Empty;
    private long _sizeOnDisk;

    public ModelItemViewModel(
        ModelDescriptor descriptor,
        ModelManager? manager,
        Func<string, bool> confirm,
        Action<string, string, bool> report)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _manager = manager;
        _confirm = confirm ?? (_ => false);
        _report = report ?? ((_, _, _) => { });

        InstallCommand = new AsyncRelayCommand(
            InstallAsync,
            () => CanInstall,
            ex => OnUnexpected("安装模型失败", ex));
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        DeleteCommand = new RelayCommand(Delete, () => CanDelete);
        VerifyCommand = new AsyncRelayCommand(
            VerifyAsync,
            () => CanVerify,
            ex => OnUnexpected("校验模型失败", ex));

        RefreshFromDisk(updateStatus: true);
    }

    /// <summary>安装状态变化（用于刷新汇总与按钮可用性）。</summary>
    public event Action? StateChanged;

    public ModelDescriptor Descriptor { get; }

    public string Id => Descriptor.Id;
    public string DisplayName => Descriptor.DisplayName;
    public string Description => Descriptor.Description;
    public string License => Descriptor.License;
    public string FileName => Descriptor.NormalizedFileName;
    public string DownloadUrl => Descriptor.Url;
    public bool CanDownload => Descriptor.Url.Length > 0;
    public string DownloadHint => CanDownload ? string.Empty : "该条目未配置下载地址，仅支持本地导入 .onnx";

    /// <summary>
    /// 质量档位（UI 展示用）。只使用“当前推荐/高质量/CPU 兼容/实验性”等可核查措辞，
    /// 不把研究中的“接近 SOTA”夸大为绝对 SOTA。
    /// </summary>
    public string QualityTier => Descriptor.Id.ToLowerInvariant() switch
    {
        "heart-4x-otf-gan-fp32" => "当前推荐",
        "nafnet-denoise-sidd-w64" => "当前推荐",
        "restoreformerpp-512" => "当前推荐",
        "birefnet-lite-fp16" => "当前推荐",
        "iat-exposure" => "当前推荐",
        "lama-inpaint-fp16" => "当前推荐",
        "realesrgan-x4plus-fp16" => "高质量",
        "nafnet-deblur" => "高质量",
        "realesrgan-x4plus-int8" or "birefnet-lite-int8" => "CPU 兼容",
        "rife-v425-lite" => "实验性",
        _ => string.Empty
    };

    public bool HasQualityTier => QualityTier.Length > 0;

    public string SizeText => Descriptor.SizeBytes > 0
        ? FormatUtil.FormatBytes(Descriptor.SizeBytes)
        : SizeOnDisk > 0 ? $"{FormatUtil.FormatBytes(SizeOnDisk)}（本地）" : "大小未知";

    public long SizeOnDisk
    {
        get => _sizeOnDisk;
        private set
        {
            if (SetProperty(ref _sizeOnDisk, value))
            {
                OnPropertyChanged(nameof(SizeText));
            }
        }
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        private set
        {
            if (SetProperty(ref _isInstalled, value))
            {
                RefreshCommands();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommands();
            }
        }
    }

    public bool IsError
    {
        get => _isError;
        private set => SetProperty(ref _isError, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set
        {
            if (SetProperty(ref _progressPercent, Math.Clamp(value, 0, 100)))
            {
                OnPropertyChanged(nameof(ProgressText));
            }
        }
    }

    public string ProgressText => $"{ProgressPercent:0}%";

    public string SpeedText
    {
        get => _speedText;
        private set => SetProperty(ref _speedText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string DetailText
    {
        get => _detailText;
        private set => SetProperty(ref _detailText, value);
    }

    public string ProgressBytesText
    {
        get => _progressBytesText;
        private set => SetProperty(ref _progressBytesText, value);
    }

    public string ShaText
    {
        get => _shaText;
        private set => SetProperty(ref _shaText, value);
    }

    public string ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => ErrorText.Length > 0;

    public bool CanInstall => _manager is not null && !IsBusy && !IsInstalled && CanDownload;

    public bool CanDelete => _manager is not null && !IsBusy && IsInstalled;

    public bool CanVerify => _manager is not null && !IsBusy && IsInstalled;

    public ICommand InstallCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand VerifyCommand { get; }

    /// <summary>从磁盘刷新安装状态；updateStatus=false 时保留当前状态文案（用于操作收尾）。</summary>
    public void RefreshFromDisk(bool updateStatus)
    {
        try
        {
            if (_manager is null)
            {
                IsInstalled = false;
                DetailText = "模型管理器不可用";
                if (updateStatus)
                {
                    StatusText = "不可用";
                }

                return;
            }

            ModelInstallStatus status = _manager.GetInstallStatus(Descriptor);
            IsInstalled = status.IsInstalled;
            SizeOnDisk = status.SizeOnDisk;

            string partPath = _manager.GetModelPath(Descriptor) + ".part";
            bool hasPart = false;
            try
            {
                var partInfo = new FileInfo(partPath);
                hasPart = partInfo.Exists && partInfo.Length > 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 探测 .part 失败按无临时文件处理
            }

            if (IsInstalled)
            {
                if (updateStatus)
                {
                    StatusText = "已安装";
                }

                DetailText = $"本地文件 {FormatUtil.FormatBytes(status.SizeOnDisk)}";
                if (ShaText.Length == 0 && !Descriptor.HasSha256)
                {
                    ShaText = "目录未配置 SHA256（安装时按文件大小校验）";
                }
                else if (ShaText.Length == 0)
                {
                    ShaText = "安装时已按目录 SHA256 校验";
                }
            }
            else if (hasPart)
            {
                if (updateStatus)
                {
                    StatusText = "未完成（可续传）";
                }

                DetailText = "已保留临时文件，重新安装将从断点续传";
            }
            else
            {
                if (updateStatus)
                {
                    StatusText = "未安装";
                }

                DetailText = Descriptor.SizeBytes > 0
                    ? $"预计下载 {FormatUtil.FormatBytes(Descriptor.SizeBytes)}"
                    : "文件大小未知，下载时以服务器返回为准";
            }
        }
        catch (Exception ex) when (ex is ModelCatalogException or IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"刷新模型状态失败（{Descriptor.Id}）：{ex.Message}");
            IsInstalled = false;
        }
        finally
        {
            RefreshCommands();
        }
    }

    /// <summary>安装（或续传）模型。</summary>
    public async Task InstallAsync()
    {
        if (_manager is null || IsBusy)
        {
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        IsBusy = true;
        IsError = false;
        ErrorText = string.Empty;
        ProgressPercent = 0;
        SpeedText = string.Empty;
        ProgressBytesText = "正在连接…";
        StatusText = "下载中…";

        var progress = new Progress<ModelDownloadProgress>(value =>
        {
            if (value.Fraction >= 0)
            {
                ProgressPercent = value.Fraction * 100;
            }

            SpeedText = FormatUtil.FormatSpeed(value.BytesPerSecond);
            ProgressBytesText = value.TotalBytes is long total
                ? $"{FormatUtil.FormatBytes(value.BytesReceived)} / {FormatUtil.FormatBytes(total)}"
                : FormatUtil.FormatBytes(value.BytesReceived);
        });

        try
        {
            string path = await _manager.EnsureModelAsync(Descriptor.Id, progress, token).ConfigureAwait(true);
            ProgressPercent = 100;
            SpeedText = string.Empty;
            ProgressBytesText = string.Empty;
            StatusText = "已安装";
            ShaText = Descriptor.HasSha256 ? "安装时已按目录 SHA256 校验" : "目录未配置 SHA256（按文件大小校验）";
            _report("模型安装完成", $"{DisplayName} 已就绪：{path}", false);
            UiLog.Info($"模型“{DisplayName}”安装完成。", "模型");
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消（可续传）";
            ProgressPercent = 0;
            SpeedText = string.Empty;
            ProgressBytesText = string.Empty;
            UiLog.Warn($"模型“{DisplayName}”下载已取消。", "模型");
        }
        catch (Exception ex)
        {
            MarkError(ex.Message);
            _report("模型下载失败", $"{DisplayName}：{ex.Message}", true);
            UiLog.Error($"模型“{DisplayName}”下载失败：{ex.Message}", "模型");
        }
        finally
        {
            IsBusy = false;
            RefreshFromDisk(updateStatus: false);
            if (!IsError && IsInstalled)
            {
                StatusText = "已安装";
            }

            NotifyStateChanged();
        }
    }

    /// <summary>本地 .onnx 导入（由窗口文件对话框调用）。</summary>
    public async Task ImportAsync(string sourcePath)
    {
        if (_manager is null)
        {
            _report("模型目录不可用", "请先修复 models/catalog.json 后重启。", true);
            return;
        }

        if (IsBusy)
        {
            _report("请稍候", "当前有模型操作正在进行。", false);
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        IsBusy = true;
        IsError = false;
        ErrorText = string.Empty;
        ProgressPercent = 0;
        SpeedText = string.Empty;
        ProgressBytesText = "正在复制本地文件…";
        StatusText = "导入中…";
        ShaText = string.Empty;

        var progress = new Progress<ModelDownloadProgress>(value =>
        {
            if (value.Fraction >= 0)
            {
                ProgressPercent = value.Fraction * 100;
            }

            SpeedText = FormatUtil.FormatSpeed(value.BytesPerSecond);
            ProgressBytesText = FormatUtil.FormatBytes(value.BytesReceived);
        });

        try
        {
            string path = await _manager.ImportLocalAsync(Descriptor.Id, sourcePath, progress, token)
                .ConfigureAwait(true);
            ProgressPercent = 100;
            StatusText = "已导入";
            ShaText = Descriptor.HasSha256 ? "导入时已按目录 SHA256 校验" : "目录未配置 SHA256（未做哈希校验）";
            _report("模型导入完成", $"{DisplayName}：{path}", false);
            UiLog.Info($"模型“{DisplayName}”已从本地导入。", "模型");
        }
        catch (OperationCanceledException)
        {
            StatusText = "导入已取消";
            UiLog.Warn($"模型“{DisplayName}”导入已取消。", "模型");
        }
        catch (Exception ex)
        {
            MarkError(ex.Message);
            _report("模型导入失败", $"{DisplayName}：{ex.Message}", true);
            UiLog.Error($"模型“{DisplayName}”导入失败：{ex.Message}", "模型");
        }
        finally
        {
            IsBusy = false;
            SpeedText = string.Empty;
            ProgressBytesText = string.Empty;
            RefreshFromDisk(updateStatus: false);
            if (!IsError && IsInstalled)
            {
                StatusText = "已安装";
            }

            NotifyStateChanged();
        }
    }

    /// <summary>计算并展示 SHA256；目录配置了期望值时给出是否一致。</summary>
    public async Task VerifyAsync()
    {
        if (_manager is null || !IsInstalled || IsBusy)
        {
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsBusy = true;
        IsError = false;
        StatusText = "正在计算 SHA256…";

        try
        {
            string hash = await _manager.ComputeSha256Async(Descriptor, _cts.Token).ConfigureAwait(true);
            if (Descriptor.HasSha256)
            {
                bool ok = string.Equals(hash, Descriptor.NormalizedSha256, StringComparison.OrdinalIgnoreCase);
                ShaText = $"SHA256 {hash}";
                StatusText = ok ? "校验通过" : "校验不一致";
                IsError = !ok;
                if (!ok)
                {
                    _report("模型校验不一致", $"{DisplayName} 的 SHA256 与目录不符，建议删除后重新下载。", true);
                }
                else
                {
                    _report("模型校验通过", $"{DisplayName} 的 SHA256 与目录一致。", false);
                }
            }
            else
            {
                ShaText = $"SHA256 {hash}";
                StatusText = "已计算 SHA256（目录未配置期望值）";
                _report("SHA256 已计算", $"{DisplayName}：{hash}", false);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "校验已取消";
        }
        catch (Exception ex)
        {
            MarkError(ex.Message);
            _report("模型校验失败", $"{DisplayName}：{ex.Message}", true);
        }
        finally
        {
            IsBusy = false;
            RefreshFromDisk(updateStatus: false);
        }
    }

    public void Cancel()
    {
        try
        {
            _cts?.Cancel();
            StatusText = "正在取消…";
        }
        catch (ObjectDisposedException)
        {
            // 操作已结束，忽略
        }
    }

    private void Delete()
    {
        if (_manager is null || IsBusy)
        {
            return;
        }

        if (!_confirm($"确定删除模型“{DisplayName}”？\n文件将从本地移除，之后可重新下载。"))
        {
            return;
        }

        try
        {
            bool deleted = _manager.DeleteModel(Descriptor.Id);
            ShaText = string.Empty;
            ErrorText = string.Empty;
            IsError = false;
            RefreshFromDisk(updateStatus: true);
            _report("模型已删除", deleted ? $"{DisplayName} 已从本地删除。" : $"{DisplayName} 之前未安装，已清理临时文件。", false);
            UiLog.Info($"模型“{DisplayName}”已删除。", "模型");
        }
        catch (Exception ex)
        {
            MarkError(ex.Message);
            _report("删除模型失败", $"{DisplayName}：{ex.Message}", true);
        }
        finally
        {
            NotifyStateChanged();
        }
    }

    private void MarkError(string message)
    {
        IsError = true;
        ErrorText = message;
        StatusText = "失败";
    }

    private void OnUnexpected(string title, Exception ex)
    {
        MarkError(ex.Message);
        _report(title, $"{DisplayName}：{ex.Message}", true);
        UiLog.Error($"{title}：{ex.Message}", "模型");
        IsBusy = false;
    }

    private void NotifyStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("模型状态通知失败", ex);
        }
    }

    private void RefreshCommands()
    {
        (InstallCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (DeleteCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (VerifyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }
}
