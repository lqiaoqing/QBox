using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal readonly record struct DesktopDrop(string[] Paths, bool Internal, string? Folder, DragDropEffects Effect);

internal sealed class DesktopItemCommands(Action<DesktopIcon> open, Action<string, string> renamed,
    Action refresh, Action<string> report, Func<Window, string[], bool> placeCutIcons)
{
    private const string PreferredDropEffect = "Preferred DropEffect";

    private const string IconDragFormat = "QBox.Desktop.IconTargets";

    internal static DataObject CreateDragData(string[] targets)
    {
        var data = new DataObject(IconDragFormat, targets);
        // 文件系统目标给标准 OLE 接收方，回收站等 Shell 虚拟图标仍只用于 QBox 内部。
        var paths = targets.Where(Path.IsPathFullyQualified).ToArray();
        if (paths.Length != 0) data.SetData(DataFormats.FileDrop, paths, false);
        return data;
    }

    internal static void DragIcons(UIElement source, string[] targets, FrameworkElement? dragVisual = null,
        Point? offset = null, Func<string[], int, int, bool>? tryDropOnDesktopBlank = null)
    {
        var data = CreateDragData(targets);
        AttachDragImage(data, dragVisual, offset);
        var intercepted = false;
        void OnQueryContinueDrag(object? _, QueryContinueDragEventArgs e)
        {
            if (e.Action != DragAction.Drop || tryDropOnDesktopBlank == null || !GetCursorPos(out var pt)) return;
            var under = WindowFromPoint(pt);
            if (under != 0 && under == NativeDesktopGuard.FindIconList() && tryDropOnDesktopBlank(targets, pt.X, pt.Y))
            {
                // 拖回原生桌面空白处时取消 Shell 默认 FileDrop，避免触发“源和目标相同”提示，直接由钩子落位到原生网格。
                intercepted = true;
                e.Action = DragAction.Cancel;
                e.Handled = true;
            }
        }
        DragDrop.AddQueryContinueDragHandler(source, OnQueryContinueDrag);
        try { DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link); }
        finally
        {
            DragDrop.RemoveQueryContinueDragHandler(source, OnQueryContinueDrag);
            _ = intercepted;
        }
    }

    // 通过 Windows Shell IDragSourceHelper 生成跟随鼠标的半透明图标幽灵图。
    private static void AttachDragImage(DataObject data, FrameworkElement? visual, Point? offset)
    {
        if (visual == null || visual.ActualWidth < 1 || visual.ActualHeight < 1) return;
        nint hbmp = 0;
        IDragSourceHelper? helper = null;
        try
        {
            var capture = visual is Border { Child: FrameworkElement inner } && inner.ActualWidth >= 1 && inner.ActualHeight >= 1
                ? inner
                : visual;
            var dpi = VisualTreeHelper.GetDpi(capture);
            var width = Math.Clamp((int)Math.Ceiling(capture.ActualWidth * dpi.DpiScaleX), 1, 512);
            var height = Math.Clamp((int)Math.Ceiling(capture.ActualHeight * dpi.DpiScaleY), 1, 512);
            var rtb = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var ctx = drawing.RenderOpen())
            {
                var brush = new VisualBrush(capture)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top
                };
                ctx.DrawRectangle(brush, null, new Rect(0, 0, capture.ActualWidth, capture.ActualHeight));
            }
            rtb.Render(drawing);
            rtb.Freeze();
            var stride = width * 4;
            var pixels = new byte[stride * height];
            rtb.CopyPixels(pixels, stride, 0);

            var header = new BitmapInfoHeader { Size = 40, Width = width, Height = height, Planes = 1, Bits = 32 };
            var dc = GetDC(0);
            try { hbmp = CreateDIBSection(dc, in header, 0, out var bits, 0, 0); }
            finally { if (dc != 0) ReleaseDC(0, dc); }
            if (hbmp == 0) return;

            var dibHeader = new BitmapInfoHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            var screenDc = GetDC(0);
            nint memDc = 0;
            nint old = 0;
            var ok = false;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                old = memDc != 0 ? SelectObject(memDc, hbmp) : 0;
                if (old != 0)
                {
                    // SetDIBitsToDevice 写入 bottom-up HBITMAP，保证与所有 Windows 版本的 DragDropHelper 兼容。
                    ok = SetDIBitsToDevice(memDc, 0, 0, (uint)width, (uint)height, 0, 0, 0, (uint)height,
                        pixels, in dibHeader, 0) > 0;
                }
            }
            finally
            {
                if (memDc != 0 && old != 0) SelectObject(memDc, old);
                if (memDc != 0) DeleteDC(memDc);
                if (screenDc != 0) ReleaseDC(0, screenDc);
            }
            if (!ok) { DeleteObject(hbmp); hbmp = 0; return; }

            var helperType = Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04F991962"));
            if (helperType == null) { DeleteObject(hbmp); hbmp = 0; return; }
            helper = Activator.CreateInstance(helperType) as IDragSourceHelper;
            if (helper == null) { DeleteObject(hbmp); hbmp = 0; return; }

            var ox = Math.Clamp((int)Math.Round((offset?.X ?? visual.ActualWidth / 2) * dpi.DpiScaleX), 0, width - 1);
            var oy = Math.Clamp((int)Math.Round((offset?.Y ?? visual.ActualHeight / 2) * dpi.DpiScaleY), 0, height - 1);
            var image = new ShDragImage
            {
                Width = width,
                Height = height,
                OffsetX = ox,
                OffsetY = oy,
                HbmpDragImage = hbmp,
                ColorKey = unchecked((int)0xFFFFFFFF)
            };
            if (helper.InitializeFromBitmap(ref image, (System.Runtime.InteropServices.ComTypes.IDataObject)data) >= 0)
                hbmp = 0; // InitializeFromBitmap 成功后由 Shell 接管 HBITMAP 生命周期。
        }
        catch (Exception error) when (error is COMException or ExternalException or ArgumentException or InvalidOperationException)
        {
        }
        finally
        {
            if (hbmp != 0) DeleteObject(hbmp);
            if (helper != null) Marshal.ReleaseComObject(helper);
        }
    }

    internal static DesktopDrop? ReadDrop(DragEventArgs e, DesktopIcon? hit)
    {
        try
        {
            var own = e.Data.GetData(IconDragFormat, false) as string[];
            if (own is { Length: > 0 } && hit is not { IsDirectory: true, IsShellItem: false })
                return new(own, true, null, DragDropEffects.Move & e.AllowedEffects);
            var paths = (e.Data.GetData(DataFormats.FileDrop, false) as string[] ?? [])
                .Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length == 0 && hit is not { IsDirectory: true, IsShellItem: false })
            {
                var shellTargets = ReadShellIdList(e.Data);
                if (shellTargets.Length != 0)
                    return new(shellTargets, false, null, DragDropEffects.Move & e.AllowedEffects);
            }
            if (paths.Length == 0 || (own != null && own.Length != paths.Length)) return null;
            var folder = hit is { IsDirectory: true, IsShellItem: false } ? hit.Target : null;
            var target = folder ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (target.Length == 0 || paths.Any(path => DesktopShellActions.ContainsFolder(path, target))) return null;
            var allowCopy = (e.AllowedEffects & DragDropEffects.Copy) != 0;
            var allowMove = (e.AllowedEffects & DragDropEffects.Move) != 0;
            var control = e.KeyStates.HasFlag(DragDropKeyStates.ControlKey);
            var shift = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
            var effect = control ? (allowCopy ? DragDropEffects.Copy : DragDropEffects.None) :
                shift ? (allowMove ? DragDropEffects.Move : DragDropEffects.None) :
                allowMove && DesktopShellActions.SameVolume(paths, target) ? DragDropEffects.Move :
                allowCopy ? DragDropEffects.Copy : DragDropEffects.None;
            return new(paths, own != null, folder, effect);
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    internal static bool DragThreshold(DesktopClickGesture gesture, Point point) =>
        gesture.Move(point.X, point.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);

    internal static bool CompleteClick(DesktopClickGesture gesture, string? target, Point point) =>
        gesture.Release(target, point.X, point.Y, Environment.TickCount64, System.Windows.Forms.SystemInformation.DoubleClickTime,
            SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);

    internal void Create(bool directory)
    {
        if (Try(() => DesktopShellActions.CreateDesktopItem(directory))) refresh();
    }

    internal void DisplaySettings() => OpenSettings("ms-settings:display");
    internal void PersonalizationSettings() => OpenSettings("ms-settings:personalization");

    private void OpenSettings(string uri) => Try(() =>
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
    });

    internal void Key(Window window, KeyEventArgs e, IReadOnlyList<DesktopIcon> selection, Action selectAll, FrameworkElement anchor)
    {
        if (e.OriginalSource is TextBox) return;
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control)
        {
            if (key == System.Windows.Input.Key.A) selectAll();
            else if (key == System.Windows.Input.Key.C) PutClipboard(selection, false);
            else if (key == System.Windows.Input.Key.X) PutClipboard(selection, true);
            else if (key == System.Windows.Input.Key.V) Paste(window);
            else return;
        }
        else if (modifiers == ModifierKeys.Alt && key == System.Windows.Input.Key.Enter && selection.Count > 0)
        {
            Try(() => DesktopShellActions.ShowProperties(new WindowInteropHelper(window).Handle, selection[0].Target));
        }
        else
        {
            if (key == System.Windows.Input.Key.Delete) Recycle(window, selection);
            else if (key == System.Windows.Input.Key.F2 && selection.Count == 1) Rename(window, selection[0], anchor);
            else if (key == System.Windows.Input.Key.Enter) foreach (var icon in selection) open(icon);
            else if (key == System.Windows.Input.Key.Apps || (key == System.Windows.Input.Key.F10 && modifiers == ModifierKeys.Shift))
            {
                var point = anchor.PointToScreen(new Point(10, 12));
                ShowMenu(window, selection, point);
            }
            else return;
        }
        e.Handled = true;
    }

    internal bool ShowMenu(Window window, IReadOnlyList<DesktopIcon> selection, Point point, Action? release = null) =>
        PresentationSource.FromVisual(window) is HwndSource source && DesktopFileContextMenu.Show(source,
            selection.Select(item => item.Target).ToArray(), (int)point.X, (int)point.Y, release);

    internal void Rename(Window window, DesktopIcon item, FrameworkElement anchor)
    {
        if (item.IsShellItem) return;
        var original = Path.GetFileName(item.Target);
        var input = new TextBox { Text = original, MinWidth = Math.Max(110, anchor.ActualWidth), MaxWidth = 420, Padding = new(4) };
        InlineEdit(anchor, input, text =>
        {
            var accepted = Try(() =>
            {
                var destination = DesktopShellActions.Rename(item.Target, text);
                if (!destination.Equals(item.Target, StringComparison.Ordinal)) renamed(item.Target, destination);
            });
            return accepted;
        });
        if (!item.IsDirectory && item.Extension.Length < original.Length)
            input.Select(0, original.Length - item.Extension.Length);
    }

    internal static void InlineEdit(FrameworkElement anchor, TextBox input, Func<string, bool> save)
    {
        var editor = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Bottom, StaysOpen = false, Child = input };
        input.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) editor.IsOpen = false;
            else if (e.Key == System.Windows.Input.Key.Enter)
            {
                if (!save(input.Text.Trim())) return;
                editor.IsOpen = false;
            }
            else return;
            e.Handled = true;
        };
        editor.IsOpen = true;
        input.Focus();
        input.SelectAll();
    }

    internal void Recycle(Window window, IReadOnlyList<DesktopIcon> selection)
    {
        if (selection.Count != 0 && Try(() => DesktopShellActions.Recycle(new WindowInteropHelper(window).Handle,
            selection.Where(icon => !icon.IsShellItem).Select(icon => icon.Target)))) refresh();
    }

    internal void Paste(Window window)
    {
        Try(() =>
        {
            var data = Clipboard.GetDataObject();
            if (data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
            var cut = data.GetData(PreferredDropEffect) is MemoryStream effect && effect.Length >= 4 &&
                (BitConverter.ToInt32(effect.ToArray()) & 2) != 0;
            // 同一个 Windows 桌面的剪切粘贴用于调整归属；外部路径才交给 Shell 搬移。
            if (!cut || !placeCutIcons(window, paths))
                DesktopShellActions.Paste(new WindowInteropHelper(window).Handle, paths, cut);
            // Shell 使用该格式区分剪切和复制；成功后清除剪切标记，避免重复移动。
            if (cut && Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Cast<string>().SequenceEqual(paths))
                Clipboard.Clear();
            refresh();
        });
    }

    private void PutClipboard(IReadOnlyList<DesktopIcon> selection, bool cut)
    {
        Try(() =>
        {
            var paths = new StringCollection();
            paths.AddRange(selection.Where(icon => !icon.IsShellItem).Select(icon => icon.Target).ToArray());
            if (paths.Count == 0) return;
            var data = new DataObject();
            data.SetFileDropList(paths);
            data.SetData(PreferredDropEffect, new MemoryStream(BitConverter.GetBytes(cut ? 2 : 1), writable: false));
            Clipboard.SetDataObject(data, true);
        });
    }

    private bool Try(Action action)
    {
        try { action(); return true; }
        catch (OperationCanceledException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or Win32Exception)
        {
            report(error.Message);
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShDragImage
    {
        public int Width, Height, OffsetX, OffsetY;
        public nint HbmpDragImage;
        public int ColorKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int X, Y;
        public uint Colors, ImportantColors;
    }

    [ComImport, Guid("DE5BF786-477A-11D2-839D-00C04F991962"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDragSourceHelper
    {
        [PreserveSig] int InitializeFromBitmap(ref ShDragImage dragImage, System.Runtime.InteropServices.ComTypes.IDataObject dataObject);
        [PreserveSig] int InitializeFromWindow(nint hwnd, ref int point, System.Runtime.InteropServices.ComTypes.IDataObject dataObject);
    }

    private static string[] ReadShellIdList(IDataObject data)
    {
        if (!data.GetDataPresent("Shell IDList Array")) return [];
        if (data.GetData("Shell IDList Array") is not MemoryStream stream) return [];
        var bytes = stream.ToArray();
        if (bytes.Length < 8) return [];
        var count = BitConverter.ToInt32(bytes, 0);
        if (count <= 0 || bytes.Length < (count + 2) * 4) return [];
        var parentOffset = BitConverter.ToInt32(bytes, 4);
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var basePtr = handle.AddrOfPinnedObject();
            var parentPidl = basePtr + parentOffset;
            var results = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var childOffset = BitConverter.ToInt32(bytes, (i + 2) * 4);
                var full = ILCombine(parentPidl, basePtr + childOffset);
                if (full == 0) continue;
                try
                {
                    if (SHGetNameFromIDList(full, 0x80028000, out var parsing) >= 0 && !string.IsNullOrEmpty(parsing))
                        results.Add(parsing);
                }
                finally { Marshal.FreeCoTaskMem(full); }
            }
            return [.. results];
        }
        finally { handle.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("shell32.dll")] private static extern nint ILCombine(nint parent, nint child);
    [DllImport("shell32.dll")] private static extern int SHGetNameFromIDList(nint pidl, uint style, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, in BitmapInfoHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern int SetDIBitsToDevice(nint dc, int xDest, int yDest, uint width, uint height,
        int xSrc, int ySrc, uint startScan, uint scanLines, byte[] bits, in BitmapInfoHeader info, uint usage);
}
