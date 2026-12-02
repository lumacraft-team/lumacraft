using System.Windows.Threading;
using LumaCraft.Studio.MVVM;

namespace LumaCraft.Studio.ViewModels;

/// <summary>
/// 非阻塞错误横幅。显示在内容区顶部，不拦截操作；支持展开详情与手动关闭。
/// 自动隐藏（错误 12 秒 / 提示 7 秒），由 DispatcherTimer 在 UI 线程收尾。
/// </summary>
public sealed class BannerViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer;
    private bool _isVisible;
    private bool _isError = true;
    private string _title = string.Empty;
    private string _message = string.Empty;
    private string _detail = string.Empty;
    private bool _isDetailVisible;

    public BannerViewModel()
    {
        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            IsVisible = false;
        };

        DismissCommand = new RelayCommand(() => IsVisible = false);
        ToggleDetailCommand = new RelayCommand(() => IsDetailVisible = !IsDetailVisible);
    }

    public RelayCommand DismissCommand { get; }

    public RelayCommand ToggleDetailCommand { get; }

    public bool IsVisible
    {
        get => _isVisible;
        private set => SetProperty(ref _isVisible, value);
    }

    public bool IsError
    {
        get => _isError;
        private set => SetProperty(ref _isError, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    public string Detail
    {
        get => _detail;
        private set
        {
            if (SetProperty(ref _detail, value))
            {
                OnPropertyChanged(nameof(HasDetail));
            }
        }
    }

    public bool HasDetail => !string.IsNullOrWhiteSpace(_detail);

    public bool IsDetailVisible
    {
        get => _isDetailVisible;
        private set => SetProperty(ref _isDetailVisible, value);
    }

    public void Show(string title, string message, string? detail = null, bool isError = true)
    {
        Title = title ?? string.Empty;
        Message = message ?? string.Empty;
        Detail = detail ?? string.Empty;
        IsError = isError;
        IsDetailVisible = false;
        IsVisible = true;

        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(isError ? 12 : 7);
        _timer.Start();
    }

    public void Hide()
    {
        _timer.Stop();
        IsVisible = false;
    }
}
