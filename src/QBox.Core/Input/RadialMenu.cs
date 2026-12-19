namespace QBox.Core.Input;

/// <summary>
/// 快捷轮盘的稳定入口标识、默认顺序与配置归一化规则。
/// </summary>
public static class RadialMenuItems
{
    public const string Search = "search";
    public const string Clipboard = "clipboard";
    public const string Capture = "capture";
    public const string Pin = "pin";
    public const string Translate = "translate";
    public const string Notes = "notes";
    public const string Desktop = "desktop";
    public const string Settings = "settings";

    public const string ControlBoth = "Both";
    public const string ControlLeft = "Left";
    public const string ControlRight = "Right";
    public const string ControlRightMouse = "RightMouse";
    /// <summary>双触发模式：单独长按任意 Ctrl 或单独长按鼠标右键均可打开轮盘。</summary>
    public const string ControlCtrlOrRightMouse = "CtrlOrRightMouse";
    public const string DefaultControlKey = ControlBoth;
    public const int DefaultHoldMilliseconds = 500;

    // 从正上方开始顺时针排列。
    public static readonly string[] DefaultOrder = [Search, Clipboard, Capture, Pin, Translate, Notes, Desktop, Settings];
    public static readonly int[] HoldMillisecondsChoices = [500, 800, 1000, 1500, 2000];
    /// <summary>设置页触发方式选项顺序：左右 Ctrl（默认）、仅左、仅右、长按右键、Ctrl 或右键。</summary>
    public static readonly string[] ControlKeyChoices =
        [ControlBoth, ControlLeft, ControlRight, ControlRightMouse, ControlCtrlOrRightMouse];

    public static bool IsKnown(string? id) => id != null && Array.IndexOf(DefaultOrder, id) >= 0;

    public static string NormalizeControlKey(string? key) => key?.ToLowerInvariant() switch
    {
        "left" => ControlLeft,
        "right" => ControlRight,
        "rightmouse" => ControlRightMouse,
        "ctrlorrightmouse" => ControlCtrlOrRightMouse,
        "both" => ControlBoth,
        _ => DefaultControlKey
    };

    /// <summary>当前触发方式是否允许 Ctrl 长按触发。</summary>
    public static bool SupportsControlTrigger(string? key) =>
        NormalizeControlKey(key) is ControlBoth or ControlLeft or ControlRight or ControlCtrlOrRightMouse;

    /// <summary>当前触发方式是否允许鼠标右键长按触发。</summary>
    public static bool SupportsRightMouseTrigger(string? key) =>
        NormalizeControlKey(key) is ControlRightMouse or ControlCtrlOrRightMouse;

    public static int NormalizeHoldMilliseconds(int milliseconds) =>
        Array.IndexOf(HoldMillisecondsChoices, milliseconds) >= 0 ? milliseconds : DefaultHoldMilliseconds;

    /// <summary>
    /// 1.3.54 一次性迁移：原长按右键用户自动切换为左右 Ctrl / 0.5 秒；
    /// 已使用 Ctrl 或双触发模式的用户保留原选择与自定义时长，缺失值回落到左右 Ctrl / 0.5 秒。
    /// </summary>
    public static (string ControlKey, int HoldMilliseconds) MigrateRightMouseToCtrlDefault(string? controlKey, int holdMilliseconds)
    {
        var normalizedKey = NormalizeControlKey(controlKey);
        if (normalizedKey == ControlRightMouse) return (DefaultControlKey, DefaultHoldMilliseconds);
        return (normalizedKey, NormalizeHoldMilliseconds(holdMilliseconds));
    }

    public static string[] NormalizeOrder(IEnumerable<string>? order)
    {
        var result = new List<string>(DefaultOrder.Length);
        if (order != null)
        {
            foreach (var raw in order)
            {
                var id = NormalizeId(raw);
                if (id != null && !result.Contains(id)) result.Add(id);
            }
        }
        foreach (var id in DefaultOrder)
            if (!result.Contains(id)) result.Add(id);
        return [.. result];
    }

    public static string[] NormalizeHidden(IEnumerable<string>? hidden)
    {
        var result = new List<string>();
        if (hidden != null)
        {
            foreach (var raw in hidden)
            {
                var id = NormalizeId(raw);
                if (id != null && !result.Contains(id)) result.Add(id);
            }
        }
        return [.. result];
    }

    public static (string[] Order, string[] Hidden) Normalize(string[]? order, string[]? hidden)
    {
        var normalizedOrder = NormalizeOrder(order);
        var normalizedHidden = NormalizeHidden(hidden);
        // 全隐藏视为损坏配置，同时恢复默认顺序与全部显示。
        if (normalizedHidden.Length >= normalizedOrder.Length)
            return ([.. DefaultOrder], []);
        return (normalizedOrder, normalizedHidden);
    }

    public static string[] VisibleIds(string[]? order, string[]? hidden)
    {
        var normalized = Normalize(order, hidden);
        return [.. normalized.Order.Where(id => !normalized.Hidden.Contains(id))];
    }

    private static string? NormalizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var id = raw.Trim().ToLowerInvariant();
        return IsKnown(id) ? id : null;
    }
}

/// <summary>
/// 轮盘扇区几何与命中计算：坐标原点为轮盘中心，x 向右、y 向下。
/// </summary>
public static class RadialMenuLayout
{
    public const double OuterRadius = 182;
    public const double InnerRadius = 60;
    public const int Hub = -1;
    public const int Outside = -2;

    public static int HitTest(double x, double y, int visibleCount)
    {
        if (visibleCount <= 0) return Outside;
        var radius = Math.Sqrt(x * x + y * y);
        if (radius <= InnerRadius) return Hub;
        if (radius > OuterRadius) return Outside;
        if (visibleCount == 1) return 0;
        // 从正上方顺时针计角，扇区 0 的中心位于正上方。
        var angle = Math.Atan2(x, -y) * 180.0 / Math.PI;
        if (angle < 0) angle += 360.0;
        var step = 360.0 / visibleCount;
        var index = (int)Math.Floor((angle + step / 2.0) % 360.0 / step);
        return Math.Clamp(index, 0, visibleCount - 1);
    }
}

/// <summary>
/// 单独按住指定一侧 Ctrl 的长按候选检测。
/// 只用 VK_LCONTROL / VK_RCONTROL 区分左右，通用 VK_CONTROL 仅结合扩展键标志识别侧别；
/// 其他键、Shift/Alt/Win、另一侧 Ctrl 都会取消候选，取消或成功后需等全部 Ctrl 抬起才能重新开始。
/// </summary>
public sealed class ControlHoldDetector
{
    public const int LeftControl = 1;
    public const int RightControl = 2;

    private int _allowed = LeftControl | RightControl;
    private int _holdMilliseconds = RadialMenuItems.DefaultHoldMilliseconds;
    private int _controls;
    private int _modifiers;
    private bool _candidate;
    private bool _blocked;
    private bool _suppressed;
    private long _candidateStart;
    private int _candidateControl;

    public ControlHoldDetector(int holdMilliseconds = RadialMenuItems.DefaultHoldMilliseconds,
        string? controlKey = RadialMenuItems.ControlBoth)
    {
        Configure(holdMilliseconds, controlKey);
    }

    public bool CandidateActive => _candidate;
    public int CandidateControl => _candidateControl;
    public long CandidateStart => _candidateStart;
    public int HoldMilliseconds => _holdMilliseconds;
    public bool Blocked => _blocked;
    public bool Suppressed
    {
        get => _suppressed;
        set
        {
            if (_suppressed == value) return;
            _suppressed = value;
            if (value) Cancel();
        }
    }

    /// <summary>解析按键对应的 Ctrl 侧别：1 左、2 右、0 非 Ctrl；通用 0x11 依据扩展键标志判断。</summary>
    public static int ResolveControlSide(uint virtualKey, bool extended) => virtualKey switch
    {
        0xa2 => LeftControl,
        0xa3 => RightControl,
        0x11 => extended ? RightControl : LeftControl,
        _ => 0
    };

    public void Configure(int holdMilliseconds, string? controlKey)
    {
        _holdMilliseconds = RadialMenuItems.NormalizeHoldMilliseconds(holdMilliseconds);
        _allowed = RadialMenuItems.NormalizeControlKey(controlKey) switch
        {
            RadialMenuItems.ControlLeft => LeftControl,
            RadialMenuItems.ControlRight => RightControl,
            _ => LeftControl | RightControl
        };
        Reset();
    }

    public void Reset()
    {
        _controls = 0;
        _modifiers = 0;
        _candidate = false;
        _blocked = false;
        _candidateControl = 0;
    }

    /// <summary>用系统实时按键状态清理漏收抬起事件后残留的 Ctrl 与修饰键。</summary>
    public void SyncState(int pressedControls, int pressedModifiers)
    {
        _controls &= pressedControls;
        _modifiers &= pressedModifiers;
        if (_candidate && (_controls & _candidateControl) == 0)
        {
            _candidate = false;
            _candidateControl = 0;
        }
        if (_controls == 0) _blocked = false;
    }

    /// <summary>处理一次键盘事件；不记录任何普通键的键码或文本内容。</summary>
    public void OnKey(uint virtualKey, bool extended, bool down, long time)
    {
        var control = ResolveControlSide(virtualKey, extended);
        if (control == 0)
        {
            var modifier = ModifierBit(virtualKey);
            if (modifier == 0)
            {
                // 其他普通键在候选期间按下即撤销候选，避免把组合键当成单独长按。
                if (down && _candidate) Cancel();
                return;
            }
            if (down)
            {
                _modifiers |= modifier;
                if (_candidate) Cancel();
            }
            else _modifiers &= ~modifier;
            return;
        }

        if (down)
        {
            if ((_controls & control) != 0) return; // 自动重复不重新计时，也不取消候选
            _controls |= control;
            if (_blocked || _suppressed || _candidate)
            {
                if (_candidate) Cancel();
                return;
            }
            // 按下时即要求指定侧独占且无 Shift/Alt/Win，计时中与到期沿用同一规则。
            if ((_allowed & control) == 0 || _modifiers != 0 || _controls != control) return;
            _candidate = true;
            _candidateStart = time;
            _candidateControl = control;
            return;
        }

        if ((_controls & control) == 0) return;
        _controls &= ~control;
        if (_candidate)
        {
            // 提前松开取消候选；仍按住另一侧 Ctrl 时保持阻塞。
            _candidate = false;
            _candidateControl = 0;
            _blocked = _controls != 0;
        }
        if (_controls == 0) _blocked = false;
    }

    /// <summary>到期复核：仍只按住候选侧 Ctrl、无修饰键、前台未变且未锁屏时才算成功。</summary>
    public bool TryComplete(long time, bool noShiftAltWin, bool sameForeground, bool unlocked)
    {
        if (!_candidate) return false;
        if (!noShiftAltWin || !sameForeground || !unlocked ||
            _controls != _candidateControl || _modifiers != 0 ||
            time - _candidateStart < _holdMilliseconds)
        {
            Cancel();
            return false;
        }
        _candidate = false;
        _candidateControl = 0;
        _blocked = _controls != 0;
        return true;
    }

    /// <summary>取消当前候选；Ctrl 尚未全部抬起前禁止开始新的候选。</summary>
    public void Cancel()
    {
        if (!_candidate && !_blocked) return;
        _candidate = false;
        _candidateControl = 0;
        _blocked = _controls != 0;
    }

    private static int ModifierBit(uint virtualKey) => virtualKey switch
    {
        0xa0 => 1, 0xa1 => 2, 0xa4 => 4, 0xa5 => 8,
        0x5b => 16, 0x5c => 32, 0x10 => 64, 0x12 => 128, _ => 0
    };
}
