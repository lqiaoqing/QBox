using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 单张速记卡片视图：展示时间/来源元信息、悬停操作栏、Markdown 渲染正文与可点击的 #标签胶囊。
/// </summary>
internal sealed class NoteCardControl : Border
{
    public NoteCardControl(
        NoteCard card,
        NotesService service,
        bool showPasteBack,
        bool batchMode,
        bool isSelected,
        Action<NoteCard, bool>? onSelectChanged,
        Action<NoteCard>? onEdit,
        Action<NoteCard>? onPasteBack,
        Action<string>? onSelectTag,
        Action<string>? onNotify)
    {
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(13, 10, 13, 11);
        Margin = new Thickness(0, 0, 0, 9);
        SetResourceReference(BackgroundProperty, "WarmSurface");
        SetResourceReference(BorderBrushProperty, isSelected ? "WarmAccent" : "WarmBorder");

        var root = new StackPanel();

        // 顶部元信息与快捷操作
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 7) };

        var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 };
        actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("复制", () =>
        {
            if (service.CopyTextToClipboard(card.Content)) onNotify?.Invoke("已复制卡片正文");
        }));
        if (showPasteBack && onPasteBack != null)
            actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("回贴", () => onPasteBack(card), accent: true));
        actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("悬浮", () => service.PinToScreen(card)));
        if (onEdit != null)
            actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("编辑", () => onEdit(card)));
        actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton(card.IsPinned ? "取消置顶" : "置顶", () => service.TogglePin(card.Id)));
        actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton(card.IsArchived ? "还原" : "归档", () => service.ToggleArchive(card.Id)));
        actions.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("删除", () => service.Delete(card.Id)));

        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);

        var meta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (batchMode)
        {
            var check = new CheckBox
            {
                IsChecked = isSelected,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0),
                Cursor = Cursors.Hand
            };
            check.Click += (_, _) => onSelectChanged?.Invoke(card, check.IsChecked == true);
            meta.Children.Add(check);
        }
        if (card.IsPinned)
        {
            var pinBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1.5, 5, 1.5),
                Margin = new Thickness(0, 0, 6, 0)
            };
            pinBadge.SetResourceReference(BackgroundProperty, "WarmSelected");
            var pinText = new TextBlock { Text = "已置顶", FontSize = 11, FontWeight = FontWeights.SemiBold };
            pinText.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
            pinBadge.Child = pinText;
            meta.Children.Add(pinBadge);
        }

        var timeText = new TextBlock
        {
            Text = NotesService.FormatRelativeTime(card.UpdatedAt),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        timeText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        meta.Children.Add(timeText);

        if (!string.IsNullOrWhiteSpace(card.SourceTitle))
        {
            var sourceBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1.5, 5, 1.5)
            };
            sourceBadge.SetResourceReference(BackgroundProperty, "WarmResult");
            var sourceText = new TextBlock
            {
                Text = card.SourceTitle.Length > 24 ? card.SourceTitle[..24] + "…" : card.SourceTitle,
                FontSize = 11
            };
            sourceText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            sourceBadge.Child = sourceText;
            meta.Children.Add(sourceBadge);
        }

        header.Children.Add(meta);
        root.Children.Add(header);

        // Markdown 渲染正文
        root.Children.Add(CardMarkdownRenderer.Render(
            card,
            service,
            lineIndex => service.ToggleTodo(card.Id, lineIndex),
            onSelectTag,
            code =>
            {
                if (service.CopyTextToClipboard(code)) onNotify?.Invoke("已复制代码块");
            }));

        // 底部标签胶囊
        if (card.Tags.Length > 0)
        {
            var tagWrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var tag in card.Tags)
            {
                var currentTag = tag;
                var chip = new Button
                {
                    Content = "#" + currentTag,
                    FontSize = 11,
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 5, 3),
                    Cursor = Cursors.Hand,
                    BorderThickness = new Thickness(0)
                };
                chip.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
                chip.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
                chip.Click += (_, _) => onSelectTag?.Invoke(currentTag);
                tagWrap.Children.Add(chip);
            }
            root.Children.Add(tagWrap);
        }

        Child = root;

        MouseEnter += (_, _) =>
        {
            if (!isSelected) SetResourceReference(BorderBrushProperty, "WarmAccent");
            actions.Opacity = 1.0;
        };
        MouseLeave += (_, _) =>
        {
            if (!isSelected) SetResourceReference(BorderBrushProperty, "WarmBorder");
            actions.Opacity = 0.85;
        };
    }
}
