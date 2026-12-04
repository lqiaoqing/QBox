using System.Runtime.InteropServices;
using QBox.Core.Organization;

namespace QBox.Windows;

public sealed partial class NativeDesktopGuard
{
    private FenceBounds[] _lastMask = [], _lastProtected = [];
    private FenceBounds _lastBounds;
    private bool _applied, _lastHideAll;

    public bool ApplyMask(DesktopIconSnapshot snapshot, IReadOnlySet<string> assigned, bool hideAll)
    {
        if (!Alive || FindIconList() != Target || !IsWindowVisible(Target) || GetPropW(Target, OwnerProperty) != _guard.Id ||
            !GetWindowRect(Target, out var bounds)) return false;
        var native = snapshot.Icons.Where(icon => icon.HasNativePosition).ToArray();
        if (!hideAll && (ReadIconCount(Target) != snapshot.NativeItemCount || native.Any(icon => icon.NativeBounds == null)))
            return false;

        static FenceBounds[] Rectangles(IEnumerable<DesktopIcon> icons) => icons.SelectMany(icon =>
            icon.NativeBounds is { } item ? new[] { item.Icon, item.Label } : []).Where(box => box.Width > 0 && box.Height > 0)
            .Distinct().OrderBy(box => box.Left).ThenBy(box => box.Top).ThenBy(box => box.Right).ThenBy(box => box.Bottom).ToArray();
        var mask = hideAll ? [] : Rectangles(native.Where(icon => assigned.Contains(icon.Target)));
        var protect = mask.Length == 0 ? [] : Rectangles(native.Where(icon => !assigned.Contains(icon.Target)));
        if (_applied && _lastBounds == bounds && _lastHideAll == hideAll && _lastMask.SequenceEqual(mask) &&
            _lastProtected.SequenceEqual(protect)) return true;
        if (!SetMask(bounds, mask, protect, hideAll)) return false;
        (_applied, _lastBounds, _lastHideAll, _lastMask, _lastProtected) = (true, bounds, hideAll, mask, protect);
        return true;
    }

    private bool SetMask(FenceBounds bounds, FenceBounds[] mask, FenceBounds[] protect, bool hideAll)
    {
        if (mask.Length == 0 && !hideAll) return !_applied || SetWindowRgn(Target, 0, true) != 0;
        var visible = CreateRectRgn(0, 0, hideAll ? 0 : bounds.Width, hideAll ? 0 : bounds.Height);
        var hidden = CreateRectRgn(0, 0, 0, 0);
        var piece = CreateRectRgn(0, 0, 0, 0);
        try
        {
            if (visible == 0 || hidden == 0 || piece == 0) return false;
            bool Combine(FenceBounds box, int mode, int padding) =>
                SetRectRgn(piece, box.Left - bounds.Left - padding, box.Top - bounds.Top - padding,
                    box.Right - bounds.Left + padding, box.Bottom - bounds.Top + padding) &&
                CombineRgn(hidden, hidden, piece, mode) != 0;

            // 入格图标的文字阴影也要裁掉。相邻的原生图标与名称优先保留完整。
            foreach (var box in mask) if (!Combine(box, 2, 2)) return false;
            foreach (var box in protect) if (!Combine(box, 4, 2)) return false;
            if (CombineRgn(visible, visible, hidden, 4) == 0 || GetPropW(Target, OwnerProperty) != _guard.Id ||
                SetWindowRgn(Target, visible, true) == 0) return false;
            visible = 0;
            return true;
        }
        finally
        {
            if (visible != 0) DeleteObject(visible);
            if (hidden != 0) DeleteObject(hidden);
            if (piece != 0) DeleteObject(piece);
        }
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out FenceBounds bounds);
    [DllImport("gdi32.dll")] private static extern bool SetRectRgn(nint region, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint destination, nint first, nint second, int mode);
}
