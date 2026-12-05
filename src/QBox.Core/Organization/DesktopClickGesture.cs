namespace QBox.Core.Organization;

public sealed class DesktopClickGesture
{
    private (string Target, double X, double Y, long Time)? _last;
    private (string Target, double X, double Y)? _pressed;
    private bool _moved;

    public void Press(string target, double x, double y)
    {
        if (_pressed != null || (_last is { } last && !SameTarget(last.Target, target))) _last = null;
        _pressed = (target, x, y);
        _moved = false;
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
        }
        return dx >= dragWidth || dy >= dragHeight;
    }

    public void ObserveTarget(string? target)
    {
        if (_pressed is not { } press || SameTarget(press.Target, target)) return;
        _moved = true;
        _last = null;
    }

    public bool Release(string? target, double x, double y, long time, long doubleClickTime,
        double dragWidth, double dragHeight)
    {
        Move(x, y, dragWidth, dragHeight);
        var pressed = _pressed;
        _pressed = null;
        if (pressed is not { } press || _moved || !SameTarget(press.Target, target))
        {
            _last = null;
            return false;
        }
        var activate = _last is { } last && SameTarget(last.Target, target) &&
            time >= last.Time && time - last.Time <= doubleClickTime &&
            Math.Abs(last.X - x) < dragWidth / 2 && Math.Abs(last.Y - y) < dragHeight / 2;
        _last = activate ? null : (press.Target, x, y, time);
        return activate;
    }

    public void Cancel()
    {
        _pressed = null;
        _last = null;
    }

    private static bool SameTarget(string first, string? second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);
}
