using System.Runtime.InteropServices;
using System.Windows.Automation;
using QBox.Windows.Translation;

namespace QBox.Desktop.Translation;

internal static class AccessibleSelectionReader
{
    private static int _inProgress;

    internal static async Task<AccessibleSelection> ReadAsync(nint window, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _inProgress, 1, 0) != 0) return default;
        // UIA 跨进程调用可能卡在目标程序；只等待有限时间，并限制同时探测的次数。
        var read = Task.Run(() =>
        {
            try
            {
                var root = AutomationElement.FromHandle(window);
                var focus = AutomationElement.FocusedElement;
                if (focus == null || root.Current.ProcessId != focus.Current.ProcessId) return default;
                if (focus.Current.IsPassword) return new AccessibleSelection(Blocked: true, Text: null);
                if (!focus.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) || pattern is not TextPattern text)
                    return default;

                var selected = string.Join("\n", text.GetSelection()
                    .Select(range => range.GetText(-1)).Where(value => !string.IsNullOrWhiteSpace(value)));
                return string.IsNullOrWhiteSpace(selected) ? default : new AccessibleSelection(Blocked: false, Text: selected);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
            {
                return default;
            }
            finally { Volatile.Write(ref _inProgress, 0); }
        });

        try { return await read.WaitAsync(TimeSpan.FromMilliseconds(300), token); }
        catch (TimeoutException) { return default; }
    }
}
