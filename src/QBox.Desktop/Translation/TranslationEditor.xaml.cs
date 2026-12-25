using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Search;
using QBox.Core.Translation;

namespace QBox.Desktop.Translation;

public partial class TranslationEditor : UserControl
{
    internal sealed record EngineChoice(string Id, string Name, bool Online);
    private readonly LatestQueryGate _gate = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private TranslationCoordinator? _coordinator;
    private Func<DesktopSettings>? _settings;
    private Action<string, string, bool>? _saveEngines;
    private Action<bool>? _manage;
    private Action? _openSettings;
    private Action? _openQuick;
    private Action<string?, string, byte[]?>? _saveToNotes;
    private readonly List<ResultCard> _cards = [];
    private bool _updating;
    private bool _quick;
    private int _revision;

    internal string SourceText => Input.Text;

    public TranslationEditor()
    {
        InitializeComponent();
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = TranslateAsync();
        };
        // 仅快捷面板卸载时取消请求；工作台切到设置/搜索等页面时保持后台翻译不中断。
        Unloaded += (_, _) => { if (_quick) CancelCurrent(); };
    }

    internal void Initialize(TranslationCoordinator coordinator, Func<DesktopSettings> settings,
        Action<string, string, bool> saveEngines, Action<bool> manage, Action openSettings, Action? openQuick,
        Action<string?, string, byte[]?>? saveToNotes = null)
    {
        _coordinator = coordinator;
        _settings = settings;
        _saveEngines = saveEngines;
        _manage = manage;
        _openSettings = openSettings;
        _openQuick = openQuick;
        _saveToNotes = saveToNotes;
        _quick = openQuick == null;
        _updating = true;
        WorkbenchTools.Visibility = _quick ? Visibility.Collapsed : Visibility.Visible;
        PasteButton.Visibility = _quick ? Visibility.Collapsed : Visibility.Visible;
        CountText.Visibility = _quick ? Visibility.Collapsed : Visibility.Visible;
        foreach (var combo in new[] { SourceLanguage, TargetLanguage })
        {
            combo.ItemsSource = TranslationLanguage.All;
            combo.DisplayMemberPath = nameof(TranslationLanguage.DisplayName);
            combo.SelectedValuePath = nameof(TranslationLanguage.Code);
            combo.SelectedValue = "auto";
        }
        TargetLanguage.ToolTip = "自动检测目标时，中文译为英语，其他语言译为简体中文。";
        _updating = false;
        RefreshOptions();
        SetupCards();
    }

    internal void RefreshOptions()
    {
        if (_coordinator == null || _settings == null) return;
        var settings = _settings();
        var choices = _coordinator.Providers.Where(provider => !provider.IsOnline || settings.TranslateAllowOnline)
            .Select(provider => new EngineChoice(provider.EngineId, provider.DisplayName, provider.IsOnline)).ToList();
        var currentPrimary = PrimaryEngine.SelectedValue as string;
        var targetPrimary = choices.Any(choice => choice.Id == settings.TranslatePrimaryEngine)
            ? settings.TranslatePrimaryEngine : TranslationEngineIds.OfflineHyMt;
        var currentCompare = CompareEngine.SelectedValue as string;
        var targetCompareEnabled = !_quick && settings.TranslateCompareEnabled;
        var engineRemoved = (currentPrimary != null && !choices.Any(choice => choice.Id == currentPrimary))
            || (CompareMode.IsChecked == true && currentCompare != null && !choices.Any(choice => choice.Id == currentCompare));
        // 仅当已选引擎被移除（例如关闭联网开关）时才取消正在进行的翻译，切回翻译页不打断后台任务。
        if (engineRemoved) CancelCurrent();
        _updating = true;
        try
        {
            ConfigureCombo(PrimaryEngine, choices);
            PrimaryEngine.SelectedValue = targetPrimary;
            ConfigureCombo(CompareEngine, choices);
            CompareMode.IsChecked = targetCompareEnabled;
            if (CompareMode.IsChecked == true && choices.Any(choice => choice.Id == settings.TranslateCompareEngine)
                && settings.TranslateCompareEngine != SelectedEngine)
                CompareEngine.SelectedValue = settings.TranslateCompareEngine;
            CompareEngine.Visibility = CompareMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            OnlineGuide.Visibility = settings.TranslateAllowOnline ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _updating = false; }
    }

    private static void ConfigureCombo(ComboBox box, List<EngineChoice> choices)
    {
        box.DisplayMemberPath = nameof(EngineChoice.Name);
        box.SelectedValuePath = nameof(EngineChoice.Id);
        box.ItemsSource = choices;
    }

    private string SelectedEngine => PrimaryEngine.SelectedValue as string ?? TranslationEngineIds.OfflineHyMt;

    internal void SetNotice(string message) => Status.Text = message ?? "";

    internal void SetSource(string text, bool translate, bool preserveExistingWhenEmpty = false)
    {
        CancelCurrent();
        if (!(preserveExistingWhenEmpty && string.IsNullOrEmpty(text)))
        {
            _updating = true;
            Input.Text = text;
            _updating = false;
        }
        UpdateCount();
        SetupCards();
        Status.Text = "";
        if (translate && !string.IsNullOrWhiteSpace(text)) _ = TranslateAsync();
        else Input.Focus();
    }

    internal void CancelCurrent()
    {
        _debounce.Stop();
        _gate.Cancel();
        _revision++;
        if (CancelButton != null) CancelButton.Visibility = Visibility.Collapsed;
    }

    private bool IsOfflineEngineReady => _coordinator?.Providers.Any(provider =>
        provider.EngineId == TranslationEngineIds.OfflineHyMt && provider.IsConfigured) == true;

    internal void RefreshInstalledComponents(bool retry)
    {
        if (InstallGuide.Visibility != Visibility.Visible || !IsOfflineEngineReady) return;
        // 只重试当前面板中原来被安装引导挡住的本机请求。
        if (retry && SelectedEngine == TranslationEngineIds.OfflineHyMt && CompareMode.IsChecked != true && !string.IsNullOrWhiteSpace(Input.Text))
        {
            _ = TranslateAsync();
            return;
        }
        SetupCards();
        Status.Text = "离线翻译组件已就绪。";
    }

    private async Task TranslateAsync()
    {
        var coordinator = _coordinator;
        if (coordinator == null || string.IsNullOrWhiteSpace(Input.Text)) return;
        if (CompareMode.IsChecked == true && CompareEngine.SelectedValue == null)
        {
            Status.Text = "请选择对照副引擎。";
            return;
        }
        if (CompareMode.IsChecked == true && CompareEngine.SelectedValue as string == SelectedEngine)
        {
            Status.Text = "请选择不同的对照引擎。";
            return;
        }
        _debounce.Stop();
        var revision = ++_revision;
        var engine = SelectedEngine;
        var request = new TranslationRequest(Input.Text, SourceLanguage.SelectedValue as string ?? "auto",
            TargetLanguage.SelectedValue as string ?? "auto", engine);
        var compare = CompareMode.IsChecked == true && CompareEngine.SelectedValue is string;
        SetupCards();
        CancelButton.Visibility = Visibility.Visible;
        Status.Text = "正在翻译…";
        SetPendingName(_cards[0], engine);
        if (compare) SetPendingName(_cards[1], (string)CompareEngine.SelectedValue);

        Action<string> StreamTo(int index) => fragment =>
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (revision == _revision && index < _cards.Count)
                    _cards[index].Text.AppendText(fragment);
            });
        };

        Action<int, int> OnSegment = (current, total) =>
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (revision == _revision)
                    Status.Text = $"正在翻译第 {current}/{total} 段…";
            });
        };

        try
        {
            TranslationResult[] results = compare
                ? await coordinator.TranslateCompareAsync(_gate, request, (string)CompareEngine.SelectedValue, StreamTo(0), StreamTo(1))
                : [await coordinator.TranslateAsync(_gate, request, StreamTo(0), onSegment: OnSegment)];
            if (revision != _revision) return;
            // 完整译文覆盖已排队的流式片段，避免慢 UI 在结果完成后再次追加。
            CancelButton.Visibility = Visibility.Collapsed;
            _revision++;
            for (var index = 0; index < results.Length; index++) ShowResult(_cards[index], results[index], request.SourceText);
            var first = results[0];
            CopyButton.IsEnabled = first.ErrorMessage == null;
            SaveNotesButton.IsEnabled = CopyButton.IsEnabled && _saveToNotes != null;
            Status.Text = first.ErrorMessage == null ? Summary(first) : first.ErrorMessage;
            if (!compare && first.EngineId == TranslationEngineIds.OfflineHyMt && first.ErrorMessage != null
                && !IsOfflineEngineReady)
            {
                InstallHint.Text = "离线翻译需要推理运行时与 " + TranslationModelInstaller.ModelLabel + "（约 1.1 GB）。";
                InstallGuide.Visibility = Visibility.Visible;
            }
            if (HistoryPanel.Visibility == Visibility.Visible) RefreshHistory();
        }
        catch (OperationCanceledException)
        {
            if (revision == _revision) Status.Text = "已取消。";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (revision == _revision) Status.Text = "翻译失败，请检查引擎配置或重试。";
        }
        finally
        {
            if (revision == _revision) CancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void SetPendingName(ResultCard card, string engine) => card.Label.Text = EngineDisplayName(engine);

    private string EngineDisplayName(string engine) =>
        _coordinator?.Providers.FirstOrDefault(provider => provider.EngineId == engine)?.DisplayName ?? "历史引擎";

    private static string Summary(TranslationResult result)
    {
        var time = result.Elapsed.TotalMilliseconds < 1000 ? $"{result.Elapsed.TotalMilliseconds:0.#} ms" : $"{result.Elapsed.TotalSeconds:0.0} s";
        return $"{(result.IsFromOffline ? "离线" : "联网")} · {result.EngineDisplayName} · {time}";
    }

    private void SetupCards()
    {
        OutputCards.Children.Clear();
        _cards.Clear();
        InstallGuide.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        SaveNotesButton.IsEnabled = false;
        var count = CompareMode.IsChecked == true && CompareEngine.SelectedValue != null ? 2 : 1;
        OutputRow.MinHeight = count == 2 ? 182 : 86;
        // 视口太矮时让外层滚动，双引擎模式下给两张译文卡都留出正文高度。
        EditorPanels.MinHeight = InputRow.MinHeight + ResizeRow.Height.Value + OutputRow.MinHeight;
        for (var index = 0; index < count; index++)
        {
            var grid = new Grid { Margin = new Thickness(8) };
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var label = new TextBlock { Text = "译文", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var output = new TextBox { Background = (Brush)FindResource("WarmResult"), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            System.Windows.Automation.AutomationProperties.SetName(output, index == 0 ? "主引擎译文" : "副引擎译文");
            var copy = new Button
            {
                Content = "复制",
                Tag = FindResource("CopyGlyph"),
                ContentTemplate = (DataTemplate)FindResource("ActionLabel"),
                IsEnabled = false
            };
            DockPanel.SetDock(copy, Dock.Right);
            header.Children.Add(copy);
            header.Children.Add(label);
            var pills = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            Grid.SetRow(output, 1);
            Grid.SetRow(pills, 2);
            grid.Children.Add(header);
            grid.Children.Add(output);
            grid.Children.Add(pills);
            var border = new Border { Background = (Brush)FindResource("WarmResult"), BorderBrush = (Brush)FindResource("WarmBorder"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 4), Child = grid };
            OutputCards.Children.Add(border);
            var card = new ResultCard(label, output, pills, copy);
            copy.Click += (_, _) => Copy(card.CopyText);
            _cards.Add(card);
        }
    }

    private void ShowResult(ResultCard card, TranslationResult result, string sourceText)
    {
        card.Label.Text = result.ErrorMessage == null ? Summary(result) : result.EngineDisplayName;
        card.Text.Clear();
        card.Pills.Children.Clear();
        card.Copy.IsEnabled = result.ErrorMessage == null;
        card.CopyText = result.TranslatedText;
        if (result.ErrorMessage != null)
        {
            card.Text.Text = result.ErrorMessage;
            return;
        }
        card.Text.Text = result.TranslatedText;

        // 译文为英文或原文为简短英文时，都直接展示可一键复制的程序员命名胶囊。
        var namingCandidate = result.TargetLanguage == "en" ? result.TranslatedText
            : result.DetectedSourceLanguage == "en" ? sourceText : "";
        var namings = NamingConverter.ConvertAll(namingCandidate);
        if (namings.Count == 0) return;
        card.Pills.Children.Add(new TextBlock
        {
            Text = "变量命名：",
            FontSize = 11,
            Foreground = (Brush)FindResource("WarmMuted"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 4)
        });
        foreach (var pair in namings)
        {
            var pill = new Button
            {
                Content = pair.Value,
                ToolTip = $"{pair.Key} · 点击复制",
                FontSize = 11,
                Padding = new Thickness(7, 2, 7, 2)
            };
            pill.Click += (_, _) => Copy(pair.Value, $"已复制 {pair.Key}：{pair.Value}");
            card.Pills.Children.Add(pill);
        }
    }

    private void ScheduleAutoTranslate()
    {
        if (string.IsNullOrWhiteSpace(Input.Text)) return;
        _debounce.Interval = TimeSpan.FromMilliseconds(Input.Text.Length <= 300 ? 450 : 800);
        _debounce.Stop();
        _debounce.Start();
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        if (_updating || _coordinator == null) return;
        CancelCurrent();
        UpdateCount();
        SetupCards();
        Status.Text = "";
        ScheduleAutoTranslate();
    }

    private void UpdateCount() => CountText.Text = $"{Input.Text.Length} 字符";

    private void OnOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_updating || _coordinator == null) return;
        CancelCurrent();
        var compare = CompareMode.IsChecked == true;
        CompareEngine.Visibility = compare ? Visibility.Visible : Visibility.Collapsed;
        if (CompareEngine.SelectedValue is string secondary && secondary == SelectedEngine)
            CompareEngine.SelectedIndex = -1;
        if (ReferenceEquals(sender, PrimaryEngine) || ReferenceEquals(sender, CompareEngine) || ReferenceEquals(sender, CompareMode))
            _saveEngines?.Invoke(SelectedEngine, CompareEngine.SelectedValue as string ?? "", compare);
        SetupCards();
        Status.Text = "";
        ScheduleAutoTranslate();
    }

    private void OnSwap(object sender, RoutedEventArgs e)
    {
        var source = SourceLanguage.SelectedValue as string ?? "auto";
        if (source == "auto") source = LanguageDetector.Detect(Input.Text);
        var target = LanguageDetector.ResolveTargetLanguage(source, TargetLanguage.SelectedValue as string ?? "auto");
        _updating = true;
        SourceLanguage.SelectedValue = target;
        TargetLanguage.SelectedValue = source;
        _updating = false;
        if (!string.IsNullOrWhiteSpace(Input.Text)) _ = TranslateAsync();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            _ = TranslateAsync();
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && CopyButton.IsEnabled)
        {
            e.Handled = true;
            Copy(_cards[0].CopyText);
        }
    }

    private void Copy(string text, string? message = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { System.Windows.Clipboard.SetText(text); Status.Text = message ?? "已复制。"; }
        catch (ExternalException) { Status.Text = "剪贴板正在使用，请重试。"; }
    }

    private void OnPaste(object sender, RoutedEventArgs e)
    {
        try { Input.Paste(); }
        catch (ExternalException) { Status.Text = "剪贴板正在使用，请重试。"; }
    }

    private void OnTranslate(object sender, RoutedEventArgs e) => _ = TranslateAsync();
    private void OnCancel(object sender, RoutedEventArgs e) { CancelCurrent(); Status.Text = "已取消。"; }
    private void OnCopy(object sender, RoutedEventArgs e) { if (_cards.Count != 0) Copy(_cards[0].CopyText); }

    private void OnSaveToNotes(object sender, RoutedEventArgs e)
    {
        if (_saveToNotes == null || _cards.Count == 0) return;
        var translated = _cards[0].CopyText.Trim();
        var source = Input.Text.Trim();
        if (string.IsNullOrEmpty(translated) && string.IsNullOrEmpty(source)) return;
        var content = string.IsNullOrEmpty(source)
            ? translated
            : $"> {source.Replace("\r\n", "\n").Replace("\n", "\n> ")}\n\n{translated}\n#翻译";
        _saveToNotes(content, "来自翻译", null);
        Status.Text = "已存入速记。";
    }
    private void OnTidy(object sender, RoutedEventArgs e) => Input.Text = LanguageDetector.MergePdfLineBreaks(Input.Text);
    private void OnClear(object sender, RoutedEventArgs e) { Input.Clear(); Input.Focus(); }
    private void OnInstall(object sender, RoutedEventArgs e) => _manage?.Invoke(false);
    private void OnImport(object sender, RoutedEventArgs e) => _manage?.Invoke(true);
    private void OnOpenSettings(object sender, RoutedEventArgs e) => _openSettings?.Invoke();
    private void OnOpenQuick(object sender, RoutedEventArgs e) => _openQuick?.Invoke();

    private void OnHistoryToggle(object sender, RoutedEventArgs e)
    {
        HistoryPanel.Visibility = HistoryPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (HistoryPanel.Visibility == Visibility.Visible) RefreshHistory();
    }

    private void RefreshHistory()
    {
        if (_coordinator == null || HistoryList == null) return;
        HistoryList.ItemsSource = _coordinator.History.Query(HistoryQuery.Text, FavoritesOnly.IsChecked == true);
    }

    private void OnHistoryFilter(object sender, RoutedEventArgs e) => RefreshHistory();

    private void OnHistorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not TranslationHistoryEntry entry) return;
        SetSource(entry.SourceText, translate: false);
        _updating = true;
        SourceLanguage.SelectedValue = entry.SourceLanguage;
        TargetLanguage.SelectedValue = entry.TargetLanguage;
        _updating = false;
        ShowResult(_cards[0], new(entry.EngineId, EngineDisplayName(entry.EngineId), entry.SourceLanguage, entry.TargetLanguage,
            entry.TranslatedText, TimeSpan.Zero, !entry.EngineId.StartsWith("online-", StringComparison.Ordinal)), entry.SourceText);
        CopyButton.IsEnabled = true;
        SaveNotesButton.IsEnabled = _saveToNotes != null;
        Status.Text = $"历史译文 · {entry.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
    }

    private void OnFavorite(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is TranslationHistoryEntry entry) MutateHistory(history => history.ToggleFavorite(entry.Id));
    }

    private void OnDeleteHistory(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is TranslationHistoryEntry entry) MutateHistory(history => history.Delete(entry.Id));
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("清空未收藏的翻译历史？", "翻译历史", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            MutateHistory(history => history.ClearUnfavorited());
    }

    private void MutateHistory(Action<TranslationHistoryStore> change)
    {
        if (_coordinator == null) return;
        try { change(_coordinator.History); RefreshHistory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = "翻译历史暂时无法保存。";
        }
    }

    private sealed record ResultCard(TextBlock Label, TextBox Text, WrapPanel Pills, Button Copy)
    {
        internal string CopyText { get; set; } = "";
    }
}
