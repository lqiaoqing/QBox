using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed class DesktopItemCommands(Action<DesktopIcon> open, Action<string, string> renamed,
    Action refresh, Action<string> report, Func<Window, string[], bool> placeCutIcons)
{
    private const string PreferredDropEffect = "Preferred DropEffect";

    private const string IconDragFormat = "QBox.Desktop.IconTargets";

    internal static void DragIcons(UIElement source, string[] targets, Action<string[], Point> blankDrop)
    {
        var released = false;
        QueryContinueDragEventHandler observe = (_, e) =>
            released = !e.EscapePressed && (e.KeyStates & DragDropKeyStates.LeftMouseButton) == 0;
        source.AddHandler(DragDrop.QueryContinueDragEvent, observe, handledEventsToo: true);
        DragDropEffects effect;
        try { effect = DragDrop.DoDragDrop(source, new DataObject(IconDragFormat, targets), DragDropEffects.Link); }
        finally { source.RemoveHandler(DragDrop.QueryContinueDragEvent, observe); }

        // 图标层只占图标区域。松手落在 Explorer 空白处时，由拖动发起方完成 QBox 内部散放。
        if (effect != DragDropEffects.None || !released) return;
        var at = System.Windows.Forms.Cursor.Position;
        if (System.Windows.Forms.Screen.FromPoint(at).WorkingArea.Contains(at) &&
            DesktopWindowLayer.IsDesktopBackground(at.X, at.Y, NativeDesktopGuard.FindDefView(), NativeDesktopGuard.FindIconList()))
            blankDrop(targets, new Point(at.X, at.Y));
    }

    internal static string[]? DragTargets(IDataObject data) =>
        data.GetData(IconDragFormat) as string[] ?? data.GetData(DataFormats.FileDrop) as string[];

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
}
