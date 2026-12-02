using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace LumaCraft.Studio.MVVM;

/// <summary>
/// 最小可用的 MVVM 通知基类（手写，不引入 MVVM 框架）。
/// SetProperty 统一做相等判断，避免无意义的 UI 重绘。
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        try
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
        catch (Exception ex)
        {
            // 订阅方异常不得把状态变更变成崩溃；记录后继续
            Services.AppLog.Error("属性变更通知处理失败", ex);
        }
    }

    /// <summary>通知多个派生属性（计算属性刷新时使用）。</summary>
    protected void RaiseAll(params string[] propertyNames)
    {
        foreach (string name in propertyNames)
        {
            OnPropertyChanged(name);
        }
    }
}
