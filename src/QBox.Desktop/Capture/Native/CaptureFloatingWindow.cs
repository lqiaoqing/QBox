using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace QBox.Desktop.Capture;

/// <summary>
/// 原生截图画布的小尺寸 WPF 浮层基类辅助：
/// 负责 Owner 绑定、非激活鼠标点击（不抢占画布焦点）、鼠标穿透及 WarmTheme 兜底加载。
/// </summary>
internal static class CaptureFloatingWindow
{
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTransparent = 0x00000020;

    internal static void EnsureWarmTheme(Window window)
    {
        if (Application.Current?.TryFindResource("WarmSurface") != null) return;
        var uri = new Uri("pack://application:,,,/QBox.Desktop;component/WarmTheme.xaml", UriKind.Absolute);
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = uri });
    }

    internal static void Configure(Window window, nint ownerHwnd, bool hitTestTransparent = false, bool allowActivate = false)
    {
        window.WindowStyle = WindowStyle.None;
        window.AllowsTransparency = true;
        window.ResizeMode = ResizeMode.NoResize;
        window.ShowInTaskbar = false;
        window.ShowActivated = allowActivate;
        window.Topmost = true;
        window.UseLayoutRounding = true;
        window.SnapsToDevicePixels = true;

        if (ownerHwnd != 0)
            new WindowInteropHelper(window).Owner = ownerHwnd;

        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == 0) return;

            var exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() | WsExToolWindow;
            if (!allowActivate) exStyle |= WsExNoActivate;
            if (hitTestTransparent) exStyle |= WsExTransparent;
            SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle));

            if (!allowActivate && HwndSource.FromHwnd(hwnd) is { } source)
            {
                source.AddHook((nint _, int msg, nint _, nint _, ref bool handled) =>
                {
                    if (msg == WmMouseActivate)
                    {
                        handled = true;
                        return new IntPtr(MaNoActivate);
                    }
                    return IntPtr.Zero;
                });
            }
        };
    }

    internal static void MoveDip(Window window, double leftDip, double topDip)
    {
        if (double.IsNaN(window.Left) || Math.Abs(window.Left - leftDip) > 0.25) window.Left = leftDip;
        if (double.IsNaN(window.Top) || Math.Abs(window.Top - topDip) > 0.25) window.Top = topDip;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(nint hWnd, int nIndex, IntPtr dwNewLong);
}
