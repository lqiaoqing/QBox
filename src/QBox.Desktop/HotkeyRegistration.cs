using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using QBox.Core.Input;
using QBox.Windows.Input;

namespace QBox.Desktop;

/// <summary>
/// 供设置页总览与冲突排查面板展示的单条快捷键状态记录。
/// </summary>
internal sealed record HotkeyOverviewEntry(
    string Action,
    string Binding,
    string Scope,
    string TriggerType,
    bool Enabled,
    bool Registered,
    string StatusDetail,
    bool HasConflict = false,
    string? TargetGroupKey = null);

/// <summary>
/// 全局快捷键注册（RegisterHotKey）与轮盘输入协调器的界面入口；
/// 低级键盘/鼠标钩子、候选计时与序列状态统一由独立线程的 <see cref="RadialInputCoordinator"/> 持有。
/// </summary>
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
    private readonly RadialInputCoordinator _radial;
    private int _id, _clipboardId, _captureId, _pinClipboardId, _translateId, _desktopBoxesId, _notesId;
    private readonly int[] _slotErrors = new int[7];
    private readonly bool[] _slotRegistered = new bool[7];
    private int _nextId = 0x5140;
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
    public bool RightTakeoverPaused => _radial.RightTakeoverPaused;
    public string? RightPauseNotice => _radial.RightPauseNotice;
    /// <summary>当前会话是否处于锁屏或断开连接状态，供更新弹窗延迟提醒判断。</summary>
    public bool SessionLocked { get; private set; }

    public HotkeyRegistration(
        Window window,
        Action toggle,
        Action<RadialEffect> radialEffect,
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
        _radial = new RadialInputCoordinator(radialEffect, RadialMenuTracker.ContainsScreenPoint);
        _source.AddHook(Hook);
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public bool Set(string setting)
    {
        if (setting == "DoubleCtrl")
        {
            _radial.SetSearchDoubleCtrl(true);
            if (_id != 0) { UnregisterHotKey(_handle, _id); _id = 0; }
            Setting = setting;
            Display = "双击 Ctrl";
            LastError = 0;
            _slotErrors[0] = 0;
            _slotRegistered[0] = true;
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
            _slotErrors[0] = 1409;
            return false;
        }
        if (_id != 0 && string.Equals(Setting, setting, StringComparison.OrdinalIgnoreCase))
        {
            _slotErrors[0] = 0;
            _slotRegistered[0] = true;
            return true;
        }
        var id = ++_nextId;
        if (!RegisterHotKey(_handle, id, modifiers | 0x4000, virtualKey))
        {
            LastError = Marshal.GetLastPInvokeError();
            _slotErrors[0] = LastError;
            return false;
        }
        LastError = 0;
        _slotErrors[0] = 0;
        _slotRegistered[0] = true;
        // 新组合注册成功后再释放旧组合，注册失败时仍保留可用的唤起入口。
        if (_id != 0) UnregisterHotKey(_handle, _id);
        _id = id;
        Setting = setting;
        Display = display;
        // 搜索改为其他热键时关闭双击检测，但轮盘所需的键盘监听由协调器按需保留。
        _radial.SetSearchDoubleCtrl(false);
        return true;
    }

    /// <summary>在系统瞬态卡顿导致低级钩子被静默摘除后，按需重挂轮盘与双击 Ctrl 钩子以自愈。</summary>
    public void EnsureKeyboardHook() => _radial.EnsureHooks();

    /// <summary>配置快捷轮盘触发方式与长按时间；协调器在输入线程内按空闲规则更新钩子。</summary>
    public void SetRadialMenu(bool enabled, string? controlKey, int holdMilliseconds) =>
        _radial.ConfigureRadial(enabled, controlKey, holdMilliseconds);

    /// <summary>以独立原因集合暂停/恢复轮盘识别（录键、截图、锁屏互不覆盖）。</summary>
    public void SetRadialPause(RadialPauseReason reason, bool paused) => _radial.SetPause(reason, paused);

    public void SetRadialPreviewVisible(bool visible) => _radial.SetPreviewVisible(visible);

    public void RadialPanelHidden() => _radial.PanelHidden();

    public bool IsRadialPanelActive(long sequenceId) => _radial.IsPanelSessionActive(sequenceId);

    public bool IsRadialExecutionAllowed(long generation) => _radial.IsExecutionAllowed(generation);

    public void SelectRadialItem(long sequenceId, string actionId) => _radial.SelectRadialItem(sequenceId, actionId);

    public void CancelRadialPanel(long sequenceId, string reason) => _radial.CancelPanelRequested(sequenceId, reason);

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            SessionLocked = true;
            _radial.SetSessionLocked(true);
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon
            or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            SessionLocked = false;
            _radial.SetSessionLocked(false);
        }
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
            _slotErrors[slotIndex] = 0;
            _slotRegistered[slotIndex] = false;
            return true;
        }
        if (HasConflict(setting, slotIndex))
        {
            LastError = 1409;
            _slotErrors[slotIndex] = 1409;
            return false;
        }
        if (!TryParseHotkey(setting, out var modifiers, out var virtualKey, out var display))
        {
            LastError = 87;
            _slotErrors[slotIndex] = 87;
            return false;
        }
        if (slotId != 0 && string.Equals(currentSetting, setting, StringComparison.OrdinalIgnoreCase))
        {
            _slotErrors[slotIndex] = 0;
            _slotRegistered[slotIndex] = true;
            return true;
        }
        var id = ++_nextId;
        if (!RegisterHotKey(_handle, id, modifiers | 0x4000, virtualKey))
        {
            LastError = Marshal.GetLastPInvokeError();
            _slotErrors[slotIndex] = LastError;
            return false;
        }
        LastError = 0;
        _slotErrors[slotIndex] = 0;
        _slotRegistered[slotIndex] = true;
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

    /// <summary>
    /// 汇总当前所有全局热键、手势与窗口内快捷键的实际注册状态及冲突说明。
    /// </summary>
    public IReadOnlyList<HotkeyOverviewEntry> GetOverview(DesktopSettings settings)
    {
        HotkeyOverviewEntry Slot(string action, string setting, string display, int slotIndex, string triggerType = "系统热键", string? targetGroupKey = null)
        {
            var enabled = !string.IsNullOrWhiteSpace(setting);
            var err = _slotErrors[slotIndex];
            var reg = _slotRegistered[slotIndex];
            var internalConflict = enabled && HasConflict(setting, slotIndex);
            var conflict = internalConflict || err == 1409;
            var status = !enabled
                ? "已禁用"
                : internalConflict
                    ? "内部冲突（与 QBox 其他动作重复）"
                    : err == 1409
                        ? "外部占用冲突（无法确定占用程序）"
                        : err != 0
                            ? $"注册失败（错误码 {err}）"
                            : reg
                                ? "已生效"
                                : "未注册";
            return new HotkeyOverviewEntry(action, enabled ? display : "已禁用", "全局", triggerType, enabled, reg && !conflict, status, conflict, targetGroupKey);
        }

        var list = new List<HotkeyOverviewEntry>(16)
        {
            Slot("搜索唤起", settings.Hotkey, Display, 0, settings.Hotkey == "DoubleCtrl" ? "双击修饰键" : "系统热键", "search.hotkeys"),
            Slot("剪贴板历史", settings.ClipboardHotkey, ClipboardDisplay, 1, targetGroupKey: "clipboard.hotkeys"),
            Slot("屏幕截图", settings.CaptureHotkey, CaptureDisplay, 2, targetGroupKey: "capture.hotkeys"),
            Slot("剪贴板贴图", settings.PinClipboardHotkey, PinClipboardDisplay, 3, targetGroupKey: "capture.hotkeys"),
            Slot("划词翻译", settings.TranslateHotkey, TranslateDisplay, 4, targetGroupKey: "translation.hotkeys"),
            Slot("桌面整理切换", DesktopBoxesSetting, FormatClipboardDisplay(DesktopBoxesSetting), 5, targetGroupKey: "desktop.hotkeys"),
            Slot("速记窗口", settings.NotesHotkey, NotesDisplay, 6, targetGroupKey: "notes.sync"),
            new(
                "快捷轮盘",
                settings.RadialMenuEnabled ? $"长按 {settings.RadialMenuControlKey}（{settings.RadialMenuHoldMilliseconds}ms）" : "已禁用",
                "全局",
                "长按手势",
                settings.RadialMenuEnabled,
                settings.RadialMenuEnabled && !RightTakeoverPaused,
                !settings.RadialMenuEnabled ? "已禁用" : (RightTakeoverPaused ? (RightPauseNotice ?? "已暂停") : "已启用"),
                TargetGroupKey: "general.radial"),
            new(
                "文件对话框快速跳转",
                settings.DialogJumpEnabled ? FormatClipboardDisplay(settings.DialogJumpHotkey) : "已禁用",
                "文件对话框",
                "窗口内热键",
                settings.DialogJumpEnabled,
                settings.DialogJumpEnabled,
                settings.DialogJumpEnabled ? "仅在打开/另存为对话框生效" : "已禁用",
                TargetGroupKey: "search.dialogjump"),
            new("结果操作面板", "Ctrl + K", "搜索窗口", "窗口内快捷键", true, true, "按能力展示打开、定位、终端、编辑器等动作"),
            new("切换文件预览", "F4", "搜索窗口", "窗口内快捷键", true, true, "切换右侧预览面板"),
            new("复制路径/入口", "Ctrl + Shift + C", "搜索窗口", "窗口内快捷键", true, true, "复制当前选中项路径或应用入口"),
            new("刷新搜索索引", "Ctrl + R", "搜索窗口", "窗口内快捷键", true, true, "重新加载当前索引"),
            new("纯文本粘贴", "Shift + Enter", "剪贴板浮窗", "窗口内快捷键", true, true, "仅对文本/HTML/文件生效"),
            new("置顶剪贴板条目", "Ctrl + P", "剪贴板浮窗", "窗口内快捷键", true, true, "切换当前条目的置顶状态"),
            new("预览剪贴板条目", "F3", "剪贴板浮窗", "窗口内快捷键", true, true, "打开完整内容预览")
        };
        return list;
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
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        _radial.Dispose();
        if (_id != 0) { UnregisterHotKey(_handle, _id); _id = 0; }
        if (_clipboardId != 0) { UnregisterHotKey(_handle, _clipboardId); _clipboardId = 0; }
        if (_captureId != 0) { UnregisterHotKey(_handle, _captureId); _captureId = 0; }
        if (_pinClipboardId != 0) { UnregisterHotKey(_handle, _pinClipboardId); _pinClipboardId = 0; }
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
}
