using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using QBox.Core.Organization;
using QBox.Core.Search;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer : IDisposable
{
    private readonly MainWindow _owner;
    private readonly DesktopArchiveService _archive;
    private readonly string _statePath;
    private readonly Action<Exception> _log;
    private readonly Action<string> _reveal;
    private readonly Func<string, bool> _setHotkey;
    private readonly Dictionary<Guid, DesktopBoxWindow> _windows = [];
    private readonly DispatcherTimer _layerTimer;
    private readonly CancellationTokenSource _lifetime = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private DesktopOrganization _state = DesktopOrganization.Empty;
    private DesktopWindowLayer? _layer;
    private bool _hidden;
    private bool _disposed;
    private bool _arrangeQueued;
    private string? _loadFailure;
    private TextBlock? _message;
    private ContentControl? _body;
    private int _tab;
    private readonly List<RadioButton> _tabButtons = [];
    private Guid? _selectedGroup;
    private string _filter = "";
    private string _status = "";

    internal DesktopOrganizer(MainWindow owner, string directory, Action<Exception> log,
        Action<string> reveal, Func<string, bool> setHotkey)
    {
        _owner = owner;
        _log = log;
        _reveal = reveal;
        _setHotkey = setHotkey;
        _statePath = Path.Combine(directory, "desktop-organization.json");
        _archive = new(DesktopArchiveFileSystem.CurrentDesktop, directory);
        ReadState();
        _layerTimer = new(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(650) };
        _layerTimer.Tick += (_, _) => Arrange();
    }

    internal void Start()
    {
        if (_state.Enabled && !_setHotkey(_state.Hotkey)) Report("桌面整理快捷键不可用，可从托盘开启格子。");
        SyncWindows();
        _storageStartup = RefreshStorageAsync(recover: true);
        _ = EnsureIconViewAsync();
    }

    private void ReadState()
    {
        if (!File.Exists(_statePath)) return;
        try
        {
            var state = JsonSerializer.Deserialize<DesktopOrganization>(File.ReadAllBytes(_statePath), Json);
            if (state is not { Version: 1, Groups: not null, Boxes: not null, Destinations: not null, Hotkey: not null } ||
                !ValidLayout(state.Groups, state.Boxes, state.Layouts ?? []) ||
                (state.IconLayout ?? []).Any(box => box is not { Name.Length: > 0, GroupId: null, Folder: null } ||
                    !double.IsFinite(box.Left) || !double.IsFinite(box.Top) || !double.IsFinite(box.Width) ||
                    !double.IsFinite(box.Height) || box.Width < 190 || box.Height < 114) ||
                (state.IconLayout ?? []).Select(box => box.Id).Distinct().Count() != (state.IconLayout?.Length ?? 0) ||
                (state.IconAssignments ?? []).Any(item => item is not { Target.Length: > 0 } ||
                    !(state.IconLayout ?? []).Any(box => box.Id == item.BoxId)) ||
                (state.IconAssignments ?? []).Select(item => item.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
                    (state.IconAssignments?.Length ?? 0) ||
                (state.NameRules ?? []).Any(rule => rule is not { Pattern.Length: > 0 }
                    || !DesktopArchivePlanner.Categories.Contains(rule.Category)))
                throw new InvalidDataException("桌面整理配置格式无效");
            _state = state;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            _loadFailure = "桌面整理配置读取失败。可保留原文件并重建。";
            _log(error);
        }
    }

    private bool Save(DesktopOrganization next)
    {
        if (_loadFailure != null)
        {
            Report(_loadFailure);
            return false;
        }
        try
        {
            DesktopStore.WriteJson(_statePath, next);
            _state = next;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log(error);
            Report("无法保存桌面整理配置，请检查数据目录。");
            return false;
        }
    }

    private void RebuildState()
    {
        try
        {
            File.Move(_statePath, _statePath + "." + Guid.NewGuid().ToString("N") + ".bak");
            _loadFailure = null;
            Report("旧配置已保存为备份。");
            if (_owner.FindName("ToolHost") is ContentControl host) host.Content = Build();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report(error.Message); }
    }

    internal FrameworkElement Build()
    {
        var shell = new DockPanel { Margin = new Thickness(24, 16, 24, 12) };
        shell.Resources[typeof(Button)] = _owner.FindResource("WarmButton");
        shell.Resources[typeof(TextBox)] = _owner.FindResource("WarmSettingsTextBox");
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = Label("桌面整理", 24);
        title.FontWeight = FontWeights.SemiBold;
        header.Children.Add(title);
        var tabs = new WrapPanel();
        var names = new[] { "格子", "项目分组", "归档" };
        _tabButtons.Clear();
        for (var index = 0; index < names.Length; index++)
        {
            var tab = index;
            var choice = new RadioButton { Content = names[index], GroupName = "DesktopOrganizationTabs",
                Style = (Style)_owner.FindResource("WarmSettingsTab"), IsChecked = _tab == index };
            choice.Checked += (_, _) =>
            {
                if (_tab == tab) return;
                _tab = tab;
                RefreshPage();
            };
            _tabButtons.Add(choice);
            tabs.Children.Add(choice);
        }
        header.Children.Add(tabs);
        _message = Label(_status, 13, "WarmMuted");
        header.Children.Add(_message);
        if (_loadFailure != null)
        {
            header.Children.Add(Label(_loadFailure));
            header.Children.Add(Button("保留备份并重建", RebuildState));
        }
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);
        _body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        shell.Children.Add(_body);
        RefreshPage();
        return shell;
    }

    private void RefreshPage()
    {
        if (_disposed || _body == null) return;
        if (_tabButtons.Count > _tab) _tabButtons[_tab].IsChecked = true;
        _body.Content = _tab switch { 1 => BuildGroups(), 2 => BuildArchive(), _ => BuildBoxes() };
    }

    private FrameworkElement BuildBoxes()
    {
        var page = new StackPanel();
        var actions = new WrapPanel();
        actions.Children.Add(Button("一键整理桌面", () => _ = RunCommandAsync(DesktopAction.Organize)));
        actions.Children.Add(Button("恢复桌面", () => _ = RunCommandAsync(DesktopAction.Restore)));
        actions.Children.Add(Button("新建桌面格子", () => _ = RunCommandAsync(DesktopAction.NewBox)));
        actions.Children.Add(Button(_state.Enabled ? "关闭桌面格子" : "启用桌面格子", () => Enable(!_state.Enabled)));
        actions.Children.Add(Button(_hidden ? "恢复显示" : "收起全部", Toggle));
        actions.Children.Add(Button("新建引用格子", () => CreateGroup(show: true)));
        actions.Children.Add(Button("映射文件夹", AddFolderBox));
        actions.Children.Add(Button("重试显示", () => { _hidden = false; SyncWindows(); _ = EnsureIconViewAsync(); RefreshPage(); }));
        page.Children.Add(actions);
        AddLayoutControls(page);

        var options = new WrapPanel();
        var startup = new CheckBox { Content = "登录 Windows 时启动 QBox", IsChecked = _state.StartWithWindows, Margin = new Thickness(2, 8, 14, 8) };
        startup.Click += (_, _) => { SetStartup(startup.IsChecked == true); startup.IsChecked = _state.StartWithWindows; };
        options.Children.Add(startup);
        var hotkey = new TextBox { Text = _state.Hotkey, Width = 150, ToolTip = "例如 Ctrl+Shift+D，留空禁用", Margin = new Thickness(0, 1, 6, 6) };
        options.Children.Add(hotkey);
        options.Children.Add(Button("保存收起快捷键", () => SaveHotkey(hotkey.Text)));
        page.Children.Add(options);
        var iconBoxesVisible = _state.Enabled && ShowIconBoxes && !_hidden && !_shellUnavailable;
        if (_state.Boxes.Length == 0 && _storageBoxes.Length == 0 && (IconLayout.Length == 0 || !iconBoxesVisible))
            page.Children.Add(Label("创建普通格子，或选择一个现有文件夹显示到桌面。", 14, "WarmMuted"));
        foreach (var box in _state.Boxes)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
            row.Children.Add(Label(box.GroupId is { } groupId ? FindGroup(groupId)?.Name ?? box.Name : box.Name));
            if (box.Folder != null) row.Children.Add(Label(box.Folder, 13, "WarmMuted"));
            row.Children.Add(Button(box.Locked ? "解锁" : "锁定", () =>
            {
                var current = _state.Boxes.FirstOrDefault(item => item.Id == box.Id);
                if (current != null) UpdateBox(current with { Locked = !current.Locked });
            }));
            row.Children.Add(Button("移除格子", () => RemoveBox(box.Id)));
            page.Children.Add(row);
        }
        foreach (var box in _storageBoxes)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
            row.Children.Add(Label(box.Name + " · 收纳格子"));
            row.Children.Add(Button("打开收纳目录", () => _reveal(box.Folder!)));
            row.Children.Add(Button("重命名", () => RenameStorageBox(box.Id)));
            row.Children.Add(Button("解散并恢复文件", () => _ = RunStorageCommandAsync(restore: true, box.Folder)));
            page.Children.Add(row);
        }
        var iconRows = page;
        if (!iconBoxesVisible && IconLayout.Length > 0)
        {
            iconRows = new StackPanel();
            page.Children.Add(new Expander { Header = $"已保存的桌面图标格子（{IconLayout.Length} 个，未显示）",
                Content = iconRows, Margin = new Thickness(0, 10, 0, 0) });
        }
        foreach (var box in IconLayout)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 2) };
            row.Children.Add(Label(box.Name + " · 桌面图标"));
            row.Children.Add(Button("重命名", () => RenameIconBox(box.Id)));
            row.Children.Add(Button("解散格子", () => DissolveIconBox(box.Id)));
            iconRows.Children.Add(row);
        }
        return Scroll(page);
    }

    private FrameworkElement BuildGroups()
    {
        var page = new DockPanel();
        var actions = new WrapPanel();
        actions.Children.Add(Button("新建分组", () => CreateGroup(show: false)));
        DockPanel.SetDock(actions, Dock.Top);
        page.Children.Add(actions);
        var groups = new ComboBox
        {
            ItemsSource = _state.Groups, DisplayMemberPath = nameof(DesktopGroup.Name), SelectedValuePath = nameof(DesktopGroup.Id),
            MinWidth = 160, Margin = new Thickness(0, 4, 8, 5)
        };
        groups.SelectedValue = _selectedGroup;
        if (groups.SelectedIndex < 0 && _state.Groups.Length != 0) groups.SelectedIndex = 0;
        actions.Children.Add(groups);
        var detail = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        page.Children.Add(detail);
        void ShowGroup()
        {
            _selectedGroup = (groups.SelectedItem as DesktopGroup)?.Id;
            detail.Content = groups.SelectedItem is DesktopGroup group ? BuildGroup(group) : Label("从搜索结果加入分组，或先新建一个分组。");
        }
        groups.SelectionChanged += (_, _) => ShowGroup();
        ShowGroup();
        return page;
    }

    private FrameworkElement BuildGroup(DesktopGroup group)
    {
        var panel = new DockPanel { AllowDrop = true };
        panel.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
            e.Handled = true;
        };
        panel.Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(group.Id, paths); };
        var tools = new WrapPanel();
        var filter = new TextBox { Text = _filter, Width = 170, ToolTip = "搜索组内项目", Margin = new Thickness(0, 0, 8, 6) };
        tools.Children.Add(filter);
        tools.Children.Add(Button("添加文件…", () => AddGroupFiles(group)));
        tools.Children.Add(Button("添加文件夹…", () => { if (PickFolder() is { } folder) AddPaths(group.Id, [folder]); }));
        tools.Children.Add(Button("显示到桌面", () => ShowGroupBox(group)));
        tools.Children.Add(Button("重命名", () =>
        {
            if (Prompt("重命名分组", group.Name) is { } name) ReplaceGroup(group with { Name = name });
        }));
        tools.Children.Add(Button("分组上移", () => MoveGroup(group, -1)));
        tools.Children.Add(Button("分组下移", () => MoveGroup(group, 1)));
        tools.Children.Add(Button("移除分组", () =>
        {
            if (MessageBox.Show(_owner, "移除分组和它的桌面格子？原文件会保留。", "桌面整理", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            Update(_state with { Groups = _state.Groups.Where(item => item.Id != group.Id).ToArray(),
                Boxes = _state.Boxes.Where(box => box.GroupId != group.Id).ToArray(),
                Layouts = (_state.Layouts ?? []).Select(layout => layout with
                {
                    Boxes = layout.Boxes.Where(box => box.GroupId != group.Id).ToArray()
                }).ToArray() });
        }));
        DockPanel.SetDock(tools, Dock.Top);
        panel.Children.Add(tools);
        var list = new ListBox { DisplayMemberPath = nameof(DesktopReference.Name) };
        list.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        list.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is DesktopReference item) OpenReference(item); };
        list.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && list.SelectedItem is DesktopReference item) OpenReference(item); };
        var menu = new ContextMenu();
        void ItemAction(string title, Action<DesktopReference> action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => { if (list.SelectedItem is DesktopReference reference) action(reference); };
            menu.Items.Add(item);
        }
        ItemAction("打开", OpenReference);
        ItemAction("在资源管理器中定位", item => { if (item.AppId == null) _reveal(item.Target); });
        ItemAction("重新定位文件…", item =>
        {
            var open = new OpenFileDialog();
            if (open.ShowDialog(_owner) == true) Relocate(group, item, open.FileName);
        });
        ItemAction("重新定位文件夹…", item => { if (PickFolder() is { } folder) Relocate(group, item, folder); });
        ItemAction("上移", item => MoveItem(group, item, -1));
        ItemAction("下移", item => MoveItem(group, item, 1));
        ItemAction("移出分组", item => ReplaceGroup(group with { Items = group.Items.Where(candidate => !candidate.Matches(item)).ToArray() }));
        list.ContextMenu = menu;
        void Filter() => list.ItemsSource = group.Items.Where(item => item.Name.Contains(_filter, StringComparison.CurrentCultureIgnoreCase)
            || item.Target.Contains(_filter, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.AppId == null && !File.Exists(item.Target) && !Directory.Exists(item.Target)
                ? item with { Name = item.Name + "（路径失效）" } : item).ToArray();
        filter.TextChanged += (_, _) => { _filter = filter.Text; Filter(); };
        Filter();
        panel.Children.Add(list);
        return panel;
    }

    internal MenuItem BuildAddToGroupMenu(SearchCandidate candidate)
    {
        var root = new MenuItem { Header = "加入桌面项目分组" };
        var reference = new DesktopReference(candidate.Name, candidate.Target, candidate.Arguments, candidate.AppUserModelId,
            candidate.AppUserModelId != null || candidate.Id.StartsWith("ntfs:", StringComparison.Ordinal) ? candidate.Id : null);
        foreach (var group in _state.Groups)
        {
            var add = new MenuItem { Header = group.Name };
            add.Click += (_, _) => AddReferences(group.Id, [reference]);
            root.Items.Add(add);
        }
        var create = new MenuItem { Header = "新建分组…" };
        create.Click += (_, _) => CreateGroup(show: false, reference);
        root.Items.Add(create);
        return root;
    }

    private void CreateGroup(bool show, DesktopReference? initial = null)
    {
        var name = Prompt(show ? "新建普通格子" : "新建项目分组", "");
        if (name == null) return;
        var group = new DesktopGroup(Guid.NewGuid(), name, initial == null ? [] : [initial]);
        _selectedGroup = group.Id;
        if (show)
        {
            _hidden = false;
            Update(_state with { Enabled = true, Groups = [.. _state.Groups, group],
                Boxes = [.. _state.Boxes, NewBox(name, group.Id, null)] });
        }
        else Update(_state with { Groups = [.. _state.Groups, group] });
        Report($"已创建「{name}」。");
    }

    private void ShowGroupBox(DesktopGroup group)
    {
        _hidden = false;
        var boxes = _state.Boxes.Any(box => box.GroupId == group.Id)
            ? _state.Boxes : [.. _state.Boxes, NewBox(group.Name, group.Id, null)];
        Update(_state with { Enabled = true, Boxes = boxes });
    }

    private void AddFolderBox()
    {
        var folder = PickFolder();
        if (folder == null) return;
        var name = Prompt("文件夹格子名称", ReferenceName(folder));
        if (name == null) return;
        _hidden = false;
        Update(_state with { Enabled = true, Boxes = [.. _state.Boxes, NewBox(name, null, folder)] });
    }

    private DesktopBox NewBox(string name, Guid? group, string? folder) =>
        new(Guid.NewGuid(), name, group, folder, null, Left: 24 + _state.Boxes.Length % 7 * 32, Top: 40 + _state.Boxes.Length % 7 * 28);

    private void AddGroupFiles(DesktopGroup group)
    {
        var picker = new OpenFileDialog { Multiselect = true };
        if (picker.ShowDialog(_owner) == true) AddPaths(group.Id, picker.FileNames);
    }

    private void AddPaths(Guid group, string[] paths) => AddReferences(group,
        paths.Where(path => File.Exists(path) || Directory.Exists(path)).Select(path =>
            new DesktopReference(ReferenceName(path), Path.TrimEndingDirectorySeparator(path))));

    private static string ReferenceName(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

    private void AddReferences(Guid id, IEnumerable<DesktopReference> references)
    {
        if (FindGroup(id) is not { } group) return;
        var next = references.Aggregate(group, (current, reference) => current.Add(reference));
        if (next != group && ReplaceGroup(next)) Report($"已加入「{group.Name}」。");
    }

    private DesktopGroup? FindGroup(Guid id) => _state.Groups.FirstOrDefault(group => group.Id == id);
    private bool ReplaceGroup(DesktopGroup group) => Update(_state with
    {
        Groups = _state.Groups.Select(item => item.Id == group.Id ? group : item).ToArray()
    });

    private void MoveGroup(DesktopGroup group, int step)
    {
        var rows = _state.Groups.ToArray();
        var index = Array.IndexOf(rows, group);
        if (index < 0 || (uint)(index + step) >= (uint)rows.Length) return;
        (rows[index], rows[index + step]) = (rows[index + step], rows[index]);
        Update(_state with { Groups = rows });
    }

    private void MoveItem(DesktopGroup group, DesktopReference item, int step)
    {
        var rows = group.Items.ToArray();
        var index = Array.FindIndex(rows, reference => reference.Matches(item));
        if (index < 0 || (uint)(index + step) >= (uint)rows.Length) return;
        (rows[index], rows[index + step]) = (rows[index + step], rows[index]);
        ReplaceGroup(group with { Items = rows });
    }

    private void Relocate(DesktopGroup group, DesktopReference item, string path)
    {
        var replacement = new DesktopReference(ReferenceName(path), path);
        if (group.Items.Any(candidate => !candidate.Matches(item) && candidate.Matches(replacement)))
        {
            Report("目标已在该分组中。");
            return;
        }
        ReplaceGroup(group with { Items = group.Items.Select(candidate => candidate.Matches(item) ? replacement : candidate).ToArray() });
    }

    private async void OpenReference(DesktopReference item)
    {
        try
        {
            if (item.Target.StartsWith("::{", StringComparison.Ordinal))
            {
                using var shell = Process.Start(new ProcessStartInfo("explorer.exe", "shell:" + item.Target) { UseShellExecute = true });
                return;
            }
            if (item.IndexedId != null)
            {
                var kind = item.AppId != null ? SearchItemKind.Application : SearchItemKind.File;
                var candidate = new SearchCandidate(item.IndexedId, item.Name, item.Target, kind, item.Arguments, AppUserModelId: item.AppId);
                await Task.Run(() => ShellTargetLauncher.OpenIndexed(candidate, _lifetime.Token));
            }
            else
            {
                if (!Path.IsPathFullyQualified(item.Target) || (!File.Exists(item.Target) && !Directory.Exists(item.Target)))
                    throw new IOException("目标已移动或暂不可用，请在分组中重新定位。");
                using var process = Process.Start(new ProcessStartInfo(item.Target) { UseShellExecute = true, Arguments = item.Arguments ?? "" });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is InvalidOperationException)
        {
            _log(error);
            Report(error.Message);
            if (!_owner.IsVisible) MessageBox.Show(error.Message, "QBox 桌面整理", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private string? PickFolder()
    {
        var picker = new OpenFolderDialog { Title = "选择文件夹" };
        return picker.ShowDialog(_owner) == true ? picker.FolderName : null;
    }

    private string? Prompt(string title, string initial, Window? source = null)
    {
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Resources[typeof(Button)] = _owner.FindResource("WarmButton");
        panel.Resources[typeof(TextBox)] = _owner.FindResource("WarmSettingsTextBox");
        var input = new TextBox { Text = initial, MaxLength = 80, MinWidth = 280, Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(input);
        var owner = source?.IsVisible == true ? source : _owner.IsVisible ? _owner : null;
        var dialog = new Window
        {
            Owner = owner, Title = title, Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        dialog.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var save = Button("确定", () => { if (input.Text.Trim().Length != 0) dialog.DialogResult = true; });
        save.IsDefault = true;
        actions.Children.Add(save);
        var cancel = new Button { Content = "取消", IsCancel = true };
        actions.Children.Add(cancel);
        panel.Children.Add(actions);
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private static Button Button(string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 7, 6), Padding = new Thickness(10, 4, 10, 4) };
        button.Click += (_, _) => action();
        return button;
    }

    private TextBlock Label(string text, double font = 14, string brush = "WarmInk") => new()
    {
        Text = text, FontSize = font, Foreground = (Brush)_owner.FindResource(brush), Margin = new Thickness(0, 3, 10, 7),
        TextWrapping = TextWrapping.Wrap
    };

    private static ScrollViewer Scroll(UIElement content) => new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    private void Report(string message)
    {
        _status = message;
        if (_message != null) _message.Text = message;
    }
}
