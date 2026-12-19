using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using QBox.Core.Notes;
using QBox.Core.Notes.Sync;

namespace QBox.Desktop.Notes;

/// <summary>
/// 同步历史修订与本地一致性备份浏览/校验/试还原窗口（统一使用全局 WarmTheme.xaml 资源，绝不直接覆盖在线库）。
/// </summary>
internal sealed class NotesHistoryWindow : Window
{
    private readonly SyncCoordinator _sync;
    private readonly StackPanel _panel;

    public NotesHistoryWindow(SyncCoordinator sync)
    {
        _sync = sync;
        Title = "同步历史与备份恢复";
        Width = 700;
        Height = 540;
        MinWidth = 520;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WarmSurface");

        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var tip = new TextBlock
        {
            Text = "从回收站移除的速记仍保留在不可变历史修订中，可点击「恢复为新卡」找回。\n备份支持「校验并试还原」至独立空目录，绝不覆盖当前在线库。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(tip, Dock.Left);

        var openBtn = new Button { Content = "打开备份目录", VerticalAlignment = VerticalAlignment.Center };
        openBtn.SetResourceReference(StyleProperty, "WarmButton");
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

        RenderAll();
    }

    private void RenderAll()
    {
        _panel.Children.Clear();
        RenderRevisions();
        RenderBackups();
    }

    private void RenderRevisions()
    {
        var heading = new TextBlock
        {
            Text = "历史修订（最多显示最近 50 条）",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        _panel.Children.Add(heading);

        var revisions = _sync.GetAllKnownCardRevisions().Take(50).ToArray();
        if (revisions.Length == 0)
        {
            var empty = new TextBlock { Text = "暂无同步修订记录。", FontSize = 12, Margin = new Thickness(0, 0, 0, 12) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _panel.Children.Add(empty);
            return;
        }

        foreach (var rev in revisions)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            border.SetResourceReference(BackgroundProperty, "WarmResult");
            border.SetResourceReference(BorderBrushProperty, "WarmBorder");

            var row = new DockPanel();
            if (rev.Card != null)
            {
                var restoreBtn = new Button
                {
                    Content = "恢复为新卡",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                restoreBtn.SetResourceReference(StyleProperty, "WarmButton");
                restoreBtn.Click += (_, _) =>
                {
                    var (ok, msg, _) = _sync.RestoreRevisionAsNewCard(rev);
                    MessageBox.Show(msg, "历史恢复", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
                };
                DockPanel.SetDock(restoreBtn, Dock.Right);
                row.Children.Add(restoreBtn);
            }

            var preview = (rev.Card?.Content ?? "").Replace("\r", " ").Replace("\n", " ");
            if (preview.Length > 100) preview = preview[..100] + "…";
            var text = new TextBlock
            {
                Text = $"[{rev.Kind}] 卡片 {rev.EntityId} · {rev.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n{(string.IsNullOrEmpty(preview) ? "(无正文)" : preview)}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
            row.Children.Add(text);
            border.Child = row;
            _panel.Children.Add(border);
        }
    }

    private void RenderBackups()
    {
        var heading = new TextBlock
        {
            Text = "本地一致性备份快照",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 6)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        _panel.Children.Add(heading);

        var backups = BackupVerifier.ListBackups(_sync.BackupRootDirectory);
        if (backups.Length == 0)
        {
            var empty = new TextBlock { Text = "暂无本地备份记录。", FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _panel.Children.Add(empty);
            return;
        }

        var backupDirs = Directory.Exists(_sync.BackupRootDirectory)
            ? Directory.EnumerateDirectories(_sync.BackupRootDirectory).ToDictionary(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
            : new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var b in backups)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            border.SetResourceReference(BackgroundProperty, "WarmResult");
            border.SetResourceReference(BorderBrushProperty, "WarmBorder");

            var row = new DockPanel();
            var matchDir = backupDirs.Values.FirstOrDefault(d => d.Contains(b.BackupId, StringComparison.OrdinalIgnoreCase));
            if (matchDir != null)
            {
                var verifyBtn = new Button
                {
                    Content = "校验并试还原",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                verifyBtn.SetResourceReference(StyleProperty, "WarmButton");
                verifyBtn.Click += (_, _) => RunTrialRestore(matchDir);
                DockPanel.SetDock(verifyBtn, Dock.Right);
                row.Children.Add(verifyBtn);
            }

            var text = new TextBlock
            {
                Text = $"{(b.IsProtected ? "[受保护] " : "")}{b.Reason}  ·  {b.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n卡片 {b.CardCount} 张 · 图片 {b.AssetCount} 张 · 文件 {b.Files.Length} 个",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
            row.Children.Add(text);
            border.Child = row;
            _panel.Children.Add(border);
        }
    }

    private static void RunTrialRestore(string backupDirectory)
    {
        var tempRestore = Path.Combine(Path.GetTempPath(), "qbox-trial-restore-" + Guid.NewGuid().ToString("N")[..8]);
        var res = BackupVerifier.RestoreToIsolatedDirectory(backupDirectory, tempRestore);
        if (!res.Success)
        {
            MessageBox.Show($"备份校验或试还原失败：\n{res.ErrorMessage}", "备份校验", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        try
        {
            var probe = new NotesStore(tempRestore);
            probe.Load();
            var open = MessageBox.Show(
                $"校验并隔离试还原通过！\n读回卡片：{probe.Count} 张\n图片文件：{res.Manifest?.AssetCount ?? 0} 个\n\n是否打开隔离恢复目录查看？（不会修改当前在线库）",
                "试还原成功",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (open == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo("explorer.exe", tempRestore) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            MessageBox.Show($"隔离目录试读失败：{error.Message}", "试还原失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
