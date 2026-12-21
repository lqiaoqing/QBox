using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QBox.Core.Notes.Sync;
using QBox.Windows.Notes;

namespace QBox.Desktop.Notes;

/// <summary>
/// 设置 → 坚果云同步 单层卡片视图：严格还原 design/preview-0.png 与 preview-1.png 布局与 WarmTheme.xaml 资源。
/// </summary>
internal sealed class NotesSyncSettingsView : Border
{
    private const double NarrowBreakpoint = 560.0;
    private static readonly Geometry CloudUploadIconGeometry = Geometry.Parse(
        "M6.5,18.5 H17.5 C19.43,18.5 21,16.93 21,15 C21,13.21 19.65,11.74 17.91,11.53 C17.46,8.4 14.77,6 11.5,6 C8.49,6 5.95,8.04 5.21,10.82 C3.4,11.22 2,12.83 2,14.75 C2,16.82 3.68,18.5 5.75,18.5 Z M12,15 V10.5 M12,10.5 L9.8,12.7 M12,10.5 L14.2,12.7");

    private readonly NotesService _notes;
    private readonly NoteSyncCredentialStore _credentialStore;
    private readonly Func<string> _getDeviceAlias;
    private readonly Action<bool> _onEnabledChanged;
    private readonly TextBlock _statusBadge;
    private readonly StackPanel _bodyHost;
    private readonly DispatcherTimer _clockTimer;

    private bool _wizardOpen;
    private bool _isNarrow;
    private SyncPreviewReport? _preview;
    private string _pendingAccount = "";
    private string _pendingPassword = "";
    private CancellationTokenSource? _activeCts;
    private bool _subscribed;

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

        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        Margin = new Thickness(0, 16, 0, 4);
        ClipToBounds = true;
        SetResourceReference(BackgroundProperty, "WarmSurface");
        SetResourceReference(BorderBrushProperty, "WarmBorder");

        var root = new StackPanel();

        // 顶部浅灰标题栏（21 DIP 朱砂云图标 + 16 DIP 半粗标题 + 右侧同基线状态）
        var headerBar = new Border
        {
            Padding = new Thickness(18, 12, 18, 12),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        headerBar.SetResourceReference(BackgroundProperty, "WarmResult");
        headerBar.SetResourceReference(BorderBrushProperty, "WarmBorder");

        var headerDock = new DockPanel();
        var leftTitle = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var cloudIcon = new System.Windows.Shapes.Path
        {
            Data = CloudUploadIconGeometry,
            Width = 21,
            Height = 21,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.65,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        cloudIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "WarmAccent");

        var titleText = new TextBlock
        {
            Text = "坚果云同步",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        leftTitle.Children.Add(cloudIcon);
        leftTitle.Children.Add(titleText);
        DockPanel.SetDock(leftTitle, Dock.Left);

        _statusBadge = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        DockPanel.SetDock(_statusBadge, Dock.Right);
        headerDock.Children.Add(_statusBadge);
        headerDock.Children.Add(leftTitle);
        headerBar.Child = headerDock;
        root.Children.Add(headerBar);

        _bodyHost = new StackPanel();
        root.Children.Add(_bodyHost);
        Child = root;

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        _clockTimer.Tick += (_, _) => RenderStatusHeader(_notes.SyncStatus);

        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                _notes.SyncStatusChanged += OnStatusChanged;
                _subscribed = true;
            }
            _clockTimer.Start();
            Render();
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed)
            {
                _notes.SyncStatusChanged -= OnStatusChanged;
                _subscribed = false;
            }
            _clockTimer.Stop();
            _activeCts?.Cancel();
        };
        SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width > 0 && e.NewSize.Width < NarrowBreakpoint;
            if (narrow != _isNarrow)
            {
                _isNarrow = narrow;
                Render();
            }
        };

        // 首次构造先订阅并渲染，确保离屏测试也能正确显示状态。
        _notes.SyncStatusChanged += OnStatusChanged;
        _subscribed = true;
        Render();
    }

    private void OnStatusChanged(SyncStatusSnapshot snapshot)
    {
        RenderStatusHeader(snapshot);
        if (!_wizardOpen) Render();
    }

    /// <summary>
    /// 供设置页、速记工作台与 Ctrl+3 浮窗共用的统一紧凑云状态映射（关闭同步默认隐藏）。
    /// </summary>
    internal static (bool Visible, string Text, string ToolTip, string ForegroundKey) FormatCompactCloudStatus(NotesService notes, SyncStatusSnapshot status)
    {
        if (!notes.IsSyncEnabled && status.State == SyncStateKind.Disabled)
            return (false, "", "", "WarmMuted");

        var icon = status.State switch
        {
            SyncStateKind.Synced => "✓ ",
            SyncStateKind.Uploading or SyncStateKind.Downloading or SyncStateKind.Checking or SyncStateKind.BackingUp => "↻ ",
            SyncStateKind.ConflictPending or SyncStateKind.MassDeleteConfirm => "▲ ",
            SyncStateKind.AuthError or SyncStateKind.IntegrityError or SyncStateKind.Error or SyncStateKind.StorageFull => "✕ ",
            SyncStateKind.Paused or SyncStateKind.Offline or SyncStateKind.RateLimited => "◐ ",
            _ => ""
        };
        var title = status.State == SyncStateKind.Synced && status.LastSuccessAt.HasValue
            ? SyncCoordinator.FormatLastSyncTitle(status.LastSuccessAt, DateTimeOffset.UtcNow)
            : status.Title;
        var fgKey = status.State switch
        {
            SyncStateKind.Synced => "WarmSuccess",
            SyncStateKind.AuthError or SyncStateKind.IntegrityError or SyncStateKind.Error or SyncStateKind.StorageFull => "WarmDanger",
            SyncStateKind.ConflictPending or SyncStateKind.MassDeleteConfirm => "WarmAccent",
            _ => "WarmMuted"
        };
        var tip = string.IsNullOrWhiteSpace(status.Detail) ? title : $"{title}\n{status.Detail}";
        return (true, icon + title, tip, fgKey);
    }

    private void RenderStatusHeader(SyncStatusSnapshot status)
    {
        var isConnected = _notes.IsSyncEnabled;
        if (!isConnected && status.State == SyncStateKind.Disabled)
        {
            _statusBadge.Text = "仅保存在本机";
            _statusBadge.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            AutomationProperties.SetName(_statusBadge, "坚果云同步状态：仅保存在本机");
            return;
        }

        var (_, text, _, fgKey) = FormatCompactCloudStatus(_notes, status);
        _statusBadge.Text = text;
        AutomationProperties.SetName(_statusBadge, $"坚果云同步状态：{text}");
        _statusBadge.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
    }

    private void Render()
    {
        var status = _notes.SyncStatus;
        RenderStatusHeader(status);
        _bodyHost.Children.Clear();

        if (_notes.IsSyncEnabled && _notes.SyncCoordinator?.Binding != null && !_wizardOpen)
        {
            RenderConnectedView(status);
            return;
        }

        if (_notes.IsSyncEnabled && _notes.IsSqliteActive && _notes.ActiveSqliteLibrary != null && !_wizardOpen)
        {
            RenderSqliteConnectedView(status);
            return;
        }

        if (!_wizardOpen)
        {
            RenderDisconnectedView();
            return;
        }

        RenderSetupWizard();
    }

    private void RenderDisconnectedView()
    {
        var wrap = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        var desc = new TextBlock
        {
            Text = "已保存的速记、图片、回收站和历史版本会存入你的坚果云。草稿只保存在本机。\n首版使用 HTTPS 传输、DPAPI 保护本机凭据，云端内容按可读数据处理（无端到端加密）。",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        desc.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        wrap.Children.Add(desc);

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        var hasArchivedBinding = _notes.IsSqliteActive || _notes.SyncCoordinator?.Binding != null;
        var startBtn = MakeButton(hasArchivedBinding ? "重新连接" : "开始设置", primary: true, (_, _) =>
        {
            _wizardOpen = true;
            _preview = null;
            Render();
        });
        startBtn.Margin = new Thickness(0, 0, 10, 0);
        var learnBtn = MakeButton("了解数据如何保存", primary: false, (_, _) => ShowDataSafetyDialog());
        buttons.Children.Add(startBtn);
        buttons.Children.Add(learnBtn);
        wrap.Children.Add(buttons);
        _bodyHost.Children.Add(wrap);
    }

    private void RenderSqliteConnectedView(SyncStatusSnapshot status)
    {
        var lib = _notes.ActiveSqliteLibrary!;
        var identity = lib.Identity;
        var metrics = lib.GetMetrics();
        var cp = lib.GetCheckpoint();

        var statsCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(18, 16, 18, 16),
            Padding = new Thickness(0, 14, 0, 14)
        };
        statsCard.SetResourceReference(BackgroundProperty, "WarmResult");
        statsCard.Child = _isNarrow
            ? BuildNarrowStatsGrid(metrics.ActiveCards, metrics.UniqueImages, metrics.TrashCards, metrics.PendingRevisions)
            : BuildWideStatsGrid(metrics.ActiveCards, metrics.UniqueImages, metrics.TrashCards, metrics.PendingRevisions);
        _bodyHost.Children.Add(statsCard);

        _bodyHost.Children.Add(BuildMetaRow("坚果云账号", identity.MaskedAccount, extraControl: null));
        _bodyHost.Children.Add(BuildMetaRow("当前设备", identity.DeviceAlias, extraControl: null));
        _bodyHost.Children.Add(BuildMetaRow("上次成功同步", FormatAbsoluteSyncTime(cp.LastVerifiedAt), extraControl: null));

        if (_notes.UpgradePending || status.State is SyncStateKind.AuthError or SyncStateKind.IntegrityError or SyncStateKind.Error or SyncStateKind.ConflictPending)
        {
            var alertBar = new Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(18, 10, 18, 10)
            };
            alertBar.SetResourceReference(BackgroundProperty, "WarmDangerSurface");
            alertBar.SetResourceReference(BorderBrushProperty, "WarmBorder");
            var alertText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(status.Detail) ? status.Title : status.Detail,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            alertText.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
            alertBar.Child = alertText;
            _bodyHost.Children.Add(alertBar);
        }

        var actionBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 16, 18, 16)
        };
        actionBar.SetResourceReference(BorderBrushProperty, "WarmBorder");

        var leftRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var syncBtn = MakeButton(_notes.UpgradePending ? "备份并升级同步库" : "立即同步", primary: true, async (_, _) =>
        {
            var saved = _credentialStore.Load();
            if (saved == null || string.IsNullOrWhiteSpace(saved.Account))
            {
                MessageBox.Show("当前尚未保存坚果云账号凭据，请先完成连接授权。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_notes.UpgradePending)
            {
                var backup = lib.CreateOnlineBackupBundle(Path.Combine(lib.LibraryDirectory, "..", "backups"), "upgrade", isProtected: true);
                if (!backup.Success)
                {
                    MessageBox.Show(backup.ErrorMessage ?? "未能备份，已停止升级。", "升级同步库");
                    return;
                }
                _notes.SqliteSyncEngine!.RequireUpgradeConfirmation = false;
            }
            await _notes.SyncSqliteNowAsync(saved.Account, allowCreateVault: false);
            Render();
        });
        syncBtn.Margin = new Thickness(0, 0, 8, 0);
        leftRow.Children.Add(syncBtn);

        var backupBtn = MakeButton("创建备份", primary: false, (_, _) =>
        {
            var backupDir = Path.Combine(lib.LibraryDirectory, "..", "backups");
            var res = lib.CreateOnlineBackupBundle(backupDir, "manual", isProtected: true);
            MessageBox.Show(res.Success ? $"已创建一致性备份：{res.BackupDirectory}" : (res.ErrorMessage ?? "备份失败"), "在线备份", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        });
        backupBtn.Margin = new Thickness(0, 0, 8, 0);
        leftRow.Children.Add(backupBtn);

        var trialBtn = MakeButton("试还原检查", primary: false, (_, _) =>
        {
            var backupRoot = Path.Combine(lib.LibraryDirectory, "..", "backups");
            if (!Directory.Exists(backupRoot))
            {
                MessageBox.Show("尚未找到在线备份目录，请先创建备份。", "试还原检查", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var latest = Directory.GetDirectories(backupRoot).OrderByDescending(d => d, StringComparer.Ordinal).FirstOrDefault();
            if (latest == null)
            {
                MessageBox.Show("未找到可用备份快照。", "试还原检查", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var trialDir = Path.Combine(Path.GetTempPath(), "qbox-trial-" + Guid.NewGuid().ToString("N"));
            try
            {
                var tr = QBox.Notes.Storage.SqliteNoteLibrary.VerifyAndTrialRestoreBackup(latest, trialDir);
                MessageBox.Show(tr.Success ? $"试还原通过：可恢复 {tr.Cards.Length} 张卡片（未修改在线库）" : tr.Message, "试还原检查", MessageBoxButton.OK, tr.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            finally
            {
                if (Directory.Exists(trialDir)) Directory.Delete(trialDir, recursive: true);
            }
        });
        trialBtn.Margin = new Thickness(0, 0, 8, 0);
        leftRow.Children.Add(trialBtn);

        var disconnectBtn = MakeButton("断开", primary: false, (_, _) => ConfirmAndDisconnect());
        leftRow.Children.Add(disconnectBtn);

        actionBar.Child = leftRow;
        _bodyHost.Children.Add(actionBar);
    }

    private void RenderConnectedView(SyncStatusSnapshot status)
    {
        var coord = _notes.SyncCoordinator!;
        var binding = coord.Binding!;
        var (active, trash, uniqueImages, pending) = coord.GetLocalMetrics();

        // 1. 共享底板四等分统计区（< 560 DIP 自动切换 2×2）
        var statsCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(18, 16, 18, 16),
            Padding = new Thickness(0, 14, 0, 14)
        };
        statsCard.SetResourceReference(BackgroundProperty, "WarmResult");
        statsCard.Child = _isNarrow
            ? BuildNarrowStatsGrid(active, uniqueImages, trash, pending)
            : BuildWideStatsGrid(active, uniqueImages, trash, pending);
        _bodyHost.Children.Add(statsCard);

        // 2. 三条独立元信息行（左标签、右对齐灰色值、细横线分隔）
        _bodyHost.Children.Add(BuildMetaRow("坚果云账号", binding.MaskedAccount, extraControl: null));

        var editBtn = MakeButton("编辑", primary: false, (_, _) => PromptEditDeviceAlias(coord));
        editBtn.Padding = new Thickness(10, 4, 10, 4);
        editBtn.Margin = new Thickness(10, 0, 0, 0);
        _bodyHost.Children.Add(BuildMetaRow("当前设备", binding.DeviceAlias, editBtn));

        var lastSyncText = FormatAbsoluteSyncTime(binding.LastSuccessfulSyncAt);
        _bodyHost.Children.Add(BuildMetaRow("上次成功同步", lastSyncText, extraControl: null));

        // 3. 异常 / 冲突 / 批量删除提示条（仅在异常时出现，常态零多余文字）
        if (status.State is SyncStateKind.AuthError or SyncStateKind.IntegrityError or SyncStateKind.Error or SyncStateKind.StorageFull or SyncStateKind.MassDeleteConfirm)
        {
            var alertBar = new Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(18, 10, 18, 10)
            };
            alertBar.SetResourceReference(BackgroundProperty, "WarmDangerSurface");
            alertBar.SetResourceReference(BorderBrushProperty, "WarmBorder");
            var alertText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(status.Detail) ? status.Title : status.Detail,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            alertText.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
            alertBar.Child = alertText;
            _bodyHost.Children.Add(alertBar);
        }

        // 4. 底部操作栏（主按钮 + 暂停 + 历史与恢复 | 更多 … 靠最右）
        var actionBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 16, 18, 16)
        };
        actionBar.SetResourceReference(BorderBrushProperty, "WarmBorder");

        var dock = new DockPanel();
        var moreBtn = MakeButton("更多 …", primary: false, (_, _) => OpenMoreMenu(coord));
        DockPanel.SetDock(moreBtn, Dock.Right);
        moreBtn.Margin = new Thickness(10, 0, 0, 0);

        var leftRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var conflictCount = coord.GetConflicts().Length;
        if (conflictCount > 0)
        {
            var conflictBtn = MakeButton($"查看冲突（{conflictCount}）", primary: true, (_, _) =>
            {
                new NotesConflictWindow(coord) { Owner = Window.GetWindow(this) }.ShowDialog();
                Render();
            });
            conflictBtn.Margin = new Thickness(0, 0, 10, 0);
            leftRow.Children.Add(conflictBtn);
        }
        else if (coord.IsPaused)
        {
            var resumeBtn = MakeButton("继续同步", primary: true, (_, _) =>
            {
                coord.Resume();
                Render();
            });
            resumeBtn.Margin = new Thickness(0, 0, 10, 0);
            leftRow.Children.Add(resumeBtn);
        }
        else
        {
            var syncNow = MakeButton("立即同步", primary: true, async (_, _) =>
            {
                _activeCts?.Cancel();
                _activeCts = new CancellationTokenSource();
                await coord.SyncOnceAsync(_activeCts.Token);
            });
            syncNow.Margin = new Thickness(0, 0, 10, 0);
            leftRow.Children.Add(syncNow);

            var pauseBtn = MakeButton("暂停", primary: false, (_, _) =>
            {
                coord.Pause();
                Render();
            });
            pauseBtn.Margin = new Thickness(0, 0, 10, 0);
            leftRow.Children.Add(pauseBtn);
        }

        var historyBtn = MakeButton("历史与恢复", primary: false, (_, _) =>
        {
            new NotesHistoryWindow(coord) { Owner = Window.GetWindow(this) }.ShowDialog();
        });
        leftRow.Children.Add(historyBtn);

        dock.Children.Add(moreBtn);
        dock.Children.Add(leftRow);
        actionBar.Child = dock;
        _bodyHost.Children.Add(actionBar);
    }

    private void OpenMoreMenu(SyncCoordinator coord)
    {
        var menu = new ContextMenu();
        var logItem = new MenuItem { Header = "同步记录" };
        logItem.Click += (_, _) => new NotesSyncLogWindow(coord) { Owner = Window.GetWindow(this) }.ShowDialog();

        var backupItem = new MenuItem { Header = "查看备份" };
        backupItem.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(coord.BackupRootDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", coord.BackupRootDirectory) { UseShellExecute = true });
            }
            catch { }
        };

        var diagItem = new MenuItem { Header = "导出诊断" };
        diagItem.Click += (_, _) =>
        {
            var dlg = new SaveFileDialog
            {
                Title = "导出脱敏诊断",
                Filter = "JSON 文件 (*.json)|*.json",
                FileName = $"qbox-sync-diagnostics-{DateTimeOffset.Now:yyyyMMdd-HHmm}.json"
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            File.WriteAllText(dlg.FileName, coord.BuildSanitizedDiagnostics());
            MessageBox.Show("已导出脱敏诊断文件（不含密码、正文或账号全文）。", "导出诊断", MessageBoxButton.OK, MessageBoxImage.Information);
        };

        var disconnectItem = new MenuItem { Header = "断开连接" };
        disconnectItem.Click += (_, _) => ConfirmAndDisconnect();

        menu.Items.Add(logItem);
        menu.Items.Add(backupItem);
        menu.Items.Add(diagItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(disconnectItem);
        menu.IsOpen = true;
    }

    private void PromptEditDeviceAlias(SyncCoordinator coord)
    {
        var current = coord.Binding?.DeviceAlias ?? _getDeviceAlias();
        var dlg = new Window
        {
            Title = "编辑设备别名",
            Width = 360,
            Height = 165,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this)
        };
        dlg.SetResourceReference(BackgroundProperty, "WarmSurface");
        var sp = new StackPanel { Margin = new Thickness(18) };
        var lbl = new TextBlock { Text = "设备别名（1–24 个可见字符，仅用于本机与冲突显示）", FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        var box = new TextBox { Text = current, MaxLength = 24, Margin = new Thickness(0, 0, 0, 12) };
        box.SetResourceReference(StyleProperty, "WarmSettingsTextBox");

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = MakeButton("取消", false, (_, _) => dlg.Close());
        cancel.Margin = new Thickness(0, 0, 8, 0);
        var save = MakeButton("保存", true, (_, _) =>
        {
            if (coord.UpdateDeviceAlias(box.Text, out var err))
            {
                dlg.Close();
                Render();
            }
            else
            {
                MessageBox.Show(err ?? "设备别名无效", "编辑设备别名", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
        btnRow.Children.Add(cancel);
        btnRow.Children.Add(save);
        sp.Children.Add(lbl);
        sp.Children.Add(box);
        sp.Children.Add(btnRow);
        dlg.Content = sp;
        dlg.ShowDialog();
    }

    private UIElement BuildWideStatsGrid(int active, int images, int trash, int pending)
    {
        var g = new Grid();
        for (var i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddStatCell(g, 0, 0, active.ToString(), "本机速记", rightDivider: true);
        AddStatCell(g, 0, 1, images.ToString(), "图片", rightDivider: true);
        AddStatCell(g, 0, 2, trash.ToString(), "回收站", rightDivider: true);
        AddStatCell(g, 0, 3, pending.ToString(), "待上传", rightDivider: false);
        return g;
    }

    private UIElement BuildNarrowStatsGrid(int active, int images, int trash, int pending)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddStatCell(g, 0, 0, active.ToString(), "本机速记", rightDivider: true);
        AddStatCell(g, 0, 1, images.ToString(), "图片", rightDivider: false);
        AddStatCell(g, 2, 0, trash.ToString(), "回收站", rightDivider: true);
        AddStatCell(g, 2, 1, pending.ToString(), "待上传", rightDivider: false);
        return g;
    }

    private static void AddStatCell(Grid g, int row, int col, string number, string label, bool rightDivider)
    {
        var border = new Border { BorderThickness = rightDivider ? new Thickness(0, 0, 1, 0) : new Thickness(0) };
        border.SetResourceReference(BorderBrushProperty, "WarmBorder");
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var num = new TextBlock { Text = number, FontSize = 23, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        num.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        var lbl = new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(0, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        sp.Children.Add(num);
        sp.Children.Add(lbl);
        border.Child = sp;
        Grid.SetRow(border, row);
        Grid.SetColumn(border, col);
        g.Children.Add(border);
    }

    private UIElement BuildMetaRow(string label, string value, UIElement? extraControl)
    {
        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 12, 18, 12)
        };
        bar.SetResourceReference(BorderBrushProperty, "WarmBorder");

        if (_isNarrow)
        {
            var stack = new StackPanel();
            var lbl = new TextBlock { Text = label, FontSize = 14, Margin = new Thickness(0, 0, 0, 4) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
            var valRow = new StackPanel { Orientation = Orientation.Horizontal };
            var val = new TextBlock { Text = value, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            val.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            valRow.Children.Add(val);
            if (extraControl != null) valRow.Children.Add(extraControl);
            stack.Children.Add(lbl);
            stack.Children.Add(valRow);
            bar.Child = stack;
            return bar;
        }

        var dock = new DockPanel();
        var left = new TextBlock { Text = label, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        left.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        DockPanel.SetDock(left, Dock.Left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var valText = new TextBlock { Text = value, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320, ToolTip = value };
        valText.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        right.Children.Add(valText);
        if (extraControl != null) right.Children.Add(extraControl);
        DockPanel.SetDock(right, Dock.Right);

        dock.Children.Add(right);
        dock.Children.Add(left);
        bar.Child = dock;
        return bar;
    }

    private void RenderSetupWizard()
    {
        var wrap = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        var guide = new TextBlock
        {
            Text = "只需填写坚果云账号与专用「应用密码」（无需服务器地址、目录或设备名）。\n提示：请勿输入坚果云登录密码！建议每台电脑单独生成一个应用密码，方便随时撤销。",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        guide.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        wrap.Children.Add(guide);

        var links = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var openSite = MakeButton("注册或登录坚果云", false, (_, _) => OpenUrl("https://www.jianguoyun.com/"));
        openSite.Margin = new Thickness(0, 0, 8, 0);
        var openHelp = MakeButton("如何获取应用密码", false, (_, _) => ShowAppPasswordGuide());
        links.Children.Add(openSite);
        links.Children.Add(openHelp);
        wrap.Children.Add(links);

        var accountLabel = new TextBlock { Text = "坚果云账号（邮箱）", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) };
        accountLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        var accountBox = new TextBox { Text = _pendingAccount, Margin = new Thickness(0, 0, 0, 10), MinWidth = 260 };
        accountBox.SetResourceReference(StyleProperty, "WarmSettingsTextBox");
        AutomationProperties.SetName(accountBox, "坚果云账号");

        var pwdLabel = new TextBlock { Text = "应用密码（非登录密码）", FontSize = 12, Margin = new Thickness(0, 0, 0, 4) };
        pwdLabel.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
        var pwdBox = new PasswordBox { Margin = new Thickness(0, 0, 0, 12), MinWidth = 260, Password = _pendingPassword };
        pwdBox.SetResourceReference(StyleProperty, "WarmSettingsPasswordBox");
        CommandManager.AddPreviewExecutedHandler(pwdBox, (_, e) =>
        {
            if (e.Command == ApplicationCommands.Copy || e.Command == ApplicationCommands.Cut)
                e.Handled = true;
        });
        AutomationProperties.SetName(pwdBox, "坚果云应用密码");

        wrap.Children.Add(accountLabel);
        wrap.Children.Add(accountBox);
        wrap.Children.Add(pwdLabel);
        wrap.Children.Add(pwdBox);

        var actions = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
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
        wrap.Children.Add(actions);

        if (_preview != null)
        {
            var summary = BuildPreviewSummaryBox(_preview);
            // 预览只对应当时的账号和密码，修改后需要再次核对。
            accountBox.TextChanged += (_, _) => summary.Visibility = Visibility.Collapsed;
            pwdBox.PasswordChanged += (_, _) => summary.Visibility = Visibility.Collapsed;
            wrap.Children.Add(summary);
        }

        _bodyHost.Children.Add(wrap);
    }

    private UIElement BuildPreviewSummaryBox(SyncPreviewReport preview)
    {
        var box = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 10, 0, 0),
            BorderThickness = new Thickness(1)
        };
        box.SetResourceReference(BackgroundProperty, preview.RemoteStateUnknown ? "WarmDangerSurface" : "WarmResult");
        box.SetResourceReference(BorderBrushProperty, "WarmBorder");

        var sp = new StackPanel();
        string summaryText = preview.RemoteStateUnknown
            ? $"本地 {preview.LocalActiveCount} 条有效、{preview.LocalTrashCount} 条回收站。暂时无法确认云端状态，未上传。请重试。"
            : preview.RemoteVaultExists
                ? $"已发现现有云库（{preview.MaskedAccount}）\n本地：{preview.LocalActiveCount} 有效 / {preview.LocalTrashCount} 回收站（图片 {FormatBytes(preview.LocalImageBytes)}）\n云端：{preview.RemoteActiveCount} 有效 / {preview.RemoteTrashCount} 回收站\n预计新增上传 {preview.EstimatedUploadCount} · 拉取 {preview.EstimatedDownloadCount} · 相同 {preview.IdenticalCount} · 可能冲突 {preview.PossibleConflictCount}"
                : $"将创建新云库（{preview.MaskedAccount}）\n本地：{preview.LocalActiveCount} 有效 / {preview.LocalTrashCount} 回收站（图片 {FormatBytes(preview.LocalImageBytes)}）\n预计首次上传：{preview.EstimatedUploadCount} 张卡片（不含草稿和本机配置）";

        if (_notes.IsSqliteActive)
            summaryText = $"已核对原云库（{preview.MaskedAccount}）\n本机 {preview.LocalActiveCount} 条有效、{preview.LocalTrashCount} 条回收站、{preview.EstimatedUploadCount} 条待上传。备份后将同步两端修改。";
        if (preview.RemoteVaultExists)
            summaryText += "\n若当前为旧版同步库，将在确认后升级。" + QBox.Notes.Storage.SqliteSyncEngine.UpgradeNotice;
        var summary = new TextBlock { Text = summaryText, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "WarmInk");
        sp.Children.Add(summary);

        foreach (var blocker in preview.Blockers)
        {
            var b = new TextBlock { Text = "阻断：" + blocker, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            b.SetResourceReference(TextBlock.ForegroundProperty, "WarmDanger");
            sp.Children.Add(b);
        }
        foreach (var warn in preview.Warnings)
        {
            var w = new TextBlock { Text = "提示：" + warn, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            w.SetResourceReference(TextBlock.ForegroundProperty, "WarmMuted");
            sp.Children.Add(w);
        }

        var confirmBtn = MakeButton(preview.RemoteVaultExists ? "备份并合并" : "备份并开启同步", primary: true, async (_, _) =>
        {
            await RunEnableAsync(preview);
        });
        confirmBtn.IsEnabled = preview.IsComplete;
        confirmBtn.Margin = new Thickness(0, 8, 0, 0);
        sp.Children.Add(confirmBtn);
        box.Child = sp;
        return box;
    }

    private void ConfirmAndDisconnect()
    {
        var pending = _notes.ActiveSqliteLibrary?.GetPendingOutbox().Length ?? _notes.SyncCoordinator?.PendingCount ?? 0;
        var msg = pending > 0
            ? $"只停止此电脑同步，保留本地和云端数据。\n当前尚有 {pending} 条未上传修改，重连同账号后可继续。\n\n如需彻底撤销授权，请前往坚果云网页 → 安全选项 → 第三方应用管理删除对应应用密码。"
            : "只停止此电脑同步，保留本地和云端数据。\n\n如需彻底撤销授权，请前往坚果云网页 → 安全选项 → 第三方应用管理删除对应应用密码。";
        if (MessageBox.Show(msg, "断开坚果云同步", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        _activeCts?.Cancel();
        _notes.SyncCoordinator?.Disconnect();
        _credentialStore.Clear();
        if (_notes.IsSqliteActive)
            _notes.ConfigureSync(Path.Combine(_credentialStore.StateDirectory, "notes-backups"));
        _onEnabledChanged(false);
        Render();
    }

    private async Task RunPreviewAsync(string account, string appPassword)
    {
        _activeCts?.Cancel();
        var request = _activeCts = new CancellationTokenSource();
        _preview = null;
        try
        {
            using var client = new JianguoyunClient(account, appPassword);
            var preview = await _notes.PreviewConnectionAsync(client, account, request.Token);
            if (!request.IsCancellationRequested) _preview = preview;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { MessageBox.Show(error.Message, "无法预览坚果云"); }
        if (!request.IsCancellationRequested) Render();
    }

    private async Task RunEnableAsync(SyncPreviewReport preview)
    {
        if (preview != _preview || !_bodyHost.IsEnabled) return;
        _bodyHost.IsEnabled = false;
        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();
        var client = new JianguoyunClient(_pendingAccount, _pendingPassword);
        try
        {
            await _notes.ConnectAsync(_credentialStore.StateDirectory, client, _pendingAccount,
                _getDeviceAlias(), preview, _activeCts.Token);
            _credentialStore.Save(_pendingAccount, _pendingPassword);
            _pendingPassword = "";
            _wizardOpen = false;
            _preview = null;
            _onEnabledChanged(true);
        }
        catch (Exception error)
        {
            client.Dispose();
            if (_notes.IsSqliteActive)
                _notes.ConfigureSync(Path.Combine(_credentialStore.StateDirectory, "notes-backups"));
            else _notes.SyncCoordinator?.Disconnect();
            MessageBox.Show(error.Message, "开启同步未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _bodyHost.IsEnabled = true;
            Render();
        }
    }

    private static string FormatAbsoluteSyncTime(DateTimeOffset? dt)
    {
        if (!dt.HasValue) return "尚未完成核对";
        var local = dt.Value.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date
            ? $"今天 {local:HH:mm:ss}"
            : local.ToString("yyyy-MM-dd HH:mm:ss");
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
        var btn = new Button { Content = text, FontSize = 13 };
        btn.SetResourceReference(StyleProperty, primary ? "WarmPrimaryButton" : "WarmButton");
        AutomationProperties.SetName(btn, text);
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
