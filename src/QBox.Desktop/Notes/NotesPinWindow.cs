using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 单张速记卡片的屏幕悬浮置顶窗口：支持拖动、Alt+滚轮微调透明度、待办原地勾选与一键复制。
/// </summary>
internal sealed class NotesPinWindow : Window
{
    private readonly NotesService _service;
    private readonly string _cardId;
    private readonly ContentControl _bodyHost;
    private readonly TextBlock _footerText;

    public NotesPinWindow(NoteCard card, NotesService service)
    {
        _service = service;
        _cardId = card.Id;

        Title = "QBox 悬浮速记";
        Width = 340;
        MaxHeight = 460;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        SetResourceReference(BackgroundProperty, "WarmSurface");
        SetResourceReference(ForegroundProperty, "WarmInk");

        var shell = new Border { BorderThickness = new Thickness(1.2), CornerRadius = new CornerRadius(10) };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmSurface");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmAccent");

        var dock = new DockPanel { LastChildFill = true };

        // 顶部拖拽栏
        var header = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 6, 8, 6) };
        header.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        header.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        header.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };

        var headerDock = new DockPanel { LastChildFill = true };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        rightBtns.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("复制", () =>
        {
            var latest = _service.GetById(_cardId);
            if (latest != null) _service.CopyTextToClipboard(latest.Content);
        }));
        rightBtns.Children.Add(CardMarkdownRenderer.CreateMiniActionButton("×", Close));
        DockPanel.SetDock(rightBtns, Dock.Right);
        headerDock.Children.Add(rightBtns);

        var pinTitle = new TextBlock { Text = "已悬浮置顶", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        pinTitle.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
        headerDock.Children.Add(pinTitle);
        header.Child = headerDock;
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);

        // 底部提示
        var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        footer.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");
        footer.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        _footerText = new TextBlock { Text = "Alt + 滚轮调节透明度", FontSize = 11 };
        _footerText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        footer.Child = _footerText;
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);

        // 卡片正文
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 360, Padding = new Thickness(12, 10, 12, 10) };
        _bodyHost = new ContentControl();
        scroll.Content = _bodyHost;
        dock.Children.Add(scroll);

        shell.Child = dock;
        Content = shell;

        PreviewMouseWheel += OnPreviewWheel;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _service.Changed -= RefreshCard;
        _service.Changed += RefreshCard;

        RenderCard(card);
    }

    public string CardId => _cardId;

    private void RefreshCard()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshCard);
            return;
        }
        var latest = _service.GetById(_cardId);
        if (latest == null)
        {
            Close();
            return;
        }
        RenderCard(latest);
    }

    private void RenderCard(NoteCard card)
    {
        _bodyHost.Content = CardMarkdownRenderer.Render(
            card,
            _service,
            lineIndex => _service.ToggleTodo(_cardId, lineIndex),
            null,
            code => _service.CopyTextToClipboard(code));
        var tags = card.Tags.Length > 0 ? "  ·  " + string.Join(' ', Array.ConvertAll(card.Tags, t => "#" + t)) : "";
        _footerText.Text = $"Alt + 滚轮调节透明度{tags}";
    }

    private void OnPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != ModifierKeys.Alt) return;
        e.Handled = true;
        var step = e.Delta > 0 ? 0.06 : -0.06;
        Opacity = Math.Clamp(Opacity + step, 0.45, 1.0);
    }
}
