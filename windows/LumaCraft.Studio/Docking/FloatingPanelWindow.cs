using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.Docking;

/// <summary>
/// 浮动面板窗口：标准可缩放标题栏、始终位于主窗口之上、单实例（由 DockHost 保证）。
/// 关闭窗口不销毁内容，而是触发 RedockRequested 把内容放回宿主面板。
/// 位置/尺寸在创建时按主屏工作区夹取，避免多显示器拔除后落在屏幕外。
/// </summary>
public sealed class FloatingPanelWindow : Window
{
    private readonly string _panelId;
    private bool _allowClose;

    public FloatingPanelWindow(
        string panelId,
        string title,
        object content,
        Rect? bounds,
        Window owner,
        object? dataContext)
    {
        _panelId = panelId;

        Title = $"LumaCraft Studio — {title}";
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        MinWidth = 360;
        MinHeight = 260;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        // 浮动窗口同样继承 UI 字体，避免失去 TextBlock 默认字体后回退到 Segoe UI。
        FontFamily = Application.Current?.TryFindResource("UiFont") as FontFamily
                     ?? new FontFamily("Segoe UI");

        // 主题画笔可能尚未初始化（极早期调用）；回退到深色底。
        Background = (Application.Current?.TryFindResource("Token.WindowBackgroundBrush")
                      ?? Application.Current?.TryFindResource("Token.BgBaseBrush")) as Brush
                     ?? new SolidColorBrush(Color.FromRgb(0x0F, 0x11, 0x15));

        Rect target = bounds ?? new Rect(
            owner.Left + 80,
            owner.Top + 80,
            420,
            520);
        target = ClampToWorkArea(target, owner);

        Left = target.Left;
        Top = target.Top;
        Width = target.Width;
        Height = target.Height;

        if (owner.IsLoaded)
        {
            Owner = owner;
        }

        DataContext = dataContext;
        Content = content;
    }

    public string PanelId => _panelId;

    public event EventHandler? RedockRequested;

    public Rect CurrentBounds => new(Left, Top, Math.Max(MinWidth, Width), Math.Max(MinHeight, Height));

    /// <summary>真正关闭窗口（召回/应用退出时），不触发 RedockRequested。</summary>
    public void CloseForReal()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            // 用户点标题栏关闭：隐藏并请求召回，内容状态保留
            e.Cancel = true;
            Hide();
            RedockRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        base.OnClosing(e);
    }

    private static Rect ClampToWorkArea(Rect bounds, Window owner)
    {
        Rect workArea;
        try
        {
            workArea = SystemParameters.WorkArea;
            if (workArea.Width < 320 || workArea.Height < 240)
            {
                workArea = new Rect(0, 0, 1280, 720);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            workArea = new Rect(0, 0, 1280, 720);
        }

        double width = Math.Clamp(bounds.Width, 360, Math.Max(360, workArea.Width));
        double height = Math.Clamp(bounds.Height, 260, Math.Max(260, workArea.Height));
        double left = Math.Clamp(bounds.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - width));
        double top = Math.Clamp(bounds.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));

        // 若保存位置完全不可见，回退到主窗口附近（不静默丢到屏幕外）
        if (left + width < workArea.Left + 120 || top + height < workArea.Top + 80)
        {
            left = Math.Clamp(owner.Left + 80, workArea.Left, Math.Max(workArea.Left, workArea.Right - width));
            top = Math.Clamp(owner.Top + 80, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));
        }

        return new Rect(left, top, width, height);
    }
}
