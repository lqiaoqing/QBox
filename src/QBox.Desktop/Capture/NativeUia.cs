using System.Runtime.InteropServices;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 基于 Windows 原生 COM UIA3（IUIAutomation）的按点逐层剪枝控件探测器。
/// 每次只拉取命中光标分支的直接子节点（TreeScope.Children + CacheRequest(TreeScope.Element)），避免大窗口全树遍历卡顿或超时。
/// </summary>
internal sealed class NativeUiaSession : IDisposable
{
    private const int UiaBoundingRectanglePropertyId = 30001;
    private const int UiaIsOffscreenPropertyId = 30022;
    private const int MaxDepth = 18;
    private const int MaxChildrenPerLevel = 200;

    private static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");

    private IUIAutomation? _uia;
    private IUIAutomationCondition? _rawCondition;
    private IUIAutomationCacheRequest? _childCacheRequest;
    private bool _disposed;

    public NativeUiaSession()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidCUIAutomation);
            _uia = type == null ? null : Activator.CreateInstance(type) as IUIAutomation;
            if (_uia == null) return;
            _uia.get_RawViewCondition(out _rawCondition);
            if (_uia.CreateCacheRequest(out _childCacheRequest) == 0 && _childCacheRequest != null)
            {
                _childCacheRequest.AddProperty(UiaBoundingRectanglePropertyId);
                _childCacheRequest.AddProperty(UiaIsOffscreenPropertyId);
                // 关键：仅缓存匹配元素自身属性（TreeScope.Element），防止后代递归缓存导致 O(N^2) 爆炸。
                _childCacheRequest.put_TreeScope(TreeScope.Element);
                _childCacheRequest.put_AutomationElementMode(AutomationElementMode.Full);
            }
        }
        catch
        {
            Dispose();
        }
    }

    public static void WarmupAtPoint(int screenX, int screenY)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidCUIAutomation);
            if (type == null || Activator.CreateInstance(type) is not IUIAutomation uia) return;
            try
            {
                // 在全屏遮罩盖住前先触发一次点探，唤醒 Chromium/Electron 等应用的懒加载无障碍树。
                if (uia.ElementFromPoint(new NativePoint { X = screenX, Y = screenY }, out var elem) == 0 && elem != null)
                    Marshal.ReleaseComObject(elem);
            }
            finally
            {
                Marshal.ReleaseComObject(uia);
            }
        }
        catch
        {
            // 忽略高权限或受保护窗口唤醒失败。
        }
    }

    public void DrillElementsAtPoint(
        nint hwnd,
        int screenX,
        int screenY,
        int virtualLeft,
        int virtualTop,
        int screenWidth,
        int screenHeight,
        List<CaptureRect> output)
    {
        if (_disposed || hwnd == 0 || _uia == null || _rawCondition == null || _childCacheRequest == null)
            return;

        IUIAutomationElement? current = null;
        try
        {
            if (_uia.ElementFromHandle(hwnd, out current) != 0 || current == null)
                return;

            for (var depth = 0; depth < MaxDepth && current != null; depth++)
            {
                if (current.FindAllBuildCache(TreeScope.Children, _rawCondition, _childCacheRequest, out var arr) != 0 || arr == null)
                    break;

                IUIAutomationElement? bestNext = null;
                long bestArea = long.MaxValue;
                try
                {
                    if (arr.get_Length(out var count) != 0 || count <= 0)
                        break;

                    var limit = Math.Min(count, MaxChildrenPerLevel);
                    for (var i = 0; i < limit; i++)
                    {
                        if (arr.GetElement(i, out var item) != 0 || item == null) continue;
                        var keep = false;
                        try
                        {
                            if (item.GetCachedPropertyValue(UiaIsOffscreenPropertyId, out var offObj) == 0 && offObj is true)
                                continue;

                            if (item.GetCachedPropertyValue(UiaBoundingRectanglePropertyId, out var rectObj) == 0 &&
                                rectObj is double[] { Length: >= 4 } r &&
                                !double.IsNaN(r[0]) && !double.IsNaN(r[1]) && r[2] >= 6 && r[3] >= 6)
                            {
                                if (screenX >= r[0] && screenX < r[0] + r[2] && screenY >= r[1] && screenY < r[1] + r[3])
                                {
                                    var local = new CaptureRect(
                                        (int)Math.Round(r[0]) - virtualLeft,
                                        (int)Math.Round(r[1]) - virtualTop,
                                        (int)Math.Round(r[2]),
                                        (int)Math.Round(r[3])).ClampTo(0, 0, screenWidth, screenHeight);

                                    if (local.Width >= 6 && local.Height >= 6)
                                    {
                                        output.Add(local);
                                        var area = (long)local.Width * local.Height;
                                        if (area < bestArea)
                                        {
                                            if (bestNext != null) Marshal.ReleaseComObject(bestNext);
                                            bestArea = area;
                                            bestNext = item;
                                            keep = true;
                                        }
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (!keep) Marshal.ReleaseComObject(item);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(arr);
                }

                Marshal.ReleaseComObject(current);
                current = bestNext;
            }
        }
        catch
        {
            // 部分窗口访问中断时保留已收集的层级。
        }
        finally
        {
            if (current != null) Marshal.ReleaseComObject(current);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_childCacheRequest != null) { Marshal.ReleaseComObject(_childCacheRequest); _childCacheRequest = null; }
        if (_rawCondition != null) { Marshal.ReleaseComObject(_rawCondition); _rawCondition = null; }
        if (_uia != null) { Marshal.ReleaseComObject(_uia); _uia = null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    private enum TreeScope
    {
        Element = 0x1,
        Children = 0x2,
        Descendants = 0x4
    }

    private enum AutomationElementMode
    {
        None = 0,
        Full = 1
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        [PreserveSig] int CompareElements(nint el1, nint el2, out int areSame);
        [PreserveSig] int CompareRuntimeIds(nint runtimeId1, nint runtimeId2, out int areSame);
        [PreserveSig] int GetRootElement(out IUIAutomationElement root);
        [PreserveSig] int ElementFromHandle(nint hwnd, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPoint(NativePoint pt, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
        [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement root);
        [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPointBuildCache(NativePoint pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out nint walker);
        [PreserveSig] int get_ControlViewWalker(out nint walker);
        [PreserveSig] int get_ContentViewWalker(out nint walker);
        [PreserveSig] int get_RawViewWalker(out nint walker);
        [PreserveSig] int get_RawViewCondition(out IUIAutomationCondition condition);
        [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition condition);
        [PreserveSig] int get_ContentViewCondition(out IUIAutomationCondition condition);
        [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest cacheRequest);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(out nint runtimeId);
        [PreserveSig] int FindFirst(TreeScope scope, IUIAutomationCondition condition, out IUIAutomationElement found);
        [PreserveSig] int FindAll(TreeScope scope, IUIAutomationCondition condition, out IUIAutomationElementArray found);
        [PreserveSig] int FindFirstBuildCache(TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement found);
        [PreserveSig] int FindAllBuildCache(TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElementArray found);
        [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement updatedElement);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        [PreserveSig] int GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
    }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        [PreserveSig] int get_Length(out int length);
        [PreserveSig] int GetElement(int index, out IUIAutomationElement element);
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition
    {
    }

    [ComImport, Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCacheRequest
    {
        [PreserveSig] int AddProperty(int propertyId);
        [PreserveSig] int AddPattern(int patternId);
        [PreserveSig] int Clone(out IUIAutomationCacheRequest clonedRequest);
        [PreserveSig] int get_TreeScope(out TreeScope scope);
        [PreserveSig] int put_TreeScope(TreeScope scope);
        [PreserveSig] int get_TreeFilter(out IUIAutomationCondition filter);
        [PreserveSig] int put_TreeFilter(IUIAutomationCondition filter);
        [PreserveSig] int get_AutomationElementMode(out AutomationElementMode mode);
        [PreserveSig] int put_AutomationElementMode(AutomationElementMode mode);
    }
}
