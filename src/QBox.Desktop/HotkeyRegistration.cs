using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using QBox.Core.Input;

namespace QBox.Desktop;

internal sealed class HotkeyRegistration : IDisposable
{
    private readonly nint _handle;
    private readonly HwndSource _source;
    private readonly Action _toggle;
    private readonly Action? _clipboardToggle;
    private readonly Action? _captureTrigger;
    private readonly Action? _pinClipboardTrigger;
    private readonly Action? _translateTrigger;
    private readonly Action? _desktopBoxesToggle;
    private readonly Action? _notesToggle;
    private readonly Func<string, bool>? _captureRegisteredHotkey;
    private int _id, _clipboardId, _captureId, _pinClipboardId, _translateId, _desktopBoxesId, _notesId;
    private int _nextId = 0x5140;
    private nint _keyboardHook;
    private DoubleControlDetector _doubleControl = new();
    private readonly KeyboardHookCallback _keyboardCallback;
    public string Display { get; private set; } = "未注册快捷键";
    public string Setting { get; private set; } = "";
    public string ClipboardDisplay { get; private set; } = "未启用";
    public string ClipboardSetting { get; private set; } = "";
    public string CaptureDisplay { get; private set; } = "未启用";
    public string CaptureSetting { get; private set; } = "";
    public string PinClipboardDisplay { get; private set; } = "未启用";
    public string PinClipboardSetting { get; private set; } = "";
    public string TranslateDisplay { get; private set; } = "未启用";
    public string TranslateSetting { get; private set; } = "";
    public string DesktopBoxesSetting { get; private set; } = "";
    public string NotesDisplay { get; private set; } = "未启用";
    public string NotesSetting { get; private set; } = "";
    public ushort TranslateVirtualKey => TryParseHotkey(TranslateSetting, out _, out var key, out _) ? (ushort)key : (ushort)0;
    public int LastError { get; private set; }

    public HotkeyRegistration(
        Window window,
        Action toggle,
        Action? clipboardToggle = null,
        Action? captureTrigger = null,
        Action? pinClipboardTrigger = null,
        Action? translateTrigger = null,
        Action? desktopBoxesToggle = null,
        Action? notesToggle = null,
        Func<string, bool>? captureRegisteredHotkey = null)
    {
        _handle = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_handle)!;
        _toggle = toggle;
        _clipboardToggle = clipboardToggle;
        _captureTrigger = captureTrigger;
        _pinClipboardTrigger = pinClipboardTrigger;
        _translateTrigger = translateTrigger;
        _desktopBoxesToggle = desktopBoxesToggle;
        _notesToggle = notesToggle;
        _captureRegisteredHotkey = captureRegisteredHotkey;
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
        if (string.IsNullOrWhiteSpace(setting) || !TryParseHotkey(setting, out var modifiers, out var virtualKey, out var display))
        {
            setting = "Ctrl+Alt+Space";
            _ = TryParseHotkey(setting, out modifiers, out virtualKey, out display);
        }
        if (HasConflict(setting, excludeSlot: 0))
        {
            LastError = 1409;
            return false;
        }
        if (_id != 0 && string.Equals(Setting, setting, StringComparison.OrdinalIgnoreCase)) return true;
        var id = ++_nextId;
        if (!RegisterHotKey(_handle, id, modifiers | 0x4000, virtualKey)) { LastError = Marshal.GetLastPInvokeError(); return false; }
        LastError = 0;
        // 新组合注册成功后再释放旧组合，注册失败时仍保留可用的唤起入口。
        if (_id != 0) UnregisterHotKey(_handle, _id);
        if (_keyboardHook != 0) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = 0; }
        _id = id;
        Setting = setting;
        Display = display;
        return true;
    }

    /// <summary>
    /// 在系统瞬态卡顿导致低级键盘钩子被静默摘除后，按需重挂双击 Ctrl 钩子以自愈。
    /// </summary>
    public void EnsureKeyboardHook()
    {
        if (Setting != "DoubleCtrl") return;
        var next = SetWindowsHookExW(13, _keyboardCallback, GetModuleHandleW(null), 0);
        if (next == 0) return;
        if (_keyboardHook != 0) UnhookWindowsHookEx(_keyboardHook);
        _keyboardHook = next;
    }

    public bool SetClipboard(string setting) =>
        SetAuxSlot(ref _clipboardId, v => ClipboardSetting = v, v => ClipboardDisplay = v, ClipboardSetting, setting, 1);

    public bool SetCapture(string setting) =>
        SetAuxSlot(ref _captureId, v => CaptureSetting = v, v => CaptureDisplay = v, CaptureSetting, setting, 2);

    public bool SetPinClipboard(string setting) =>
        SetAuxSlot(ref _pinClipboardId, v => PinClipboardSetting = v, v => PinClipboardDisplay = v, PinClipboardSetting, setting, 3);

    public bool SetTranslate(string setting) =>
        SetAuxSlot(ref _translateId, value => TranslateSetting = value, value => TranslateDisplay = value, TranslateSetting, setting, 4);

    public bool SetDesktopBoxes(string setting) =>
        SetAuxSlot(ref _desktopBoxesId, value => DesktopBoxesSetting = value, _ => { }, DesktopBoxesSetting, setting, 5);

    public bool SetNotes(string setting) =>
        SetAuxSlot(ref _notesId, value => NotesSetting = value, value => NotesDisplay = value, NotesSetting, setting, 6);

    public static string FormatTranslateDisplay(string setting) => FormatClipboardDisplay(setting);

    public static bool IsValidTranslateSetting([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? setting) =>
        setting != null && (string.IsNullOrWhiteSpace(setting) || TryParseHotkey(setting, out _, out _, out _));

    private bool SetAuxSlot(ref int slotId, Action<string> setSetting, Action<string> setDisplay, string currentSetting, string setting, int slotIndex)
    {
        setting ??= "";
        if (string.IsNullOrWhiteSpace(setting))
        {
            if (slotId != 0) { UnregisterHotKey(_handle, slotId); slotId = 0; }
            setSetting("");
            setDisplay("已禁用");
            LastError = 0;
            return true;
        }
        if (HasConflict(setting, slotIndex))
        {
            LastError = 1409;
            return false;
        }
        if (!TryParseHotkey(setting, out var modifiers, out var virtualKey, out var display))
        {
            LastError = 87;
            return false;
        }
        if (slotId != 0 && string.Equals(currentSetting, setting, StringComparison.OrdinalIgnoreCase))
            return true;
        var id = ++_nextId;
        if (!RegisterHotKey(_handle, id, modifiers | 0x4000, virtualKey))
        {
            LastError = Marshal.GetLastPInvokeError();
            return false;
        }
        LastError = 0;
        if (slotId != 0) UnregisterHotKey(_handle, slotId);
        slotId = id;
        setSetting(setting);
        setDisplay(display);
        return true;
    }

    public static bool TryParseHotkeySetting(string setting, out uint modifiers, out uint virtualKey, out string display) =>
        TryParseHotkey(setting, out modifiers, out virtualKey, out display);

    public bool HasGlobalConflict(string candidate) => HasConflict(candidate, excludeSlot: -1);

    private bool HasConflict(string candidate, int excludeSlot)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        bool Same(string other) => !string.IsNullOrWhiteSpace(other) && string.Equals(candidate, other, StringComparison.OrdinalIgnoreCase);
        return (excludeSlot != 0 && Same(Setting)) ||
               (excludeSlot != 1 && Same(ClipboardSetting)) ||
               (excludeSlot != 2 && Same(CaptureSetting)) ||
               (excludeSlot != 3 && Same(PinClipboardSetting)) ||
               (excludeSlot != 4 && Same(TranslateSetting)) ||
               (excludeSlot != 5 && Same(DesktopBoxesSetting)) ||
               (excludeSlot != 6 && Same(NotesSetting));
    }

    public static string FormatSearchDisplay(string setting) =>
        setting == "DoubleCtrl" ? "双击 Ctrl" :
        TryParseHotkey(setting, out _, out _, out var display) ? display : setting;

    public static string FormatClipboardDisplay(string setting) =>
        string.IsNullOrWhiteSpace(setting) ? "已禁用" :
        TryParseHotkey(setting, out _, out _, out var display) ? display : setting;

    /// <summary>
    /// 将 WPF 键盘录入的修饰键与主键格式化为标准配置串与友好展示名。
    /// </summary>
    public static bool TryFormatCapturedHotkey(ModifierKeys modifiers, Key key, out string setting, out string display, out string? partialModifiers)
    {
        setting = "";
        display = "";
        partialModifiers = null;
        var actual = key == Key.System ? Key.None : key;

        var modParts = new List<string>(4);
        if ((modifiers & ModifierKeys.Control) != 0 || actual is Key.LeftCtrl or Key.RightCtrl) modParts.Add("Ctrl");
        if ((modifiers & ModifierKeys.Alt) != 0 || actual is Key.LeftAlt or Key.RightAlt) modParts.Add("Alt");
        if ((modifiers & ModifierKeys.Shift) != 0 || actual is Key.LeftShift or Key.RightShift) modParts.Add("Shift");
        if ((modifiers & ModifierKeys.Windows) != 0 || actual is Key.LWin or Key.RWin) modParts.Add("Win");

        if (actual == Key.None || actual is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.DeadCharProcessed)
        {
            if (modParts.Count > 0) partialModifiers = string.Join(" + ", modParts) + " + …";
            return false;
        }

        var isFunctionKey = actual is >= Key.F1 and <= Key.F12;
        if (modParts.Count == 0 && !isFunctionKey) return false;

        var token = actual switch
        {
            Key.Space => "Space",
            Key.Oem3 => "Oem3",
            Key.OemMinus => "OemMinus",
            Key.OemPlus => "OemPlus",
            Key.OemOpenBrackets => "Oem4",
            Key.Oem6 => "Oem6",
            Key.Oem5 => "Oem5",
            Key.Oem1 => "Oem1",
            Key.OemQuotes => "Oem7",
            Key.OemComma => "OemComma",
            Key.OemPeriod => "OemPeriod",
            Key.OemQuestion => "Oem2",
            Key.Tab => "Tab",
            Key.Return => "Enter",
            Key.Insert => "Insert",
            Key.Delete => "Delete",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            >= Key.A and <= Key.Z => actual.ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (actual - Key.D0))).ToString(),
            >= Key.F1 and <= Key.F12 => actual.ToString(),
            _ => ""
        };
        if (token.Length == 0) return false;

        var candidate = modParts.Count == 0 ? token : string.Join("+", modParts) + "+" + token;
        if (!TryParseHotkey(candidate, out _, out _, out display)) return false;
        setting = candidate;
        return true;
    }

    private static bool TryParseHotkey(string setting, out uint modifiers, out uint virtualKey, out string display)
    {
        modifiers = 0;
        virtualKey = 0;
        display = setting;
        var parts = setting.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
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
            "OEMMINUS" or "-" => (0xBDU, "-"),
            "OEMPLUS" or "=" => (0xBBU, "="),
            "OEM4" or "[" => (0xDBU, "["),
            "OEM6" or "]" => (0xDDU, "]"),
            "OEM5" or "\\" => (0xDCU, "\\"),
            "OEM1" or ";" => (0xBAU, ";"),
            "OEM7" or "'" => (0xDEU, "'"),
            "OEMCOMMA" or "," => (0xBCU, ","),
            "OEMPERIOD" or "." => (0xBEU, "."),
            "OEM2" or "/" => (0xBFU, "/"),
            "SPACE" => (0x20U, "空格"),
            "TAB" => (0x09U, "Tab"),
            "ENTER" or "RETURN" => (0x0DU, "Enter"),
            "INSERT" => (0x2DU, "Insert"),
            "DELETE" => (0x2EU, "Delete"),
            "HOME" => (0x24U, "Home"),
            "END" => (0x23U, "End"),
            "PAGEUP" => (0x21U, "PageUp"),
            "PAGEDOWN" => (0x22U, "PageDown"),
            "UP" => (0x26U, "↑"),
            "DOWN" => (0x28U, "↓"),
            "LEFT" => (0x25U, "←"),
            "RIGHT" => (0x27U, "→"),
            _ when keyToken.Length == 1 && keyToken[0] is >= 'A' and <= 'Z' => ((uint)keyToken[0], keyToken),
            _ when keyToken.Length == 1 && keyToken[0] is >= '0' and <= '9' => ((uint)keyToken[0], keyToken),
            _ when keyToken.Length == 2 && keyToken[0] == 'D' && keyToken[1] is >= '0' and <= '9' => ((uint)keyToken[1], keyToken[1].ToString()),
            _ when keyToken.Length is 2 or 3 && keyToken[0] == 'F' && int.TryParse(keyToken[1..], out var fn) && fn is >= 1 and <= 12 => ((uint)(0x6F + fn), keyToken),
            _ => (0U, "")
        };
        var isFunctionKey = virtualKey is >= 0x70U and <= 0x7BU;
        if (virtualKey == 0 || (modifiers == 0 && !isFunctionKey)) return false;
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
        if (message != 0x0312 || wParam == 0) return 0;
        (string Setting, Action? Invoke)? slot = wParam switch
        {
            var id when id == _id => (Setting, _toggle),
            var id when id == _clipboardId => (ClipboardSetting, _clipboardToggle),
            var id when id == _captureId => (CaptureSetting, _captureTrigger),
            var id when id == _pinClipboardId => (PinClipboardSetting, _pinClipboardTrigger),
            var id when id == _translateId => (TranslateSetting, _translateTrigger),
            var id when id == _desktopBoxesId => (DesktopBoxesSetting, _desktopBoxesToggle),
            var id when id == _notesId => (NotesSetting, _notesToggle),
            _ => null
        };
        if (slot is not { } registered) return 0;
        handled = true;
        // Windows 会优先投递注册键消息，录入时交给当前设置项判断是否冲突。
        if (_captureRegisteredHotkey?.Invoke(registered.Setting) != true) registered.Invoke?.Invoke();
        return 0;
    }

    public void Dispose()
    {
        if (_id != 0) { UnregisterHotKey(_handle, _id); _id = 0; }
        if (_clipboardId != 0) { UnregisterHotKey(_handle, _clipboardId); _clipboardId = 0; }
        if (_captureId != 0) { UnregisterHotKey(_handle, _captureId); _captureId = 0; }
        if (_pinClipboardId != 0) { UnregisterHotKey(_handle, _pinClipboardId); _pinClipboardId = 0; }
        if (_keyboardHook != 0) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = 0; }
        if (_translateId != 0) { UnregisterHotKey(_handle, _translateId); _translateId = 0; }
        if (_desktopBoxesId != 0) { UnregisterHotKey(_handle, _desktopBoxesId); _desktopBoxesId = 0; }
        if (_notesId != 0) { UnregisterHotKey(_handle, _notesId); _notesId = 0; }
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
