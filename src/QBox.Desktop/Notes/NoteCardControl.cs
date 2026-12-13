using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 单张速记卡片视图：
/// - 日期与字数统计在同一栏展示，清爽不重复；
/// - 右上角直接在 ··· 左侧展示「复制」「编辑」图标（快捷浮窗另含「回贴」），其余操作收纳进无灰边带图标的 ··· 浮层菜单；
/// - 正文支持自由划选与 Ctrl+C 复制；双击顶部日期栏或点击编辑图标即在原卡片位置展开编辑。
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
        Padding = new Thickness(15, 11, 15, 13);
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

        // 顶部元信息与快捷操作行
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8), Background = Brushes.Transparent };

        var rightZone = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var quickHoverControls = new List<UIElement>();

        if (!card.IsDeleted)
        {
            if (showPasteBack && onPasteBack != null)
            {
                var pasteBtn = NotesThemeHelpers.CreatePillButton("回贴", () => onPasteBack(card), accentSoft: true, cornerRadius: 6);
                pasteBtn.FontSize = 11.5;
                pasteBtn.Padding = new Thickness(8, 2.5, 8, 2.5);
                pasteBtn.Margin = new Thickness(0, 0, 3, 0);
                pasteBtn.Opacity = 0;
                rightZone.Children.Add(pasteBtn);
                quickHoverControls.Add(pasteBtn);
            }

            // 直接在 ··· 左侧提供「复制」与「编辑」矢量图标，复制默认输出 Markdown 原文。
            var copyBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.CopyGlyph, null, "复制 Markdown", () =>
            {
                if (service.CopyCardMarkdown(card)) onNotify?.Invoke("已复制 Markdown 原文");
            }, size: 26, glyphSize: 13.5);
            copyBtn.Opacity = 0.55;
            rightZone.Children.Add(copyBtn);
            quickHoverControls.Add(copyBtn);

            if (onEdit != null)
            {
                var editBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.EditGlyph, null, "原位编辑卡片", () => onEdit(card), size: 26, glyphSize: 13.5);
                editBtn.Opacity = 0.55;
                rightZone.Children.Add(editBtn);
                quickHoverControls.Add(editBtn);
            }
        }

        var moreBtn = NotesThemeHelpers.CreateIconButton(NotesThemeHelpers.MoreDotsGlyph, null, "更多操作", () => { }, size: 26);
        moreBtn.Margin = new Thickness(0);
        moreBtn.Click += (_, _) => OpenMoreMenu(moreBtn, card, service, onNotify);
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
                Cursor = Cursors.Hand,
                Focusable = false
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

        // 日期与字数统计同一栏展示
        var dateAndWords = new TextBlock
        {
            Text = $"{card.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}  ·  {card.WordCount} 字",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        dateAndWords.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        meta.Children.Add(dateAndWords);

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
                Text = card.SourceTitle.Length > 18 ? card.SourceTitle[..18] + "…" : card.SourceTitle,
                FontSize = 10.5
            };
            sourceText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            sourceBadge.Child = sourceText;
            meta.Children.Add(sourceBadge);
        }

        header.Children.Add(meta);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && !card.IsDeleted && onEdit != null)
            {
                e.Handled = true;
                onEdit(card);
            }
        };
        root.Children.Add(header);

        // 顶部柔和标签胶囊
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

        // 可划选的 Markdown 渲染正文
        root.Children.Add(CardMarkdownRenderer.Render(
            card,
            service,
            card.IsDeleted ? null : lineIndex => service.ToggleTodo(card.Id, lineIndex),
            onSelectTag,
            code =>
            {
                if (service.CopyTextToClipboard(code)) onNotify?.Invoke("已复制代码块");
            },
            selectable: true));

        Child = root;

        MouseEnter += (_, _) =>
        {
            if (!isSelected) SetResourceReference(BorderBrushProperty, "WarmAccent");
            foreach (var ctrl in quickHoverControls) ctrl.Opacity = 1.0;
        };
        MouseLeave += (_, _) =>
        {
            if (!isSelected) SetResourceReference(BorderBrushProperty, "WarmBorder");
            foreach (var ctrl in quickHoverControls)
                ctrl.Opacity = ctrl is Button { Content: string } ? 0.0 : 0.55;
        };
    }

    private static void OpenMoreMenu(Button anchor, NoteCard card, NotesService service, Action<string>? onNotify)
    {
        var entries = new List<NoteMenuEntry>();
        if (card.IsDeleted)
        {
            entries.Add(new("恢复卡片", NotesThemeHelpers.RestoreGlyph, () =>
            {
                service.RestoreFromTrash(card.Id);
                onNotify?.Invoke("已恢复卡片");
            }));
            entries.Add(new(null, null, null, IsSeparator: true));
            entries.Add(new("彻底删除", NotesThemeHelpers.TrashGlyph, () =>
            {
                service.DeletePermanently(card.Id);
                onNotify?.Invoke("已彻底删除卡片");
            }, Danger: true));
        }
        else
        {
            entries.Add(new("悬浮卡片", NotesThemeHelpers.FloatCardGlyph, () => service.PinToScreen(card)));
            entries.Add(new("复制纯文本", NotesThemeHelpers.CopyGlyph, () =>
            {
                if (service.CopyCardPlainText(card)) onNotify?.Invoke("已复制纯文本");
            }));
            entries.Add(new(card.IsPinned ? "取消置顶" : "置顶卡片", NotesThemeHelpers.PinGlyph, () => service.TogglePin(card.Id)));
            entries.Add(new(card.IsArchived ? "取消归档" : "归档", NotesThemeHelpers.ArchiveGlyph, () => service.ToggleArchive(card.Id)));
            entries.Add(new(null, null, null, IsSeparator: true));
            entries.Add(new("移入回收站", NotesThemeHelpers.TrashGlyph, () =>
            {
                service.MoveToTrash(card.Id);
                onNotify?.Invoke("已移入回收站，可随时恢复");
            }, Danger: true));
        }
        NotesThemeHelpers.ShowIconPopupMenu(anchor, entries, minWidth: 146);
    }
}
