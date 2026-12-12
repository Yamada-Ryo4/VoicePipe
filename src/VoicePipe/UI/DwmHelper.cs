using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VoicePipe.UI;

/// <summary>启用 Windows 10/11 原生沉浸式深/浅色标题栏（DWMWA_USE_IMMERSIVE_DARK_MODE）。</summary>
internal static class DwmHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyTitleBarTheme(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int value = isDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
        }
        catch
        {
            // 旧版系统不支持 DWM 暗色标题栏时安全忽略
        }
    }
}
