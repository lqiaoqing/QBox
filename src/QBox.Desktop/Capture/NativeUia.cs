using System.Runtime.InteropServices;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 基于 Windows 原生 COM UIA3（IUIAutomation）的控件边界批量采集器，兼容 Chromium/Electron/WPF/Win32 应用。
/// </summary>
internal static class NativeUia
{
    private const int UiaBoundingRectanglePropertyId = 30001;
    private const int UiaIsOffscreenPropertyId = 30022;
    private const int MaxCachedElementsPerWindow = 4000;

    private static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");

    public static void WarmupAtPoint(int screenX, int screenY)
    {
        try
        {
            var uia = CreateAutomation();
            if (uia == null) return;
            try
            {
                // 对 Electron/Chromium 应用在遮罩盖住前先触发一次点探，唤醒懒加载无障碍树。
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
            // 个别高权限或受保护窗口忽略唤醒失败。
        }
    }

    public static CaptureRect[] CollectWindowElements(nint hwnd, int virtualLeft, int virtualTop, int screenWidth, int screenHeight)
    {
        if (hwnd == 0) return [];
        IUIAutomation? uia = null;
        IUIAutomationElement? root = null;
        IUIAutomationCondition? condition = null;
        IUIAutomationCacheRequest? cacheRequest = null;
        IUIAutomationElementArray? array = null;

        try
        {
            uia = CreateAutomation();
            if (uia == null) return [];

            if (uia.ElementFromHandle(hwnd, out root) != 0 || root == null) return [];
            if (uia.get_ControlViewCondition(out condition) != 0 || condition == null) return [];
            if (uia.CreateCacheRequest(out cacheRequest) != 0 || cacheRequest == null) return [];

            cacheRequest.AddProperty(UiaBoundingRectanglePropertyId);
            cacheRequest.AddProperty(UiaIsOffscreenPropertyId);
            cacheRequest.put_TreeScope(TreeScope.Descendants);
            cacheRequest.put_AutomationElementMode(AutomationElementMode.None);

            if (root.FindAllBuildCache(TreeScope.Descendants, condition, cacheRequest, out array) != 0 || array == null)
                return [];

            if (array.get_Length(out var count) != 0 || count <= 0)
                return [];

            var limit = Math.Min(count, MaxCachedElementsPerWindow);
            var list = new List<CaptureRect>(Math.Min(limit, 512));
            for (var i = 0; i < limit; i++)
            {
                if (array.GetElement(i, out var item) != 0 || item == null) continue;
                try
                {
                    if (item.GetCachedPropertyValue(UiaIsOffscreenPropertyId, out var offObj) == 0 && offObj is true)
                        continue;

                    if (item.GetCachedPropertyValue(UiaBoundingRectanglePropertyId, out var rectObj) == 0 &&
                        rectObj is double[] { Length: >= 4 } r &&
                        !double.IsNaN(r[0]) && !double.IsNaN(r[1]) && r[2] >= 6 && r[3] >= 6)
                    {
                        var local = new CaptureRect(
                            (int)Math.Round(r[0]) - virtualLeft,
                            (int)Math.Round(r[1]) - virtualTop,
                            (int)Math.Round(r[2]),
                            (int)Math.Round(r[3])).ClampTo(0, 0, screenWidth, screenHeight);
                        if (local.Width >= 6 && local.Height >= 6)
                            list.Add(local);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
            return list.ToArray();
        }
        catch
        {
            return [];
        }
        finally
        {
            if (array != null) Marshal.ReleaseComObject(array);
            if (cacheRequest != null) Marshal.ReleaseComObject(cacheRequest);
            if (condition != null) Marshal.ReleaseComObject(condition);
            if (root != null) Marshal.ReleaseComObject(root);
            if (uia != null) Marshal.ReleaseComObject(uia);
        }
    }

    private static IUIAutomation? CreateAutomation()
    {
        var type = Type.GetTypeFromCLSID(ClsidCUIAutomation);
        return type == null ? null : Activator.CreateInstance(type) as IUIAutomation;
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
