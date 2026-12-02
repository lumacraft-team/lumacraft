using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumaCraft.Studio.MVVM;

namespace LumaCraft.Studio.Docking;

/// <summary>
/// 可停靠面板宿主：标题栏 + 内容 + 浮动占位。
/// 使用 ContentControl 派生（模板在 Themes/Components.xaml），XAML 中嵌套的内容仍属于主窗口名称域，
/// 这样左栏列表、日志列表等既有 x:Name 字段无需搬家。
/// 浮动时由 DockHost 把 Content 移交给 FloatingPanelWindow；原位置显示“召回”占位。
/// </summary>
public class DockPanelHost : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(DockPanelHost), new PropertyMetadata("面板"));

    public static readonly DependencyProperty PanelIdProperty = DependencyProperty.Register(
        nameof(PanelId), typeof(string), typeof(DockPanelHost), new PropertyMetadata("panel"));

    public static readonly DependencyProperty CanFloatProperty = DependencyProperty.Register(
        nameof(CanFloat), typeof(bool), typeof(DockPanelHost), new PropertyMetadata(true, OnFloatStateChanged));

    public static readonly DependencyProperty CanCollapseProperty = DependencyProperty.Register(
        nameof(CanCollapse), typeof(bool), typeof(DockPanelHost), new PropertyMetadata(true));

    public static readonly DependencyProperty IsFloatingProperty = DependencyProperty.Register(
        nameof(IsFloating), typeof(bool), typeof(DockPanelHost), new PropertyMetadata(false, OnFloatStateChanged));

    public DockPanelHost()
    {
        FloatCommand = new RelayCommand(
            () => FloatRequested?.Invoke(this, EventArgs.Empty),
            () => CanFloat && !IsFloating);
        CollapseCommand = new RelayCommand(
            () => CollapseRequested?.Invoke(this, EventArgs.Empty),
            () => CanCollapse);
        RedockCommand = new RelayCommand(
            () => RedockRequested?.Invoke(this, EventArgs.Empty),
            () => IsFloating);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string PanelId
    {
        get => (string)GetValue(PanelIdProperty);
        set => SetValue(PanelIdProperty, value);
    }

    public bool CanFloat
    {
        get => (bool)GetValue(CanFloatProperty);
        set => SetValue(CanFloatProperty, value);
    }

    public bool CanCollapse
    {
        get => (bool)GetValue(CanCollapseProperty);
        set => SetValue(CanCollapseProperty, value);
    }

    public bool IsFloating
    {
        get => (bool)GetValue(IsFloatingProperty);
        set => SetValue(IsFloatingProperty, value);
    }

    public ICommand FloatCommand { get; }
    public ICommand CollapseCommand { get; }
    public ICommand RedockCommand { get; }

    public event EventHandler? FloatRequested;
    public event EventHandler? CollapseRequested;
    public event EventHandler? RedockRequested;

    internal void SetFloating(bool value)
    {
        IsFloating = value;
    }

    private static void OnFloatStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockPanelHost host)
        {
            (host.FloatCommand as RelayCommand)?.RefreshIfChanged();
            (host.RedockCommand as RelayCommand)?.RefreshIfChanged();
        }
    }
}
