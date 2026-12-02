using System.Windows.Input;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.MVVM;

/// <summary>同步命令：包装 Action / Func，供按钮与快捷键绑定。</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;
    private bool _lastCanExecute = true;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter)
    {
        bool value = _canExecute?.Invoke() ?? true;
        _lastCanExecute = value;
        return value;
    }

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
        {
            _execute();
        }
    }

    public void RaiseCanExecuteChanged()
    {
        try
        {
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppLog.Error("命令状态通知失败", ex);
        }
    }

    /// <summary>仅在状态确实变化时触发，减少无谓刷新。</summary>
    public void RefreshIfChanged()
    {
        bool value = _canExecute?.Invoke() ?? true;
        if (value != _lastCanExecute)
        {
            _lastCanExecute = value;
            RaiseCanExecuteChanged();
        }
    }
}

/// <summary>
/// 异步命令：执行期间自动禁用自身，防止重复点击；取消视为正常结束，
/// 其他异常交给 onError（由 ViewModel 转成非阻塞横幅），绝不让异常逃逸到 UI 线程。
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private bool _isRunning;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged;

    public bool IsRunning => _isRunning;

    public bool CanExecute(object? parameter) => !_isRunning && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (_isRunning || !(_canExecute?.Invoke() ?? true))
        {
            return;
        }

        _isRunning = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute();
        }
        catch (OperationCanceledException)
        {
            // 用户取消：不视为错误，由具体流程更新状态栏
        }
        catch (Exception ex)
        {
            if (_onError is not null)
            {
                try
                {
                    _onError(ex);
                }
                catch (Exception inner)
                {
                    AppLog.Error("异步命令错误处理失败", inner);
                }
            }
            else
            {
                AppLog.Error("异步命令执行失败", ex);
            }
        }
        finally
        {
            _isRunning = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged()
    {
        try
        {
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppLog.Error("异步命令状态通知失败", ex);
        }
    }
}
