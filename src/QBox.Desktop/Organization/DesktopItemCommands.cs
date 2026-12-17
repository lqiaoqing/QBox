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
using System.Windows.Threading;
using QBox.Core.Organization;
using QBox.Windows;
using OleDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace QBox.Desktop.Organization;

internal readonly record struct DesktopDrop(string[] Paths, bool Internal, string? Folder, DragDropEffects Effect);
internal sealed record DragGhostInfo(BitmapSource Bitmap, Point Offset, int Count, string[] Targets);

internal interface IDesktopRenameHost
{
    bool BeginItemRename(string target);
}

internal sealed class DesktopItemCommands(Action<DesktopIcon> open, Action<string, string> renamed,
    Action refresh, Action<string> report, Func<Window, string[], bool> placeCutIcons)
{
    private const string PreferredDropEffect = "Preferred DropEffect";
    private const int CsidlDesktop = 0;

    private const string IconDragFormat = "QBox.Desktop.IconTargets";
    private string? _hoveredShortcut, _hoveredFolder;

    internal static DataObject CreateDragData(string[] targets)
    {
        var data = new DataObject(IconDragFormat, targets);
        var paths = targets.Where(Path.IsPathFullyQualified).ToArray();
        if (paths.Length == 0) return data;
        data.SetData(DataFormats.FileDrop, paths, false);
        // 手机等 Shell 目录需要原生拖放格式。内部标记仍随同传递，虚拟图标不加入外部文件列表。
        return CreateShellDragData(paths, data) ?? data;
    }

    private static DataObject? CreateShellDragData(string[] paths, DataObject inner)
    {
        var items = new nint[paths.Length];
        nint parent = 0;
        try
        {
            for (var i = 0; i < paths.Length; i++)
                if (SHParseDisplayName(paths[i], 0, out items[i], 0, out _) < 0 || items[i] == 0) return null;

            var children = items;
            var directory = Path.GetDirectoryName(paths[0]);
            if (directory != null && paths.All(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase)))
            {
                if (SHParseDisplayName(directory, 0, out parent, 0, out _) < 0 || parent == 0) return null;
                children = items.Select(ILFindLastID).ToArray();
            }
            // 跨目录选区以 Shell 桌面为共同父级，保留各文件的完整 PIDL。
            // 跨目录时传入真实的桌面 PIDL，空指针会让 Shell 只透传内部数据。
            else if (SHGetSpecialFolderLocation(0, CsidlDesktop, out parent) < 0 || parent == 0) return null;

            var iid = typeof(OleDataObject).GUID;
            return SHCreateDataObject(parent, (uint)children.Length, children, inner, in iid, out var native) >= 0 && native != null
                ? new DataObject(native) : null;
        }
        catch (COMException) { return null; }
        finally
        {
            foreach (var item in items) Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(parent);
        }
    }

    internal static DragGhostInfo? ActiveDrag { get; private set; }
    internal static event Action<string[]?>? ActiveDragChanged;

    internal static void DragIcons(UIElement source, string[] targets, FrameworkElement? dragVisual = null, Point? offset = null)
    {
        var data = CreateDragData(targets);
        var ghost = AttachDragImage(data, dragVisual, offset);
        var ghostOffset = offset ?? (dragVisual != null ? new(dragVisual.ActualWidth / 2, dragVisual.ActualHeight / 2) : new(24, 24));
        ActiveDrag = ghost is { } bmp ? new(bmp, ghostOffset, targets.Length, targets) : null;
        ActiveDragChanged?.Invoke(targets);
        using var overlay = ghost is { } overlayBmp ? new DragGhostOverlay(overlayBmp, ghostOffset, targets.Length) : null;
        try { DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link); }
        finally
        {
            ActiveDrag = null;
            ActiveDragChanged?.Invoke(null);
        }
    }

    // 通过 Windows Shell IDragSourceHelper 生成跟随鼠标的半透明图标幽灵图，并返回冻结位图供画布内部实时跟随渲染。
    private static BitmapSource? AttachDragImage(DataObject data, FrameworkElement? visual, Point? offset)
    {
        if (visual == null || visual.ActualWidth < 1 || visual.ActualHeight < 1) return null;
        nint hbmp = 0;
        IDragSourceHelper? helper = null;
        BitmapSource? frozen = null;
        try
        {
            // 桌面图标 Tile 外层 Border 带有选中底框；优先截取其内部内容以还原原生纯净半透明幽灵图。
            var capture = visual is Border { Child: FrameworkElement inner } && inner.ActualWidth >= 1 && inner.ActualHeight >= 1
                ? inner
                : visual;
            var dpi = VisualTreeHelper.GetDpi(capture);
            var width = Math.Clamp((int)Math.Ceiling(capture.ActualWidth * dpi.DpiScaleX), 1, 512);
            var height = Math.Clamp((int)Math.Ceiling(capture.ActualHeight * dpi.DpiScaleY), 1, 512);
            var rtb = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            // 通过独立 DrawingVisual + VisualBrush 剥离父级 Canvas 的 VisualOffset，避免位图画到目标区域外变成全透明。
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
            frozen = rtb;
            var stride = width * 4;
            var pixels = new byte[stride * height];
            rtb.CopyPixels(pixels, stride, 0);

            var header = new BitmapInfoHeader { Size = 40, Width = width, Height = height, Planes = 1, Bits = 32 };
            var dc = GetDC(0);
            try { hbmp = CreateDIBSection(dc, in header, 0, out var bits, 0, 0); }
            finally { if (dc != 0) ReleaseDC(0, dc); }
            if (hbmp == 0) return frozen;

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
            if (!ok) { DeleteObject(hbmp); hbmp = 0; return frozen; }

            var helperType = Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04F991962"));
            if (helperType == null) { DeleteObject(hbmp); hbmp = 0; return frozen; }
            helper = Activator.CreateInstance(helperType) as IDragSourceHelper;
            if (helper == null) { DeleteObject(hbmp); hbmp = 0; return frozen; }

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
        return frozen;
    }

    internal DesktopDrop? ReadDrop(DragEventArgs e, DesktopIcon? hit, bool dropping = false) =>
        ResolveDrop(e.Data, e.AllowedEffects, e.KeyStates, hit, dropping);

    internal void ClearDropTarget() => _hoveredShortcut = _hoveredFolder = null;

    internal DesktopDrop? ResolveDrop(IDataObject data, DragDropEffects allowed, DragDropKeyStates keys, DesktopIcon? hit, bool dropping)
    {
        try
        {
            var folder = DropFolder(hit, dropping);
            if (dropping && _hoveredFolder != null &&
                string.Equals(_hoveredShortcut, hit?.Target, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(_hoveredFolder, folder, StringComparison.OrdinalIgnoreCase)) return null;
            var own = data.GetData(IconDragFormat, false) as string[];
            if (own is { Length: > 0 } && folder == null)
                return new(own, true, null, DragDropEffects.Move & allowed);
            var paths = (data.GetData(DataFormats.FileDrop, false) as string[] ?? [])
                .Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length == 0 || (own != null && own.Length != paths.Length)) return null;
            var target = folder ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (folder != null && paths.Contains(hit!.Target, StringComparer.OrdinalIgnoreCase)) return null;
            if (target.Length == 0 || paths.Any(path => DesktopShellActions.ContainsFolder(path, target))) return null;
            var allowCopy = (allowed & DragDropEffects.Copy) != 0;
            var allowMove = (allowed & DragDropEffects.Move) != 0;
            var control = keys.HasFlag(DragDropKeyStates.ControlKey);
            var shift = keys.HasFlag(DragDropKeyStates.ShiftKey);
            // 进入桌面文件夹默认移动，包含跨卷。复制只在明确按住 Ctrl 时触发。
            var effect = control ? (allowCopy ? DragDropEffects.Copy : DragDropEffects.None) :
                shift || folder != null ? (allowMove ? DragDropEffects.Move : DragDropEffects.None) :
                allowMove && DesktopShellActions.SameVolume(paths, target) ? DragDropEffects.Move :
                allowCopy ? DragDropEffects.Copy : DragDropEffects.None;
            return new(paths, own != null, folder, effect);
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private string? DropFolder(DesktopIcon? hit, bool dropping)
    {
        if (hit is not { IsShellItem: false }) return null;
        if (hit.IsDirectory) return hit.Target;
        if (!hit.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        // DragOver 会连续触发；松手时重新读取，避免快捷方式已改指向却仍用悬停结果。
        if (dropping) return DesktopShellActions.ReadFolderShortcut(hit.Target);
        if (string.Equals(_hoveredShortcut, hit.Target, StringComparison.OrdinalIgnoreCase)) return _hoveredFolder;
        _hoveredFolder = DesktopShellActions.ReadFolderShortcut(hit.Target);
        _hoveredShortcut = hit.Target;
        return _hoveredFolder;
    }

    internal static bool DragThreshold(DesktopClickGesture gesture, Point point) =>
        gesture.Move(point.X, point.Y, SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);

    internal static bool CompleteClick(DesktopClickGesture gesture, string? target, Point point) =>
        gesture.Release(target, point.X, point.Y, Environment.TickCount64, System.Windows.Forms.SystemInformation.DoubleClickTime,
            SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);

    internal static DesktopClickOutcome CompleteClickOutcome(DesktopClickGesture gesture, string? target, Point point) =>
        gesture.ReleaseWithOutcome(target, point.X, point.Y, Environment.TickCount64, System.Windows.Forms.SystemInformation.DoubleClickTime,
            SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);

    internal string? Create(bool directory)
    {
        string? path = null;
        Try(() => path = DesktopShellActions.CreateDesktopItem(directory));
        return path;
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

    internal bool ShowMenu(Window window, IReadOnlyList<DesktopIcon> selection, Point point, Action? release = null)
    {
        if (PresentationSource.FromVisual(window) is not HwndSource source) return false;
        Action? rename = selection.Count == 1 && !selection[0].IsShellItem && window is IDesktopRenameHost host
            ? () => host.BeginItemRename(selection[0].Target)
            : null;
        return DesktopFileContextMenu.Show(source, selection.Select(item => item.Target).ToArray(),
            (int)point.X, (int)point.Y, release, rename);
    }

    internal void Rename(Window window, DesktopIcon item, FrameworkElement anchor)
    {
        if (item.IsShellItem) return;
        if (window is IDesktopRenameHost host && host.BeginItemRename(item.Target)) return;
        var original = Path.GetFileName(item.Target);
        var input = new TextBox { Text = original, MinWidth = Math.Max(110, anchor.ActualWidth), MaxWidth = 420, Padding = new(4) };
        InlineEdit(anchor, input, text => CommitRename(window, item, text) == RenameCommitResult.Committed);
        if (!item.IsDirectory && item.Extension.Length < original.Length)
            input.Select(0, original.Length - item.Extension.Length);
    }

    /// <summary>
    /// 通过 Windows Shell IFileOperation 提交原位重命名，保留原始输入空白并在取消或失败时返回明确会话指令。
    /// </summary>
    internal RenameCommitResult CommitRename(Window window, DesktopIcon item, string userInput)
    {
        if (item.IsShellItem || string.IsNullOrWhiteSpace(userInput))
            return RenameCommitResult.CancelEditing;
        var hideExt = DesktopShellActions.IsHideKnownFileExtensions();
        var isExtHidden = DesktopRenamePolicy.IsExtensionHiddenInEditor(item, hideExt);
        var resolvedName = DesktopRenamePolicy.ResolveTargetFileName(item, userInput, hideExt);
        if (string.Equals(Path.GetFileName(item.Target), resolvedName, StringComparison.Ordinal))
            return RenameCommitResult.Committed;
        var owner = new WindowInteropHelper(window).Handle;
        try
        {
            var destination = DesktopShellActions.Rename(owner, item.Target, resolvedName,
                confirmExtensionChange: !isExtHidden && DesktopRenamePolicy.ChangesExtension(item, resolvedName));
            if (!destination.Equals(item.Target, StringComparison.Ordinal))
                renamed(item.Target, destination);
            return RenameCommitResult.Committed;
        }
        catch (DesktopShellActions.RenameConflictDeclinedException)
        {
            return RenameCommitResult.RetryEditing;
        }
        catch (OperationCanceledException)
        {
            return RenameCommitResult.CancelEditing;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or Win32Exception)
        {
            report(error.Message);
            DesktopShellActions.NotifyRenameError(owner, error.Message);
            return RenameCommitResult.RetryEditing;
        }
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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint bind, out nint pidl, uint requested, out uint attributes);
    [DllImport("shell32.dll")] private static extern nint ILFindLastID(nint pidl);
    [DllImport("shell32.dll")] private static extern int SHGetSpecialFolderLocation(nint owner, int folder, out nint pidl);
    [DllImport("shell32.dll")]
    private static extern int SHCreateDataObject(nint parent, uint count, nint[] items,
        [MarshalAs(UnmanagedType.Interface)] OleDataObject inner, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out OleDataObject? data);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, in BitmapInfoHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern int SetDIBitsToDevice(nint dc, int xDest, int yDest, uint width, uint height,
        int xSrc, int ySrc, uint startScan, uint scanLines, byte[] bits, in BitmapInfoHeader info, uint usage);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    /// <summary>
    /// 跨窗口鼠标穿透拖拽幽灵窗：保证图标在桌面画布、格子之间及跨屏拖动时全程连续显示，不挡住底层命中测试。
    /// </summary>
    private sealed class DragGhostOverlay : IDisposable
    {
        private readonly Window _window;
        private readonly DispatcherTimer _timer;
        private readonly Point _offsetDip;
        private nint _hwnd;

        public DragGhostOverlay(BitmapSource bitmap, Point offsetDip, int count)
        {
            _offsetDip = offsetDip;
            var host = new Grid { IsHitTestVisible = false };
            host.Children.Add(new Image
            {
                Source = bitmap,
                Width = bitmap.Width,
                Height = bitmap.Height,
                Opacity = 0.82,
                IsHitTestVisible = false
            });
            if (count > 1)
            {
                host.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(22, 118, 224)),
                    CornerRadius = new(9),
                    Padding = new(5, 1, 5, 1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new(0, 2, 2, 0),
                    Child = new TextBlock
                    {
                        Text = count.ToString(),
                        Foreground = Brushes.White,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold
                    }
                });
            }
            _window = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowActivated = false,
                ShowInTaskbar = false,
                Topmost = true,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                IsHitTestVisible = false,
                Focusable = false,
                Content = host
            };
            _window.SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(_window).Handle;
                var ex = (long)GetWindowLongPtrW(_hwnd, -20);
                // WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                SetWindowLongPtrW(_hwnd, -20, (nint)(ex | 0x00000020L | 0x00000080L | 0x08000000L));
                FollowCursor();
            };
            _window.Show();
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(14) };
            _timer.Tick += (_, _) => FollowCursor();
            _timer.Start();
        }

        private void FollowCursor()
        {
            if (_hwnd == 0 || !GetCursorPos(out var pt)) return;
            var dpi = VisualTreeHelper.GetDpi(_window);
            var x = pt.X - (int)Math.Round(_offsetDip.X * dpi.DpiScaleX);
            var y = pt.Y - (int)Math.Round(_offsetDip.Y * dpi.DpiScaleY);
            SetWindowPos(_hwnd, -1, x, y, 0, 0, 0x0001 | 0x0010 | 0x0200); // SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER
        }

        public void Dispose()
        {
            _timer.Stop();
            _window.Close();
        }
    }
}
