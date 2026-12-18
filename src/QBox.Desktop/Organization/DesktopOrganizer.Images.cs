using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private readonly Dictionary<string, ImageSource?> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _imageSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _changedImages = new(StringComparer.OrdinalIgnoreCase);
    private int _imageRevision;

    private IEnumerable<(string Target, int PixelSize)> ImageRequests(bool looseOnly = false)
    {
        if (_snapshot is not { } snapshot || _hidden) yield break;
        var screens = Screen.AllScreens.ToDictionary(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase);
        var primary = Screen.PrimaryScreen!;
        Screen ScreenFor(string? name) => name != null ? screens.GetValueOrDefault(name) ?? primary : primary;
        var loose = _state.LooseLayout.ToDictionary(item => item.Target, StringComparer.OrdinalIgnoreCase);
        var assigned = _state.Assignments.ToDictionary(item => item.Target, item => item.BoxId, StringComparer.OrdinalIgnoreCase);
        var sizes = _state.Fences.ToDictionary(fence => fence.Id, fence =>
            (int)Math.Round(DesktopBoxWindow.IconSize(fence.ViewMode) * DesktopDisplay.Dpi(ScreenFor(fence.Monitor))));
        var canvasSizes = screens.Values.Where(screen => _canvases.ContainsKey(screen.DeviceName)).ToDictionary(
            screen => screen.DeviceName, screen => ScreenMetrics(screen, snapshot, _state.LooseIconSize).IconSize,
            StringComparer.OrdinalIgnoreCase);
        foreach (var icon in snapshot.Icons)
        {
            if (assigned.TryGetValue(icon.Target, out var box))
            {
                if (!looseOnly && sizes.TryGetValue(box, out var size)) yield return (icon.Target, size);
            }
            else if (_state.LooseIconsVisible && loose.TryGetValue(icon.Target, out var position) &&
                canvasSizes.TryGetValue(position.Monitor, out var size))
            {
                yield return (icon.Target, size);
            }
        }
    }

    private void LoadMissingImages(bool refresh = false, bool resizing = false)
    {
        if (refresh)
        {
            // 手动刷新重新读取图标，已显示的位图保留到同一目标的新图标返回。
            _icons.ReleaseIdleCache();
            _imageRevision++;
        }
        var wanted = ImageRequests().ToArray();
        var live = new Dictionary<string, int>(wanted.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var request in wanted) live[request.Target] = request.PixelSize;
        if (resizing) _icons.CancelObsoleteSizes(live);
        foreach (var target in _imageSizes.Keys.Where(target => !live.ContainsKey(target)).ToArray())
        {
            _imageSizes.Remove(target);
            _images.Remove(target);
        }

        var revision = _imageRevision;
        foreach (var (path, size) in wanted)
        {
            if (!refresh && _imageSizes.GetValueOrDefault(path) == size) continue;
            _imageSizes[path] = size;
            if (!refresh && _icons.TryGetCached(path, out var cached, size, desktop: true))
            {
                SetImage(path, cached);
                continue;
            }

            // 缩放或重新挂载后，只接受当前目标的尺寸和会话对应的结果。
            _icons.Load(path, image => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!_disposed && _imageRevision == revision && _imageSizes.GetValueOrDefault(path) == size)
                    SetImage(path, image);
            }), size, desktop: true);
        }
    }

    private void SetImage(string target, ImageSource? image)
    {
        if (image == null || ReferenceEquals(_images.GetValueOrDefault(target), image)) return;
        _images[target] = image;
        _changedImages.Add(target);
        if (!_imageRefreshTimer.IsEnabled) _imageRefreshTimer.Start();
    }

    private void RefreshImages()
    {
        _imageRefreshTimer.Stop();
        foreach (var canvas in _canvases.Values) canvas.PresentImages(_images, _changedImages);
        foreach (var box in _windows.Values) box.PresentImages(_images, _changedImages);
        _changedImages.Clear();
    }

    private void ResetImages()
    {
        _imageRefreshTimer.Stop();
        _changedImages.Clear();
        _imageSizes.Clear();
        _images.Clear();
        _imageRevision++;
    }
}
