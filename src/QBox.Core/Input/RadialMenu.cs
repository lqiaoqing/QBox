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
    public const int DefaultHoldMilliseconds = 500;

    // 从正上方开始顺时针排列。
    public static readonly string[] DefaultOrder = [Search, Clipboard, Capture, Pin, Translate, Notes, Desktop, Settings];
    public static readonly int[] HoldMillisecondsChoices = [500, 800, 1000, 1500, 2000];

    public static bool IsKnown(string? id) => id != null && Array.IndexOf(DefaultOrder, id) >= 0;

    public static string NormalizeControlKey(string? key) => key?.ToLowerInvariant() switch
    {
        "left" => ControlLeft,
        "right" => ControlRight,
        "both" => ControlBoth,
        _ => ControlRightMouse
    };

    public static bool IsMouseControl(string? key) => NormalizeControlKey(key) == ControlRightMouse;

    public static int NormalizeHoldMilliseconds(int milliseconds) =>
        Array.IndexOf(HoldMillisecondsChoices, milliseconds) >= 0 ? milliseconds : DefaultHoldMilliseconds;

    /// <summary>旧版未迁移配置：旧默认“左右 Ctrl / 1 秒”迁移为新默认“长按右键 / 0.5 秒”，其余显式值保持不变。</summary>
    public static (string ControlKey, int HoldMilliseconds) MigrateLegacyDefaults(string? controlKey, int holdMilliseconds)
    {
        var normalizedKey = NormalizeControlKey(controlKey);
        if (string.IsNullOrWhiteSpace(controlKey) || normalizedKey == ControlBoth) normalizedKey = ControlRightMouse;
        var normalizedHold = holdMilliseconds <= 0 || holdMilliseconds == 1000
            ? DefaultHoldMilliseconds
            : NormalizeHoldMilliseconds(holdMilliseconds);
        return (normalizedKey, normalizedHold);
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

/// <summary>单独按住右键的候选检测；普通右键单击与拖动在超时前取消，不产生候选。</summary>
public sealed class RightButtonHoldDetector
{
    private int _holdMilliseconds = RadialMenuItems.DefaultHoldMilliseconds;
    private bool _candidate;
    private bool _suppressed;
    private uint _candidateStart;

    public RightButtonHoldDetector(int holdMilliseconds = RadialMenuItems.DefaultHoldMilliseconds)
    {
        Configure(holdMilliseconds);
    }

    public bool CandidateActive => _candidate;
    public uint CandidateStart => _candidateStart;
    public int HoldMilliseconds => _holdMilliseconds;
    public bool Suppressed
    {
        get => _suppressed;
        set
        {
            _suppressed = value;
            if (value) Cancel();
        }
    }

    public void Configure(int holdMilliseconds)
    {
        _holdMilliseconds = RadialMenuItems.NormalizeHoldMilliseconds(holdMilliseconds);
        Reset();
    }

    public void Reset() => _candidate = false;

    public void OnButtonDown(uint time)
    {
        if (_suppressed || _candidate) return;
        _candidate = true;
        _candidateStart = time;
    }

    public void OnButtonUp() => _candidate = false;

    public void Cancel() => _candidate = false;

    public bool TryComplete(uint time, bool buttonStillDown, bool modifiersClear, bool sameForeground, bool unlocked)
    {
        if (!_candidate) return false;
        if (!buttonStillDown || !modifiersClear || !sameForeground || !unlocked ||
            unchecked(time - _candidateStart) < (uint)_holdMilliseconds)
        {
            _candidate = false;
            return false;
        }
        _candidate = false;
        return true;
    }
}

/// <summary>
/// 单独按住指定 Ctrl 的候选检测；取消后需等全部 Ctrl 抬起才能重新开始。
/// </summary>
public sealed class ControlHoldDetector
{
    private int _allowed = 3;
    private int _holdMilliseconds = RadialMenuItems.DefaultHoldMilliseconds;
    private int _controls;
    private int _modifiers;
    private bool _candidate;
    private bool _blocked;
    private uint _candidateStart;
    private int _candidateControl;

    public ControlHoldDetector(int holdMilliseconds = RadialMenuItems.DefaultHoldMilliseconds,
        string? controlKey = RadialMenuItems.ControlBoth)
    {
        Configure(holdMilliseconds, controlKey);
    }

    public bool CandidateActive => _candidate;
    public int CandidateControl => _candidateControl;
    public uint CandidateStart => _candidateStart;
    public int HoldMilliseconds => _holdMilliseconds;
    public bool Suppressed { get; set; }

    public void Configure(int holdMilliseconds, string? controlKey)
    {
        _holdMilliseconds = RadialMenuItems.NormalizeHoldMilliseconds(holdMilliseconds);
        _allowed = RadialMenuItems.NormalizeControlKey(controlKey) switch
        {
            RadialMenuItems.ControlLeft => 1,
            RadialMenuItems.ControlRight => 2,
            _ => 3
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
        if (_controls == 0)
        {
            _blocked = false;
            if (_candidate)
            {
                _candidate = false;
                _candidateControl = 0;
            }
        }
    }

    public void OnKey(uint virtualKey, bool down, uint time)
    {
        var control = virtualKey switch { 0x11 or 0xa2 => 1, 0xa3 => 2, _ => 0 };
        if (control == 0)
        {
            var modifier = virtualKey switch
            {
                0xa0 => 1, 0xa1 => 2, 0xa4 => 4, 0xa5 => 8,
                0x5b => 16, 0x5c => 32, 0x10 => 64, 0x12 => 128, _ => 0
            };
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
            if ((_controls & control) != 0) return; // 自动重复
            if (_blocked || Suppressed || _candidate)
            {
                _controls |= control;
                if (_candidate && (control != _candidateControl || (_allowed & control) == 0)) Cancel();
                return;
            }
            _controls |= control;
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

    /// <summary>取消当前候选；Ctrl 尚未全部抬起前禁止开始新的候选。</summary>
    public void Cancel()
    {
        if (!_candidate && !_blocked) return;
        _candidate = false;
        _candidateControl = 0;
        _blocked = _controls != 0;
    }

    /// <summary>
    /// 长按超时复核：按键仍按下、无其他修饰键、前台未变且未锁屏时才算成功。
    /// </summary>
    public bool TryComplete(uint time, bool controlStillDown, bool modifiersClear, bool sameForeground, bool unlocked)
    {
        if (!_candidate) return false;
        if (!controlStillDown || !modifiersClear || !sameForeground || !unlocked ||
            unchecked(time - _candidateStart) < (uint)_holdMilliseconds)
        {
            Cancel();
            return false;
        }
        _candidate = false;
        _candidateControl = 0;
        _blocked = _controls != 0;
        return true;
    }
}
