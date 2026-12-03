using System.Runtime.InteropServices;

namespace QBox.Core.Organization;

[Flags]
public enum FenceEdges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

[StructLayout(LayoutKind.Sequential)]
public readonly record struct FenceBounds(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public static class FenceSnapEngine
{
    public static FenceBounds Snap(FenceBounds requested, FenceBounds workArea, IReadOnlyList<FenceBounds> neighbors,
        FenceEdges resizeEdges, int threshold, int minWidth, int minHeight)
    {
        var x = neighbors.SelectMany(item => new[] { item.Left, item.Right }).Append(workArea.Left).Append(workArea.Right).ToArray();
        var y = neighbors.SelectMany(item => new[] { item.Top, item.Bottom }).Append(workArea.Top).Append(workArea.Bottom).ToArray();
        if (resizeEdges == FenceEdges.None)
        {
            var dx = Delta(requested.Left, requested.Right, x, threshold);
            var dy = Delta(requested.Top, requested.Bottom, y, threshold);
            return new(requested.Left + dx, requested.Top + dy, requested.Right + dx, requested.Bottom + dy);
        }

        // 缩放时只移动鼠标所在的边，避免吸附导致固定边漂移。
        var left = resizeEdges.HasFlag(FenceEdges.Left)
            ? Math.Min(requested.Right - minWidth, Align(requested.Left, x, threshold)) : requested.Left;
        var right = resizeEdges.HasFlag(FenceEdges.Right)
            ? Math.Max(left + minWidth, Align(requested.Right, x, threshold)) : requested.Right;
        var top = resizeEdges.HasFlag(FenceEdges.Top)
            ? Math.Min(requested.Bottom - minHeight, Align(requested.Top, y, threshold)) : requested.Top;
        var bottom = resizeEdges.HasFlag(FenceEdges.Bottom)
            ? Math.Max(top + minHeight, Align(requested.Bottom, y, threshold)) : requested.Bottom;
        return new(left, top, right, bottom);
    }

    private static int Align(int edge, int[] candidates, int threshold) =>
        edge + candidates.Select(value => value - edge).Where(delta => Math.Abs(delta) <= threshold)
            .OrderBy(Math.Abs).FirstOrDefault();

    private static int Delta(int first, int second, int[] candidates, int threshold) =>
        candidates.SelectMany(value => new[] { value - first, value - second })
            .Where(delta => Math.Abs(delta) <= threshold).OrderBy(Math.Abs).FirstOrDefault();
}
