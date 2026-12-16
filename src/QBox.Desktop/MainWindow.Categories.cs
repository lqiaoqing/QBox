using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QBox.Core.Search;

namespace QBox.Desktop;

public partial class MainWindow
{
    private static readonly (SearchCategory Type, string Title)[] CategoryOrder =
    [
        (SearchCategory.All, "全部"), (SearchCategory.Folder, "文件夹"), (SearchCategory.Document, "文档"),
        (SearchCategory.Image, "图片"), (SearchCategory.Video, "视频"), (SearchCategory.Audio, "音频"),
        (SearchCategory.Archive, "压缩包"), (SearchCategory.Code, "代码"), (SearchCategory.Application, "应用"),
        (SearchCategory.File, "文件")
    ];
    private readonly List<(RadioButton Tab, TextBlock Count)> _categoryControls = [];
    private SearchCategory _category, _displayedCategory;
    private SearchCategories? _categoryCounts;

    private void InitializeCategories()
    {
        foreach (var (type, title) in CategoryOrder)
        {
            var count = new TextBlock { FontSize = 12, Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            count.SetResourceReference(ForegroundProperty, "WarmMuted");
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            label.Children.Add(new TextBlock { Text = title });
            label.Children.Add(count);
            var tab = new RadioButton
            {
                Content = label, Style = (Style)FindResource("CategoryTab"), Tag = type,
                Width = title.Length == 3 ? 98 : 86, IsChecked = type == SearchCategory.All
            };
            tab.Click += (_, _) => SelectCategory(type);
            CategoryTabs.Children.Add(tab);
            _categoryControls.Add((tab, count));
        }
    }

    private async void SelectCategory(SearchCategory type)
    {
        FocusQueryBox();
        if (_category == type || QueryBox.Text.Length == 0) return;
        _category = type;
        _autoFillTimer.Stop();
        _limit = SearchChromeLayout.ResultLimit(_chrome.Kind);
        // 放宽分类时旧选中项可能排在首批 200 条之后，按已知数量一次取回，避免预览先跳到第一条。
        if (_chrome.Kind == SearchChromeKind.Full && _categoryCounts != null && Results.SelectedItem != null)
            _limit = SearchChromeLayout.NextLimit(_chrome.Kind, _limit, _categoryCounts[type]);
        ArrangeCategories();
        await SearchAsync();
    }

    private void RefreshCategories()
    {
        // 试验版原生引擎只返回截断后的结果，不能用这些结果推算全量分类。
        CategoryBar.Visibility = ResultsPane.Visibility == Visibility.Visible && QueryBox.Text.Length > 0 &&
            (_rustEngine == null || Volatile.Read(ref _rustDisabled) != 0) ? Visibility.Visible : Visibility.Collapsed;
        if (CategoryBar.Visibility != Visibility.Visible) return;
        for (var i = 0; i < CategoryOrder.Length; i++)
        {
            var (type, title) = CategoryOrder[i];
            var (tab, count) = _categoryControls[i];
            var total = _categoryCounts?[type];
            count.Text = total switch
            {
                null => "…",
                >= 1000000 => $"{total / 10000}万",
                >= 10000 => $"{total / 10000.0:0.#}万",
                _ => total.ToString()
            };
            var description = total.HasValue ? $"{title} · {total:N0} 项" : title;
            tab.ToolTip = description;
            AutomationProperties.SetName(tab, description);
        }
        ArrangeCategories();
    }

    private void OnCategoryBarSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeCategories();

    private void ArrangeCategories()
    {
        // 固定每个标签的宽度，计数变化不会挤走相邻按钮。窄窗口优先保留全部和当前分类。
        var space = CategoryBar.ActualWidth;
        var overflow = _categoryControls.Sum(c => c.Tab.Width) > space;
        MoreCategories.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        if (overflow) space -= MoreCategories.Width;
        foreach (var (tab, _) in _categoryControls)
        {
            tab.IsChecked = (SearchCategory)tab.Tag == _category;
            if (tab.IsChecked == true) space -= tab.Width;
        }
        foreach (var (tab, _) in _categoryControls)
        {
            var active = tab.IsChecked == true;
            tab.Visibility = active || space >= tab.Width ? Visibility.Visible : Visibility.Collapsed;
            if (!active && tab.Visibility == Visibility.Visible) space -= tab.Width;
        }
    }

    private void OnMoreCategories(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreCategories, Placement = PlacementMode.Bottom };
        for (var i = 0; i < CategoryOrder.Length; i++)
        {
            if (_categoryControls[i].Tab.Visibility == Visibility.Visible) continue;
            var (type, title) = CategoryOrder[i];
            var item = new MenuItem { Header = _categoryCounts == null ? title : $"{title}     {_categoryCounts[type]:N0}" };
            item.Click += (_, _) => SelectCategory(type);
            menu.Items.Add(item);
        }
        MoreCategories.ContextMenu = menu;
        menu.Closed += (_, _) => MoreCategories.ContextMenu = null;
        menu.IsOpen = true;
    }
}
