using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DemocracyCT.Services;

/// <summary>
/// 控制无边框置顶磁贴的鼠标穿透（WS_EX_TRANSPARENT）与 Alt+Tab 隐藏（WS_EX_TOOLWINDOW）。
/// </summary>
public static class WindowHelper
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private const uint NoSize = 0x1, NoMove = 0x2, NoZOrder = 0x4, NoActivate = 0x10;

    public static void RestorePosition(Window window, int x, int y)
    {
        // Screen coordinates and working areas use the same pixel units, including negative monitor origins.
        var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(x, y)).WorkingArea;
        if (!area.Contains(x, y)) area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
        int width = (int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX);
        int height = (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY);
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - height));
        SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, x, y, 0, 0, NoSize | NoZOrder | NoActivate);
    }

    public static void LowerWithoutActivation(Window window)
    {
        // HWND_BOTTOM: removing Topmost alone can leave the HUD above the focused application.
        SetWindowPos(new WindowInteropHelper(window).Handle, new IntPtr(1), 0, 0, 0, 0, NoSize | NoMove | NoActivate);
    }

    public static void ConfigureAsHudToolWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
    }

    public static void SetClickThrough(Window window, bool enable)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if (enable)
        {
            exStyle |= WS_EX_TRANSPARENT;
        }
        else
        {
            exStyle &= ~WS_EX_TRANSPARENT;
        }
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
    }
}
