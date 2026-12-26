using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private const double CollapsedBodyMaxHeight = 200.0;
    private const double CollapseTriggerHeight = 240.0;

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
        Action<string>? onNotify,
        bool isExpanded = false,
        Action<string, bool>? onToggleExpand = null,
        string searchText = "")
    {
        CornerRadius = new CornerRadius(11);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(15, 11, 15, 13);
        Margin = new Thickness(0, 0, 0, 12);
        SetResourceReference(BackgroundProperty, "WarmSurface");
        SetResourceReference(BorderBrushProperty, isSelected ? "WarmAccent" : "WarmBorder");

        var root = new StackPanel();
        var search = new NoteSearchHighlight(service.SearchTerms(card, searchText), searchText);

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
                onNotify?.Invoke(service.CopyCardMarkdown(card) ? "已复制 Markdown 原文" : "剪贴板正被占用，请重试");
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
                Text = search.Excerpt(card.SourceTitle, 18),
                FontSize = 10.5
            };
            sourceText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            search.Apply(sourceText);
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
                if (search.Active)
                {
                    var tagText = new TextBlock { Text = "#" + currentTag };
                    search.Apply(tagText, tag: true);
                    chip.Content = tagText;
                }
                chip.Padding = new Thickness(7, 2, 7, 2);
                chip.Margin = new Thickness(0, 0, 5, 3);
                tagWrap.Children.Add(chip);
            }
            root.Children.Add(tagWrap);
        }

        // 可划选的 Markdown 渲染正文（超长内容自动折叠，支持一键展开全文/收起）
        var renderedBody = CardMarkdownRenderer.Render(
            card,
            service,
            card.IsDeleted ? null : lineIndex => service.ToggleTodo(card.Id, lineIndex),
            onSelectTag,
            code =>
            {
                if (service.CopyTextToClipboard(code)) onNotify?.Invoke("已复制代码块");
            },
            selectable: true);
        search.Apply(renderedBody);

        if (onToggleExpand != null && renderedBody is FrameworkElement bodyEl)
        {
            var expanded = isExpanded;
            var bodyHost = new Grid { ClipToBounds = true };
            bodyHost.Children.Add(renderedBody);

            // 折叠态底部渐隐遮罩（动态跟随当前主题 WarmSurface 颜色）
            var fadeOverlay = new Border
            {
                Height = 40,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            void UpdateFadeBrush()
            {
                var surf = QBoxTheme.Current["Surface"];
                fadeOverlay.Background = new LinearGradientBrush(
                    Color.FromArgb(0, surf.R, surf.G, surf.B),
                    surf,
                    new Point(0, 0),
                    new Point(0, 1));
            }
            UpdateFadeBrush();
            bodyHost.Children.Add(fadeOverlay);
            root.Children.Add(bodyHost);
            var preview = search.Preview(card.Content);
            if (preview != null) root.Children.Add(preview);

            var toggleLabel = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            toggleLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmAccent");
            var toggleIcon = NotesThemeHelpers.CreateGlyph(NotesThemeHelpers.ChevronDownGlyph, 10.5, "WarmAccent", 1.5);
            toggleIcon.Margin = new Thickness(4, 1, 0, 0);
            var toggleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            toggleStack.Children.Add(toggleLabel);
            toggleStack.Children.Add(toggleIcon);

            var expandToggleBtn = new Button
            {
                Content = toggleStack,
                Padding = new Thickness(6, 3, 6, 2),
                Margin = new Thickness(-6, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = Cursors.Hand,
                Focusable = false,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Visibility = Visibility.Collapsed,
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(6, HorizontalAlignment.Left)
            };

            void ApplyCollapseVisual(double naturalHeight)
            {
                var isLong = naturalHeight > CollapseTriggerHeight;
                if (preview != null) preview.Visibility = isLong && !expanded ? Visibility.Visible : Visibility.Collapsed;
                if (!isLong)
                {
                    bodyHost.MaxHeight = double.PositiveInfinity;
                    fadeOverlay.Visibility = Visibility.Collapsed;
                    expandToggleBtn.Visibility = Visibility.Collapsed;
                    return;
                }
                expandToggleBtn.Visibility = Visibility.Visible;
                if (expanded)
                {
                    bodyHost.MaxHeight = double.PositiveInfinity;
                    fadeOverlay.Visibility = Visibility.Collapsed;
                    toggleLabel.Text = "收起";
                    toggleIcon.Data = Geometry.Parse(NotesThemeHelpers.ChevronUpGlyph);
                }
                else
                {
                    bodyHost.MaxHeight = CollapsedBodyMaxHeight;
                    UpdateFadeBrush();
                    fadeOverlay.Visibility = Visibility.Visible;
                    toggleLabel.Text = "展开全文";
                    toggleIcon.Data = Geometry.Parse(NotesThemeHelpers.ChevronDownGlyph);
                }
            }

            if (!expanded) bodyHost.MaxHeight = CollapsedBodyMaxHeight;
            bodyEl.SizeChanged += (_, e) => ApplyCollapseVisual(e.NewSize.Height);
            expandToggleBtn.Click += (_, _) =>
            {
                expanded = !expanded;
                onToggleExpand(card.Id, expanded);
                ApplyCollapseVisual(bodyEl.ActualHeight);
            };
            root.Children.Add(expandToggleBtn);
        }
        else
        {
            root.Children.Add(renderedBody);
        }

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
                var res = service.DeletePermanentlyWithResult(card.Id);
                if (res.CompletedCount == 1) onNotify?.Invoke("已彻底删除卡片");
                else if (res.PendingCleanupCount == 1) onNotify?.Invoke("卡片已移出，但本地历史暂被占用，将在下次启动重试清理");
                else onNotify?.Invoke($"删除未完成：{res.Detail ?? "卡片状态已变化"}");
            }, Danger: true));
        }
        else
        {
            entries.Add(new("悬浮卡片", NotesThemeHelpers.FloatCardGlyph, () => service.PinToScreen(card)));
            entries.Add(new("复制纯文本", NotesThemeHelpers.CopyGlyph, () =>
            {
                onNotify?.Invoke(service.CopyCardPlainText(card) ? "已复制纯文本" : "剪贴板正被占用，请重试");
            }));
            entries.Add(new("导出 Markdown…", NotesThemeHelpers.ExportGlyph, () =>
            {
                NotesExportDialog.Export(Window.GetWindow(anchor), service, card);
            }));
            entries.Add(new("本地历史版本…", NotesThemeHelpers.RestoreGlyph, () =>
            {
                ShowLocalHistoryDialog(Window.GetWindow(anchor), card, service, onNotify);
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

    /// <summary>
    /// 离线本地修订查看、对比与「恢复为新卡」弹窗，不覆盖当前卡片正文。
    /// </summary>
    private static void ShowLocalHistoryDialog(Window? owner, NoteCard card, NotesService service, Action<string>? onNotify)
    {
        var revisions = service.GetLocalCardRevisions(card.Id);
        if (revisions.Count == 0)
        {
            onNotify?.Invoke("当前卡片暂无离线本地历史版本");
            return;
        }

        var dlg = new Window
        {
            Title = "本地历史版本（仅本机修订，恢复为新卡）",
            Width = 640,
            Height = 440,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            ResizeMode = ResizeMode.CanResize
        };
        dlg.SetResourceReference(Control.BackgroundProperty, "WarmShell");

        var root = new DockPanel { Margin = new Thickness(12) };
        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var status = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        status.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        var restoreBtn = new Button { Content = "恢复为新卡", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        var closeBtn = new Button { Content = "关闭", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        closeBtn.Click += (_, _) => dlg.Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        DockPanel.SetDock(restoreBtn, Dock.Right);
        bottom.Children.Add(closeBtn);
        bottom.Children.Add(restoreBtn);
        bottom.Children.Add(status);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var list = new ListBox { DisplayMemberPath = "Label" };
        var preview = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(list, 0);
        Grid.SetColumn(preview, 2);
        body.Children.Add(list);
        body.Children.Add(preview);
        root.Children.Add(body);
        dlg.Content = root;

        var latest = revisions[0];
        var items = revisions.Select((rev, idx) => new
        {
            Revision = rev,
            Label = idx == 0
                ? $"{rev.RecordedAtUtc.ToLocalTime():MM-dd HH:mm:ss}（最新）\n{rev.Summary}"
                : $"{rev.RecordedAtUtc.ToLocalTime():MM-dd HH:mm:ss}（{LocalNoteHistoryStore.Compare(rev, latest).Summary}）\n{rev.Summary}"
        }).ToArray();
        list.ItemsSource = items;
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < items.Length)
            {
                var r = items[list.SelectedIndex].Revision;
                var attInfo = r.Attachments.Length > 0 ? $"附件：{string.Join("、", r.Attachments)}\n---\n" : "";
                preview.Text = attInfo + r.Content;
            }
        };
        list.SelectedIndex = 0;

        restoreBtn.Click += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= items.Length) return;
            var picked = items[list.SelectedIndex].Revision;
            var created = service.RestoreLocalRevisionAsNewCard(card.Id, picked.RevisionId, out var msg);
            status.Text = msg;
            onNotify?.Invoke(msg);
            if (created != null) dlg.Close();
        };

        dlg.ShowDialog();
    }
}
