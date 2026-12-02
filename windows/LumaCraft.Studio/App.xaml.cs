using System.Windows;
using System.Windows.Threading;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using LumaCraft.Studio.Views;

namespace LumaCraft.Studio;

/// <summary>
/// 应用入口：准备目录与日志、加载模型目录与设置、构建主窗口，
/// 并挂接三条全局异常防线（UI 线程 / 非 UI 线程 / 未观察的 Task），防止闪退。
/// </summary>
public partial class App : Application
{
    private StudioContext? _context;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        AppPaths.EnsureDirectories();
        AppLog.Initialize();

        try
        {
            var settingsStore = new SettingsStore();
            StudioSettings settings = settingsStore.Load();

            // 主题必须在创建主窗口前应用：旧版 StaticResource 画笔在窗口加载时解析，
            // 晚于窗口创建再换肤会导致首批控件保持默认深色。
            ThemeService.ConfigureBackground(
                settings.BackgroundImagePath,
                settings.BackgroundDim,
                settings.BackgroundBlur);
            ThemeService.Apply(settings.ThemeId);

            _context = new StudioContext(settings, settingsStore, NodeRegistry.CreateDefault());
            _context.LoadModels();

            // 手机同步服务随 Studio 自动开启；失败不阻断主程序（错误在“手机同步”窗口可见）
            _context.StartPhoneSync();

            var viewModel = new MainViewModel(_context, Confirm);
            var window = new MainWindow { DataContext = viewModel };
            MainWindow = window;
            window.Show();

            // 初始化在窗口显示后异步进行，启动阶段不被模型/工作流 IO 阻塞
            _ = viewModel.InitializeAsync();

            // 支持命令行直接打开图片（例如从资源管理器“打开方式”或自动化冒烟测试）
            try
            {
                string[] startupImages = e.Args.Where(AppPaths.IsSupportedImage).ToArray();
                if (startupImages.Length > 0)
                {
                    _ = viewModel.ImportFilesAsync(startupImages);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("处理启动参数失败", ex);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("应用启动失败", ex);
            MessageBox.Show(
                $"LumaCraft Studio 启动失败：{ex.Message}\n\n日志：{AppLog.CurrentLogPath}",
                "LumaCraft Studio",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _context?.Dispose();
            AppLog.Info("应用退出。");
        }
        catch (Exception ex)
        {
            AppLog.Error("应用退出清理失败", ex);
        }

        base.OnExit(e);
    }

    private bool Confirm(string message)
    {
        try
        {
            Window? owner = MainWindow;
            MessageBoxResult result = owner is null
                ? MessageBox.Show(
                    message, "LumaCraft Studio", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(
                    owner, message, "LumaCraft Studio", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No);
            return result == MessageBoxResult.Yes;
        }
        catch (Exception ex)
        {
            AppLog.Error("确认对话框失败", ex);
            return false;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("UI 线程未处理异常", e.Exception);
        e.Handled = true;
        ShowFatalBanner("界面线程发生未处理错误", e.Exception);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            AppLog.Error("非 UI 线程未处理异常", exception);
        }
        else
        {
            AppLog.Error($"非 UI 线程未处理异常：{e.ExceptionObject}");
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("未观察的后台任务异常", e.Exception);
        e.SetObserved();
    }

    private void ShowFatalBanner(string title, Exception exception)
    {
        try
        {
            if (MainWindow?.DataContext is MainViewModel viewModel)
            {
                viewModel.ShowBanner(title, exception.Message, exception.ToString(), true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("展示错误横幅失败", ex);
        }
    }
}
