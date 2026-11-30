using System.Diagnostics;
using QBox.Windows.Clipboard;

namespace QBox.Windows.Translation;

public readonly record struct AccessibleSelection(bool Supported, string? Text);

public static class SelectionTextGrabber
{
    public static async Task<string?> GrabAsync(nint targetWindow, nint clipboardOwner, ushort hotkey,
        Func<nint, CancellationToken, Task<AccessibleSelection>> readAccessibleSelection,
        Func<IDisposable> suspendClipboardMonitor, Action<uint> suppressSequence, CancellationToken token)
    {
        if (targetWindow == 0 || clipboardOwner == 0 || !ClipboardTargetPaster.IsForeground(targetWindow)) return null;
        var accessible = await readAccessibleSelection(targetWindow, token);
        if (accessible.Supported)
            return ClipboardTargetPaster.IsForeground(targetWindow) ? NonBlank(accessible.Text) : null;

        for (var attempt = 0; ClipboardTargetPaster.ShortcutKeyIsDown(hotkey); attempt++)
        {
            if (attempt >= 25 || !ClipboardTargetPaster.IsForeground(targetWindow)) return null;
            await Task.Delay(12, token);
        }
        token.ThrowIfCancellationRequested();
        if (!NativeClipboard.TryReadRestorableText(out var original) || original.Sequence == 0) return null;

        using var suspension = suspendClipboardMonitor();
        if (!NativeClipboard.ClipboardSnapshotIsCurrent(original)
            || !ClipboardTargetPaster.TryCopyToClipboard(targetWindow, hotkey)) return null;

        // 发送复制后完成还原，即使面板已失效；等待期间发现其他所有者或新的序列号便放弃还原。
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 150)
        {
            await Task.Delay(15);
            var current = NativeClipboard.GetSequenceNumber();
            if (NativeClipboard.ClipboardSnapshotIsCurrent(original)) continue;
            if (!NativeClipboard.TryReadCopiedText(targetWindow, current, out var selected, out var copiedSequence))
            {
                if (NativeClipboard.GetSequenceNumber() != current) return null;
                if (!NativeClipboard.IsClipboardOwnedByWindowProcess(targetWindow)) return null;
                continue;
            }

            suppressSequence(copiedSequence);
            if (NativeClipboard.TryRestoreText(original, copiedSequence, clipboardOwner, out var restored))
                suppressSequence(restored);
            else
                return null;

            token.ThrowIfCancellationRequested();
            return ClipboardTargetPaster.IsForeground(targetWindow) ? NonBlank(selected) : null;
        }
        return null;
    }

    private static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
