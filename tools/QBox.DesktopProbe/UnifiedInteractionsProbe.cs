using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using QBox.Core.Search;
using QBox.Desktop;
using QBox.Desktop.Translation;

internal static class UnifiedInteractionsProbe
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static int Run()
    {
        if (Application.Current == null)
        {
            var newApp = new App();
            newApp.InitializeComponent();
        }
        var stateDir = Directory.CreateTempSubdirectory("qbox-r4r6-");
        var indexDir = Directory.CreateTempSubdirectory("qbox-r4r6-idx-");
        MainWindow? window = null;
        try
        {
            File.WriteAllText(Path.Combine(stateDir.FullName, "settings.json"), "{\"autoUpdate\":false,\"translateAllowOnline\":false}");
            var options = new DesktopOptions(stateDir.FullName, indexDir.FullName, true, null);
            var store = new DesktopStore(stateDir.FullName);
            var settings = new DesktopSettings(AutoUpdate: false, TranslateAllowOnline: false);
            window = new MainWindow(options, store, settings);
            window.GetType().GetMethod("InitializeTranslation", Private)?.Invoke(window, null);
            VerifyR4DraftPreservation(window);
            Console.WriteLine("Unified interactions probe passed (R4)");
            return 0;
        }
        finally
        {
            if (window != null)
            {
                try { window.GetType().GetMethod("FinalizeQuit", Private)?.Invoke(window, null); }
                catch { try { window.Close(); } catch { } }
            }
            try { stateDir.Delete(recursive: true); } catch { }
            try { indexDir.Delete(recursive: true); } catch { }
        }
    }

    private static void VerifyR4DraftPreservation(MainWindow window)
    {
        var openWorkbench = typeof(MainWindow).GetMethod("OpenTranslationWorkbench", Private)!;
        openWorkbench.Invoke(window, ["LOCAL-DRAFT", false]);
        var wbField = typeof(MainWindow).GetField("_translationWorkbench", Private)!;
        var wb = wbField.GetValue(window) ?? throw new InvalidDataException("R4: TranslationWorkbenchView 未创建");
        var editor = wb.GetType().GetField("_editor", Private)!.GetValue(wb)!;
        var input = (TextBox)editor.GetType().GetField("Input", Private)!.GetValue(editor)!;
        if (input.Text != "LOCAL-DRAFT")
            throw new InvalidDataException($"R4: 初始工作台草稿异常：{input.Text}");

        // R4 核心复现：取词失败时调用 OpenTranslationWorkbench("", true)，必须保留 11 字符草稿
        openWorkbench.Invoke(window, ["", true]);
        if (input.Text != "LOCAL-DRAFT")
            throw new InvalidDataException($"R4 复现失败：工作台草稿被清空（实际长度 {input.Text.Length}，内容 '{input.Text}'）");

        // 显式成功填入新选文时应更新一次
        openWorkbench.Invoke(window, ["Hello", false]);
        if (input.Text != "Hello")
            throw new InvalidDataException($"R4: 新选文未填入工作台（实际 '{input.Text}'）");

        // 快捷窗同样验证保留草稿
        var quickEditor = new TranslationEditor();
        quickEditor.SetSource("LOCAL-DRAFT", translate: false);
        quickEditor.SetSource("", translate: false, preserveExistingWhenEmpty: true);
        var quickInput = (TextBox)quickEditor.GetType().GetField("Input", Private)!.GetValue(quickEditor)!;
        if (quickInput.Text != "LOCAL-DRAFT")
            throw new InvalidDataException($"R4 复现失败：快捷窗草稿被清空（实际 '{quickInput.Text}'）");
    }
}
