using System.Windows.Media;
using System.Windows.Threading;
using QBox.Core.Organization;
using Screen = System.Windows.Forms.Screen;

namespace QBox.Desktop.Organization;

internal sealed partial class DesktopOrganizer
{
    private Dictionary<string, ImageSource?> _images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _imageSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _changedImages = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<(string Target, int PixelSize)> ImageRequests()
    {
        if (_snapshot is not { } snapshot || _hidden) yield break;
        var screens = Screen.AllScreens.ToDictionary(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase);
        var primary = Screen.PrimaryScreen!;
        Screen ScreenFor(string? name) => name != null ? screens.GetValueOrDefault(name) ?? primary : primary;
        var assigned = _state.Assignments.ToDictionary(item => item.Target, item => item.BoxId, StringComparer.OrdinalIgnoreCase);
        var sizes = _state.Fences.ToDictionary(fence => fence.Id, fence =>
            (int)Math.Round(DesktopBoxWindow.IconSize(fence.ViewMode) * DesktopDisplay.Dpi(ScreenFor(fence.Monitor))));
        foreach (var icon in snapshot.Icons)
        {
            if (assigned.TryGetValue(icon.Target, out var box) && sizes.TryGetValue(box, out var size))
                yield return (icon.Target, size);
        }
    }

    private void LoadMissingImages()
    {
        var wanted = ImageRequests().ToArray();
        var live = wanted.Select(item => item.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var target in _imageSizes.Keys.Where(target => !live.Contains(target)).ToArray())
        {
            _imageSizes.Remove(target);
            _images.Remove(target);
        }

        foreach (var (path, size) in wanted)
        {
            if (_imageSizes.GetValueOrDefault(path) == size) continue;
            _imageSizes[path] = size;
            if (_icons.TryGetCached(path, out var cached, size, desktop: true))
            {
                SetImage(path, cached);
                continue;
            }

            var generation = _images;
            // 缩放或重新挂载后，只接受当前目标的尺寸和会话对应的结果。
            _icons.Load(path, image => _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!_disposed && ReferenceEquals(_images, generation) && _imageSizes.GetValueOrDefault(path) == size)
                    SetImage(path, image);
            }), size, desktop: true);
        }
    }

    private void SetImage(string target, ImageSource? image)
    {
        _images[target] = image;
        _changedImages.Add(target);
        if (!_imageRefreshTimer.IsEnabled) _imageRefreshTimer.Start();
    }

    private void RefreshImages()
    {
        _imageRefreshTimer.Stop();
        foreach (var box in _windows.Values) box.PresentImages(_images, _changedImages);
        _changedImages.Clear();
    }

    private void ResetImages()
    {
        _imageRefreshTimer.Stop();
        _changedImages.Clear();
        _imageSizes.Clear();
        _images = new(StringComparer.OrdinalIgnoreCase);
    }
}
