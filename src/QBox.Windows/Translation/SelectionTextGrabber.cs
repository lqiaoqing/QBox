using System.Diagnostics;
using QBox.Windows.Clipboard;

namespace QBox.Windows.Translation;

public enum SelectionGrabFailureReason
{
    None = 0,
    PasswordField = 1,
    FocusChanged = 2,
    ClipboardUnrestorable = 3,
    ClipboardBusy = 4,
    ThirdPartyCopy = 5,
    NoSelection = 6
}

public readonly record struct AccessibleSelection(bool Blocked, string? Text);
public readonly record struct SelectionGrabResult(string? Text, SelectionGrabFailureReason Reason, bool ClipboardRestored = true);

public static class SelectionTextGrabber
{
    public static async Task<string?> GrabAsync(nint targetWindow, nint clipboardOwner, ushort hotkey,
        Func<nint, CancellationToken, Task<AccessibleSelection>> readAccessibleSelection,
        Func<IDisposable> suspendClipboardMonitor, Action<uint> suppressSequence, CancellationToken token)
    {
        var result = await GrabWithDiagnosticsAsync(targetWindow, clipboardOwner, hotkey,
            readAccessibleSelection, suspendClipboardMonitor, suppressSequence, token);
        return result.Text;
    }

    public static async Task<SelectionGrabResult> GrabWithDiagnosticsAsync(nint targetWindow, nint clipboardOwner, ushort hotkey,
        Func<nint, CancellationToken, Task<AccessibleSelection>> readAccessibleSelection,
        Func<IDisposable> suspendClipboardMonitor, Action<uint> suppressSequence, CancellationToken token)
    {
        if (targetWindow == 0 || clipboardOwner == 0 || !ClipboardTargetPaster.IsForeground(targetWindow))
            return new(null, SelectionGrabFailureReason.FocusChanged);

        var accessible = await readAccessibleSelection(targetWindow, token);
        if (accessible.Blocked) return new(null, SelectionGrabFailureReason.PasswordField);
        if (!string.IsNullOrWhiteSpace(accessible.Text))
            return ClipboardTargetPaster.IsForeground(targetWindow)
                ? new(accessible.Text, SelectionGrabFailureReason.None)
                : new(null, SelectionGrabFailureReason.FocusChanged);

        // 仅等待主键与其他修饰键抬起；若用户仍按住 Ctrl，TryCopyToClipboard 会直接补发 C。
        for (var attempt = 0; ClipboardTargetPaster.NonControlShortcutKeyIsDown(hotkey); attempt++)
        {
            if (attempt >= 30 || !ClipboardTargetPaster.IsForeground(targetWindow))
                return new(null, SelectionGrabFailureReason.FocusChanged);
            await Task.Delay(12, token);
        }
        token.ThrowIfCancellationRequested();

        if (!NativeClipboard.TryBackupClipboard(out var original, out var backupFailure))
        {
            return new(null, backupFailure == NativeClipboard.ClipboardBackupFailureReason.Busy
                ? SelectionGrabFailureReason.ClipboardBusy
                : SelectionGrabFailureReason.ClipboardUnrestorable);
        }
        var sequenceBefore = original.Sequence;

        using var suspension = suspendClipboardMonitor();
        if (!ClipboardTargetPaster.TryCopyToClipboard(targetWindow, hotkey))
            return new(null, SelectionGrabFailureReason.FocusChanged);

        // 等待目标应用写入剪贴板（浏览器/Electron/UWP 等跨进程应用可能需要 100~200ms）；短暂占用继续重试。
        var sawBusy = false;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 260)
        {
            await Task.Delay(15);
            var current = NativeClipboard.GetSequenceNumber();
            if (current == 0 || current == sequenceBefore) continue;

            var status = NativeClipboard.TryReadCopiedTextWithStatus(current, out var selected, out var copiedSequence, targetWindow);
            if (status == NativeClipboard.ClipboardReadCopyStatus.Busy)
            {
                sawBusy = true;
                continue;
            }
            if (status == NativeClipboard.ClipboardReadCopyStatus.ThirdPartyOwner ||
                status == NativeClipboard.ClipboardReadCopyStatus.SequenceChanged)
            {
                // 无法确认归属时不做自动恢复与翻译，避免覆盖用户新复制的内容。
                if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();
                return new(null, SelectionGrabFailureReason.ThirdPartyCopy);
            }

            var restoredOk = true;
            if (copiedSequence != 0)
            {
                suppressSequence(copiedSequence);
                restoredOk = NativeClipboard.TryRestoreClipboard(original, copiedSequence, clipboardOwner, out var restored);
                if (restoredOk) suppressSequence(restored);
            }

            token.ThrowIfCancellationRequested();
            if (!ClipboardTargetPaster.IsForeground(targetWindow))
                return new(null, SelectionGrabFailureReason.FocusChanged, ClipboardRestored: restoredOk);
            var clean = NonBlank(selected);
            return clean != null
                ? new(clean, SelectionGrabFailureReason.None, ClipboardRestored: restoredOk)
                : new(null, SelectionGrabFailureReason.NoSelection, ClipboardRestored: restoredOk);
        }
        return new(null, sawBusy ? SelectionGrabFailureReason.ClipboardBusy : SelectionGrabFailureReason.NoSelection);
    }

    private static string? NonBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}