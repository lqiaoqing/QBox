using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using QBox.Core.Notes.Sync;

namespace QBox.Desktop.Notes;

/// <summary>
/// 脱敏同步记录窗口（展示最近 30 次结果，导出诊断通过保存文件对话框由用户确认）。
/// </summary>
internal sealed class NotesSyncLogWindow : Window
{
    private readonly SyncCoordinator _sync;
    private readonly StackPanel _list;

    public NotesSyncLogWindow(SyncCoordinator sync)
    {
        _sync = sync;
        Title = "同步记录";
        Width = 640;
        Height = 460;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WarmSurface");

        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var tip = new TextBlock
        {
            Text = "仅保留脱敏后的操作结果与校验范围，不含速记正文、邮箱全文、密码或本地路径。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        DockPanel.SetDock(tip, Dock.Left);

        var exportBtn = new Button { Content = "导出脱敏诊断", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        exportBtn.SetResourceReference(StyleProperty, "WarmButton");
        exportBtn.Click += (_, _) =>
        {
            var dlg = new SaveFileDialog
            {
                Title = "导出脱敏同步诊断",
                Filter = "JSON 文件 (*.json)|*.json",
                FileName = $"qbox-sync-diagnostics-{DateTimeOffset.Now:yyyyMMdd-HHmm}.json"
            };
            if (dlg.ShowDialog(this) != true) return;
            File.WriteAllText(dlg.FileName, _sync.BuildSanitizedDiagnostics());
            MessageBox.Show("已导出脱敏诊断文件。", "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        DockPanel.SetDock(exportBtn, Dock.Right);
        top.Children.Add(exportBtn);
        top.Children.Add(tip);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _list = new StackPanel();
        scroll.Content = _list;
        root.Children.Add(scroll);
        Content = root;

        Render();
    }

    private void Render()
    {
        _list.Children.Clear();
        var events = _sync.GetRecentEvents(30);
        if (events.Length == 0)
        {
            var empty = new TextBlock { Text = "暂无本会话同步记录。", FontSize = 12.5, Margin = new Thickness(0, 16, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            _list.Children.Add(empty);
            return;
        }

        foreach (var e in events)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            row.SetResourceReference(BackgroundProperty, "WarmResult");
            row.SetResourceReference(BorderBrushProperty, "WarmBorder");

            var tb = new TextBlock
            {
                Text = $"{e.OccurredAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ·  {e.Result}  ·  {e.Direction}/{e.Stage}" +
                       (string.IsNullOrEmpty(e.VerifiedRange) ? "" : $"  ·  已验范围 {e.VerifiedRange}") +
                       (string.IsNullOrEmpty(e.ErrorCode) ? "" : $"  ·  [{e.ErrorCode}]"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
            row.Child = tb;
            _list.Children.Add(row);
        }
    }
}
