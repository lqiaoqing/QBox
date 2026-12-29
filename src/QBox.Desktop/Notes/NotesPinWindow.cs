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
/// 文艺收藏级单卡悬浮与分享图窗口：
/// 内置 7 套风格主题（素白/日签/手札/票根/青瓷/落日/暗夜）、4 种可切换情绪脚标，
/// 支持 2× 无黑边高清卡片图一键复制到剪贴板、保存 PNG 与复制文字。
/// </summary>
internal sealed class NotesPinWindow : Window
{
    private enum PinStyleKind { Minimal, Daily, Journal, Ticket, Celadon, Sunset, Nocturne }
    private enum FooterMoodKind { TimeNote, LiteraryQuote, SimpleWordCount, CleanBlank }

    private sealed record PinTheme(
        PinStyleKind Kind,
        string Label,
        Color StageStart,
        Color StageEnd,
        Color CardBg,
        Color CardBorder,
        Color Ink,
        Color Muted,
        Color Accent,
        Color TagBg,
        Color SwatchColor,
        bool SerifFont = false);

    private static readonly PinTheme[] Themes =
    [
        new(PinStyleKind.Minimal, "素白", Rgb(0xF3F0EC), Rgb(0xECE7E1), Rgb(0xFFFFFF), Rgb(0xE8E2DC), Rgb(0x2B2623), Rgb(0x786E68), Rgb(0xA94F34), Rgb(0xF3E6DF), Rgb(0xFFFFFF)),
        new(PinStyleKind.Daily, "日签", Rgb(0xF2E7D3), Rgb(0xEADBC2), Rgb(0xFCF6EA), Rgb(0xE4D1B0), Rgb(0x3B2F21), Rgb(0x8A745A), Rgb(0xA3612B), Rgb(0xF3E4C9), Rgb(0xEED9B5), SerifFont: true),
        new(PinStyleKind.Journal, "手札", Rgb(0xEAE5DC), Rgb(0xE2DBD0), Rgb(0xF9F6F0), Rgb(0xCFC6B8), Rgb(0x2F2A25), Rgb(0x7A7166), Rgb(0x7A573B), Rgb(0xEDE6DB), Rgb(0xDDD3C3), SerifFont: true),
        new(PinStyleKind.Ticket, "票根", Rgb(0xE8E5DF), Rgb(0xDFDCD4), Rgb(0xFDFCF9), Rgb(0xD8D2C8), Rgb(0x2C2926), Rgb(0x7A746D), Rgb(0x9E4A35), Rgb(0xEFEAE2), Rgb(0xD5CCC0)),
        new(PinStyleKind.Celadon, "青瓷", Rgb(0xDCE7E4), Rgb(0xCFE0DC), Rgb(0xF7FBFA), Rgb(0xC5D8D3), Rgb(0x243433), Rgb(0x617A77), Rgb(0x3C7A72), Rgb(0xE4F0ED), Rgb(0x8BB5AE), SerifFont: true),
        new(PinStyleKind.Sunset, "落日", Rgb(0xF4C5A8), Rgb(0xE79D88), Rgb(0xFFFDFB), Rgb(0xF2D7C7), Rgb(0x36241E), Rgb(0x88695E), Rgb(0xC45B3B), Rgb(0xFCECE4), Rgb(0xEB9F82)),
        new(PinStyleKind.Nocturne, "暗夜", Rgb(0x161414), Rgb(0x201C1B), Rgb(0x25211F), Rgb(0x4E4239), Rgb(0xF2EAE3), Rgb(0xB3A498), Rgb(0xDDB07A), Rgb(0x3A312A), Rgb(0x2E2825))
    ];

    private static readonly string[] LiteraryQuotes =
    [
        "把此刻的灵光，留给未来的自己",
        "慢一点，好想法值得被妥帖安放",
        "凡所记录，皆为序章",
        "落笔成笺，岁物丰成",
        "灵感转瞬即逝，记下即是永恒"
    ];

    private readonly NotesService _service;
    private readonly string _cardId;
    private readonly Border _cardStage;
    private readonly Grid _stageHost;
    private readonly WrapPanel _themeBar;
    private readonly StackPanel _sizeBar = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
    private const int ExportScale = 2;
    private readonly Button _footerMoodButton;
    private readonly TextBlock _statusLabel;
    private PinTheme _currentTheme = Themes[0];
    private FooterMoodKind _footerMood = FooterMoodKind.TimeNote;
    private int _quoteIndex;
    private NoteCard _currentCard;

    public NotesPinWindow(NoteCard card, NotesService service)
    {
        _service = service;
        _cardId = card.Id;
        _currentCard = card;
        _quoteIndex = Math.Abs(card.Id.GetHashCode()) % LiteraryQuotes.Length;

        Title = "QBox 悬浮速记";
        Width = 424;
        MaxHeight = 640;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");

        var shell = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8),
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.22, Color = Colors.Black }
        };
        shell.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        shell.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");

        var dock = new DockPanel { LastChildFill = true };

        // 顶部栏：状态提示 + 复制图片/保存/文字/关闭 + 7 套主题切换色块
        var topBar = new Border
        {
            CornerRadius = new CornerRadius(13, 13, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(11, 8, 9, 8)
        };
        topBar.SetResourceReference(Border.BackgroundProperty, "WarmShell");
        topBar.SetResourceReference(Border.BorderBrushProperty, "WarmBorder");
        topBar.MouseLeftButtonDown += OnHeaderDrag;

        var topStack = new StackPanel();
        var actionRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 7) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var copyImgBtn = NotesThemeHelpers.CreatePillButton("复制图片", CopyCardImage, primary: true, cornerRadius: 6);
        copyImgBtn.FontSize = 11.5;
        copyImgBtn.Padding = new Thickness(9, 3.5, 9, 3.5);
        copyImgBtn.Margin = new Thickness(0, 0, 4, 0);

        var saveImgBtn = NotesThemeHelpers.CreatePillButton("保存", SaveCardImage, cornerRadius: 6);
        saveImgBtn.FontSize = 11.5;
        saveImgBtn.Padding = new Thickness(7, 3.5, 7, 3.5);
        saveImgBtn.Margin = new Thickness(0, 0, 4, 0);

        var copyTxtBtn = NotesThemeHelpers.CreatePillButton("文字", CopyCardText, cornerRadius: 6);
        copyTxtBtn.FontSize = 11.5;
        copyTxtBtn.Padding = new Thickness(7, 3.5, 7, 3.5);
        copyTxtBtn.Margin = new Thickness(0, 0, 4, 0);

        // 始终在顶栏提供「脚标」切换按钮，即使切到「纯净留白」也能随时一键切回，且不影响高清图导出。
        _footerMoodButton = NotesThemeHelpers.CreatePillButton("脚标·时光", CycleFooterMood, cornerRadius: 6);
        _footerMoodButton.FontSize = 11;
        _footerMoodButton.Padding = new Thickness(7, 3.5, 7, 3.5);
        _footerMoodButton.Margin = new Thickness(0, 0, 4, 0);
        _footerMoodButton.ToolTip = "切换底部脚标（时光随笔 / 文艺金句 / 简洁字数 / 纯净留白）";

        var closeBtn = NotesThemeHelpers.CreateIconButton(null, "×", "关闭悬浮卡片 (Esc)", Close, size: 24);
        closeBtn.Margin = new Thickness(0);

        rightBtns.Children.Add(_footerMoodButton);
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

        _themeBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        topStack.Children.Add(_themeBar);
        topStack.Children.Add(_sizeBar);
        topBar.Child = topStack;
        DockPanel.SetDock(topBar, Dock.Top);
        dock.Children.Add(topBar);

        // 中部卡片舞台（无底部透明度条，纯粹精美卡片，复制图片时直接高清导出此区域）
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 520 };
        _stageHost = new Grid();
        _cardStage = new Border
        {
            Padding = new Thickness(18),
            Width = 800 / ExportScale,
            Child = _stageHost,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true
        };
        // 只缩放预览，正文始终按导出宽度换行，滚动条不再改变图片尺寸。
        scroll.Content = new Viewbox { Child = _cardStage, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Top };
        dock.Children.Add(scroll);

        shell.Child = dock;
        Content = shell;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _service.Changed -= RefreshCard;
        _service.Changed += RefreshCard;

        RebuildThemeButtons();
        RebuildSizeButtons();
        RenderCard(card);
    }

    public string CardId => _cardId;

    private void RebuildSizeButtons()
    {
        _sizeBar.Children.Clear();
        var label = new TextBlock { Text = "图片宽度 (px)", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        _sizeBar.Children.Add(label);
        foreach (var (name, pixels) in new[] { ("标准", 800), ("宽版", 1200), ("长文", 1600) })
        {
            var button = NotesThemeHelpers.CreatePillButton($"{name} {pixels}", () =>
            {
                _cardStage.Width = pixels / ExportScale;
                // 宽版预览尽量保持原来的字号，屏幕空间不足时才由 Viewbox 缩小。
                var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
                var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                var width = Math.Min(_cardStage.Width + 24, area.Width / scale);
                var center = Left + ActualWidth / 2;
                Width = width;
                if (center >= area.Left / scale && center < area.Right / scale)
                    Left = Math.Clamp(center - width / 2, area.Left / scale, Math.Max(area.Left / scale, area.Right / scale - width));
                RebuildSizeButtons();
            }, accentSoft: _cardStage.Width * ExportScale == pixels);
            button.Padding = new Thickness(9, 3, 9, 3);
            button.ToolTip = $"图片宽度 {pixels} 像素，按内容自动调整高度，复制和保存均生效";
            _sizeBar.Children.Add(button);
        }
    }

    private void RebuildThemeButtons()
    {
        _themeBar.Children.Clear();
        foreach (var theme in Themes)
        {
            var current = theme;
            var active = current.Kind == _currentTheme.Kind;

            var inner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var dot = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = FreezeBrush(current.SwatchColor),
                Stroke = FreezeBrush(current.CardBorder),
                StrokeThickness = 1,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            inner.Children.Add(dot);
            inner.Children.Add(new TextBlock { Text = current.Label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });

            var btn = new Button
            {
                Content = inner,
                Padding = new Thickness(6, 2.5, 7, 2.5),
                Margin = new Thickness(0, 0, 4, 2),
                Cursor = Cursors.Hand,
                Focusable = false,
                BorderThickness = new Thickness(active ? 1 : 0),
                Template = NotesThemeHelpers.CreateFlatButtonTemplate(6)
            };
            if (active)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "WarmSelected");
                btn.SetResourceReference(Control.ForegroundProperty, "WarmSelectedText");
                btn.SetResourceReference(Control.BorderBrushProperty, "WarmAccent");
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.SetResourceReference(Control.ForegroundProperty, "WarmMuted");
            }
            btn.Click += (_, _) =>
            {
                _currentTheme = current;
                RebuildThemeButtons();
                RenderCard(_currentCard);
            };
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

    private Brush CreateStageBrush(PinTheme t)
    {
        var brush = new LinearGradientBrush(t.StageStart, t.StageEnd, new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        return brush;
    }

    private void RenderCard(NoteCard card)
    {
        var t = _currentTheme;
        var inkBrush = FreezeBrush(t.Ink);
        var mutedBrush = FreezeBrush(t.Muted);
        var accentBrush = FreezeBrush(t.Accent);
        var tagBgBrush = FreezeBrush(t.TagBg);
        var serifFamily = t.SerifFont ? new FontFamily("NSimSun, Georgia, Microsoft YaHei UI") : null;

        _cardStage.Background = CreateStageBrush(t);
        _stageHost.Children.Clear();

        var contentStack = new StackPanel();
        var localTime = card.CreatedAt.ToLocalTime();

        // 1. 差异化顶部抬头
        switch (t.Kind)
        {
            case PinStyleKind.Daily:
                var dailyBox = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 12) };
                dailyBox.Children.Add(new TextBlock
                {
                    Text = localTime.ToString("dd"),
                    FontSize = 36,
                    FontWeight = FontWeights.Bold,
                    FontFamily = new FontFamily("Georgia, NSimSun"),
                    Foreground = accentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                dailyBox.Children.Add(new TextBlock
                {
                    Text = $"{localTime:yyyy 年 MM 月}  ·  {FormatChineseWeekday(localTime.DayOfWeek)}",
                    FontSize = 11.5,
                    Foreground = mutedBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                contentStack.Children.Add(dailyBox);
                contentStack.Children.Add(CreateDashedLine(t.Accent, 0.35, new Thickness(0, 0, 0, 14)));
                break;

            case PinStyleKind.Journal:
                var journalHead = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var quoteGlyph = new TextBlock
                {
                    Text = "“",
                    FontSize = 28,
                    FontFamily = new FontFamily("Georgia"),
                    Foreground = accentBrush,
                    Opacity = 0.55,
                    Margin = new Thickness(0, -6, 6, -10)
                };
                DockPanel.SetDock(quoteGlyph, Dock.Left);
                journalHead.Children.Add(quoteGlyph);
                journalHead.Children.Add(new TextBlock
                {
                    Text = $"{localTime:yyyy.MM.dd}  ·  {GetPeriodLabel(localTime.Hour)}",
                    FontSize = 11,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right
                });
                contentStack.Children.Add(journalHead);
                break;

            case PinStyleKind.Ticket:
                var ticketHead = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var noText = new TextBlock
                {
                    Text = $"NO.{localTime:yyyyMMdd}-{card.Id[..4].ToUpperInvariant()}",
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10.5,
                    Foreground = mutedBrush,
                    Opacity = 0.78
                };
                DockPanel.SetDock(noText, Dock.Right);
                ticketHead.Children.Add(noText);
                ticketHead.Children.Add(new TextBlock
                {
                    Text = "MEMORY TICKET",
                    FontFamily = new FontFamily("Bahnschrift, Consolas"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = accentBrush
                });
                contentStack.Children.Add(ticketHead);
                break;

            case PinStyleKind.Celadon:
                var celHead = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
                var seal = new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(3),
                    BorderBrush = FreezeBrush(Rgb(0xB24634)),
                    BorderThickness = new Thickness(1.2),
                    Child = new TextBlock
                    {
                        Text = "记",
                        FontSize = 11,
                        FontFamily = new FontFamily("NSimSun"),
                        FontWeight = FontWeights.Bold,
                        Foreground = FreezeBrush(Rgb(0xB24634)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                DockPanel.SetDock(seal, Dock.Right);
                celHead.Children.Add(seal);
                celHead.Children.Add(new TextBlock
                {
                    Text = $"{localTime:yyyy / MM / dd}  {GetPeriodLabel(localTime.Hour)}",
                    FontSize = 11.5,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
                contentStack.Children.Add(celHead);
                break;

            default:
                var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var brand = new TextBlock { Text = "QBox", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = mutedBrush, Opacity = 0.65 };
                DockPanel.SetDock(brand, Dock.Right);
                head.Children.Add(brand);
                head.Children.Add(new TextBlock { Text = localTime.ToString("yyyy/MM/dd HH:mm"), FontSize = 11.5, Foreground = mutedBrush, Opacity = 0.78 });
                contentStack.Children.Add(head);
                break;
        }

        // 2. 标签胶囊
        if (card.Tags.Length > 0)
        {
            var tagWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
            foreach (var tag in card.Tags)
            {
                tagWrap.Children.Add(new Border
                {
                    Background = tagBgBrush,
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 5, 3),
                    Child = new TextBlock { Text = "#" + tag, FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = accentBrush }
                });
            }
            contentStack.Children.Add(tagWrap);
        }

        // 3. 正文渲染（静态高锐度文本，适配 2× 高清导出）
        contentStack.Children.Add(CardMarkdownRenderer.Render(
            card,
            _service,
            lineIndex => _service.ToggleTodo(_cardId, lineIndex),
            null,
            code =>
            {
                if (_service.CopyTextToClipboard(code)) _statusLabel.Text = "✓ 已复制代码块";
            },
            customInk: inkBrush,
            customMuted: mutedBrush,
            customAccent: accentBrush,
            selectable: false,
            customFont: serifFamily));

        // 4. 票根专属撕口线与条形码，或常规情绪价值脚标（点击脚标可切换 4 种风格）
        if (t.Kind == PinStyleKind.Ticket)
        {
            contentStack.Children.Add(CreateDashedLine(t.Muted, 0.4, new Thickness(0, 14, 0, 10)));
            contentStack.Children.Add(BuildMoodFooter(card, t, mutedBrush, accentBrush, showBarcode: true));
        }
        else if (_footerMood != FooterMoodKind.CleanBlank)
        {
            var footerSep = new Border
            {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(38, t.Muted.R, t.Muted.G, t.Muted.B)),
                Margin = new Thickness(0, 15, 0, 10)
            };
            contentStack.Children.Add(footerSep);
            contentStack.Children.Add(BuildMoodFooter(card, t, mutedBrush, accentBrush, showBarcode: false));
        }
        else
        {
            // 纯净留白模式不放任何多余视觉元素，随时可通过顶部「脚标·留白」按钮切回。
        }

        // 5. 外框组装（手札使用双细线画框，票根带左右半圆缺口）
        UIElement cardVisual;
        if (t.Kind == PinStyleKind.Journal)
        {
            var innerFrame = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(130, t.CardBorder.R, t.CardBorder.G, t.CardBorder.B)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(16, 14, 16, 14),
                Child = contentStack
            };
            cardVisual = new Border
            {
                Background = FreezeBrush(t.CardBg),
                BorderBrush = FreezeBrush(t.CardBorder),
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(5),
                Child = innerFrame
            };
        }
        else if (t.Kind == PinStyleKind.Ticket)
        {
            var ticketGrid = new Grid();
            var mainCard = new Border
            {
                Background = FreezeBrush(t.CardBg),
                BorderBrush = FreezeBrush(t.CardBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(19, 16, 19, 14),
                Child = contentStack
            };
            ticketGrid.Children.Add(mainCard);

            // 左右票口半圆缺口（用舞台底色遮罩模拟电影票质感）
            var notchBrush = FreezeBrush(t.StageEnd);
            var leftNotch = new Ellipse { Width = 14, Height = 14, Fill = notchBrush, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(-7, 0, 0, 44) };
            var rightNotch = new Ellipse { Width = 14, Height = 14, Fill = notchBrush, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -7, 44) };
            ticketGrid.Children.Add(leftNotch);
            ticketGrid.Children.Add(rightNotch);
            cardVisual = ticketGrid;
        }
        else
        {
            cardVisual = new Border
            {
                Background = FreezeBrush(t.CardBg),
                BorderBrush = FreezeBrush(t.CardBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(20, 17, 20, 16),
                Child = contentStack
            };
        }

        // 阴影只作用于底板，避免 WPF 将超长正文和阴影一起栅格化、再拉伸。
        _stageHost.Children.Add(new Border
        {
            Background = FreezeBrush(t.CardBg),
            CornerRadius = new CornerRadius(t.Kind == PinStyleKind.Journal ? 10 : 12),
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.1, Color = Colors.Black }
        });
        _stageHost.Children.Add(cardVisual);
    }

    private UIElement BuildMoodFooter(NoteCard card, PinTheme t, Brush mutedBrush, Brush accentBrush, bool showBarcode)
    {
        var local = card.CreatedAt.ToLocalTime();
        var (titleLine, subLine) = _footerMood switch
        {
            FooterMoodKind.TimeNote => ($"{local.Year} 年第 {local.DayOfYear} 天 · {GetPeriodLabel(local.Hour)}", $"QBox 速记  ·  {card.WordCount} 字"),
            FooterMoodKind.LiteraryQuote => (LiteraryQuotes[_quoteIndex], $"{local:yyyy/MM/dd}  ·  QBox 速记"),
            _ => ("QBox 速记", $"{card.WordCount} 字  ·  {local:yyyy/MM/dd}")
        };

        var dock = new DockPanel
        {
            LastChildFill = true,
            Cursor = Cursors.Hand,
            ToolTip = "点击切换脚标文案（时光随笔 / 文艺金句 / 简洁字数 / 纯净留白）",
            Background = Brushes.Transparent
        };
        dock.MouseLeftButtonUp += (_, _) => CycleFooterMood();

        if (showBarcode)
        {
            var bars = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.45 };
            int[] widths = [2, 1, 3, 1, 2, 1, 1, 3, 2, 1, 2, 1, 3];
            foreach (var w in widths)
                bars.Children.Add(new Rectangle { Width = w, Height = 18, Fill = mutedBrush, Margin = new Thickness(0, 0, 1.5, 0) });
            DockPanel.SetDock(bars, Dock.Right);
            dock.Children.Add(bars);
        }
        else
        {
            var dotGrid = new UniformGrid { Rows = 2, Columns = 5, Width = 36, Height = 14, VerticalAlignment = VerticalAlignment.Center };
            for (var i = 0; i < 10; i++)
            {
                dotGrid.Children.Add(new Rectangle
                {
                    Width = 4.2,
                    Height = 4.2,
                    RadiusX = 1,
                    RadiusY = 1,
                    Fill = i == 4 ? accentBrush : mutedBrush,
                    Opacity = i == 4 ? 0.92 : (i % 2 == 0 ? 0.32 : 0.16)
                });
            }
            DockPanel.SetDock(dotGrid, Dock.Right);
            dock.Children.Add(dotGrid);
        }

        var textStack = new StackPanel();
        textStack.Children.Add(new TextBlock
        {
            Text = titleLine,
            FontSize = 11.5,
            FontWeight = _footerMood == FooterMoodKind.SimpleWordCount ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = _footerMood == FooterMoodKind.LiteraryQuote ? mutedBrush : accentBrush,
            TextWrapping = TextWrapping.Wrap
        });
        textStack.Children.Add(new TextBlock
        {
            Text = subLine,
            FontSize = 10.5,
            Foreground = mutedBrush,
            Opacity = 0.72,
            Margin = new Thickness(0, 2, 0, 0)
        });
        dock.Children.Add(textStack);
        return dock;
    }

    private void CycleFooterMood()
    {
        if (_footerMood == FooterMoodKind.LiteraryQuote)
        {
            _quoteIndex = (_quoteIndex + 1) % LiteraryQuotes.Length;
            _footerMood = FooterMoodKind.SimpleWordCount;
        }
        else
        {
            _footerMood = _footerMood switch
            {
                FooterMoodKind.TimeNote => FooterMoodKind.LiteraryQuote,
                FooterMoodKind.SimpleWordCount => FooterMoodKind.CleanBlank,
                _ => FooterMoodKind.TimeNote
            };
        }
        _footerMoodButton.Content = _footerMood switch
        {
            FooterMoodKind.TimeNote => "脚标·时光",
            FooterMoodKind.LiteraryQuote => "脚标·金句",
            FooterMoodKind.SimpleWordCount => "脚标·简洁",
            _ => "脚标·留白"
        };
        RenderCard(_currentCard);
    }

    private static Line CreateDashedLine(Color color, double opacity, Thickness margin) => new()
    {
        X1 = 0,
        X2 = 1,
        Stretch = Stretch.Fill,
        Stroke = FreezeBrush(color),
        StrokeThickness = 1,
        StrokeDashArray = [3, 3],
        Opacity = opacity,
        Margin = margin
    };

    private static string GetPeriodLabel(int hour) => hour switch
    {
        >= 5 and < 11 => "清晨随笔",
        >= 11 and < 14 => "午间片刻",
        >= 14 and < 18 => "午后拾光",
        >= 18 and < 22 => "黄昏杂记",
        _ => "深夜随笔"
    };

    private static string FormatChineseWeekday(DayOfWeek dow) => dow switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日"
    };

    internal RenderTargetBitmap? RenderHighDpiCardBitmap()
    {
        _cardStage.UpdateLayout();
        var pixelWidth = (int)(_cardStage.Width * ExportScale);
        var pixelHeight = (int)Math.Floor(_cardStage.ActualHeight * ExportScale);
        if (pixelHeight < 2) return null;
        // 直接绘制不透明舞台，绕过预览缩放和滚动视口。
        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96 * ExportScale, 96 * ExportScale, PixelFormats.Pbgra32);
        bitmap.Render(_cardStage);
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
        if (_service.CopyCardPlainText(_currentCard))
            _statusLabel.Text = "✓ 已复制纯文本";
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            var cur = dep;
            while (cur != null)
            {
                if (cur is Button) return;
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
