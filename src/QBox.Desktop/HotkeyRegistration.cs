using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using QBox.Core.Input;

namespace QBox.Desktop;

internal sealed class HotkeyRegistration : IDisposable
{
    private readonly nint _handle;
    private readonly HwndSource _source;
    private readonly Action _toggle;
    private readonly Action? _clipboardToggle;
    private int _id, _clipboardId;
    private int _nextId = 0x5140;
    private nint _keyboardHook;
    private DoubleControlDetector _doubleControl = new();
    private readonly KeyboardHookCallback _keyboardCallback;
    public string Display { get; private set; } = "未注册快捷键";
    public string Setting { get; private set; } = "";
    public string ClipboardDisplay { get; private set; } = "未启用";
    public string ClipboardSetting { get; private set; } = "";
    public int LastError { get; private set; }

    public HotkeyRegistration(Window window, Action toggle, Action? clipboardToggle = null)
    {
        _handle = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_handle)!;
        _toggle = toggle;
        _clipboardToggle = clipboardToggle;
        _keyboardCallback = OnKeyboard;
        _source.AddHook(Hook);
    }

    public bool Set(string setting)
    {
        if (setting == "DoubleCtrl")
        {
            if (_keyboardHook != 0) return true;
            var hook = SetWindowsHookExW(13, _keyboardCallback, GetModuleHandleW(null), 0);
            if (hook == 0) { LastError = Marshal.GetLastPInvokeError(); return false; }
            if (_id != 0) { UnregisterHotKey(_handle, _id); _id = 0; }
            _keyboardHook = hook;
            _doubleControl = new();
            Setting = setting;
            Display = "双击 Ctrl";
            LastError = 0;
            return true;
        }
        setting = setting is "Ctrl+Space" or "Ctrl+Shift+Space" ? setting : "Ctrl+Alt+Space";
        if (_id != 0 && Setting == setting) return true;
        var modifiers = setting switch { "Ctrl+Space" => 2U, "Ctrl+Shift+Space" => 6U, _ => 3U };
        var id = ++_nextId;
        if (!RegisterHotKey(_handle, id, modifiers | 0x4000, 0x20)) { LastError = Marshal.GetLastPInvokeError(); return false; }
        LastError = 0;
        // 新组合注册成功后再释放旧组合，注册失败时仍保留可用的唤起入口。
        if (_id != 0) UnregisterHotKey(_handle, _id);
        if (_keyboardHook != 0) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = 0; }
        _id = id;
        Setting = setting;
        Display = setting switch { "Ctrl+Space" => "Ctrl + 空格", "Ctrl+Shift+Space" => "Ctrl + Shift + 空格", _ => "Ctrl + Alt + 空格" };
        return true;
    }

    public bool SetClipboard(string setting)
    {
        setting ??= "";
        if (string.IsNullOrWhiteSpace(setting))
        {
            if (_clipboardId != 0) { UnregisterHotKey(_handle, _clipboardId); _clipboardId = 0; }
            ClipboardSetting = "";
            ClipboardDisplay = "已禁用";
            LastError = 0;
            return true;
        }
        if (string.Equals(setting, Setting, StringComparison.OrdinalIgnoreCase))
        {
            LastError = 1409;
            return false;
        }
        if (!TryParseHotkey(setting, out var modifiers, out var virtualKey, out var display))
        {
            LastError = 87;
            return false;
        }
        if (_clipboardId != 0 && string.Equals(ClipboardSetting, setting, StringComparison.OrdinalIgnoreCase))
            return true;
        var id = ++_nextId;
        if (!RegisterHotKey(_handle, id, modifiers | 0x4000, virtualKey))
        {
            LastError = Marshal.GetLastPInvokeError();
            return false;
        }
        LastError = 0;
        if (_clipboardId != 0) UnregisterHotKey(_handle, _clipboardId);
        _clipboardId = id;
        ClipboardSetting = setting;
        ClipboardDisplay = display;
        return true;
    }

    public static string FormatClipboardDisplay(string setting) =>
        string.IsNullOrWhiteSpace(setting) ? "已禁用" :
        TryParseHotkey(setting, out _, out _, out var display) ? display : setting;

    private static bool TryParseHotkey(string setting, out uint modifiers, out uint virtualKey, out string display)
    {
        modifiers = 0;
        virtualKey = 0;
        display = setting;
        var parts = setting.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        var labels = new List<string>();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToUpperInvariant())
            {
                case "CTRL": case "CONTROL": modifiers |= 2U; labels.Add("Ctrl"); break;
                case "ALT": modifiers |= 1U; labels.Add("Alt"); break;
                case "SHIFT": modifiers |= 4U; labels.Add("Shift"); break;
                case "WIN": modifiers |= 8U; labels.Add("Win"); break;
                default: return false;
            }
        }
        var keyToken = parts[^1].ToUpperInvariant();
        string keyLabel;
        (virtualKey, keyLabel) = keyToken switch
        {
            "OEM3" or "`" or "~" => (0xC0U, "`"),
            "SPACE" => (0x20U, "空格"),
            _ when keyToken.Length == 1 && keyToken[0] is >= 'A' and <= 'Z' => ((uint)keyToken[0], keyToken),
            _ when keyToken.Length == 1 && keyToken[0] is >= '0' and <= '9' => ((uint)keyToken[0], keyToken),
            _ => (0U, "")
        };
        if (virtualKey == 0 || modifiers == 0) return false;
        labels.Add(keyLabel);
        display = string.Join(" + ", labels);
        return true;
    }

    private nint OnKeyboard(int code, nint message, nint data)
    {
        if (code >= 0 && (message == 0x100 || message == 0x101 || message == 0x104 || message == 0x105))
        {
            var key = unchecked((uint)Marshal.ReadInt32(data));
            var down = message == 0x100 || message == 0x104;
            var time = unchecked((uint)Marshal.ReadInt32(data, 12));
            SyncDoubleControlState(key, down);
            if (_doubleControl.OnKey(key, down, time) && !_source.Dispatcher.HasShutdownStarted)
                _source.Dispatcher.BeginInvoke(_toggle);
        }
        // 不拦截或保存用户按键，界面切换排到消息队列，保持全局钩子回调短小。
        return CallNextHookEx(_keyboardHook, code, message, data);
    }

    private void SyncDoubleControlState(uint currentKey, bool down)
    {
        var currentControl = currentKey switch { 0x11 or 0xa2 => 1, 0xa3 => 2, _ => 0 };
        if (currentControl == 0) return;
        // 锁屏、UAC 或管理员窗口切换时低级钩子可能丢失按键抬起事件，按系统异步状态清理残留修饰键和另一侧 Ctrl。
        var pressedControls = (IsKeyPressed(0xa2) ? 1 : 0) | (IsKeyPressed(0xa3) ? 2 : 0);
        if (down) pressedControls |= currentControl;
        var pressedModifiers =
            (IsKeyPressed(0xa0) ? 1 : 0) | (IsKeyPressed(0xa1) ? 2 : 0) |
            (IsKeyPressed(0xa4) ? 4 : 0) | (IsKeyPressed(0xa5) ? 8 : 0) |
            (IsKeyPressed(0x5b) ? 16 : 0) | (IsKeyPressed(0x5c) ? 32 : 0) |
            (IsKeyPressed(0x10) ? 64 : 0) | (IsKeyPressed(0x12) ? 128 : 0);
        _doubleControl.SyncState(pressedControls, pressedModifiers);
    }

    private static bool IsKeyPressed(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private nint Hook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312)
        {
            if (wParam == _id) { handled = true; _toggle(); }
            else if (wParam == _clipboardId) { handled = true; _clipboardToggle?.Invoke(); }
        }
        return 0;
    }

    public void Dispose()
    {
        if (_id != 0) { UnregisterHotKey(_handle, _id); _id = 0; }
        if (_clipboardId != 0) { UnregisterHotKey(_handle, _clipboardId); _clipboardId = 0; }
        if (_keyboardHook != 0) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = 0; }
        _source.RemoveHook(Hook);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint handle, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint handle, int id);
    private delegate nint KeyboardHookCallback(int code, nint message, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int kind, KeyboardHookCallback callback, nint module, uint thread);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
}
