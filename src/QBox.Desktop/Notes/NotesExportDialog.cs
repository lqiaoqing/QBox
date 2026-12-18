using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>速记卡片“导出 Markdown…”的另存为流程与完成/错误提示。</summary>
internal static class NotesExportDialog
{
    public static void Export(Window? owner, NotesService service, NoteCard card)
    {
        // 另存为与完成提示期间暂停快捷浮窗的失焦隐藏。
        using var scope = NotesThemeHelpers.KeepPopupOpen();
        var dialog = new SaveFileDialog
        {
            Title = "导出 Markdown",
            Filter = "Markdown 文件 (*.md)|*.md",
            DefaultExt = ".md",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = service.SuggestExportFileName(card)
        };
        var accepted = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (accepted != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        var result = service.ExportCardMarkdown(card, dialog.FileName);
        if (!result.Success)
        {
            NotesThemeHelpers.ShowChoiceDialog(owner, "无法导出 Markdown", result.Error ?? "导出失败。", "确定", null);
            return;
        }
        var message = string.IsNullOrEmpty(result.AssetsDirectory)
            ? $"已导出到：\n{result.DocumentPath}"
            : $"已导出到：\n{result.DocumentPath}\n\n已复制 {result.CopiedAssets} 个图片附件到：\n{result.AssetsDirectory}";
        var openFolder = NotesThemeHelpers.ShowChoiceDialog(owner, "导出完成", message, "打开所在目录", "关闭");
        if (openFolder && !string.IsNullOrEmpty(result.DocumentPath)) OpenInExplorer(result.DocumentPath);
    }

    private static void OpenInExplorer(string documentPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{documentPath}\"") { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
    }
}
