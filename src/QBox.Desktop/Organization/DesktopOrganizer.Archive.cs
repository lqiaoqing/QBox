using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using QBox.Core.Organization;
using QBox.Windows;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private ArchiveRow[] _preview = [];
    private ArchiveBatch? _batch;
    private bool _previewReady;
    private CancellationTokenSource? _archiving;

    private FrameworkElement BuildArchive()
    {
        var page = new DockPanel();
        var header = new StackPanel();
        header.Children.Add(Label("先预览文件去向，再确认归档。", 14, "WarmMuted"));
        var actions = new WrapPanel();
        actions.Children.Add(Button("移动文件到收纳目录…", () => _ = RunStorageCommandAsync(restore: false)));
        actions.Children.Add(Button("恢复已收纳文件…", () => _ = RunStorageCommandAsync(restore: true)));
        var choose = Button("设置分类目录…", EditDestinations);
        choose.IsEnabled = _archiving == null;
        actions.Children.Add(choose);
        var rules = Button("文件名规则…", EditNameRules);
        rules.IsEnabled = _archiving == null;
        actions.Children.Add(rules);
        var preview = Button("预览桌面", () => _ = PreviewAsync());
        preview.IsEnabled = _archiving == null;
        actions.Children.Add(preview);
        var history = Button("归档历史…", ShowHistory);
        history.IsEnabled = _archiving == null;
        actions.Children.Add(history);
        if (_archiving != null) actions.Children.Add(Button("取消任务", () => _archiving?.Cancel()));
        if (_previewReady)
        {
            var run = Button(_storagePreviewRoot == null ? "确认并归档" : "确认并收纳", () => _ = ApplyAsync());
            run.IsEnabled = _archiving == null && _preview.Any(row => row.CanSelect);
            actions.Children.Add(run);
        }
        if (_batch is { StorageRoot: null })
        {
            var batch = _batch;
            var undo = Button("撤销本批", () => _ = RunBatchAsync(token => _archive.Undo(batch.Id, token)));
            undo.IsEnabled = _archiving == null && batch.Entries.Any(entry => entry.Status == ArchiveStatus.Moved);
            actions.Children.Add(undo);
            if (batch.Entries.Any(entry => entry.Status is ArchiveStatus.Pending or ArchiveStatus.Copied or ArchiveStatus.Review or ArchiveStatus.RetainedBoth))
            {
                var recover = Button("核对中断记录", () => _ = RunBatchAsync(_ => _archive.Reconcile(batch.Id)));
                recover.IsEnabled = _archiving == null;
                actions.Children.Add(recover);
            }
        }
        header.Children.Add(actions);
        if (_previewReady && _storagePreviewRoot != null)
        {
            var refresh = Button("重新预览桌面", () =>
            {
                _previewReady = false;
                _ = RunStorageCommandAsync(restore: false);
            });
            refresh.IsEnabled = _archiving == null;
            actions.Children.Add(refresh);
            header.Children.Add(Label(_storagePreviewRoot, 13, "WarmMuted"));
            header.Children.Add(Label(string.Join(" · ", DesktopArchivePlanner.StorageCategories.Select(category =>
                $"{category} {_preview.Count(row => row.Category == category && row.CanSelect)} 项")), 13, "WarmMuted"));
        }
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);

        if (_previewReady)
        {
            var grid = CreateArchiveGrid();
            var checkbox = new FrameworkElementFactory(typeof(CheckBox));
            checkbox.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            checkbox.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(ArchiveRow.CanSelect)));
            checkbox.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(nameof(ArchiveRow.Selected)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            grid.Columns.Add(new DataGridTemplateColumn { Header = "选中", CellTemplate = new DataTemplate { VisualTree = checkbox }, Width = 58 });
            AddColumn(grid, "分类", nameof(ArchiveRow.Category), 76);
            AddColumn(grid, "源文件", nameof(ArchiveRow.Source));
            AddColumn(grid, "目标路径", nameof(ArchiveRow.Destination));
            AddColumn(grid, "说明", nameof(ArchiveRow.Detail), 130);
            grid.ItemsSource = _preview;
            grid.IsEnabled = _archiving == null;
            page.Children.Add(grid);
        }
        else if (_batch != null)
        {
            var rows = _batch.Entries.Select(entry => new ArchiveResultRow(entry.Source.Path, entry.Destination,
                StatusName(entry.Status), entry.Detail ?? "")).ToArray();
            var grid = CreateArchiveGrid();
            grid.ItemsSource = rows;
            AddColumn(grid, "状态", nameof(ArchiveResultRow.Status), 95);
            AddColumn(grid, "源文件", nameof(ArchiveResultRow.Source));
            AddColumn(grid, "目标文件", nameof(ArchiveResultRow.Destination));
            AddColumn(grid, "说明", nameof(ArchiveResultRow.Detail), 150);
            var menu = new ContextMenu();
            var showSource = new MenuItem { Header = "定位原位置" };
            var showDestination = new MenuItem { Header = "定位目标位置" };
            showSource.Click += (_, _) => { if (grid.SelectedItem is ArchiveResultRow row) RevealArchivePath(row.Source); };
            showDestination.Click += (_, _) => { if (grid.SelectedItem is ArchiveResultRow row) RevealArchivePath(row.Destination); };
            menu.Items.Add(showSource);
            menu.Items.Add(showDestination);
            grid.ContextMenu = menu;
            page.Children.Add(grid);
        }
        else page.Children.Add(Label("点击「预览桌面」查看可整理的普通文件。", 14, "WarmMuted"));
        return page;
    }

    private void RevealArchivePath(string path)
    {
        var target = File.Exists(path) ? path : Path.GetDirectoryName(path);
        if (target != null) _reveal(target);
    }

    private static DataGrid CreateArchiveGrid()
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, EnableRowVirtualization = true, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal
        };
        grid.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        grid.SetResourceReference(Control.ForegroundProperty, "WarmInk");
        var row = new Style(typeof(DataGridRow));
        row.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("WarmSurface")));
        row.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("WarmInk")));
        var selected = new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("WarmSelected")));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("WarmSelectedText")));
        row.Triggers.Add(selected);
        grid.RowStyle = row;
        return grid;
    }

    private static void AddColumn(DataGrid grid, string header, string path, double? width = null)
    {
        var display = new Style(typeof(TextBlock));
        display.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        display.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(path)));
        grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path),
            Width = width is { } pixels ? new DataGridLength(pixels) : new DataGridLength(1, DataGridLengthUnitType.Star), ElementStyle = display });
    }

    private Dictionary<string, string> Destinations()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "QBox 归档");
        return DesktopArchivePlanner.Categories.ToDictionary(category => category, category =>
            _state.Destinations.TryGetValue(category, out var path) ? path : Path.Combine(root, category));
    }

    private void EditDestinations()
    {
        var destinations = Destinations();
        var fields = new Dictionary<string, TextBox>();
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Resources[typeof(Button)] = _owner.FindResource("WarmButton");
        panel.Resources[typeof(TextBox)] = _owner.FindResource("WarmSettingsTextBox");
        var dialog = new Window { Owner = _owner, Content = panel, Title = "归档分类目录",
            SizeToContent = SizeToContent.Height, Width = 585, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        foreach (var (category, folder) in destinations)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var field = new TextBox { Text = folder, Margin = new Thickness(0, 0, 6, 4) };
            fields.Add(category, field);
            var browse = Button("选择…", () =>
            {
                var picker = new Microsoft.Win32.OpenFolderDialog();
                if (picker.ShowDialog(dialog) == true) field.Text = picker.FolderName;
            });
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            var label = Label(category);
            label.Width = 65;
            row.Children.Add(label);
            row.Children.Add(field);
            panel.Children.Add(row);
        }
        var info = Label("", 13, "WarmMuted");
        panel.Children.Add(info);
        var save = Button("保存分类目录", () =>
        {
            try
            {
                var paths = fields.ToDictionary(item => item.Key, item => Path.GetFullPath(item.Value.Text.Trim()));
                foreach (var path in paths.Values)
                {
                    DesktopArchiveFileSystem.ValidateLocalPath(path, allowMissing: true);
                    if (File.Exists(path)) throw new IOException("归档目标必须是文件夹。");
                }
                if (!Save(_state with { Destinations = paths })) return;
                _previewReady = false;
                dialog.DialogResult = true;
            }
            catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error)) { info.Text = error.Message; }
        });
        save.IsDefault = true;
        panel.Children.Add(save);
        if (dialog.ShowDialog() == true) RefreshPage();
    }

    private async Task PreviewAsync()
    {
        if (_archiving != null) return;
        var destinations = Destinations();
        var rules = _state.NameRules ?? [];
        await RunArchiveAsync(async token =>
        {
            var rows = await Task.Run(() => _archive.Preview(destinations, rules), token);
            token.ThrowIfCancellationRequested();
            _preview = rows.Select(item => new ArchiveRow(item)).ToArray();
            _storagePreviewRoot = null;
            _previewReady = true;
            _batch = null;
            Report($"找到 {_preview.Count(row => row.CanSelect)} 个可归档文件。");
        });
    }

    private void EditNameRules()
    {
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(Label("每行填一条规则，例如 *.log=文档。按从上到下的顺序使用第一条匹配规则。"));
        panel.Children.Add(Label("可选分类为图片、文档、压缩包、其他。", 13, "WarmMuted"));
        var input = new TextBox { AcceptsReturn = true, MinHeight = 136, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = string.Join(Environment.NewLine, (_state.NameRules ?? []).Select(rule => rule.Pattern + "=" + rule.Category)) };
        input.SetResourceReference(FrameworkElement.StyleProperty, "WarmSettingsTextBox");
        panel.Children.Add(input);
        var message = Label("", 13, "WarmMuted");
        panel.Children.Add(message);
        var dialog = new Window { Owner = _owner, Title = "归档文件名规则", Content = panel, Width = 510,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
        var save = Button("保存规则", () =>
        {
            var rules = new List<ArchiveNameRule>();
            foreach (var line in input.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var split = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (split.Length != 2 || split[0].Length is 0 or > 256 || split[0].IndexOfAny(['/', '\\', ':']) != -1 ||
                    !DesktopArchivePlanner.Categories.Contains(split[1]))
                {
                    message.Text = "无法识别规则：" + line;
                    return;
                }
                rules.Add(new(split[0], split[1]));
            }
            if (!Save(_state with { NameRules = [.. rules] })) return;
            _previewReady = false;
            dialog.DialogResult = true;
        });
        save.SetResourceReference(FrameworkElement.StyleProperty, "WarmButton");
        panel.Children.Add(save);
        if (dialog.ShowDialog() == true) RefreshPage();
    }

    private async Task ApplyAsync()
    {
        var selected = _preview.Where(row => row.Selected && row.CanSelect).Select(row => row.Item with { Selected = true }).ToArray();
        if (selected.Length == 0) { Report("请先勾选要归档的文件。"); return; }
        if (_storagePreviewRoot is { } root)
        {
            await ApplyStorageAsync(root, selected);
            return;
        }
        if (MessageBox.Show(_owner, $"按预览路径移动已勾选的 {selected.Length} 个文件？", "确认归档", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunBatchAsync(token => _archive.Apply(selected, token));
    }

    private Task RunBatchAsync(Func<CancellationToken, ArchiveBatch> run) => RunArchiveAsync(async token =>
    {
        _batch = await Task.Run(() => run(token), CancellationToken.None);
        _previewReady = false;
        _preview = [];
        var counts = _batch.Entries.GroupBy(entry => entry.Status).Select(group => $"{StatusName(group.Key)} {group.Count()}");
        Report(string.Join(" · ", counts));
    });

    private async Task RunArchiveAsync(Func<CancellationToken, Task> run)
    {
        if (_archiving != null || _disposed) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _archiving = cancellation;
        Report("正在处理…");
        RefreshPage();
        try { await _storageStartup; await run(cancellation.Token); }
        catch (OperationCanceledException) { Report("已取消。"); }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is InvalidOperationException or System.Text.Json.JsonException)
        {
            _log(error);
            Report(error.Message);
        }
        finally
        {
            _archiving = null;
            RefreshPage();
        }
    }

    private void ShowHistory()
    {
        try
        {
            var history = _archive.History().Where(batch => batch.StorageRoot == null).ToArray();
            if (history.Length == 0) { Report("暂无归档历史。"); return; }
            var panel = new DockPanel { Margin = new Thickness(12) };
            var filter = new TextBox { ToolTip = "按文件名、路径或日期筛选历史", Margin = new Thickness(0, 0, 0, 8) };
            filter.SetResourceReference(FrameworkElement.StyleProperty, "WarmSettingsTextBox");
            DockPanel.SetDock(filter, Dock.Top);
            panel.Children.Add(filter);
            var all = history.Select(batch => new HistoryRow(batch)).ToArray();
            var list = new ListBox { ItemsSource = all, DisplayMemberPath = nameof(HistoryRow.Label) };
            list.SetResourceReference(Control.ForegroundProperty, "WarmInk");
            list.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            filter.TextChanged += (_, _) =>
            {
                var term = filter.Text.Trim();
                list.ItemsSource = all.Where(row => row.Label.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                    || row.Batch.Entries.Any(entry => entry.Source.Path.Contains(term, StringComparison.OrdinalIgnoreCase)
                        || entry.Destination.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
                list.SelectedIndex = list.Items.Count == 0 ? -1 : 0;
            };
            panel.Children.Add(list);
            var dialog = new Window { Owner = _owner, Title = "归档历史", Width = 440, Height = 320, Content = panel,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dialog.SetResourceReference(Control.BackgroundProperty, "WarmSurface");
            void Choose()
            {
                if (list.SelectedItem is not HistoryRow row) return;
                _batch = row.Batch;
                _previewReady = false;
                dialog.DialogResult = true;
            }
            list.MouseDoubleClick += (_, _) => Choose();
            list.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) Choose(); };
            list.SelectedIndex = 0;
            if (dialog.ShowDialog() == true) RefreshPage();
        }
        catch (Exception error) when (DesktopArchiveFileSystem.IsFileError(error) || error is System.Text.Json.JsonException)
        {
            _log(error);
            Report("部分归档记录无法读取，记录文件已保留。");
        }
    }

    private static string StatusName(ArchiveStatus status) => status switch
    {
        ArchiveStatus.Moved => "已归档", ArchiveStatus.Restored => "已撤销", ArchiveStatus.Skipped => "已跳过",
        ArchiveStatus.RetainedBoth => "两处均保留", ArchiveStatus.Copied => "已复制待核对",
        ArchiveStatus.Pending => "未完成", _ => "待核对"
    };

    private sealed class ArchiveRow(ArchivePlanItem item)
    {
        public ArchivePlanItem Item { get; } = item;
        public bool Selected { get; set; } = item.Selected;
        public bool CanSelect => Item.SkipReason == null && Item.Destination != null;
        public string Source => Item.Source.Path;
        public string Destination => Item.Destination ?? "";
        public string Category => Item.Category;
        public string Detail => Item.SkipReason ?? "";
    }

    private sealed record ArchiveResultRow(string Source, string Destination, string Status, string Detail);
    private sealed record HistoryRow(ArchiveBatch Batch)
    {
        public string Label => $"{Batch.Created:g}   {Batch.Entries.Length} 个文件";
    }
}
