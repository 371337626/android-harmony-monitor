using System;
using System.Windows;
using AdbMonitor.App.ViewModels;

namespace AdbMonitor.App;

public partial class App : Application
{
    private SingleInstanceCoordinator? _singleInstance;
    internal ServicesHost Services { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash("AppDomain.UnhandledException", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            LogCrash("UnobservedTaskException", args.Exception);

        // 最早阶段完成单实例判断：互斥量已存在时直接退出，不创建任何窗口/线程
        _singleInstance = new SingleInstanceCoordinator(
            "AdbMonitor.SingleInstance",
            "AdbMonitor.ActivateExistingInstance");
        if (!_singleInstance.IsPrimary)
        {
            _singleInstance.RequestActivation();
            Shutdown();
            return;
        }

        // 统一设置服务；主题在任何控件创建前恢复（含"跟随系统"解析）
        Services = new ServicesHost();
        ApplyTheme(Services.Settings.GetString("theme"));

        var mainVm = new MainViewModel(Services);
        var window = new MainWindow { DataContext = mainVm };
        MainWindow = window;
        _singleInstance.ActivationRequested += () =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() => RestoreMainWindow(window));
        };
        _singleInstance.StartListening();
        window.Show();
        _ = Services.StartAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Services?.Dispose(); } catch { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static void RestoreMainWindow(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    /// <summary>解析后的主题（含"跟随系统"），供标题栏等 Win32 外观使用。</summary>
    public static bool IsDarkThemeResolved { get; private set; }

    /// <summary>运行时切换主题（浅/深/跟随系统）。</summary>
    public static void ApplyTheme(string theme)
    {
        var resolved = theme switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => IsSystemDark() ? "dark" : "light",
        };
        IsDarkThemeResolved = resolved == "dark";
        if (Current is not App app) return;
        var dicts = app.Resources.MergedDictionaries;
        if (dicts.Count == 0) return;
        var source = resolved == "dark" ? "Themes/Dark.xaml" : "Themes/Light.xaml";
        if (dicts[0].Source?.OriginalString != source)
        {
            dicts[0] = new ResourceDictionary { Source = new Uri(source, UriKind.Relative) };
        }
        foreach (Window window in app.Windows) TitleBarTheme.Apply(window);
    }

    private static bool IsSystemDark()
    {
        try
        {
            var key = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            return key is int v && v == 0;
        }
        catch { return false; }
    }

    private static void LogCrash(string kind, Exception? exc)
        // 崩溃日志同样走有界自清理：崩溃循环时这个文件本来会一条条无限追加下去
        => AdbMonitor.Core.Diagnostics.RotatingLog.AppendLine(CrashLogName,
            $"[{DateTime.Now:HH:mm:ss}] {kind}: {exc}");

    public const string CrashLogName = "adb-monitor-crash.log";
}
