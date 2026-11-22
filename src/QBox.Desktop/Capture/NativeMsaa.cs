using System.Runtime.InteropServices;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 基于 Windows 原生 MSAA（AccessibleObjectFromWindow + IAccessible.accHitTest）绕过上层遮罩，
/// 直接由目标进程排版引擎按屏幕坐标命中内部控件与 DOM 元素层级。
/// </summary>
internal static class NativeMsaa
{
    private const uint ObjidClient = 0xFFFFFFFCu;
    private const int MaxDepth = 32;
    private static readonly Guid IidIAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    public static void CollectHitTestHierarchy(
        nint hwnd,
        int screenX,
        int screenY,
        int virtualLeft,
        int virtualTop,
        int screenWidth,
        int screenHeight,
        List<CaptureRect> output)
    {
        if (hwnd == 0) return;
        IAccessible? root = null;
        try
        {
            var iid = IidIAccessible;
            if (AccessibleObjectFromWindow(hwnd, ObjidClient, ref iid, out var obj) != 0 || obj is not IAccessible acc)
                return;

            root = acc;
            var current = acc;
            var visitedBounds = new HashSet<CaptureRect>();

            for (var depth = 0; depth < MaxDepth && current != null; depth++)
            {
                try
                {
                    current.accLocation(out var lx, out var ly, out var lw, out var lh, 0);
                    if (lw >= 6 && lh >= 6 &&
                        screenX >= lx && screenX < lx + lw && screenY >= ly && screenY < ly + lh)
                    {
                        var local = new CaptureRect(lx - virtualLeft, ly - virtualTop, lw, lh)
                            .ClampTo(0, 0, screenWidth, screenHeight);
                        if (local.Width >= 6 && local.Height >= 6 && visitedBounds.Add(local))
                            output.Add(local);
                    }
                }
                catch
                {
                    // 部分容器节点未返回自身 Location，继续向下探测子命中。
                }

                object? hit;
                try { hit = current.accHitTest(screenX, screenY); }
                catch { break; }

                if (hit == null) break;

                if (hit is int childId)
                {
                    if (childId != 0)
                    {
                        try
                        {
                            current.accLocation(out var cx, out var cy, out var cw, out var ch, childId);
                            if (cw >= 6 && ch >= 6 &&
                                screenX >= cx && screenX < cx + cw && screenY >= cy && screenY < cy + ch)
                            {
                                var localChild = new CaptureRect(cx - virtualLeft, cy - virtualTop, cw, ch)
                                    .ClampTo(0, 0, screenWidth, screenHeight);
                                if (localChild.Width >= 6 && localChild.Height >= 6 && visitedBounds.Add(localChild))
                                    output.Add(localChild);
                            }
                        }
                        catch { }
                    }
                    break;
                }

                if (hit is IAccessible nextAcc)
                {
                    if (ReferenceEquals(nextAcc, current)) break;
                    if (!ReferenceEquals(current, root)) Marshal.ReleaseComObject(current);
                    current = nextAcc;
                }
                else
                {
                    break;
                }
            }

            if (current != null && !ReferenceEquals(current, root))
                Marshal.ReleaseComObject(current);
        }
        catch
        {
            // 跨进程 COM 调用偶发断开时保留已收集层级。
        }
        finally
        {
            if (root != null) Marshal.ReleaseComObject(root);
        }
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(
        nint hwnd,
        uint dwId,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);

    [ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IAccessible
    {
        [DispId(-5000)] object accParent { [return: MarshalAs(UnmanagedType.IDispatch)] get; }
        [DispId(-5001)] int accChildCount { get; }
        [DispId(-5002)] object get_accChild(object varChild);
        [DispId(-5003)] string get_accName(object varChild);
        [DispId(-5004)] string get_accValue(object varChild);
        [DispId(-5005)] string get_accDescription(object varChild);
        [DispId(-5006)] object get_accRole(object varChild);
        [DispId(-5007)] object get_accState(object varChild);
        [DispId(-5008)] string get_accHelp(object varChild);
        [DispId(-5009)] int get_accHelpTopic(out string pszHelpFile, object varChild);
        [DispId(-5010)] string get_accKeyboardShortcut(object varChild);
        [DispId(-5011)] object accFocus { get; }
        [DispId(-5012)] object accSelection { get; }
        [DispId(-5013)] string get_accDefaultAction(object varChild);
        [DispId(-5014)] void accSelect(int flagsSelect, object varChild);
        [DispId(-5015)] void accLocation(out int pxLeft, out int pyTop, out int pcxWidth, out int pcyHeight, object varChild);
        [DispId(-5016)] object accNavigate(int navDir, object varStart);
        [DispId(-5017)] object accHitTest(int xLeft, int yTop);
    }
}
