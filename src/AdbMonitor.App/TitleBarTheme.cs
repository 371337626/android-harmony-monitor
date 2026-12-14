using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AdbMonitor.App;

/// <summary>让系统标题栏（DWM 沉浸式深色）跟随应用主题，避免深色主题下标题栏仍是白色。</summary>
internal static class TitleBarTheme
{
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>在窗口构造时调用：HWND 创建后立即套用当前主题，之后主题切换由 App.ApplyTheme 广播。</summary>
    public static void Attach(Window window)
        => window.SourceInitialized += (_, _) => Apply(window);

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var enabled = App.IsDarkThemeResolved ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, UseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
        {
            var legacy = enabled;
            DwmSetWindowAttribute(hwnd, UseImmersiveDarkModeBefore20H1, ref legacy, sizeof(int));
        }
    }
}
