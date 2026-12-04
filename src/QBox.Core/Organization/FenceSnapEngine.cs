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

public readonly record struct FenceSnapGuide(bool Vertical, int Position, int Start, int End);

public static class FenceSnapEngine
{
    public static FenceBounds Snap(FenceBounds requested, FenceBounds workArea, IReadOnlyList<FenceBounds> neighbors,
        FenceEdges resizeEdges, int threshold, int minWidth, int minHeight) =>
        SnapWithGuides(requested, workArea, neighbors, resizeEdges, threshold, minWidth, minHeight).Bounds;

    /// <summary>
    /// 计算格子拖动或四边八角缩放时的磁吸目标矩形，并返回命中的视觉对齐辅助线。
    /// </summary>
    public static (FenceBounds Bounds, FenceSnapGuide[] Guides) SnapWithGuides(FenceBounds requested, FenceBounds workArea,
        IReadOnlyList<FenceBounds> neighbors, FenceEdges resizeEdges, int threshold, int minWidth, int minHeight)
    {
        var x = neighbors.SelectMany(item => new[] { item.Left, item.Right }).Append(workArea.Left).Append(workArea.Right).ToArray();
        var y = neighbors.SelectMany(item => new[] { item.Top, item.Bottom }).Append(workArea.Top).Append(workArea.Bottom).ToArray();
        var guides = new List<FenceSnapGuide>(2);
        FenceBounds result;
        if (resizeEdges == FenceEdges.None)
        {
            var dx = Delta(requested.Left, requested.Right, x, threshold);
            var dy = Delta(requested.Top, requested.Bottom, y, threshold);
            result = new(requested.Left + dx, requested.Top + dy, requested.Right + dx, requested.Bottom + dy);
            if (dx != 0)
            {
                if (x.Contains(result.Left)) guides.Add(BuildGuide(true, result.Left, result, workArea, neighbors));
                else if (x.Contains(result.Right)) guides.Add(BuildGuide(true, result.Right, result, workArea, neighbors));
            }
            if (dy != 0)
            {
                if (y.Contains(result.Top)) guides.Add(BuildGuide(false, result.Top, result, workArea, neighbors));
                else if (y.Contains(result.Bottom)) guides.Add(BuildGuide(false, result.Bottom, result, workArea, neighbors));
            }
            return (result, [.. guides]);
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
        result = new(left, top, right, bottom);
        if (resizeEdges.HasFlag(FenceEdges.Left) && x.Contains(left)) guides.Add(BuildGuide(true, left, result, workArea, neighbors));
        else if (resizeEdges.HasFlag(FenceEdges.Right) && x.Contains(right)) guides.Add(BuildGuide(true, right, result, workArea, neighbors));
        if (resizeEdges.HasFlag(FenceEdges.Top) && y.Contains(top)) guides.Add(BuildGuide(false, top, result, workArea, neighbors));
        else if (resizeEdges.HasFlag(FenceEdges.Bottom) && y.Contains(bottom)) guides.Add(BuildGuide(false, bottom, result, workArea, neighbors));
        return (result, [.. guides]);
    }

    private static FenceSnapGuide BuildGuide(bool vertical, int position, FenceBounds current, FenceBounds workArea,
        IReadOnlyList<FenceBounds> neighbors)
    {
        if (vertical)
        {
            var matched = neighbors.Where(item => item.Left == position || item.Right == position).Append(current).ToArray();
            var start = matched.Length > 1 ? matched.Min(item => item.Top) : workArea.Top;
            var end = matched.Length > 1 ? matched.Max(item => item.Bottom) : workArea.Bottom;
            return new(true, position, start, end);
        }
        else
        {
            var matched = neighbors.Where(item => item.Top == position || item.Bottom == position).Append(current).ToArray();
            var start = matched.Length > 1 ? matched.Min(item => item.Left) : workArea.Left;
            var end = matched.Length > 1 ? matched.Max(item => item.Right) : workArea.Right;
            return new(false, position, start, end);
        }
    }

    private static int Align(int edge, int[] candidates, int threshold) =>
        edge + candidates.Select(value => value - edge).Where(delta => Math.Abs(delta) <= threshold)
            .OrderBy(Math.Abs).FirstOrDefault();

    private static int Delta(int first, int second, int[] candidates, int threshold) =>
        candidates.SelectMany(value => new[] { value - first, value - second })
            .Where(delta => Math.Abs(delta) <= threshold).OrderBy(Math.Abs).FirstOrDefault();
}
