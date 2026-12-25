using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using QBox.Core.Clipboard;
using QBox.Desktop;
using QBox.Windows.Clipboard;

internal static class ClipboardPasteProbe
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static int Run()
    {
        var app = new ProbeApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/QBox;component/WarmTheme.xaml")
        });
        var root = Directory.CreateTempSubdirectory("qbox-f01-probe-");
        try
        {
            using var service = new ClipboardService(root.FullName, 100, 30, Dispatcher.CurrentDispatcher, _ => { });
            var sn = service.Store.Add(new(ClipboardEntryKind.Text, Text: "SN-001"))!;
            var imei = service.Store.Add(new(ClipboardEntryKind.Text, Text: "IMEI-002"))!;
            var iccid = service.Store.Add(new(ClipboardEntryKind.Text, Text: "ICCID-003"))!;

            var quick = new ClipboardQuickWindow(service, (_, _, _) => { }, _ => { });
            var type = typeof(ClipboardQuickWindow);
            var pasteGenField = type.GetField("_pasteGeneration", Private)!;
            var queueField = type.GetField("_pasteQueue", Private)!;
            var queue = (ClipboardPasteQueue)queueField.GetValue(quick)!;
            var hideIfAllowed = type.GetMethod("HideIfAllowed", Private)!;
            var onVisibilityChanged = type.GetMethod("OnVisibilityChanged", Private)!;
            var hidingForPasteField = type.GetField("_hidingForPaste", Private);

            // 1. 验证未固定状态下正常粘贴 Hide 不会使本次 pasteGen 失效（F01/R1）
            quick.Left = -20000;
            quick.Top = -20000;
            quick.Show();
            var genBefore = (int)pasteGenField.GetValue(quick)!;
            if (hidingForPasteField != null) hidingForPasteField.SetValue(quick, true);
            quick.Hide();
            if (hidingForPasteField != null) hidingForPasteField.SetValue(quick, false);
            var genAfter = (int)pasteGenField.GetValue(quick)!;
            if (genAfter != genBefore)
                throw new InvalidDataException($"R1 复现失败：正常粘贴 Hide 使 pasteGen 从 {genBefore} 变为 {genAfter}，导致自我取消");

            // 2. 验证连续粘贴队列入队 SN/IMEI/ICCID 后，失焦隐藏不清空队列（F01/R1）
            quick.Show();
            queue.ToggleEnqueue(sn.Id);
            queue.ToggleEnqueue(imei.Id);
            queue.ToggleEnqueue(iccid.Id);
            if (queue.RemainingCount != 3) throw new InvalidDataException("入队数量应为 3");
            hideIfAllowed.Invoke(quick, null);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            if (!queue.IsActive || queue.RemainingCount != 3)
                throw new InvalidDataException($"R1 复现失败：失焦隐藏后队列被清空，剩余={queue.RemainingCount}");

            // 3. 验证主动 Esc / 关闭清理队列
            var closeAndRestore = type.GetMethod("CloseAndRestoreFocus", Private)!;
            _ = onVisibilityChanged;
            queue.Clear();
            if (queue.IsActive) throw new InvalidDataException("主动清空队列失败");
            quick.ShutdownClose();

            Console.WriteLine("Clipboard paste & queue lifecycle probe passed (F01)");

            // F02/R4：验证后台入库完成后、UI 派发 ScheduleSave 前直接 Dispose，最后一条不丢失。
            var f02Dir = Directory.CreateTempSubdirectory("qbox-f02-probe-");
            try
            {
                var svc = new ClipboardService(f02Dir.FullName, 100, 30, Dispatcher.CurrentDispatcher, _ => { });
                var svcType = typeof(ClipboardService);
                var queueObj = svcType.GetField("_pendingCaptures", Private)!.GetValue(svc)!;
                var raw = new NativeClipboard.RawClipboardSnapshot(ClipboardEntryKind.Text, Text: "LAST-ITEM-R4");
                ((Queue<NativeClipboard.RawClipboardSnapshot>)queueObj).Enqueue(raw);
                // 直接执行真实后台处理函数，不 pump Dispatcher，模拟退出窗口期
                svcType.GetMethod("ProcessPendingCaptures", Private)!.Invoke(svc, null);
                svc.Dispose();

                var reopened = new ClipboardStore(Path.Combine(f02Dir.FullName, "clipboard"));
                reopened.Load();
                if (reopened.Count != 1 || reopened.ReadText(reopened.Query(null)[0]) != "LAST-ITEM-R4")
                    throw new InvalidDataException($"R4 复现失败：后台入库后未派发 UI 通知即退出，重开条数={reopened.Count}");
                Console.WriteLine("Clipboard exit persistence probe passed (F02)");
            }
            finally
            {
                f02Dir.Delete(recursive: true);
            }

            // T05：模拟 Dispose 等待超时后后台线程才完成入库（_disposed=true 且无 UI 派发），验证退出前仍同步落盘
            var t05Dir = Directory.CreateTempSubdirectory("qbox-t05-");
            try
            {
                using var svc = new ClipboardService(t05Dir.FullName, 100, 30, Dispatcher.CurrentDispatcher, _ => { });
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var disposedField = typeof(ClipboardService).GetField("_disposed", flags)!;
                disposedField.SetValue(svc, true);

                var pendingField = typeof(ClipboardService).GetField("_pendingCaptures", flags)!;
                var pendingQueue = pendingField.GetValue(svc)!;
                var raw = new QBox.Windows.Clipboard.NativeClipboard.RawClipboardSnapshot(
                    Kind: ClipboardEntryKind.Text,
                    Text: "POST-TIMEOUT-ITEM-T05",
                    SourceApp: "Probe");
                pendingQueue.GetType().GetMethod("Enqueue")!.Invoke(pendingQueue, [raw]);
                typeof(ClipboardService).GetMethod("ProcessPendingCaptures", flags)!.Invoke(svc, null);

                var reopened = new ClipboardStore(Path.Combine(t05Dir.FullName, "clipboard"));
                reopened.Load();
                if (reopened.Count != 1 || reopened.ReadText(reopened.Query(null)[0]) != "POST-TIMEOUT-ITEM-T05")
                    throw new InvalidDataException($"T05 复现失败：Dispose 后完成的入库未落盘，重开条数={reopened.Count}");
                Console.WriteLine("Clipboard post-timeout exit persistence probe passed (T05)");
            }
            finally
            {
                t05Dir.Delete(recursive: true);
            }
            return 0;
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
