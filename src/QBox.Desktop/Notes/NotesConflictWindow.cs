using System.Windows;
using System.Windows.Controls;
using QBox.Core.Notes.Sync;

namespace QBox.Desktop.Notes;

/// <summary>
/// 速记同步冲突比较与解决窗口（保守保留双方版本，支持“保留两份（推荐）”与“采用此版本”）。
/// </summary>
internal sealed class NotesConflictWindow : Window
{
    private readonly SyncCoordinator _sync;
    private readonly StackPanel _listPanel;

    public NotesConflictWindow(SyncCoordinator sync)
    {
        _sync = sync;
        Title = "同步冲突确认";
        Width = 680;
        Height = 480;
        MinWidth = 520;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "SurfaceBrush");

        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new TextBlock
        {
            Text = "两台电脑都改过以下速记，两个版本都已保留。请选择处理方式：",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        header.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _listPanel = new StackPanel();
        scroll.Content = _listPanel;
        root.Children.Add(scroll);
        Content = root;

        RenderConflicts();
    }

    private void RenderConflicts()
    {
        _listPanel.Children.Clear();
        var conflicts = _sync.GetConflicts();
        if (conflicts.Length == 0)
        {
            var empty = new TextBlock { Text = "当前没有待处理的同步冲突。", FontSize = 13, Margin = new Thickness(0, 20, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _listPanel.Children.Add(empty);
            return;
        }

        foreach (var group in conflicts)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 10)
            };
            card.SetResourceReference(BackgroundProperty, "SurfaceMutedBrush");
            card.SetResourceReference(BorderBrushProperty, "LineBrush");

            var sp = new StackPanel();
            var title = new TextBlock
            {
                Text = group.HasDeleteIntent ? $"冲突卡片 {group.EntityId}（含删除意图）" : $"冲突卡片 {group.EntityId}",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            sp.Children.Add(title);

            foreach (var branch in group.Branches)
            {
                var branchBox = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                branchBox.SetResourceReference(BackgroundProperty, "SurfaceBrush");
                branchBox.SetResourceReference(BorderBrushProperty, "LineBrush");

                var bsp = new StackPanel();
                var meta = new TextBlock
                {
                    Text = $"{branch.DeviceAlias} · {branch.Revision.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · 附件 {branch.AttachmentCount} 张{(branch.IsDeleteIntent ? " · [删除意图]" : "")}",
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                meta.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                bsp.Children.Add(meta);

                var preview = new TextBlock
                {
                    Text = branch.ContentPreview.Length > 240 ? branch.ContentPreview[..240] + "…" : branch.ContentPreview,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 6)
                };
                preview.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
                bsp.Children.Add(preview);

                var useBtn = new Button { Content = "采用此版本", Padding = new Thickness(10, 4, 10, 4), HorizontalAlignment = HorizontalAlignment.Left };
                useBtn.SetResourceReference(StyleProperty, "SecondaryButton");
                useBtn.Click += (_, _) =>
                {
                    if (_sync.ResolveConflict(group, ConflictResolutionChoice.UseVersion, branch.Revision.RevisionId, out var msg))
                        RenderConflicts();
                    else
                        MessageBox.Show(msg, "冲突处理", MessageBoxButton.OK, MessageBoxImage.Warning);
                };
                bsp.Children.Add(useBtn);
                branchBox.Child = bsp;
                sp.Children.Add(branchBox);
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            var keepBoth = new Button { Content = "保留两份（推荐）", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
            keepBoth.SetResourceReference(StyleProperty, "PrimaryButton");
            keepBoth.Click += (_, _) =>
            {
                if (group.Branches.Length == 0) return;
                if (_sync.ResolveConflict(group, ConflictResolutionChoice.KeepBoth, group.Branches[0].Revision.RevisionId, out var msg))
                    RenderConflicts();
                else
                    MessageBox.Show(msg, "冲突处理", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            var later = new Button { Content = "稍后", Padding = new Thickness(12, 5, 12, 5) };
            later.SetResourceReference(StyleProperty, "SecondaryButton");
            later.Click += (_, _) => Close();
            actions.Children.Add(keepBoth);
            actions.Children.Add(later);
            sp.Children.Add(actions);

            card.Child = sp;
            _listPanel.Children.Add(card);
        }
    }
}
