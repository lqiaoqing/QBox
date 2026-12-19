using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using QBox.Core.Notes.Sync;
using QBox.Windows.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 设置 → 速记 → 坚果云同步 卡片视图（遵循朱砂白/深色主题资源、无服务器地址输入框、默认关闭无联网）。
/// </summary>
internal sealed class NotesSyncSettingsView : Border
{
    private readonly NotesService _notes;
    private readonly NoteSyncCredentialStore _credentialStore;
    private readonly Func<string> _getDeviceAlias;
    private readonly Action<bool> _onEnabledChanged;
    private readonly StackPanel _root;
    private readonly TextBlock _statusBadge;
    private readonly TextBlock _statusDetail;
    private readonly StackPanel _contentHost;

    private bool _wizardOpen;
    private SyncPreviewReport? _preview;
    private string _pendingAccount = "";
    private string _pendingPassword = "";
    private CancellationTokenSource? _activeCts;

    public NotesSyncSettingsView(
        NotesService notes,
        NoteSyncCredentialStore credentialStore,
        Func<string> getDeviceAlias,
        Action<bool> onEnabledChanged)
    {
        _notes = notes;
        _credentialStore = credentialStore;
        _getDeviceAlias = getDeviceAlias;
        _onEnabledChanged = onEnabledChanged;

        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(14, 12, 14, 12);
        Margin = new Thickness(0, 8, 0, 4);
        SetResourceReference(BackgroundProperty, "SurfaceMutedBrush");
        SetResourceReference(BorderBrushProperty, "LineBrush");

        _root = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var title = new TextBlock
        {
            Text = "坚果云同步（可选）",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        DockPanel.SetDock(title, Dock.Left);

        _statusBadge = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        DockPanel.SetDock(_statusBadge, Dock.Right);
        header.Children.Add(title);
        header.Children.Add(_statusBadge);
        _root.Children.Add(header);

        _statusDetail = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        _statusDetail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _root.Children.Add(_statusDetail);

        _contentHost = new StackPanel();
        _root.Children.Add(_contentHost);
        Child = _root;

        _notes.SyncStatusChanged += OnStatusChanged;
        Unloaded += (_, _) =>
        {
            _notes.SyncStatusChanged -= OnStatusChanged;
            _activeCts?.Cancel();
        };

        Render();
    }

    private void OnStatusChanged(SyncStatusSnapshot snapshot)
    {
        RenderStatusHeader(snapshot);
        if (!_wizardOpen) Render();
    }

    private void RenderStatusHeader(SyncStatusSnapshot status)
    {
        var icon = status.State switch
        {
            SyncStateKind.Synced => "● ",
            SyncStateKind.Uploading or SyncStateKind.Downloading or SyncStateKind.Checking or SyncStateKind.BackingUp => "↻ ",
            SyncStateKind.ConflictPending or SyncStateKind.MassDeleteConfirm => "▲ ",
            SyncStateKind.AuthError or SyncStateKind.IntegrityError or SyncStateKind.Error or SyncStateKind.StorageFull => "✕ ",
            SyncStateKind.Paused or SyncStateKind.Offline or SyncStateKind.RateLimited => "◐ ",
            _ => "○ "
        };
        _statusBadge.Text = icon + status.Title;
        AutomationProperties.SetName(_statusBadge, $"坚果云同步状态：{status.Title}");
        var isAlert = status.State is SyncStateKind.AuthError or SyncStateKind.IntegrityError or SyncStateKind.Error or SyncStateKind.ConflictPending or SyncStateKind.MassDeleteConfirm or SyncStateKind.StorageFull;
        _statusBadge.SetResourceReference(TextBlock.ForegroundProperty, isAlert ? "AccentBrush" : "MutedBrush");
        _statusDetail.Text = string.IsNullOrWhiteSpace(status.Detail) ? "已保存的速记、图片、回收站和历史版本会存入你的坚果云。草稿只保存在本机。" : status.Detail;
    }

    private void Render()
    {
        var status = _notes.SyncStatus;
        RenderStatusHeader(status);
        _contentHost.Children.Clear();

        if (_notes.SyncCoordinator?.Binding != null && !_wizardOpen)
        {
            RenderConnectedActions(status);
            return;
        }

        if (!_wizardOpen)
        {
            var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
            var startBtn = MakeButton("开始设置", primary: true, (_, _) =>
            {
                _wizardOpen = true;
                _preview = null;
                Render();
            });
            startBtn.Margin = new Thickness(0, 0, 8, 0);
            var learnBtn = MakeButton("了解数据如何保存", primary: false, (_, _) => ShowDataSafetyDialog());
            buttons.Children.Add(startBtn);
            buttons.Children.Add(learnBtn);
            _contentHost.Children.Add(buttons);
            return;
        }

        RenderSetupWizard();
    }

    private void RenderSetupWizard()
    {
        var guide = new TextBlock
        {
            Text = "只需填写坚果云账号与专用「应用密码」（无需服务器地址、目录或设备名）。\n提示：请勿输入坚果云登录密码！建议每台电脑单独生成一个应用密码，方便随时撤销。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        guide.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        _contentHost.Children.Add(guide);

        var links = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var openSite = MakeButton("注册或登录坚果云", false, (_, _) => OpenUrl("https://www.jianguoyun.com/"));
        openSite.Margin = new Thickness(0, 0, 8, 0);
        var openHelp = MakeButton("如何获取应用密码", false, (_, _) => ShowAppPasswordGuide());
        links.Children.Add(openSite);
        links.Children.Add(openHelp);
        _contentHost.Children.Add(links);

        var accountLabel = new TextBlock { Text = "坚果云账号（邮箱）", FontSize = 12, Margin = new Thickness(0, 0, 0, 3) };
        accountLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var accountBox = new TextBox
        {
            Text = _pendingAccount,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(8, 5, 8, 5),
            MinWidth = 260
        };
        AutomationProperties.SetName(accountBox, "坚果云账号");

        var pwdLabel = new TextBlock { Text = "应用密码（非登录密码）", FontSize = 12, Margin = new Thickness(0, 0, 0, 3) };
        pwdLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var pwdBox = new PasswordBox
        {
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(8, 5, 8, 5),
            MinWidth = 260
        };
        pwdBox.Password = _pendingPassword;
        // 禁止从密码框复制。
        System.Windows.Input.CommandManager.AddPreviewExecutedHandler(pwdBox, (_, e) =>
        {
            if (e.Command == System.Windows.Input.ApplicationCommands.Copy || e.Command == System.Windows.Input.ApplicationCommands.Cut)
                e.Handled = true;
        });
        AutomationProperties.SetName(pwdBox, "坚果云应用密码");

        _contentHost.Children.Add(accountLabel);
        _contentHost.Children.Add(accountBox);
        _contentHost.Children.Add(pwdLabel);
        _contentHost.Children.Add(pwdBox);

        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
        var previewBtn = MakeButton("连接并预览", primary: true, async (_, _) =>
        {
            _pendingAccount = accountBox.Text.Trim();
            _pendingPassword = pwdBox.Password;
            if (string.IsNullOrWhiteSpace(_pendingAccount) || string.IsNullOrWhiteSpace(_pendingPassword))
            {
                MessageBox.Show("请填写坚果云账号和应用密码。", "QBox 坚果云同步", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await RunPreviewAsync(_pendingAccount, _pendingPassword);
        });
        previewBtn.Margin = new Thickness(0, 0, 8, 0);

        var cancelBtn = MakeButton("取消", false, (_, _) =>
        {
            _activeCts?.Cancel();
            _pendingPassword = "";
            _preview = null;
            _wizardOpen = false;
            Render();
        });
        actions.Children.Add(previewBtn);
        actions.Children.Add(cancelBtn);
        _contentHost.Children.Add(actions);

        if (_preview != null)
            RenderPreviewSummary(_preview);
    }

    private void RenderPreviewSummary(SyncPreviewReport preview)
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 0),
            BorderThickness = new Thickness(1)
        };
        box.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        box.SetResourceReference(BorderBrushProperty, "LineBrush");

        var sp = new StackPanel();
        string summaryText;
        if (preview.RemoteStateUnknown)
        {
            summaryText = $"本地 {preview.LocalActiveCount} 条有效、{preview.LocalTrashCount} 条回收站。暂时无法确认云端状态，未上传。请重试。";
        }
        else if (preview.RemoteVaultExists)
        {
            summaryText = $"已发现现有云库（{preview.MaskedAccount}）\n本地：{preview.LocalActiveCount} 有效 / {preview.LocalTrashCount} 回收站（图片 {FormatBytes(preview.LocalImageBytes)}）\n云端：{preview.RemoteActiveCount} 有效 / {preview.RemoteTrashCount} 回收站\n预计新增上传 {preview.EstimatedUploadCount} · 拉取 {preview.EstimatedDownloadCount} · 相同 {preview.IdenticalCount} · 可能冲突 {preview.PossibleConflictCount}";
        }
        else
        {
            summaryText = $"将创建新云库（{preview.MaskedAccount}）\n本地：{preview.LocalActiveCount} 有效 / {preview.LocalTrashCount} 回收站（图片 {FormatBytes(preview.LocalImageBytes)}）\n预计首次上传：{preview.EstimatedUploadCount} 张卡片（不含草稿和本机配置）";
        }
        var summary = new TextBlock
        {
            Text = summaryText,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        sp.Children.Add(summary);

        foreach (var blocker in preview.Blockers)
        {
            var b = new TextBlock { Text = "阻断：" + blocker, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            b.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            sp.Children.Add(b);
        }
        foreach (var warn in preview.Warnings)
        {
            var w = new TextBlock { Text = "提示：" + warn, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            w.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            sp.Children.Add(w);
        }

        var note = new TextBlock
        {
            Text = "不会自动覆盖已有速记。遇到不同版本会把两份都留下。",
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 8)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        sp.Children.Add(note);

        var confirmBtn = MakeButton(preview.RemoteVaultExists ? "备份并合并" : "备份并开启同步", primary: true, async (_, _) =>
        {
            await RunEnableAsync(preview);
        });
        confirmBtn.IsEnabled = preview.IsComplete;
        sp.Children.Add(confirmBtn);
        box.Child = sp;
        _contentHost.Children.Add(box);
    }

    private void RenderConnectedActions(SyncStatusSnapshot status)
    {
        var binding = _notes.SyncCoordinator?.Binding;
        if (binding != null)
        {
            var meta = new TextBlock
            {
                Text = $"账号：{binding.MaskedAccount}  ·  设备别名：{binding.DeviceAlias}  ·  上次同步：{(binding.LastSuccessfulSyncAt.HasValue ? binding.LastSuccessfulSyncAt.Value.ToLocalTime().ToString("MM-dd HH:mm") : "尚未完成")}",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            meta.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _contentHost.Children.Add(meta);
        }

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        var syncNow = MakeButton("立即同步", primary: true, async (_, _) =>
        {
            if (_notes.SyncCoordinator == null) return;
            _activeCts?.Cancel();
            _activeCts = new CancellationTokenSource();
            var res = await _notes.SyncCoordinator.SyncOnceAsync(_activeCts.Token);
            if (!res.Success && !string.IsNullOrWhiteSpace(res.Message))
                _statusDetail.Text = res.Message;
        });
        syncNow.Margin = new Thickness(0, 0, 6, 6);

        var pauseBtn = MakeButton(_notes.SyncCoordinator?.IsPaused == true ? "恢复同步" : "暂停", false, (_, _) =>
        {
            if (_notes.SyncCoordinator == null) return;
            if (_notes.SyncCoordinator.IsPaused) _notes.SyncCoordinator.Resume();
            else _notes.SyncCoordinator.Pause();
            Render();
        });
        pauseBtn.Margin = new Thickness(0, 0, 6, 6);

        var conflictCount = _notes.SyncCoordinator?.GetConflicts().Length ?? 0;
        var conflictBtn = MakeButton(conflictCount > 0 ? $"冲突（{conflictCount}）" : "冲突", conflictCount > 0, (_, _) =>
        {
            if (_notes.SyncCoordinator == null) return;
            new NotesConflictWindow(_notes.SyncCoordinator) { Owner = Window.GetWindow(this) }.ShowDialog();
            Render();
        });
        conflictBtn.Margin = new Thickness(0, 0, 6, 6);

        var historyBtn = MakeButton("历史与恢复", false, (_, _) =>
        {
            if (_notes.SyncCoordinator == null) return;
            new NotesHistoryWindow(_notes.SyncCoordinator) { Owner = Window.GetWindow(this) }.ShowDialog();
        });
        historyBtn.Margin = new Thickness(0, 0, 6, 6);

        var backupBtn = MakeButton("查看备份", false, (_, _) =>
        {
            var dir = _notes.SyncCoordinator?.BackupRootDirectory;
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            }
            catch { }
        });
        backupBtn.Margin = new Thickness(0, 0, 6, 6);

        var diagBtn = MakeButton("导出诊断", false, (_, _) =>
        {
            var diag = _notes.SyncCoordinator?.BuildSanitizedDiagnostics() ?? "{}";
            Clipboard.SetText(diag);
            MessageBox.Show("已将脱敏诊断信息复制到剪贴板（不含密码、账号全文、正文或图片）。", "QBox 坚果云同步", MessageBoxButton.OK, MessageBoxImage.Information);
        });
        diagBtn.Margin = new Thickness(0, 0, 6, 6);

        var disconnectBtn = MakeButton("断开连接", false, (_, _) =>
        {
            var pending = _notes.SyncCoordinator?.PendingCount ?? 0;
            var msg = pending > 0
                ? $"只停止此电脑同步，保留本地和云端数据。\n当前尚有 {pending} 条未上传修改，重连同账号后可继续。\n\n如需彻底撤销授权，请前往坚果云网页 → 安全选项 → 第三方应用管理删除对应应用密码。"
                : "只停止此电脑同步，保留本地和云端数据。\n\n如需彻底撤销授权，请前往坚果云网页 → 安全选项 → 第三方应用管理删除对应应用密码。";
            if (MessageBox.Show(msg, "断开坚果云同步", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            _activeCts?.Cancel();
            _notes.SyncCoordinator?.Disconnect();
            _credentialStore.Clear();
            _onEnabledChanged(false);
            Render();
        });
        disconnectBtn.Margin = new Thickness(0, 0, 0, 6);

        row.Children.Add(syncNow);
        row.Children.Add(pauseBtn);
        row.Children.Add(conflictBtn);
        row.Children.Add(historyBtn);
        row.Children.Add(backupBtn);
        row.Children.Add(diagBtn);
        row.Children.Add(disconnectBtn);
        _contentHost.Children.Add(row);

        if (status.State == SyncStateKind.MassDeleteConfirm)
        {
            var warnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var applyDel = MakeButton("确认应用批量移除", true, (_, _) => _notes.SyncCoordinator?.ConfirmPendingMassDelete());
            applyDel.Margin = new Thickness(0, 0, 8, 0);
            var cancelDel = MakeButton("取消并暂停", false, (_, _) => _notes.SyncCoordinator?.CancelPendingMassDelete());
            warnRow.Children.Add(applyDel);
            warnRow.Children.Add(cancelDel);
            _contentHost.Children.Add(warnRow);
        }
    }

    private async Task RunPreviewAsync(string account, string appPassword)
    {
        if (_notes.SyncCoordinator == null) return;
        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();
        using var client = new JianguoyunClient(account, appPassword);
        _preview = await _notes.SyncCoordinator.PreviewAsync(client, account, _activeCts.Token);
        Render();
    }

    private async Task RunEnableAsync(SyncPreviewReport preview)
    {
        if (_notes.SyncCoordinator == null) return;
        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();
        var client = new JianguoyunClient(_pendingAccount, _pendingPassword);
        var (ok, message, _) = await _notes.SyncCoordinator.EnableAndInitialSyncAsync(client, _pendingAccount, _getDeviceAlias(), preview, _activeCts.Token);
        if (ok)
        {
            _credentialStore.Save(_pendingAccount, _pendingPassword);
            _pendingPassword = "";
            _wizardOpen = false;
            _preview = null;
            _onEnabledChanged(true);
            Render();
        }
        else
        {
            MessageBox.Show(message, "开启同步未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            Render();
        }
    }

    private static void ShowDataSafetyDialog()
    {
        MessageBox.Show(
            "1. 同步范围：仅同步已保存的速记卡片、图片、回收站和历史版本；草稿、窗口位置、快捷键、日志与凭据只保存在本机。\n\n" +
            "2. 加密边界：首版使用 HTTPS 传输、Windows 当前用户 DPAPI 保护本机凭据；云端内容按可读数据处理（无端到端加密）。\n\n" +
            "3. 删除策略：同步库中“从回收站移除”仅追加删除标记，不自动物理清除远端历史，可通过历史恢复；历史记录会占用坚果云空间。\n\n" +
            "4. 断开与撤销：断开仅停止本机同步，保留本地与云端数据；如需彻底撤销授权，请在坚果云网页删除对应应用密码。",
            "数据如何保存", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void ShowAppPasswordGuide()
    {
        MessageBox.Show(
            "获取坚果云应用密码（3 步）：\n\n" +
            "1. 登录网页版坚果云 → 右上角点击账户名 → 账户信息。\n" +
            "2. 切换到「安全选项」→ 找到「第三方应用管理」。\n" +
            "3. 点击「添加应用密码」，名称可填 QBox-办公室，生成后复制粘贴到此处。",
            "如何获取应用密码", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static Button MakeButton(string text, bool primary, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5, 12, 5),
            FontSize = 12,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        btn.Click += onClick;
        return btn;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }
}
