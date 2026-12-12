using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 单张速记卡片视图：柔和阴影层次、极简时间头部、右上角 ··· 分组菜单（底部含字数与修改时间）及双击编辑。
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
        CornerRadius = new CornerRadius(11);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(15, 12, 15, 13);
        Margin = new Thickness(0, 0, 0, 12);
        Effect = new DropShadowEffect
        {
            BlurRadius = 10,
            ShadowDepth = 1.5,
            Opacity = 0.065,
            Color = Colors.Black
        };
        SetResourceReference(BackgroundProperty, "WarmSurface");
        SetResourceReference(BorderBrushProperty, isSelected ? "WarmAccent" : "WarmBorder");

        var root = new StackPanel();

        // 顶部极简元信息行：左侧时间/状态，右侧悬停回贴（仅浮窗）+ ··· 菜单按钮
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };

        var rightZone = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button? pasteBackBtn = null;
        if (showPasteBack && onPasteBack != null && !card.IsDeleted)
        {
            pasteBackBtn = NotesThemeHelpers.CreatePillButton("回贴", () => onPasteBack(card), accentSoft: true, cornerRadius: 6);
            pasteBackBtn.FontSize = 11.5;
            pasteBackBtn.Padding = new Thickness(8, 2.5, 8, 2.5);
            pasteBackBtn.Margin = new Thickness(0, 0, 4, 0);
            pasteBackBtn.Opacity = 0;
            rightZone.Children.Add(pasteBackBtn);
        }

        var moreBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.MoreDotsGlyph, null, "更多操作", () => { }, size: 26);
        moreBtn.Margin = new Thickness(0);
        moreBtn.Click += (_, _) => OpenCardMenu(moreBtn, card, service, showPasteBack, onEdit, onPasteBack, onNotify);
        rightZone.Children.Add(moreBtn);
        DockPanel.SetDock(rightZone, Dock.Right);
        header.Children.Add(rightZone);

        var meta = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (batchMode && !card.IsDeleted)
        {
            var check = new CheckBox
            {
                IsChecked = isSelected,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Cursor = Cursors.Hand
            };
            check.Click += (_, _) => onSelectChanged?.Invoke(card, check.IsChecked == true);
            meta.Children.Add(check);
        }
        if (card.IsPinned && !card.IsDeleted)
        {
            var pinBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1.5, 5, 1.5),
                Margin = new Thickness(0, 0, 6, 0)
            };
            pinBadge.SetResourceReference(BackgroundProperty, "WarmSelected");
            var pinText = new TextBlock { Text = "置顶", FontSize = 10.5, FontWeight = FontWeights.SemiBold };
            pinText.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
            pinBadge.Child = pinText;
            meta.Children.Add(pinBadge);
        }

        var timeText = new TextBlock
        {
            Text = card.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        timeText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        meta.Children.Add(timeText);

        if (!string.IsNullOrWhiteSpace(card.SourceTitle))
        {
            var sourceBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5)
            };
            sourceBadge.SetResourceReference(BackgroundProperty, "WarmResult");
            var sourceText = new TextBlock
            {
                Text = card.SourceTitle.Length > 20 ? card.SourceTitle[..20] + "…" : card.SourceTitle,
                FontSize = 10.5
            };
            sourceText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            sourceBadge.Child = sourceText;
            meta.Children.Add(sourceBadge);
        }

        header.Children.Add(meta);
        root.Children.Add(header);

        // 顶部柔和标签胶囊（参考 Flomo 卡片顶部气泡）
        if (card.Tags.Length > 0)
        {
            var tagWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var tag in card.Tags)
            {
                var currentTag = tag;
                var chip = NotesThemeHelpers.CreatePillButton("#" + currentTag, () => onSelectTag?.Invoke(currentTag), accentSoft: true, cornerRadius: 5);
                chip.FontSize = 11.5;
                chip.FontWeight = FontWeights.Medium;
                chip.Padding = new Thickness(7, 2, 7, 2);
                chip.Margin = new Thickness(0, 0, 5, 3);
                tagWrap.Children.Add(chip);
            }
            root.Children.Add(tagWrap);
        }

        // Markdown 渲染正文
        root.Children.Add(CardMarkdownRenderer.Render(
            card,
            service,
            card.IsDeleted ? null : lineIndex => service.ToggleTodo(card.Id, lineIndex),
            onSelectTag,
            code =>
            {
                if (service.CopyTextToClipboard(code)) onNotify?.Invoke("已复制代码块");
            }));

        Child = root;

        MouseEnter += (_, _) =>
        {
            if (!isSelected) SetResourceReference(BorderBrushProperty, "WarmAccent");
            if (pasteBackBtn != null) pasteBackBtn.Opacity = 1.0;
        };
        MouseLeave += (_, _) =>
        {
            if (!isSelected) SetResourceReference(BorderBrushProperty, "WarmBorder");
            if (pasteBackBtn != null) pasteBackBtn.Opacity = 0.0;
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && !card.IsDeleted && onEdit != null)
            {
                e.Handled = true;
                onEdit(card);
            }
        };
    }

    private static void OpenCardMenu(
        Button anchor,
        NoteCard card,
        NotesService service,
        bool showPasteBack,
        Action<NoteCard>? onEdit,
        Action<NoteCard>? onPasteBack,
        Action<string>? onNotify)
    {
        var menu = new ContextMenu { PlacementTarget = anchor };

        void AddItem(string header, Action action, bool danger = false)
        {
            var item = new MenuItem { Header = header };
            if (danger) item.SetResourceReference(Control.ForegroundProperty, "WarmDanger");
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        if (card.IsDeleted)
        {
            AddItem("恢复卡片", () =>
            {
                service.RestoreFromTrash(card.Id);
                onNotify?.Invoke("已恢复卡片");
            });
            AddItem("彻底删除", () =>
            {
                service.DeletePermanently(card.Id);
                onNotify?.Invoke("已彻底删除卡片");
            }, danger: true);
        }
        else
        {
            AddItem("悬浮卡片", () => service.PinToScreen(card));
            if (onEdit != null) AddItem("编辑", () => onEdit(card));
            AddItem("复制正文", () =>
            {
                if (service.CopyTextToClipboard(card.Content)) onNotify?.Invoke("已复制卡片正文");
            });
            if (showPasteBack && onPasteBack != null)
                AddItem("回贴到原窗口", () => onPasteBack(card));

            menu.Items.Add(new Separator());
            AddItem(card.IsPinned ? "取消置顶" : "置顶", () => service.TogglePin(card.Id));
            AddItem(card.IsArchived ? "取消归档" : "归档", () => service.ToggleArchive(card.Id));

            menu.Items.Add(new Separator());
            AddItem("移入回收站", () =>
            {
                service.MoveToTrash(card.Id);
                onNotify?.Invoke("已移入回收站，可随时恢复");
            }, danger: true);
        }

        // 菜单底部信息区：字数统计 + 修改日期（参考图 6）
        menu.Items.Add(new Separator());
        var wordInfo = new MenuItem { Header = $"字数统计：{card.WordCount}", IsEnabled = false };
        var editInfo = new MenuItem { Header = $"编辑于 {card.UpdatedAt.ToLocalTime():MM-dd HH:mm}", IsEnabled = false };
        menu.Items.Add(wordInfo);
        menu.Items.Add(editInfo);

        menu.IsOpen = true;
    }
}
