using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Threading;
using QBox.Core.Notes.Sync;
using QBox.Desktop.Notes;
using QBox.Windows.Notes;

namespace QBox.Desktop;

public partial class MainWindow
{
    private NoteSyncCredentialStore? _notesSyncCredentials;
    private DispatcherTimer? _notesSyncDebounce;
    private DispatcherTimer? _notesSyncPeriodic;
    private CancellationTokenSource? _notesSyncCts;

    private string ResolveNotesSyncBackupDirectory() =>
        Path.Combine(_options.StateDirectory, "notes-backups");

    private void InitializeNotesSync()
    {
        if (_notes == null) return;
        _notesSyncCredentials = new NoteSyncCredentialStore(_options.StateDirectory);
        var backupDir = ResolveNotesSyncBackupDirectory();

        ICloudNoteStore? cloud = null;
        if (_settings.NotesSyncEnabled && !_options.NotesSqliteStage1)
        {
            var creds = _notesSyncCredentials.Load();
            if (creds != null)
                cloud = new JianguoyunClient(creds.Account, creds.AppPassword);
        }

        _notes.ConfigureSync(backupDir, cloud);
        _notes.Changed += OnNotesChangedForSync;

        _notesSyncDebounce = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _notesSyncDebounce.Tick += async (_, _) =>
        {
            _notesSyncDebounce.Stop();
            await TriggerNotesSyncAsync();
        };

        _notesSyncPeriodic = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(Random.Shared.Next(0, 25))
        };
        _notesSyncPeriodic.Tick += async (_, _) => await TriggerNotesSyncAsync();

        if (_settings.NotesSyncEnabled && cloud != null)
        {
            _notesSyncPeriodic.Start();
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4));
                if (!_quitting) await TriggerNotesSyncAsync();
            });
        }
    }

    private void OnNotesChangedForSync()
    {
        if (_quitting || _notes?.IsSyncEnabled != true || _notes.SyncCoordinator?.IsPaused == true) return;
        _notesSyncDebounce?.Stop();
        _notesSyncDebounce?.Start();
    }

    private async Task TriggerNotesSyncAsync()
    {
        if (_quitting || _notes?.IsSyncEnabled != true || _notes.SyncCoordinator == null) return;
        if (_notes.SyncCoordinator.IsPaused) return;
        _notesSyncCts?.Cancel();
        _notesSyncCts = new CancellationTokenSource();
        try
        {
            await _notes.SyncCoordinator.SyncOnceAsync(_notesSyncCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _store.Log(error); }
    }

    private void ShutdownNotesSync()
    {
        if (_notes != null) _notes.Changed -= OnNotesChangedForSync;
        _notesSyncDebounce?.Stop();
        _notesSyncPeriodic?.Stop();
        _notesSyncCts?.Cancel();
        _notes?.ShutdownSync();
    }

    private void AddNotesSyncSettingsCard(Panel group)
    {
        if (_notes == null) return;
        _notesSyncCredentials ??= new NoteSyncCredentialStore(_options.StateDirectory);
        var card = new NotesSyncSettingsView(
            _notes,
            _notesSyncCredentials,
            () => string.IsNullOrWhiteSpace(_settings.NotesSyncDeviceAlias) ? "电脑 A" : _settings.NotesSyncDeviceAlias,
            enabled =>
            {
                _settings = _settings with { NotesSyncEnabled = enabled };
                SaveSettings();
                if (enabled) _notesSyncPeriodic?.Start();
                else _notesSyncPeriodic?.Stop();
            });
        group.Children.Add(card);
    }
}
