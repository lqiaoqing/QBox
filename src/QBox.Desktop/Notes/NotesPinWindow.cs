using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using QBox.Core.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 参考 Flomo 分享卡片设计的精美单卡悬浮置顶窗口：
/// 顶部支持 5 套视觉主题一键切换、一键复制 2× 高清卡片图、保存 PNG 与复制文字，底部内置透明度拖动条。
/// </summary>
internal sealed class NotesPinWindow : Window
{
    private sealed record PinTheme(
        string Key,
        string Label,
        Color CardBg,
        Color CardBorder,
        Color Ink,
        Color Muted,
        Color Accent,
        Color TagBg,
        double BorderThickness = 1,
        bool ShowDailyHeader = false);

    private static readonly PinTheme[] Themes =
    [
        new("minimal", "素白", Rgb(0xFFFFFF), Rgb(0xEAE5DF), Rgb(0x2B2623), Rgb(0x756B65), Rgb(0xA94F34), Rgb(0xEEF3FF)),
        new("warm", "暖笺", Rgb(0xFAF5EE), Rgb(0xE5D7C6), Rgb(0x352922), Rgb(0x7D6B5D), Rgb(0xA94F34), Rgb(0xF1E1D6)),
        new("daily", "日签", Rgb(0xFBF4E4), Rgb(0xE6D4B4), Rgb(0x3A2E20), Rgb(0x88735B), Rgb(0x9C6635), Rgb(0xF2E3C6), ShowDailyHeader: true),
        new("journal", "手札", Rgb(0xF7F5F0), Rgb(0xCFC7BB), Rgb(0x2E2B27), Rgb(0x78726A), Rgb(0x6C5B4D), Rgb(0xEAE5DC), BorderThickness: 2),
        new("dark", "暗夜", Rgb(0x22201E), Rgb(0x463D37), Rgb(0xF1E9E3), Rgb(0xAFA298), Rgb(0xDB9A7D), Rgb(0x3A2F2A))
    ];

    private readonly NotesService _service;
    private readonly string _cardId;
    private readonly Border _cardStage;
    private readonly Border _cardFrame;
    private readonly StackPanel _cardContentStack;
    private readonly StackPanel _themeBar;
    private readonly TextBlock _statusLabel;
    private readonly TextBlock _opacityValueText;
    private PinTheme _currentTheme = Themes[0];
    private NoteCard _currentCard;

    public NotesPinWindow(NoteCard card, NotesService service)
    {
        _service = service;
        _cardId = card.Id;
        _currentCard = card;

        Title = "QBox 悬浮速记";
        Width = 404;
        MaxHeight = 620;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        var shell = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8),
            Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.22, Color = Colors.Black }
        };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var dock = new DockPanel { LastChildFill = true };

        // 顶部控制栏：5 套主题 + 复制图片 + 保存 + 文字 + 关闭（支持拖拽移动窗口）
        var topBar = new Border
        {
            CornerRadius = new CornerRadius(13, 13, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 7, 8, 7)
        };
        topBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        topBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        topBar.MouseLeftButtonDown += OnHeaderDrag;

        var topStack = new StackPanel();
        var actionRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var copyImgBtn = NotesThemeHelpers.CreatePillButton("复制图片", CopyCardImage, primary: true, cornerRadius: 6);
        copyImgBtn.FontSize = 11.5;
        copyImgBtn.Padding = new Thickness(8, 3, 8, 3);
        copyImgBtn.Margin = new Thickness(0, 0, 4, 0);

        var saveImgBtn = NotesThemeHelpers.CreatePillButton("保存", SaveCardImage, cornerRadius: 6);
        saveImgBtn.FontSize = 11.5;
        saveImgBtn.Padding = new Thickness(7, 3, 7, 3);
        saveImgBtn.Margin = new Thickness(0, 0, 4, 0);

        var copyTxtBtn = NotesThemeHelpers.CreatePillButton("文字", CopyCardText, cornerRadius: 6);
        copyTxtBtn.FontSize = 11.5;
        copyTxtBtn.Padding = new Thickness(7, 3, 7, 3);
        copyTxtBtn.Margin = new Thickness(0, 0, 4, 0);

        var closeBtn = NotesThemeHelpers.CreateIconButton(null, "×", "关闭悬浮卡片 (Esc)", Close, size: 24);
        closeBtn.Margin = new Thickness(0);

        rightBtns.Children.Add(copyImgBtn);
        rightBtns.Children.Add(saveImgBtn);
        rightBtns.Children.Add(copyTxtBtn);
        rightBtns.Children.Add(closeBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        actionRow.Children.Add(rightBtns);

        _statusLabel = new TextBlock { Text = "悬浮卡片", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _statusLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmSelectedText");
        actionRow.Children.Add(_statusLabel);
        topStack.Children.Add(actionRow);

        _themeBar = new StackPanel { Orientation = Orientation.Horizontal };
        topStack.Children.Add(_themeBar);
        topBar.Child = topStack;
        DockPanel.SetDock(topBar, Dock.Top);
        dock.Children.Add(topBar);

        // 底部透明度拖动条（替代 Alt+滚轮）
        var bottomBar = new Border
        {
            CornerRadius = new CornerRadius(0, 0, 13, 13),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 6, 12, 6)
        };
        bottomBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        bottomBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var opacityGrid = new Grid();
        opacityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        opacityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        opacityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });

        var opLabel = new TextBlock { Text = "透明度", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        opLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        Grid.SetColumn(opLabel, 0);
        opacityGrid.Children.Add(opLabel);

        var slider = new Slider
        {
            Minimum = 45,
            Maximum = 100,
            Value = 98,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            IsMoveToPointEnabled = true
        };
        Grid.SetColumn(slider, 1);
        opacityGrid.Children.Add(slider);

        _opacityValueText = new TextBlock { Text = "98%", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _opacityValueText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        Grid.SetColumn(_opacityValueText, 2);
        opacityGrid.Children.Add(_opacityValueText);

        slider.ValueChanged += (_, e) =>
        {
            var pct = (int)Math.Round(e.NewValue);
            Opacity = pct / 100.0;
            _opacityValueText.Text = $"{pct}%";
        };
        bottomBar.Child = opacityGrid;
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        dock.Children.Add(bottomBar);

        // 中部精美卡片舞台（复制/保存图片时直接高清渲染 _cardStage）
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 450 };
        _cardStage = new Border { Padding = new Thickness(14) };
        _cardStage.SetResourceReference(Border.BackgroundProperty, "WarmCanvas");

        _cardContentStack = new StackPanel();
        _cardFrame = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 15),
            Child = _cardContentStack,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.09, Color = Colors.Black }
        };
        _cardStage.Child = _cardFrame;
        scroll.Content = _cardStage;
        dock.Children.Add(scroll);

        shell.Child = dock;
        Content = shell;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _service.Changed -= RefreshCard;
        _service.Changed += RefreshCard;

        RebuildThemeButtons();
        RenderCard(card);
    }

    public string CardId => _cardId;

    private void RebuildThemeButtons()
    {
        _themeBar.Children.Clear();
        foreach (var theme in Themes)
        {
            var current = theme;
            var active = current.Key == _currentTheme.Key;
            var btn = NotesThemeHelpers.CreatePillButton(current.Label, () =>
            {
                _currentTheme = current;
                RebuildThemeButtons();
                RenderCard(_currentCard);
            }, accentSoft: active, cornerRadius: 5);
            btn.FontSize = 11.5;
            btn.Padding = new Thickness(8, 2.5, 8, 2.5);
            btn.Margin = new Thickness(0, 0, 5, 0);
            if (!active)
            {
                btn.Background = Brushes.Transparent;
                btn.BorderThickness = new Thickness(0);
                btn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
            }
            _themeBar.Children.Add(btn);
        }
    }

    private void RefreshCard()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshCard);
            return;
        }
        var latest = _service.GetById(_cardId);
        if (latest == null || latest.IsDeleted)
        {
            Close();
            return;
        }
        _currentCard = latest;
        RenderCard(latest);
    }

    private void RenderCard(NoteCard card)
    {
        var t = _currentTheme;
        var inkBrush = FreezeBrush(t.Ink);
        var mutedBrush = FreezeBrush(t.Muted);
        var accentBrush = FreezeBrush(t.Accent);
        var tagBgBrush = FreezeBrush(t.TagBg);

        _cardFrame.Background = FreezeBrush(t.CardBg);
        _cardFrame.BorderBrush = FreezeBrush(t.CardBorder);
        _cardFrame.BorderThickness = new Thickness(t.BorderThickness);
        _cardContentStack.Children.Clear();

        var localTime = card.CreatedAt.ToLocalTime();

        // 日签主题：大号居中日历头
        if (t.ShowDailyHeader)
        {
            var dailyHead = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(64, t.Accent.R, t.Accent.G, t.Accent.B)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 0, 10),
                Margin = new Thickness(0, 0, 0, 12)
            };
            var dailyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            dailyStack.Children.Add(new TextBlock
            {
                Text = localTime.ToString("dd"),
                FontSize = 30,
                FontWeight = FontWeights.Bold,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            dailyStack.Children.Add(new TextBlock
            {
                Text = localTime.ToString("yyyy 年 MM 月 · ddd"),
                FontSize = 11,
                Foreground = mutedBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            dailyHead.Child = dailyStack;
            _cardContentStack.Children.Add(dailyHead);
        }
        else
        {
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var brand = new TextBlock { Text = "QBox", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = mutedBrush, Opacity = 0.7 };
            DockPanel.SetDock(brand, Dock.Right);
            head.Children.Add(brand);
            head.Children.Add(new TextBlock { Text = localTime.ToString("yyyy/MM/dd HH:mm"), FontSize = 11.5, Foreground = mutedBrush, Opacity = 0.78 });
            _cardContentStack.Children.Add(head);
        }

        // 标签胶囊
        if (card.Tags.Length > 0)
        {
            var tagWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            foreach (var tag in card.Tags)
            {
                var chip = new Border
                {
                    Background = tagBgBrush,
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 5, 3),
                    Child = new TextBlock { Text = "#" + tag, FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = accentBrush }
                };
                tagWrap.Children.Add(chip);
            }
            _cardContentStack.Children.Add(tagWrap);
        }

        // 正文渲染
        _cardContentStack.Children.Add(CardMarkdownRenderer.Render(
            card,
            _service,
            lineIndex => _service.ToggleTodo(_cardId, lineIndex),
            null,
            code =>
            {
                if (_service.CopyTextToClipboard(code)) _statusLabel.Text = "已复制代码块";
            },
            customInk: inkBrush,
            customMuted: mutedBrush,
            customAccent: accentBrush));

        // 底部签名脚标（参考图 7）
        var footerBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(42, t.Muted.R, t.Muted.G, t.Muted.B)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 14, 0, 0),
            Padding = new Thickness(0, 10, 0, 0)
        };
        var footerDock = new DockPanel { LastChildFill = true };

        // 右下角装饰小点阵
        var dotGrid = new UniformGrid { Rows = 2, Columns = 5, Width = 38, Height = 15, VerticalAlignment = VerticalAlignment.Bottom };
        for (var i = 0; i < 10; i++)
        {
            dotGrid.Children.Add(new Rectangle
            {
                Width = 4.5,
                Height = 4.5,
                RadiusX = 1,
                RadiusY = 1,
                Fill = i == 4 ? accentBrush : mutedBrush,
                Opacity = i == 4 ? 0.95 : (i % 2 == 0 ? 0.35 : 0.18)
            });
        }
        DockPanel.SetDock(dotGrid, Dock.Right);
        footerDock.Children.Add(dotGrid);

        var stats = _service.GetStats();
        var signStack = new StackPanel();
        signStack.Children.Add(new TextBlock { Text = "QBox 速记", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = accentBrush });
        signStack.Children.Add(new TextBlock { Text = $"{card.WordCount} 字 · 共 {stats.All} 张卡片", FontSize = 10.5, Foreground = mutedBrush, Opacity = 0.72, Margin = new Thickness(0, 1.5, 0, 0) });
        footerDock.Children.Add(signStack);

        footerBorder.Child = footerDock;
        _cardContentStack.Children.Add(footerBorder);
    }

    private RenderTargetBitmap? RenderHighDpiCardBitmap()
    {
        _cardStage.UpdateLayout();
        var width = Math.Ceiling(_cardStage.ActualWidth);
        var height = Math.Ceiling(_cardStage.ActualHeight);
        if (width <= 0 || height <= 0) return null;

        // 2× 高清倍率（192 DPI）导出，保证贴到聊天软件或文档中文字锐利清晰。
        const double scale = 2.0;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(width * scale),
            (int)Math.Ceiling(height * scale),
            96 * scale,
            96 * scale,
            PixelFormats.Pbgra32);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var brush = new VisualBrush(_cardStage) { Stretch = Stretch.None };
            dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
        }
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void CopyCardImage()
    {
        var bmp = RenderHighDpiCardBitmap();
        if (bmp == null) return;
        try
        {
            System.Windows.Clipboard.SetImage(bmp);
            _statusLabel.Text = "✓ 已复制高清卡片图";
        }
        catch
        {
            _statusLabel.Text = "复制图片失败";
        }
    }

    private void SaveCardImage()
    {
        var bmp = RenderHighDpiCardBitmap();
        if (bmp == null) return;
        var dialog = new SaveFileDialog
        {
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"QBox-速记-{_currentCard.CreatedAt.ToLocalTime():yyyyMMdd-HHmm}.png"
        };
        if (dialog.ShowDialog(this) != true) return;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = File.Create(dialog.FileName);
        encoder.Save(stream);
        _statusLabel.Text = "✓ 已保存卡片图片";
    }

    private void CopyCardText()
    {
        if (_service.CopyTextToClipboard(_currentCard.Content))
            _statusLabel.Text = "✓ 已复制文字";
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            var cur = dep;
            while (cur != null)
            {
                if (cur is Button or Slider) return;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }
        try { DragMove(); } catch { }
    }

    private static Color Rgb(int hex) => Color.FromRgb((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex);

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
