using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using QBox.Core.Translation;
using QBox.Desktop.Translation;
using QBox.Windows.Clipboard;
using QBox.Windows.Translation;

namespace QBox.Desktop;

public partial class MainWindow
{
    private TranslationService? _translation;
    private TranslationQuickWindow? _translationQuick;
    private TranslationWorkbenchView? _translationWorkbench;
    private bool _translationHotkeyActive;
    private CancellationTokenSource? _translationConnection;

    private void InitializeTranslation()
    {
        _translation = new(_options.StateDirectory, () => _settings.TranslateAllowOnline, () => _settings.TranslateIdleMinutes,
            () => _settings.TranslateOfflineBackend,
            () => _settings.TranslateDeepLApiKey,
            () => new(_settings.TranslateOpenAiBaseUrl, _settings.TranslateOpenAiApiKey,
                _settings.TranslateOpenAiModel, _settings.TranslateOpenAiPrompt), _store.Log);
    }

    private async void ToggleTranslation()
    {
        if (_quitting || _clipboard == null || _translation == null || _translationHotkeyActive) return;
        if (_translationQuick is { IsVisible: true, IsActive: true })
        {
            _translationQuick.HidePanel(restoreFocus: true);
            return;
        }
        // 只要 QBox 主界面未关闭/最小化，按下 Ctrl+2 都直接带入划词结果并跳到主界面翻译工作台。
        var jumpToWorkbench = IsVisible && WindowState != WindowState.Minimized;
        if (IsVisible && IsActive)
        {
            OpenTranslationWorkbench("");
            return;
        }

        var target = ClipboardTargetPaster.CaptureTarget().WindowHandle;
        var text = "";
        if (_settings.TranslateGrabSelection)
        {
            _translationHotkeyActive = true;
            try
            {
                text = await SelectionTextGrabber.GrabAsync(target, new WindowInteropHelper(this).Handle,
                    _hotkey?.TranslateVirtualKey ?? 0, AccessibleSelectionReader.ReadAsync,
                    _clipboard.SuspendCapture, _clipboard.SuppressCaptureSequence, _lifetime.Token) ?? "";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
            {
                _store.Log(error);
            }
            finally { _translationHotkeyActive = false; }
        }
        if (_quitting) return;
        if (jumpToWorkbench)
        {
            _translationQuick?.HidePanel();
            OpenTranslationWorkbench(text);
        }
        else
        {
            ShowTranslationQuick(text, target);
        }
    }

    private void ShowTranslationQuick(string text, nint target)
    {
        if (_translation == null || _quitting) return;
        _translationQuick ??= new TranslationQuickWindow(CreateTranslationEditor(quick: true), OpenTranslationWorkbench, (left, top) =>
        {
            _settings = _settings with { TranslateQuickLeft = left, TranslateQuickTop = top };
            SaveSettings();
        });
        _translationQuick.Present(target, text, _settings.TranslateQuickLeft, _settings.TranslateQuickTop);
    }

    private TranslationWorkbenchView GetTranslationWorkbench()
    {
        _translationWorkbench ??= new(CreateTranslationEditor(quick: false));
        _translationWorkbench.RefreshOptions();
        return _translationWorkbench;
    }

    private TranslationEditor CreateTranslationEditor(bool quick)
    {
        var editor = new TranslationEditor();
        editor.Initialize(_translation!.Coordinator, () => _settings,
            (primary, compare, enabled) => SaveTranslationEngines(primary, compare, enabled, quick),
            ShowTranslationInstaller, ShowTranslationSettings,
            quick ? null : () => ShowTranslationQuick("", new WindowInteropHelper(this).Handle));
        return editor;
    }

    private void SaveTranslationEngines(string primary, string compare, bool enabled, bool quick)
    {
        _settings = quick ? _settings with { TranslatePrimaryEngine = primary } : _settings with
        {
            TranslatePrimaryEngine = primary,
            TranslateCompareEngine = compare,
            TranslateCompareEnabled = enabled
        };
        SaveSettings();
    }

    private void OpenTranslationWorkbench(string text)
    {
        if (_quitting || _translation == null) return;
        ShowTranslationPage("Translate");
        _translationWorkbench?.Present(text);
    }

    private void ShowTranslationSettings()
    {
        _translationQuick?.HidePanel();
        ShowTranslationPage("Settings");
        Dispatcher.BeginInvoke(() =>
        {
            if (_page == "Settings") _translationSettingsHeader?.BringIntoView();
        });
    }

    private TextBlock? _translationSettingsHeader;

    private void ShowTranslationPage(string page)
    {
        var wasVisible = IsVisible;
        if (!wasVisible) { _chrome.ShowFromHidden(); Show(); }
        _chrome.TryExpandToFull();
        SetPage(page);
        ApplyChromeAfterKindChange();
        if (!wasVisible) PlaceWindow(true);
        WindowState = WindowState.Normal;
        ActivateWindow();
    }

    private void ShowTranslationInstaller(bool import)
    {
        if (_translation == null || _quitting) return;
        var dialog = new TranslationInstallWindow(_translation, _store.Log, import);
        var quick = _translationQuick is { IsVisible: true, IsActive: true } activeQuick ? activeQuick : null;
        var workbench = quick == null ? ToolHost.Content as TranslationWorkbenchView : null;
        if (quick != null)
        {
            dialog.Owner = quick;
            quick.RunModal(() => dialog.ShowDialog());
        }
        else
        {
            if (IsVisible) dialog.Owner = this;
            dialog.ShowDialog();
        }
        if (_quitting) return;
        _translationQuick?.RefreshInstalledComponents(quick != null);
        _translationWorkbench?.RefreshInstalledComponents(workbench != null);
    }

    private bool SetTranslateHotkey(string setting)
    {
        if (_hotkey?.SetTranslate(setting) != true)
        {
            _notice = "翻译快捷键已被占用或与其他模块冲突，当前保持为 " + _hotkey?.TranslateDisplay;
            RefreshStatus();
            return false;
        }
        _settings = _settings with { TranslateHotkey = setting };
        SaveSettings();
        _notice = null;
        RefreshStatus();
        return true;
    }

    private void AddTranslationSettings(Panel page)
    {
        _translationSettingsHeader = Text("翻译", 17);
        page.Children.Add(_translationSettingsHeader);
        page.Children.Add(Text("翻译唤起键", 14, Muted));
        var presets = new[]
        {
            new KeyValuePair<string, string>(DesktopDefaults.TranslateHotkey, "Ctrl + 2"),
            new KeyValuePair<string, string>("Ctrl+Alt+D2", "Ctrl + Alt + 2"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        page.Children.Add(BuildHotkeySelector(presets, _hotkey?.TranslateSetting ?? _settings.TranslateHotkey,
            HotkeyRegistration.FormatTranslateDisplay, SetTranslateHotkey,
            () => _hotkey?.TranslateSetting ?? _settings.TranslateHotkey,
            () => _hotkey?.TranslateDisplay ?? HotkeyRegistration.FormatTranslateDisplay(_settings.TranslateHotkey)));
        var grab = new CheckBox { Content = "唤起时自动读取选中文本", IsChecked = _settings.TranslateGrabSelection, Margin = new Thickness(0, 4, 0, 10) };
        grab.Click += (_, _) => { _settings = _settings with { TranslateGrabSelection = grab.IsChecked == true }; SaveSettings(); };
        page.Children.Add(grab);

        var status = Text(TranslationInstalledSummary(), 13, Muted);
        var manage = Button("离线引擎管理…", (_, _) => { ShowTranslationInstaller(false); status.Text = TranslationInstalledSummary(); });
        page.Children.Add(manage);
        page.Children.Add(status);
        page.Children.Add(Text("离线模型闲置释放", 14, Muted));
        var minutes = new TextBox { Text = _settings.TranslateIdleMinutes.ToString(CultureInfo.InvariantCulture), Width = 75,
            HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 4, 6, 4) };
        var idleRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        idleRow.Children.Add(minutes);
        idleRow.Children.Add(Button("保存分钟数", (_, _) =>
        {
            if (int.TryParse(minutes.Text, out var value))
            {
                _settings = _settings with { TranslateIdleMinutes = Math.Clamp(value, 1, 60) };
                SaveSettings();
            }
            minutes.Text = _settings.TranslateIdleMinutes.ToString(CultureInfo.InvariantCulture);
        }));
        page.Children.Add(idleRow);

        page.Children.Add(Text("离线加速后端", 14, Muted));
        var backendOptions = new[]
        {
            new KeyValuePair<string, string>("auto", "自动（优先 Vulkan，失败回退 CPU）"),
            new KeyValuePair<string, string>("cpu", "仅 CPU（短句更快，持续负载较高）"),
            new KeyValuePair<string, string>("vulkan", "Vulkan 显卡")
        };
        var backendCombo = new ComboBox
        {
            ItemsSource = backendOptions,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = _settings.TranslateOfflineBackend,
            MinWidth = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 10)
        };
        backendCombo.SelectionChanged += (_, _) =>
        {
            if (backendCombo.SelectedValue is not string value || value == _settings.TranslateOfflineBackend) return;
            _settings = _settings with { TranslateOfflineBackend = value };
            SaveSettings();
            if (_translation != null)
                _ = _translation.ChangeRuntimeAsync(_ => Task.CompletedTask);
        };
        page.Children.Add(backendCombo);

        var online = new CheckBox { Content = "开启联网翻译", IsChecked = _settings.TranslateAllowOnline, Margin = new Thickness(0, 4, 0, 8) };
        page.Children.Add(online);
        var configuration = new StackPanel { Visibility = _settings.TranslateAllowOnline ? Visibility.Visible : Visibility.Collapsed };
        page.Children.Add(configuration);
        configuration.Children.Add(Text("选用在线引擎时，原文会发送到所选服务。必应和 Google 的免 Key 通道为实验功能。", 13, Muted));
        TextBox Field(string title, string value)
        {
            configuration.Children.Add(Text(title, 13, Muted));
            var input = new TextBox { Text = value, MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 7) };
            configuration.Children.Add(input);
            return input;
        }
        PasswordBox Secret(string title, string value)
        {
            configuration.Children.Add(Text(title, 13, Muted));
            var input = new PasswordBox { Password = value, MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 7) };
            configuration.Children.Add(input);
            return input;
        }
        var deepL = Secret("DeepL API Key", _settings.TranslateDeepLApiKey);
        var address = Field("OpenAI 兼容 Base URL", _settings.TranslateOpenAiBaseUrl);
        var key = Secret("OpenAI 兼容 API Key", _settings.TranslateOpenAiApiKey);
        var model = Field("OpenAI 兼容模型", _settings.TranslateOpenAiModel);
        var prompt = Field("自定义提示词（留空使用默认）", _settings.TranslateOpenAiPrompt);
        prompt.ToolTip = "可使用 {source_language} 与 {target_language}。";
        var connectionStatus = Text("", 13, Muted);
        void SaveProviderSettings()
        {
            _settings = _settings with
            {
                TranslateDeepLApiKey = deepL.Password.Trim(),
                TranslateOpenAiBaseUrl = address.Text.Trim(),
                TranslateOpenAiApiKey = key.Password.Trim(),
                TranslateOpenAiModel = model.Text.Trim(),
                TranslateOpenAiPrompt = prompt.Text.Trim()
            };
            SaveSettings();
        }
        configuration.Children.Add(Button("保存在线配置", (_, _) => { SaveProviderSettings(); connectionStatus.Text = "在线配置已保存。"; }));
        var row = new WrapPanel();
        var testEngine = new ComboBox { MinWidth = 150, Margin = new Thickness(0, 4, 8, 8),
            ItemsSource = _translation?.Coordinator.Providers.Where(provider => provider.IsOnline).ToArray(),
            DisplayMemberPath = nameof(ITranslationProvider.DisplayName) };
        testEngine.SelectedIndex = 0;
        row.Children.Add(testEngine);
        var test = Button("测试连接", async (_, _) =>
        {
            if (!_settings.TranslateAllowOnline || testEngine.SelectedItem is not ITranslationProvider provider) return;
            SaveProviderSettings();
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _translationConnection = connection;
            testEngine.IsEnabled = false;
            connectionStatus.Text = "正在发送测试短句…";
            try
            {
                var result = await provider.TranslateAsync(new("Hello.", "en", "zh-Hans", provider.EngineId), null, connection.Token);
                connectionStatus.Text = result.ErrorMessage ?? (string.IsNullOrWhiteSpace(result.TranslatedText)
                    ? "引擎未返回译文。" : "连接成功。");
            }
            catch (OperationCanceledException) { connectionStatus.Text = "已取消连接测试。"; }
            finally
            {
                if (ReferenceEquals(_translationConnection, connection)) _translationConnection = null;
                testEngine.IsEnabled = true;
            }
        });
        test.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = testEngine });
        row.Children.Add(test);
        configuration.Children.Add(row);
        configuration.Children.Add(connectionStatus);
        online.Click += (_, _) =>
        {
            var allow = online.IsChecked == true;
            _settings = _settings with { TranslateAllowOnline = allow };
            if (!allow)
            {
                _translationConnection?.Cancel();
                if (_settings.TranslatePrimaryEngine.StartsWith("online-", StringComparison.Ordinal))
                    _settings = _settings with { TranslatePrimaryEngine = TranslationEngineIds.OfflineHyMt };
                if (_settings.TranslateCompareEngine.StartsWith("online-", StringComparison.Ordinal))
                    _settings = _settings with { TranslateCompareEnabled = false };
            }
            configuration.Visibility = allow ? Visibility.Visible : Visibility.Collapsed;
            _translationQuick?.RefreshOptions();
            _translationWorkbench?.RefreshOptions();
            SaveSettings();
        };
    }

    private string TranslationInstalledSummary()
    {
        if (_translation == null) return "离线组件尚未初始化。";
        var installer = _translation.Installer;
        return $"推理运行时 · {(installer.HasRuntime ? "已安装" : "未安装")}    模型 · {(installer.HasModel ? "已安装" : "未安装")}";
    }

    private void ShutdownTranslation()
    {
        _translationConnection?.Cancel();
        _translationQuick?.ShutdownClose();
        _translationWorkbench?.CancelCurrent();
        _translation?.Dispose();
    }
}
