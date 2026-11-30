using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace QBox.Desktop.Translation;

public partial class TranslationInstallWindow : Window
{
    private static readonly TranslationComponent[] Components = Enum.GetValues<TranslationComponent>();
    private readonly TranslationService _service;
    private readonly Action<Exception> _log;
    private CancellationTokenSource? _operation;

    internal TranslationInstallWindow(TranslationService service, Action<Exception> log, bool importModel)
    {
        InitializeComponent();
        _service = service;
        _log = log;
        RefreshRows();
        if (importModel) Loaded += (_, _) => ChooseImport(TranslationComponent.Model);
    }

    private void RefreshRows()
    {
        Rows.Children.Clear();
        foreach (var component in Components)
        {
            var info = _service.Installer.GetStatus(component);
            var title = ComponentName(component);
            var hasCache = _service.Installer.HasCachedPackage(component);
            var left = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            left.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Foreground = Brushes.Black });
            left.Children.Add(new TextBlock { Text = info.Installed ? $"已安装 · {info.Bytes / 1048576d:0.#} MB"
                : hasCache ? "未安装 · 有下载缓存" : "未安装",
                Foreground = Brushes.DimGray, Margin = new Thickness(0, 2, 0, 0) });
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            if (!info.Installed) actions.Children.Add(ActionButton("下载", async () => await InstallAsync(component, null)));
            actions.Children.Add(ActionButton("导入…", () => ChooseImport(component)));
            if (info.Installed || hasCache)
                actions.Children.Add(ActionButton(info.Installed ? "卸载" : "清理缓存",
                    async () => await UninstallAsync(component, info.Installed)));
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            row.Children.Add(left);
            Rows.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(206, 215, 230)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8),
                Background = Brushes.White, Margin = new Thickness(0, 3, 0, 3), Child = row });
        }
        InstallAll.IsEnabled = Components.Any(component => !_service.Installer.GetStatus(component).Installed);
    }

    private static string ComponentName(TranslationComponent component) => component switch
    {
        TranslationComponent.Runtime => "llama-server 推理运行时",
        TranslationComponent.Model => TranslationModelInstaller.ModelLabel,
        _ => "ECDICT 离线词典"
    };

    private static Button ActionButton(string label, Action action)
    {
        var button = new Button { Content = label, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(5, 0, 0, 0) };
        button.Click += (_, _) => action();
        return button;
    }

    private async void ChooseImport(TranslationComponent component)
    {
        if (_operation != null) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择本地翻译组件",
            Filter = component switch
            {
                TranslationComponent.Runtime => "llama-server ZIP|*.zip",
                TranslationComponent.Model => "GGUF 模型或 ZIP|*.gguf;*.zip",
                _ => "ECDICT CSV 或 ZIP|*.csv;*.zip"
            }
        };
        if (dialog.ShowDialog(this) == true) await InstallAsync(component, dialog.FileName);
    }

    private Task InstallAsync(TranslationComponent component, string? path) =>
        RunAsync((progress, token) => InstallComponentAsync(component, path, progress, token));

    private Task InstallComponentAsync(TranslationComponent component, string? path,
        IProgress<TranslationInstallProgress> progress, CancellationToken token)
    {
        Task Install(CancellationToken current) => _service.Installer.InstallAsync(component, path, progress, current);
        return component == TranslationComponent.Dictionary ? Install(token) : _service.ChangeRuntimeAsync(Install, token);
    }

    private async void OnInstallAll(object sender, RoutedEventArgs e)
    {
        await RunAsync(async (progress, token) =>
        {
            foreach (var component in Components)
            {
                token.ThrowIfCancellationRequested();
                if (!_service.Installer.GetStatus(component).Installed)
                    await InstallComponentAsync(component, null, progress, token);
            }
        });
    }

    private Task UninstallAsync(TranslationComponent component, bool installed)
    {
        var name = ComponentName(component);
        var prompt = installed ? $"卸载 {name} 并清理下载缓存？" : $"清理 {name} 的下载缓存？";
        if (MessageBox.Show(this, prompt, Title, MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return Task.CompletedTask;
        return RunAsync(async (_, token) =>
        {
            Task Remove(CancellationToken cancellation) =>
                Task.Run(() => _service.Installer.Uninstall(component, cacheOnly: !installed), cancellation);
            if (!installed || component == TranslationComponent.Dictionary) await Remove(token);
            else await _service.ChangeRuntimeAsync(Remove, token);
        });
    }

    private async Task RunAsync(Func<IProgress<TranslationInstallProgress>, CancellationToken, Task> action)
    {
        if (_operation != null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        var progress = new Progress<TranslationInstallProgress>(value =>
        {
            if (!ReferenceEquals(_operation, operation)) return;
            Status.Text = value.Message;
            ProgressBar.IsIndeterminate = value.Percent == null;
            if (value.Percent != null) ProgressBar.Value = value.Percent.Value;
        });
        Rows.IsEnabled = InstallAll.IsEnabled = false;
        Cancel.Content = "取消操作";
        ProgressBar.IsIndeterminate = true;
        Status.Text = "正在处理…";
        try
        {
            await action(progress, operation.Token);
            ProgressBar.Value = 100;
            Status.Text = "操作完成。";
        }
        catch (OperationCanceledException) { Status.Text = "已取消。"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or InvalidDataException or System.Net.Http.HttpRequestException or Microsoft.VisualBasic.FileIO.MalformedLineException)
        {
            _log(error);
            Status.Text = error is System.Net.Http.HttpRequestException
                ? "下载失败，请检查网络或导入本地安装包。" : error.Message;
        }
        finally
        {
            _operation = null;
            ProgressBar.IsIndeterminate = false;
            Cancel.Content = "关闭";
            Rows.IsEnabled = true;
            RefreshRows();
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_operation == null) Close();
        else _operation.Cancel();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_operation == null) return;
        _operation.Cancel();
        e.Cancel = true;
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try { _service.Installer.OpenModelsFolder(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Status.Text = "无法打开模型目录。";
            _log(error);
        }
    }
}
