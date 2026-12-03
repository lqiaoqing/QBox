using System.Runtime.InteropServices;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private bool _shellUnavailable;
    private ShellIconLoader? _boxIcons;
    private const string StartupDescription = "QBox 桌面整理启动项";

    private bool Update(DesktopOrganization state)
    {
        var wasEnabled = _state.Enabled;
        if (!Save(state)) return false;
        SyncWindows();
        if (wasEnabled != state.Enabled && !_setHotkey(state.Enabled ? state.Hotkey : ""))
            Report("快捷键不可用，仍可通过托盘操作。");
        RefreshPage();
        return true;
    }

    internal void Toggle()
    {
        if (!_state.Enabled) { Enable(true); return; }
        _hidden = !_hidden;
        if (_hidden) StopIconView();
        SyncWindows();
        if (!_hidden) _ = EnsureIconViewAsync();
        RefreshPage();
    }

    private void Enable(bool enabled)
    {
        _hidden = false;
        if (!enabled) StopIconView();
        Update(_state with { Enabled = enabled });
        if (enabled) _ = EnsureIconViewAsync();
    }

    private void SaveHotkey(string value)
    {
        var shortcut = value.Trim();
        if (!HotkeyRegistration.IsValidTranslateSetting(shortcut))
        {
            Report("请输入组合快捷键，例如 Ctrl+Shift+D。");
            return;
        }
        var previous = _state.Hotkey;
        if (!_setHotkey(shortcut))
        {
            Report("无法注册这个快捷键，请更换组合。");
            return;
        }
        if (!Save(_state with { Hotkey = shortcut })) _setHotkey(_state.Enabled ? previous : "");
        else
        {
            if (!_state.Enabled) _setHotkey("");
            Report("桌面格子快捷键已保存。");
        }
    }

    private void SyncWindows()
    {
        if (_disposed) return;
        var boxes = _state.Boxes.Concat(_storageBoxes).Concat(ShowIconBoxes ? IconLayout : []).ToArray();
        foreach (var id in _windows.Keys.Where(id => !_state.Enabled || !boxes.Any(box => box.Id == id)).ToArray())
        {
            _windows[id].Close();
            _windows.Remove(id);
        }
        if (!_state.Enabled || _hidden || (boxes.Length == 0 && !ShowIconBoxes))
        {
            foreach (var window in _windows.Values) window.Hide();
            StopLayer();
            return;
        }
        if (_layer == null)
        {
            _layer = new(QueueArrange);
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            _layerTimer.Start();
        }
        _boxIcons ??= new();
        foreach (var box in boxes)
        {
            if (!_windows.TryGetValue(box.Id, out var window))
            {
                var storage = _storageBoxes.Any(item => item.Id == box.Id);
                var icons = IconLayout.Any(item => item.Id == box.Id);
                window = new(box, FindGroup, SaveBoxPlacement, icons ? DissolveIconBox : RemoveBox, AddPaths, OpenReference, _reveal,
                    storage ? (id, paths) => DropForStorage(id, paths) : null,
                    storage ? () => _ = RunStorageCommandAsync(restore: true, box.Folder) : null,
                    storage ? () => RenameStorageBox(box.Id) : icons ? () => RenameIconBox(box.Id) : null,
                    icons ? GetIconItems : null, icons ? (id, paths) => _ = PlaceIconsInBoxAsync(id, paths) : null,
                    icons ? target => ReleaseIcon(target) : null, icons ? SetLooseDropSurface : null,
                    icons ? (action, window) => _ = RunCommandAsync(action, window) : null);
                _windows.Add(box.Id, window);
            }
            window.IconLoader = _boxIcons;
            if (!window.IsVisible)
            {
                window.Show();
                window.Place();
            }
            else _ = window.RefreshAsync();
        }
        SyncLooseIcons();
        Arrange();
    }

    private void SaveBoxPlacement(DesktopBox box)
    {
        if (IconLayout.Any(item => item.Id == box.Id))
            Save(_state with { IconLayout = IconLayout.Select(item => item.Id == box.Id ? box : item).ToArray() });
        else if (_storageBoxes.Any(item => item.Id == box.Id))
        {
            var saved = _state.StorageLayout ?? [];
            if (!Save(_state with { StorageLayout = [.. saved.Where(item => item.Id != box.Id), box] })) return;
            _storageBoxes = _storageBoxes.Select(item => item.Id == box.Id ? box : item).ToArray();
        }
        else Save(_state with { Boxes = _state.Boxes.Select(item => item.Id == box.Id ? box : item).ToArray() });
    }

    private void UpdateBox(DesktopBox box)
    {
        if (!Save(_state with { Boxes = _state.Boxes.Select(item => item.Id == box.Id ? box : item).ToArray() })) return;
        if (_windows.Remove(box.Id, out var old)) old.Close();
        SyncWindows();
        RefreshPage();
    }

    private void RemoveBox(Guid id) => Update(_state with { Boxes = _state.Boxes.Where(box => box.Id != id).ToArray() });

    private void QueueArrange()
    {
        if (_disposed || _arrangeQueued) return;
        _arrangeQueued = true;
        _owner.Dispatcher.BeginInvoke(() =>
        {
            _arrangeQueued = false;
            Arrange();
        });
    }

    private void Arrange()
    {
        if (_layer == null || _hidden || _disposed) return;
        var handles = _windows.Values.Select(window => window.Handle)
            .Concat(_looseIcons.Values.Where(window => window.IsVisible).Select(window => window.Handle))
            .Where(handle => handle != 0).ToArray();
        if (handles.Length == 0) return;
        if (!_layer.Arrange(handles))
        {
            foreach (var window in _windows.Values) window.Hide();
            StopIconView();
            if (!_shellUnavailable)
            {
                _shellUnavailable = true;
                Report("桌面暂不可用。可以继续使用工作台，或重试显示格子。");
            }
            return;
        }
        if (!_shellUnavailable) return;
        _shellUnavailable = false;
        foreach (var window in _windows.Values) { window.Show(); window.Place(); }
        Report("桌面格子已恢复。");
        _layer.Arrange(handles);
    }

    private void DisplayChanged(object? sender, EventArgs args) => _owner.Dispatcher.BeginInvoke(() =>
    {
        if (_disposed || _hidden) return;
        foreach (var window in _windows.Values.Where(window => window.IsVisible)) window.Place();
        if (_iconVisibility != null)
        {
            StopIconView();
            _ = EnsureIconViewAsync();
        }
        Arrange();
    });

    private void StopLayer()
    {
        StopIconView();
        _boxIcons?.Dispose();
        _boxIcons = null;
        if (_layer == null) return;
        _layerTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        _layer.Dispose();
        _layer = null;
        _shellUnavailable = false;
    }

    private void SetStartup(bool enabled)
    {
        var regularState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DesktopDefaults.StateFolder);
        if (!string.Equals(Path.GetDirectoryName(_statePath), regularState, StringComparison.OrdinalIgnoreCase))
        {
            Report("独立测试状态不写入 Windows 启动项。");
            return;
        }
        var before = _state.StartWithWindows;
        try
        {
            WriteStartup(enabled);
            if (!Save(_state with { StartWithWindows = enabled })) WriteStartup(before);
            else Report(enabled ? "登录 Windows 时将启动 QBox。" : "已移除 QBox 桌面整理启动项。");
        }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is COMException)
        {
            _log(error);
            Report("无法更新登录启动项：" + error.Message);
        }
    }

    private static void WriteStartup(bool enabled)
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        if (string.IsNullOrEmpty(folder)) throw new IOException("无法定位当前用户启动目录");
        var path = Path.Combine(folder, DesktopDefaults.StateFolder + ".Organizer.Startup.lnk");
        if (!enabled && !File.Exists(path)) return;
        var executable = Environment.ProcessPath ?? throw new IOException("无法定位 QBox.exe");
        if (!Path.GetFileName(executable).StartsWith("QBox", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请通过 QBox.exe 设置登录启动");
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows 快捷方式服务不可用");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic? link = null;
        try
        {
            link = shell.CreateShortcut(path);
            if (File.Exists(path) && (string)link.Description != StartupDescription)
                throw new IOException("同名启动快捷方式已存在");
            if (!enabled) { File.Delete(path); return; }
            link.Description = StartupDescription;
            link.TargetPath = executable;
            link.Arguments = "--start-hidden";
            link.WorkingDirectory = Path.GetDirectoryName(executable);
            link.Save();
        }
        finally
        {
            if (link != null) Marshal.FinalReleaseComObject((object)link);
            Marshal.FinalReleaseComObject((object)shell);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        StopLayer();
        foreach (var window in _windows.Values) window.Close();
        _windows.Clear();
        _lifetime.Dispose();
    }
}
