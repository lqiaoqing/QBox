using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using QBox.Core.Translation;
using QBox.Desktop.Translation;
using QBox.Windows.Clipboard;
using QBox.Windows.Translation;
using Screen = System.Windows.Forms.Screen;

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

    internal void ToggleTranslation() => ToggleTranslation(preferCursor: false);

    internal void ToggleTranslationFromDesktop() => ToggleTranslation(preferCursor: true);

    private async void ToggleTranslation(bool preferCursor)
    {
        if (_quitting || _clipboard == null || _translation == null || _translationHotkeyActive) return;
        if (_translationQuick is { IsVisible: true, IsActive: true })
        {
            _translationQuick.HidePanel(restoreFocus: true);
            return;
        }
        var target = ClipboardTargetPaster.CaptureTarget().WindowHandle;
        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = TranslationQuickWindow.InvocationScreen(preferCursor ? 0 : target, cursor);
        if (!preferCursor && IsVisible && IsActive)
        {
            OpenTranslationWorkbench("");
            return;
        }

        var text = "";
        var grabReason = SelectionGrabFailureReason.None;
        var clipboardRestored = true;
        if (_settings.TranslateGrabSelection)
        {
            _translationHotkeyActive = true;
            try
            {
                var grabbed = await SelectionTextGrabber.GrabWithDiagnosticsAsync(target, new WindowInteropHelper(this).Handle,
                    _hotkey?.TranslateVirtualKey ?? 0, AccessibleSelectionReader.ReadAsync,
                    _clipboard.SuspendCapture, _clipboard.SuppressCaptureSequence, _lifetime.Token);
                text = grabbed.Text ?? "";
                grabReason = grabbed.Reason;
                clipboardRestored = grabbed.ClipboardRestored;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
            {
                _store.Log(error);
                grabReason = SelectionGrabFailureReason.ClipboardBusy;
            }
            finally { _translationHotkeyActive = false; }
        }
        if (_quitting) return;
        var grabNotice = text.Length > 0 && !clipboardRestored
            ? "已填入选中文本，但未能恢复原剪贴板内容（可能被其他程序占用或已变更）。"
            : FormatSelectionGrabNotice(grabReason);
        // 划词可能异步等待复制，始终沿用触发翻译时所在的屏幕。
        if (!preferCursor && IsVisible && WindowState != WindowState.Minimized &&
            Screen.FromHandle(new WindowInteropHelper(this).Handle).DeviceName == screen.DeviceName)
        {
            _translationQuick?.HidePanel();
            OpenTranslationWorkbench(text, preserveExistingWhenEmpty: text.Length == 0 && grabReason != SelectionGrabFailureReason.None);
            if (grabNotice != null) _translationWorkbench?.SetNotice(grabNotice);
        }
        else
        {
            ShowTranslationQuick(text, target, screen, cursor, preserveExistingWhenEmpty: text.Length == 0 && grabReason != SelectionGrabFailureReason.None);
            if (grabNotice != null) _translationQuick?.SetNotice(grabNotice);
        }
    }

    private static string? FormatSelectionGrabNotice(SelectionGrabFailureReason reason) => reason switch
    {
        SelectionGrabFailureReason.PasswordField => "当前为密码输入框，已出于安全原因跳过自动取词，请手动输入。",
        SelectionGrabFailureReason.ClipboardUnrestorable => "当前剪贴板包含不可保真恢复的格式（如 Excel/OLE），已保留原内容，请手动粘贴翻译。",
        SelectionGrabFailureReason.ClipboardBusy => "剪贴板暂时被其他程序占用，未改动原内容，请稍后重试或手动粘贴。",
        SelectionGrabFailureReason.ThirdPartyCopy => "取词期间检测到剪贴板发生外部变更，已保留最新内容，请手动粘贴。",
        SelectionGrabFailureReason.FocusChanged => "触发窗口焦点已变化，已取消自动取词，请手动粘贴。",
        SelectionGrabFailureReason.NoSelection => "未读取到选中文字，可直接输入或粘贴翻译。",
        _ => null
    };

    private void ShowTranslationQuick(string text, nint target, Screen? screen = null, System.Drawing.Point? cursor = null, bool preserveExistingWhenEmpty = false)
    {
        if (_translation == null || _quitting) return;
        _translationQuick ??= new TranslationQuickWindow(CreateTranslationEditor(quick: true), t => OpenTranslationWorkbench(t), (left, top) =>
        {
            _settings = _settings with { TranslateQuickLeft = left, TranslateQuickTop = top };
            SaveSettings();
        });
        var pointer = cursor ?? System.Windows.Forms.Cursor.Position;
        _translationQuick.Present(target, text, screen ?? TranslationQuickWindow.InvocationScreen(target, pointer), pointer,
            _settings.TranslateQuickLeft, _settings.TranslateQuickTop, preserveExistingWhenEmpty);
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
            quick ? null : () => ShowTranslationQuick("", new WindowInteropHelper(this).Handle),
            SaveToNotes);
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

    /// <summary>
    /// 打开空白翻译工作台供手动输入，供工具命令面板调用（不抓取旧选区、不拒绝空文本）。
    /// </summary>
    internal void OpenTranslateWorkbenchEmpty() => OpenTranslationWorkbench("");

    private void OpenTranslationWorkbench(string text, bool preserveExistingWhenEmpty = false)
    {
        if (_quitting || _translation == null) return;
        ShowTranslationPage("Translate");
        _translationWorkbench?.Present(text, preserveExistingWhenEmpty);
    }

    private void ShowTranslationSettings()
    {
        _translationQuick?.HidePanel();
        _settingsCategory = SettingsCategory.Translation;
        ShowTranslationPage("Settings");
    }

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
        var shortcuts = AddSettingsGroup(page, "快捷与交互", groupKey: "translation.hotkeys");
        var presets = new[]
        {
            new KeyValuePair<string, string>(DesktopDefaults.TranslateHotkey, "Ctrl + 2"),
            new KeyValuePair<string, string>("Ctrl+Alt+D2", "Ctrl + Alt + 2"),
            new KeyValuePair<string, string>("", "已禁用")
        };
        AddSettingsRow(shortcuts, "翻译唤起键", BuildHotkeySelector(presets, _hotkey?.TranslateSetting ?? _settings.TranslateHotkey,
            HotkeyRegistration.FormatTranslateDisplay, SetTranslateHotkey,
            () => _hotkey?.TranslateSetting ?? _settings.TranslateHotkey,
            () => _hotkey?.TranslateDisplay ?? HotkeyRegistration.FormatTranslateDisplay(_settings.TranslateHotkey)));
        var grab = SettingsSwitch(_settings.TranslateGrabSelection);
        void SaveGrabSelection(object sender, RoutedEventArgs e)
        {
            _settings = _settings with { TranslateGrabSelection = grab.IsChecked == true };
            SaveSettings();
        }
        grab.Checked += SaveGrabSelection;
        grab.Unchecked += SaveGrabSelection;
        AddSettingsRow(shortcuts, "唤起时读取选中文本", grab);

        var offline = AddSettingsGroup(page, "离线翻译", groupKey: "translation.engines");
        var status = SettingsValue(TranslationInstalledSummary());
        var manage = Button("离线引擎管理…", (_, _) => { ShowTranslationInstaller(false); status.Text = TranslationInstalledSummary(); });
        AddSettingsRow(offline, "离线模型", manage);
        AddSettingsRow(offline, "安装状态", status);
        var minutes = new TextBox { Text = _settings.TranslateIdleMinutes.ToString(CultureInfo.InvariantCulture), Width = 54,
            VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(6, 4, 6, 4) };
        var idleRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        System.Windows.Automation.AutomationProperties.SetName(minutes, "闲置释放分钟数");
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
        var backendOptions = new[]
        {
            new KeyValuePair<string, string>("auto", "自动"),
            new KeyValuePair<string, string>("cpu", "仅 CPU"),
            new KeyValuePair<string, string>("vulkan", "Vulkan 显卡")
        };
        var backendCombo = new ComboBox
        {
            ItemsSource = backendOptions,
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            SelectedValue = _settings.TranslateOfflineBackend,
            MinWidth = 110,
            MaxWidth = 320,
            ToolTip = "自动优先使用 Vulkan，失败时回退到 CPU。仅 CPU 通常适合短句，但持续负载较高。"
        };
        backendCombo.SelectionChanged += (_, _) =>
        {
            if (backendCombo.SelectedValue is not string value || value == _settings.TranslateOfflineBackend) return;
            _settings = _settings with { TranslateOfflineBackend = value };
            SaveSettings();
            if (_translation != null)
                _ = _translation.ChangeRuntimeAsync(_ => Task.CompletedTask);
        };
        AddSettingsRow(offline, "加速后端", backendCombo);
        AddSettingsRow(offline, "闲置释放（分钟）", idleRow);

        var network = AddSettingsGroup(page, "联网翻译", groupKey: "translation.network");
        var online = SettingsSwitch(_settings.TranslateAllowOnline);
        AddSettingsRow(network, "允许联网翻译", online);
        var configuration = new StackPanel { Visibility = _settings.TranslateAllowOnline ? Visibility.Visible : Visibility.Collapsed };
        network.Children.Add(configuration);
        var disclosure = Text("选用在线引擎时，原文会发送到所选服务。必应和 Google 的免 Key 通道为实验功能。", 13, Muted);
        disclosure.Margin = new Thickness(14, 6, 14, 10);
        configuration.Children.Add(disclosure);
        TextBox Field(string title, string value)
        {
            var input = new TextBox { Text = value, MinWidth = 100, MaxWidth = 320, Padding = new Thickness(6, 4, 6, 4) };
            AddSettingsRow(configuration, title, input);
            input.HorizontalAlignment = HorizontalAlignment.Stretch;
            return input;
        }
        PasswordBox Secret(string title, string value)
        {
            var input = new PasswordBox { Password = value, MinWidth = 100, MaxWidth = 320, Padding = new Thickness(6, 4, 6, 4) };
            AddSettingsRow(configuration, title, input);
            input.HorizontalAlignment = HorizontalAlignment.Stretch;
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
        AddSettingsRow(configuration, "在线配置", Button("保存在线配置", (_, _) => { SaveProviderSettings(); connectionStatus.Text = "在线配置已保存。"; }));
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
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
        AddSettingsRow(configuration, "连接测试", row);
        connectionStatus.Margin = new Thickness(14, 0, 14, 8);
        configuration.Children.Add(connectionStatus);
        void SetOnlineAvailability(object sender, RoutedEventArgs e)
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
        }
        online.Checked += SetOnlineAvailability;
        online.Unchecked += SetOnlineAvailability;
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
