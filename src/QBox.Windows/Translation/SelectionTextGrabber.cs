using System.Diagnostics;
using QBox.Windows.Clipboard;

namespace QBox.Windows.Translation;

public readonly record struct AccessibleSelection(bool Blocked, string? Text);

public static class SelectionTextGrabber
{
    public static async Task<string?> GrabAsync(nint targetWindow, nint clipboardOwner, ushort hotkey,
        Func<nint, CancellationToken, Task<AccessibleSelection>> readAccessibleSelection,
        Func<IDisposable> suspendClipboardMonitor, Action<uint> suppressSequence, CancellationToken token)
    {
        if (targetWindow == 0 || clipboardOwner == 0 || !ClipboardTargetPaster.IsForeground(targetWindow)) return null;
        var accessible = await readAccessibleSelection(targetWindow, token);
        if (accessible.Blocked) return null;
        if (!string.IsNullOrWhiteSpace(accessible.Text))
            return ClipboardTargetPaster.IsForeground(targetWindow) ? accessible.Text : null;

        // 仅等待主键与其他修饰键抬起；若用户仍按住 Ctrl，TryCopyToClipboard 会直接补发 C。
        for (var attempt = 0; ClipboardTargetPaster.NonControlShortcutKeyIsDown(hotkey); attempt++)
        {
            if (attempt >= 30 || !ClipboardTargetPaster.IsForeground(targetWindow)) return null;
            await Task.Delay(12, token);
        }
        token.ThrowIfCancellationRequested();
        var hasBackup = NativeClipboard.TryBackupClipboard(out var original);
        var sequenceBefore = hasBackup ? original.Sequence : NativeClipboard.GetSequenceNumber();

        using var suspension = suspendClipboardMonitor();
        if (!ClipboardTargetPaster.TryCopyToClipboard(targetWindow, hotkey)) return null;

        // 等待目标应用写入剪贴板（浏览器/Electron/UWP 等跨进程应用可能需要 100~200ms）。
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 260)
        {
            await Task.Delay(15);
            var current = NativeClipboard.GetSequenceNumber();
            if (current == 0 || current == sequenceBefore) continue;
            if (!NativeClipboard.TryReadCopiedText(current, out var selected, out var copiedSequence))
                continue;

            suppressSequence(copiedSequence);
            if (hasBackup && NativeClipboard.TryRestoreClipboard(original, copiedSequence, clipboardOwner, out var restored))
                suppressSequence(restored);

            token.ThrowIfCancellationRequested();
            return ClipboardTargetPaster.IsForeground(targetWindow) ? NonBlank(selected) : null;
        }
        return null;
    }

    private static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
