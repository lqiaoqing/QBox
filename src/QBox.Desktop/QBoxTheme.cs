using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace QBox.Desktop;

public sealed class QBoxTheme : INotifyPropertyChanged
{
    internal const string Light = "light";
    internal const string Dark = "dark";
    internal const string FollowSystem = "system";

    private static readonly IReadOnlyDictionary<string, (Color Light, Color Dark)> Colors =
        new Dictionary<string, (Color Light, Color Dark)>(StringComparer.Ordinal)
        {
            ["Canvas"] = (Rgb(0xF9F6F3), Rgb(0x211E1D)),
            ["Shell"] = (Rgb(0xF1ECE8), Rgb(0x1B1918)),
            ["Surface"] = (Rgb(0xFCFAF8), Rgb(0x2B2724)),
            ["Result"] = (Rgb(0xF8EFEB), Rgb(0x302923)),
            ["Border"] = (Rgb(0xE1D9D3), Rgb(0x51453E)),
            ["Ink"] = (Rgb(0x2B2623), Rgb(0xF1E9E3)),
            ["Muted"] = (Rgb(0x675E58), Rgb(0xBEB0A6)),
            ["Accent"] = (Rgb(0xA94F34), Rgb(0xDB9A7D)),
            ["OnAccent"] = (Rgb(0xFFFFFF), Rgb(0x211710)),
            ["Selected"] = (Rgb(0xF0DDD3), Rgb(0x49332B)),
            ["SelectedText"] = (Rgb(0x88412B), Rgb(0xEDAE93)),
            ["SwitchOff"] = (Rgb(0x80766F), Rgb(0x6D6058)),
            ["SwitchThumb"] = (Rgb(0xFFFFFF), Rgb(0xF1E9E3)),
            ["Danger"] = (Rgb(0x8F3D32), Rgb(0xF6A89C)),
            ["DangerSurface"] = (Rgb(0xFCE8E6), Rgb(0x542E2B)),
            ["Success"] = (Rgb(0x08783B), Rgb(0x83C6A0))
        };

    public static QBoxTheme Current { get; } = new();

    private bool _isDark;
    private QBoxTheme() { }

    public Color this[string key] => _isDark ? Colors[key].Dark : Colors[key].Light;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal static string Normalize(string? mode) => mode is FollowSystem or Dark ? mode : Light;

    internal void Apply(string mode)
    {
        var dark = mode == Dark || (mode == FollowSystem && WindowsUsesDarkApps());
        if (_isDark == dark) return;
        _isDark = dark;
        // 画刷保留同一个实例，已打开的窗口和代码生成的控件直接重绘，不重建页面。
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        foreach (Window window in Application.Current.Windows)
            UpdateNativeFrame(window);
    }

    internal void UpdateNativeFrame(Window window)
    {
        if (window.WindowStyle == WindowStyle.None) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        const int ImmersiveDarkMode = 20;
        var useDarkFrame = _isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, ImmersiveDarkMode, ref useDarkFrame, sizeof(int));
    }

    private static bool WindowsUsesDarkApps()
    {
        try
        {
            using var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return personalize?.GetValue("AppsUseLightTheme") is 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static Color Rgb(int value) => Color.FromRgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
