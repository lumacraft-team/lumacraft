using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.Docking;

/// <summary>单个浮动面板的持久化状态。</summary>
public sealed class FloatingLayout
{
    public string Id { get; set; } = string.Empty;
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; } = 420;
    public double Height { get; set; } = 520;
}

/// <summary>窗口位置状态。</summary>
public sealed class WindowLayout
{
    public double Left { get; set; } = 100;
    public double Top { get; set; } = 80;
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 820;
    public string State { get; set; } = "Normal";
}

/// <summary>
/// 壳层布局状态（schemaVersion=1，字段与规范 2.11 对齐的精简骨架）。
/// 只保存面板宽度、日志可见性与浮动窗口，不保存页面内部工作流数据。
/// </summary>
public sealed class UiLayoutState
{
    public int SchemaVersion { get; set; } = 1;
    public WindowLayout Window { get; set; } = new();
    public double LibraryWidth { get; set; } = 272;
    public double InspectorWidth { get; set; } = 360;
    public bool LibraryVisible { get; set; } = true;
    public bool InspectorVisible { get; set; } = true;
    public bool LogVisible { get; set; }
    public double LogHeight { get; set; } = 176;
    public string ActiveTab { get; set; } = "gallery";
    public Dictionary<string, FloatingLayout> Floating { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>把越界值夹回安全范围；返回是否修正。</summary>
    public bool Normalize()
    {
        bool changed = false;

        if (Window is null)
        {
            Window = new WindowLayout();
            changed = true;
        }

        double width = Math.Clamp(Window.Width, 1100, 6000);
        double height = Math.Clamp(Window.Height, 700, 4000);
        if (!NearlyEqual(width, Window.Width) || !NearlyEqual(height, Window.Height))
        {
            changed = true;
        }

        Window.Width = width;
        Window.Height = height;
        Window.State = Window.State is "Maximized" ? "Maximized" : "Normal";

        double libraryWidth = Math.Clamp(LibraryWidth, 208, 420);
        double inspectorWidth = Math.Clamp(InspectorWidth, 296, 440);
        double logHeight = Math.Clamp(LogHeight, 136, 280);
        if (!NearlyEqual(libraryWidth, LibraryWidth) ||
            !NearlyEqual(inspectorWidth, InspectorWidth) ||
            !NearlyEqual(logHeight, LogHeight))
        {
            changed = true;
        }

        LibraryWidth = libraryWidth;
        InspectorWidth = inspectorWidth;
        LogHeight = logHeight;
        ActiveTab = string.IsNullOrWhiteSpace(ActiveTab) ? "gallery" : ActiveTab;

        Rect workArea = GetWorkArea(Window.Left, Window.Top, Window.Width, Window.Height);
        double left = Math.Clamp(Window.Left, workArea.Left - 8, workArea.Right - 160);
        double top = Math.Clamp(Window.Top, workArea.Top - 8, workArea.Bottom - 80);
        if (!NearlyEqual(left, Window.Left) || !NearlyEqual(top, Window.Top))
        {
            changed = true;
        }

        Window.Left = left;
        Window.Top = top;

        Floating ??= new Dictionary<string, FloatingLayout>(StringComparer.OrdinalIgnoreCase);
        foreach (FloatingLayout floating in Floating.Values)
        {
            if (floating is null)
            {
                continue;
            }

            floating.Width = Math.Clamp(floating.Width, 360, 2000);
            floating.Height = Math.Clamp(floating.Height, 260, 1600);
            Rect floatingWork = GetWorkArea(floating.Left, floating.Top, floating.Width, floating.Height);
            floating.Left = Math.Clamp(floating.Left, floatingWork.Left - 8, floatingWork.Right - 120);
            floating.Top = Math.Clamp(floating.Top, floatingWork.Top - 8, floatingWork.Bottom - 60);
        }

        return changed;
    }

    private static bool NearlyEqual(double a, double b)
    {
        return Math.Abs(a - b) < 0.5;
    }

    private static Rect GetWorkArea(double left, double top, double width, double height)
    {
        try
        {
            // 主窗口可能跨屏，这里取虚拟桌面范围做保守校验，避免把窗口夹到主屏之外。
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualTop = SystemParameters.VirtualScreenTop;
            double virtualWidth = SystemParameters.VirtualScreenWidth;
            double virtualHeight = SystemParameters.VirtualScreenHeight;
            if (virtualWidth >= 320 && virtualHeight >= 240)
            {
                return new Rect(virtualLeft, virtualTop, virtualWidth, virtualHeight);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 回退到主屏工作区
        }

        Rect workArea = SystemParameters.WorkArea;
        if (workArea.Width < 320 || workArea.Height < 240)
        {
            workArea = new Rect(0, 0, 1280, 720);
        }

        return workArea;
    }
}

/// <summary>
/// ui-layout.json 读写：原子写入（临时文件 + 替换）、大小/版本校验、失败回退默认布局。
/// 文件损坏时保留原文件为 .bak，避免用户布局被静默覆盖。
/// </summary>
public sealed class LayoutStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
    };

    public string FilePath => AppPaths.UiLayoutPath;

    public UiLayoutState Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new UiLayoutState();
            }

            var info = new FileInfo(FilePath);
            if (info.Length <= 0 || info.Length > 512 * 1024)
            {
                BackupAndLog("布局文件大小异常");
                return new UiLayoutState();
            }

            string json = File.ReadAllText(FilePath, Encoding.UTF8);
            UiLayoutState? state = JsonSerializer.Deserialize<UiLayoutState>(json, JsonOptions);
            if (state is null)
            {
                BackupAndLog("布局文件内容为空");
                return new UiLayoutState();
            }

            if (state.SchemaVersion is < 1 or > 1)
            {
                BackupAndLog($"布局 schemaVersion={state.SchemaVersion} 不受支持");
                return new UiLayoutState();
            }

            if (state.Normalize())
            {
                AppLog.Warn("布局中存在越界值，已修正到安全范围。");
            }

            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            AppLog.Error("读取布局失败，使用默认布局", ex);
            BackupAndLog("布局文件解析失败");
            return new UiLayoutState();
        }
    }

    public void Save(UiLayoutState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Normalize();

        string tempPath = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(AppPaths.RootDirectory);
            string json = JsonSerializer.Serialize(state, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Error("保存布局失败", ex);
            TryDelete(tempPath);
        }
    }

    private void BackupAndLog(string reason)
    {
        AppLog.Warn($"{reason}，使用默认布局。");
        try
        {
            if (File.Exists(FilePath))
            {
                string backup = FilePath + ".bak";
                File.Copy(FilePath, backup, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"备份损坏布局失败：{ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响主流程
        }
    }
}
