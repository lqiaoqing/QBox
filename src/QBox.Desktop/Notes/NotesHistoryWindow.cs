using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using QBox.Core.Notes.Sync;

namespace QBox.Desktop.Notes;

/// <summary>
/// 本地一致性备份浏览与隔离恢复窗口（严禁直接覆盖在线同步库）。
/// </summary>
internal sealed class NotesHistoryWindow : Window
{
    private readonly SyncCoordinator _sync;
    private readonly StackPanel _panel;

    public NotesHistoryWindow(SyncCoordinator sync)
    {
        _sync = sync;
        Title = "同步备份与恢复";
        Width = 620;
        Height = 420;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "SurfaceBrush");

        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var tip = new TextBlock
        {
            Text = "关键备份（首次合并前、批量删除前、恢复前）不会被自动轮转清理。\n恢复操作默认还原到新的独立目录，绝不直接覆盖当前在线库。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(tip, Dock.Left);

        var openBtn = new Button { Content = "打开备份目录", Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        openBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        openBtn.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_sync.BackupRootDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", _sync.BackupRootDirectory) { UseShellExecute = true });
            }
            catch { }
        };
        DockPanel.SetDock(openBtn, Dock.Right);
        top.Children.Add(openBtn);
        top.Children.Add(tip);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _panel = new StackPanel();
        scroll.Content = _panel;
        root.Children.Add(scroll);
        Content = root;

        RenderBackups();
    }

    private void RenderBackups()
    {
        _panel.Children.Clear();
        var backups = BackupVerifier.ListBackups(_sync.BackupRootDirectory);
        if (backups.Length == 0)
        {
            var empty = new TextBlock { Text = "暂无本地备份记录。", FontSize = 12.5, Margin = new Thickness(0, 16, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _panel.Children.Add(empty);
            return;
        }

        foreach (var b in backups)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8)
            };
            border.SetResourceReference(BackgroundProperty, "SurfaceMutedBrush");
            border.SetResourceReference(BorderBrushProperty, "LineBrush");

            var text = new TextBlock
            {
                Text = $"{(b.IsProtected ? "[受保护] " : "")}{b.Reason}  ·  {b.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n卡片 {b.CardCount} 张 · 图片 {b.AssetCount} 张 · 文件 {b.Files.Length} 个",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            border.Child = text;
            _panel.Children.Add(border);
        }
    }
}
