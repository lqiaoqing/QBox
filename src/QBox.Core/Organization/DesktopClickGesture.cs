namespace QBox.Core.Organization;

/// <summary>
/// 桌面图标单次鼠标释放后的交互意图判定结果。
/// </summary>
public enum DesktopClickOutcome
{
    None,
    Activate,
    PendingRename
}

public sealed class DesktopClickGesture
{
    private (string Target, double X, double Y, long Time)? _last;
    private (string Target, double X, double Y)? _pressed;
    private bool _moved;
    private bool _eligibleForRename;

    public void Press(string target, double x, double y) =>
        Press(target, x, y, wasSelected: false, onTitle: false);

    /// <summary>
    /// 记录鼠标按下状态，同时保存按下前是否已单独选中以及是否命中文件名区域，用于慢速二次单击重命名判定。
    /// </summary>
    public void Press(string target, double x, double y, bool wasSelected, bool onTitle)
    {
        if (_pressed != null || (_last is { } last && !SameTarget(last.Target, target))) _last = null;
        _pressed = (target, x, y);
        _moved = false;
        _eligibleForRename = wasSelected && onTitle && !string.IsNullOrEmpty(target);
    }

    public bool Move(double x, double y, double dragWidth, double dragHeight)
    {
        if (_pressed is not { } press) return false;
        var dx = Math.Abs(x - press.X);
        var dy = Math.Abs(y - press.Y);
        // 轻微拖动已经让这次点击失效，真正启动 OLE 仍使用完整的系统拖动阈值。
        if (dx >= dragWidth / 2 || dy >= dragHeight / 2)
        {
            _moved = true;
            _last = null;
            _eligibleForRename = false;
        }
        return dx >= dragWidth || dy >= dragHeight;
    }

    public void ObserveTarget(string? target)
    {
        if (_pressed is not { } press || SameTarget(press.Target, target)) return;
        _moved = true;
        _last = null;
        _eligibleForRename = false;
    }

    public bool Release(string? target, double x, double y, long time, long doubleClickTime,
        double dragWidth, double dragHeight) =>
        ReleaseWithOutcome(target, x, y, time, doubleClickTime, dragWidth, dragHeight) == DesktopClickOutcome.Activate;

    /// <summary>
    /// 完成点击并区分打开（双击）、待重命名（已选中项慢速单击文件名）与普通选中。
    /// </summary>
    public DesktopClickOutcome ReleaseWithOutcome(string? target, double x, double y, long time, long doubleClickTime,
        double dragWidth, double dragHeight)
    {
        Move(x, y, dragWidth, dragHeight);
        var pressed = _pressed;
        var eligibleForRename = _eligibleForRename;
        _pressed = null;
        _eligibleForRename = false;
        if (pressed is not { } press || _moved || !SameTarget(press.Target, target))
        {
            _last = null;
            return DesktopClickOutcome.None;
        }
        var activate = _last is { } last && SameTarget(last.Target, target) &&
            time >= last.Time && time - last.Time <= doubleClickTime &&
            Math.Abs(last.X - x) < dragWidth / 2 && Math.Abs(last.Y - y) < dragHeight / 2;
        if (activate)
        {
            _last = null;
            return DesktopClickOutcome.Activate;
        }
        _last = (press.Target, x, y, time);
        return eligibleForRename ? DesktopClickOutcome.PendingRename : DesktopClickOutcome.None;
    }

    public void Cancel()
    {
        _pressed = null;
        _last = null;
        _eligibleForRename = false;
    }

    private static bool SameTarget(string first, string? second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);
}
