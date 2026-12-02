using System.Windows;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.Docking;

/// <summary>
/// 轻量停靠管理器（骨架）：
/// - 注册 DockPanelHost 后，由它负责把面板内容移入/移出 FloatingPanelWindow；
/// - 同一面板只允许一个浮动实例；关闭浮动窗口即召回，不销毁内容；
/// - 布局状态由 LayoutStore 原子持久化；主窗口关闭时强制关闭所有浮动窗口。
/// 首版边界：只做“固定插槽 + 单面板浮动”，不做任意标签撕裂/嵌套 Dock（与规范 2.10 一致）。
/// </summary>
public sealed class DockHost : IDisposable
{
    private readonly Window _owner;
    private readonly Dictionary<string, DockPanelHost> _panels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FloatingPanelWindow> _floating = new(StringComparer.OrdinalIgnoreCase);
    private readonly LayoutStore _layoutStore = new();
    private bool _disposed;

    public DockHost(Window owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    /// <summary>浮动窗口集合变化（用于节流保存布局）。</summary>
    public event Action? FloatingChanged;

    public void Register(DockPanelHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (string.IsNullOrWhiteSpace(host.PanelId))
        {
            throw new ArgumentException("面板必须有 PanelId 才能注册。", nameof(host));
        }

        _panels[host.PanelId] = host;
        host.FloatRequested += OnFloatRequested;
        host.RedockRequested += OnRedockRequested;
    }

    public bool IsFloating(string panelId)
    {
        return _floating.ContainsKey(panelId);
    }

    /// <summary>浮动面板；bounds 为空时使用窗口右下方默认位置。</summary>
    public void Float(string panelId, Rect? bounds = null, bool quiet = false)
    {
        if (_disposed || _floating.ContainsKey(panelId) || !_panels.TryGetValue(panelId, out DockPanelHost? host))
        {
            return;
        }

        object content = host.Content;
        if (content is null)
        {
            return;
        }

        object? dataContext = host.DataContext;

        // 先把内容与宿主分离，再交给浮动窗口；XAML 名称域保留在元素上，绑定继续工作。
        host.Content = null;
        host.SetFloating(true);

        try
        {
            var window = new FloatingPanelWindow(panelId, host.Title, content, bounds, _owner, dataContext);
            window.RedockRequested += (_, _) => Redock(panelId);
            _floating[panelId] = window;
            window.Show();

            AppLog.Info($"面板“{host.Title}”已浮动。");
            if (!quiet)
            {
                FloatingChanged?.Invoke();
            }
        }
        catch (Exception ex)
        {
            // 浮动失败时把内容放回，保持界面可用
            AppLog.Error("浮动面板失败", ex);
            host.Content = content;
            host.SetFloating(false);
            if (_floating.TryGetValue(panelId, out FloatingPanelWindow? failed))
            {
                _floating.Remove(panelId);
                try
                {
                    failed.CloseForReal();
                }
                catch (Exception closeEx)
                {
                    AppLog.Warn($"关闭失败浮动窗口失败：{closeEx.Message}");
                }
            }
        }
    }

    /// <summary>召回浮动面板并把内容放回宿主。</summary>
    public void Redock(string panelId, bool quiet = false)
    {
        if (!_floating.TryGetValue(panelId, out FloatingPanelWindow? window))
        {
            if (_panels.TryGetValue(panelId, out DockPanelHost? orphan) && orphan.IsFloating)
            {
                orphan.SetFloating(false);
            }

            return;
        }

        object? content = window.Content;
        window.Content = null;
        _floating.Remove(panelId);

        if (_panels.TryGetValue(panelId, out DockPanelHost? host))
        {
            host.Content = content;
            host.SetFloating(false);
        }

        try
        {
            window.CloseForReal();
            AppLog.Info($"面板“{panelId}”已召回。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"关闭浮动窗口失败：{ex.Message}");
        }

        if (!quiet)
        {
            FloatingChanged?.Invoke();
        }
    }

    /// <summary>召回所有浮动面板（重置布局/关闭应用前使用）。</summary>
    public void RedockAll()
    {
        foreach (string panelId in _floating.Keys.ToList())
        {
            Redock(panelId, quiet: true);
        }
    }

    /// <summary>启动时按布局恢复浮动面板（不触发保存，避免启动即写盘）。</summary>
    public void RestoreFloating(UiLayoutState state)
    {
        if (state.Floating is null)
        {
            return;
        }

        foreach (FloatingLayout floating in state.Floating.Values)
        {
            if (string.IsNullOrWhiteSpace(floating.Id))
            {
                continue;
            }

            Float(
                floating.Id,
                new Rect(floating.Left, floating.Top, floating.Width, floating.Height),
                quiet: true);
        }
    }

    /// <summary>把当前浮动窗口边界写回布局对象。</summary>
    public void CaptureFloating(UiLayoutState state)
    {
        state.Floating ??= new Dictionary<string, FloatingLayout>(StringComparer.OrdinalIgnoreCase);
        state.Floating.Clear();

        foreach ((string id, FloatingPanelWindow window) in _floating)
        {
            Rect bounds = window.CurrentBounds;
            state.Floating[id] = new FloatingLayout
            {
                Id = id,
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
            };
        }
    }

    public UiLayoutState LoadLayout()
    {
        return _layoutStore.Load();
    }

    public void SaveLayout(UiLayoutState state)
    {
        CaptureFloating(state);
        _layoutStore.Save(state);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (DockPanelHost host in _panels.Values)
        {
            host.FloatRequested -= OnFloatRequested;
            host.RedockRequested -= OnRedockRequested;
        }

        foreach (FloatingPanelWindow window in _floating.Values.ToList())
        {
            try
            {
                window.CloseForReal();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"关闭浮动窗口失败：{ex.Message}");
            }
        }

        _floating.Clear();
        _panels.Clear();
    }

    private void OnFloatRequested(object? sender, EventArgs e)
    {
        if (sender is DockPanelHost host)
        {
            Float(host.PanelId);
        }
    }

    private void OnRedockRequested(object? sender, EventArgs e)
    {
        if (sender is DockPanelHost host)
        {
            Redock(host.PanelId);
        }
    }
}
