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

    // 浅色为朱砂白，深色列保持原值；新增语义色在深色下映射原控件状态，新增竖线在深色下透明。
    private static readonly IReadOnlyDictionary<string, (Color Light, Color Dark)> Colors =
        new Dictionary<string, (Color Light, Color Dark)>(StringComparer.Ordinal)
        {
            ["Canvas"] = (Rgb(0xFCFCFB), Rgb(0x211E1D)),
            ["Shell"] = (Rgb(0xF7F7F6), Rgb(0x1B1918)),
            ["Surface"] = (Rgb(0xFFFFFF), Rgb(0x2B2724)),
            ["Result"] = (Rgb(0xF5F5F3), Rgb(0x302923)),
            ["Border"] = (Rgb(0xE6E5E2), Rgb(0x51453E)),
            ["Ink"] = (Rgb(0x282828), Rgb(0xF1E9E3)),
            ["Muted"] = (Rgb(0x686967), Rgb(0xBEB0A6)),
            ["Accent"] = (Rgb(0xA94F34), Rgb(0xDB9A7D)),
            ["OnAccent"] = (Rgb(0xFFFFFF), Rgb(0x211710)),
            ["Selected"] = (Rgb(0xF2F2F0), Rgb(0x49332B)),
            ["SelectedText"] = (Rgb(0x91432C), Rgb(0xEDAE93)),
            ["SwitchOff"] = (Rgb(0x777976), Rgb(0x6D6058)),
            ["SwitchThumb"] = (Rgb(0xFFFFFF), Rgb(0xF1E9E3)),
            ["Danger"] = (Rgb(0x8F3D32), Rgb(0xF6A89C)),
            ["DangerSurface"] = (Rgb(0xFCE8E6), Rgb(0x542E2B)),
            ["Success"] = (Rgb(0x08783B), Rgb(0x83C6A0)),
            ["FocusBorder"] = (Rgb(0xCDA394), Rgb(0xDB9A7D)),
            // 搜索框聚焦外沿：浅色为 4% 不透明度 Accent，深色沿用无外发光。
            ["FocusGlow"] = (Color.FromArgb(10, 0xA9, 0x4F, 0x34), Clear),
            ["PrimaryBorder"] = (Rgb(0xA94F34), Rgb(0x51453E)),
            ["PrimaryHover"] = (Rgb(0x963F29), Rgb(0xDB9A7D)),
            ["PrimaryPressed"] = (Rgb(0x803622), Rgb(0x49332B)),
            ["PrimaryPressedBorder"] = (Rgb(0x803622), Rgb(0x51453E)),
            ["PrimaryPressedForeground"] = (Rgb(0xFFFFFF), Rgb(0xEDAE93)),
            ["CategoryHover"] = (Rgb(0xF7F7F6), Rgb(0x2B2724)),
            ["CategorySelectedBackground"] = (Rgb(0xA94F34), Rgb(0x49332B)),
            ["CategorySelectedForeground"] = (Rgb(0xFFFFFF), Rgb(0xEDAE93)),
            ["NavHoverBackground"] = (Rgb(0xFFFFFF), Clear),
            ["NavHoverBorder"] = (Clear, Rgb(0x51453E)),
            ["NavSelectedBackground"] = (Rgb(0xFFFFFF), Rgb(0x49332B)),
            ["NavSelectedForeground"] = (Rgb(0xA94F34), Rgb(0xEDAE93)),
            ["NavMarker"] = (Rgb(0xA94F34), Clear),
            ["SelectionMarker"] = (Rgb(0xA94F34), Clear)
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
    private static Color Clear => Color.FromArgb(0, 0, 0, 0);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
