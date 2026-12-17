using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using QBox.Core.Organization;

namespace QBox.Desktop;

public partial class App : System.Windows.Application
{
    static App()
    {
        // 关闭 WPF 选区 Adorner 覆盖层，使 TextBox 能够以深蓝底白字（SelectionOpacity = 1）渲染选区，对齐 Windows 原生编辑框。
        AppContext.SetSwitch("Switch.System.Windows.Controls.Text.UseAdornerForTextboxSelectionRendering", false);
    }

    private Mutex? _instance;
    private EventWaitHandle? _show;
    private readonly List<EventWaitHandle> _desktopActions = [];
    private Task? _eventLoop;
    private CancellationTokenSource? _watch;
    private bool _ownsMutex;
    private DesktopStore? _store;
    private bool _workerMode;
    private string _appearance = QBoxTheme.Light;
    private bool _watchingAppearance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var options = DesktopOptions.Parse(e.Args);
            _workerMode = options.WorkerJob != null;
            _store = new(options.StateDirectory);
            if (options.WorkerJob != null)
            {
                var code = await Task.Run(() => IndexUpdateJob.RunWorker(options));
                Shutdown(code);
                return;
            }
            var identity = WindowsIdentity.GetCurrent().User?.Value + options.StateDirectory.ToUpperInvariant();
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
            _show = new(false, EventResetMode.AutoReset, @"Local\QBox.Show." + suffix);
            foreach (var command in DesktopActions.Commands)
                _desktopActions.Add(new(false, EventResetMode.AutoReset, @"Local\QBox.Organizer." + command.Argument + "." + suffix));
            _instance = new(true, @"Local\QBox.Desktop." + suffix, out _ownsMutex);
            if (!_ownsMutex)
            {
                if (options.OrganizerAction is { } action) _desktopActions[Array.FindIndex(DesktopActions.Commands, command => command.Action == action)].Set();
                // Windows 可能延后启动登录项，此时交给已运行的 QBox，避免把主窗口唤出。
                else if (!options.StartHidden) _show.Set();
                Shutdown();
                return;
            }
            var settings = _store.Load();
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) => QBoxTheme.Current.UpdateNativeFrame((Window)sender)));
            ChangeAppearance(settings.Appearance);
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _watchingAppearance = true;
            var window = new MainWindow(options, _store, settings);
            MainWindow = window;
            if (options.StartHidden) window.InitializeHidden();
            else window.Show();
            _watch = new();
            var token = _watch.Token;
            _eventLoop = Task.Run(() =>
            {
                WaitHandle[] handles = [token.WaitHandle, _show!, .. _desktopActions];
                while (!token.IsCancellationRequested)
                {
                    var index = WaitHandle.WaitAny(handles);
                    if (index == 0 || token.IsCancellationRequested) break;
                    if (index == 1) Dispatcher.BeginInvoke(window.ShowWorkbench);
                    else
                    {
                        var action = DesktopActions.Commands[index - 2].Action;
                        Dispatcher.BeginInvoke(() => window.DispatchDesktopAction(action));
                    }
                }
            }, token);
            if (options.OrganizerAction is { } initial)
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => window.DispatchDesktopAction(initial));
        }
        catch (Exception error)
        {
            _store?.Log(error);
            if (!_workerMode)
                System.Windows.MessageBox.Show("QBox 无法启动：" + error.Message, "QBox", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_watchingAppearance) SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _watch?.Cancel();
        _eventLoop?.GetAwaiter().GetResult();
        _show?.Dispose();
        foreach (var action in _desktopActions) action.Dispose();
        _watch?.Dispose();
        if (_ownsMutex) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }

    internal void ChangeAppearance(string? mode)
    {
        _appearance = QBoxTheme.Normalize(mode);
        QBoxTheme.Current.Apply(_appearance);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_appearance == QBoxTheme.FollowSystem) QBoxTheme.Current.Apply(_appearance);
        });
    }
}
