using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 剪映文件系统级衔接。
///
/// 明确的合规边界：不注入剪映进程、不调用其未公开 API、不改剪映配置。
/// 只做三件事：打开导出目录、复制路径到剪贴板、按用户配置启动剪映可执行文件。
/// 每个操作都带参数校验与异常兜底，返回用户可读的结果。
/// </summary>
public static class JianyingService
{
    /// <summary>打开目录（资源管理器）。返回 (是否成功, 提示)。</summary>
    public static (bool Ok, string Message) OpenDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return (false, "尚未设置剪映导出目录，请先在设置中配置。");
        }

        try
        {
            string fullPath = Path.GetFullPath(directory);
            if (!Directory.Exists(fullPath))
            {
                return (false, $"导出目录不存在：{fullPath}");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(fullPath);
            Process.Start(startInfo);
            return (true, "已打开导出目录。");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or Win32Exception
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            AppLog.Error("打开导出目录失败", ex);
            return (false, $"打开目录失败：{ex.Message}");
        }
    }

    /// <summary>在资源管理器中选中文件。</summary>
    public static (bool Ok, string Message) RevealFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, "没有可定位的成片文件。");
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // explorer 的 /select 语法要求路径与参数同token，Windows 文件名不允许双引号，无注入风险
            startInfo.ArgumentList.Add($"/select,\"{Path.GetFullPath(filePath)}\"");
            Process.Start(startInfo);
            return (true, "已在资源管理器中定位文件。");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or Win32Exception
                                       or UnauthorizedAccessException or NotSupportedException)
        {
            AppLog.Error("定位成片文件失败", ex);
            return (false, $"定位文件失败：{ex.Message}");
        }
    }

    /// <summary>复制路径到剪贴板（UI 线程调用）。</summary>
    public static (bool Ok, string Message) CopyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (false, "路径为空，无法复制。");
        }

        try
        {
            Clipboard.SetText(path);
            return (true, "路径已复制到剪贴板。");
        }
        catch (Exception ex) when (ex is COMException or ExternalException or ArgumentException)
        {
            AppLog.Error("复制路径失败", ex);
            return (false, $"复制失败（剪贴板被其他程序占用？）：{ex.Message}");
        }
    }

    /// <summary>启动剪映可执行文件（UseShellExecute，不注入进程）。</summary>
    public static (bool Ok, string Message) Launch(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return (false, "尚未配置剪映可执行文件路径。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(exePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (false, $"剪映路径非法：{ex.Message}");
        }

        if (!File.Exists(fullPath))
        {
            return (false, $"剪映可执行文件不存在：{fullPath}");
        }

        if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "剪映路径必须指向 .exe 文件。");
        }

        try
        {
            string? workingDirectory = Path.GetDirectoryName(fullPath);
            var startInfo = new ProcessStartInfo
            {
                FileName = fullPath,
                UseShellExecute = true,
                WorkingDirectory = workingDirectory ?? string.Empty
            };
            Process.Start(startInfo);
            return (true, "已启动剪映（仅启动，不注入进程）。");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
                                       or IOException or UnauthorizedAccessException)
        {
            AppLog.Error("启动剪映失败", ex);
            return (false, $"启动剪映失败：{ex.Message}");
        }
    }
}
