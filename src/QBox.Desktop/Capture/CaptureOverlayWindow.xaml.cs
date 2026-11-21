using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 全屏截图选区与标注窗口：支持多屏高 DPI 冻结、窗口/UI 元素探测、放大镜取色、矢量标注与贴图输出。
/// </summary>
public partial class CaptureOverlayWindow : Window
{
    private enum InteractionMode { Hovering, DraggingNew, MovingSelection, ResizingSelection, DrawingAnnotation }
    private enum ResizeEdge { None, NW, N, NE, E, SE, S, SW, W }

    private readonly CapturedScreen _screen;
    private readonly CaptureRegionHistory _regionHistory;
    private readonly UiElementInspector _inspector = new();
    private readonly Action<BitmapSource> _onCopy;
    private readonly Action<BitmapSource, double, double> _onPin;
    private readonly Action<BitmapSource> _onSave;

    private double _scaleX = 1.0, _scaleY = 1.0;
    private bool _detectElements = true;
    private bool _showRelativeCoords;
    private bool _showCursor;
    private CaptureColorFormat _colorFormat = CaptureColorFormat.Hex;

    private InteractionMode _mode = InteractionMode.Hovering;
    private ResizeEdge _resizeEdge = ResizeEdge.None;
    private CaptureRect _selection;
    private CaptureRect _dragOriginSelection;
    private int _dragStartPhysX, _dragStartPhysY;
    private int _lastHoverPhysX = int.MinValue, _lastHoverPhysY = int.MinValue;
    private long _lastHoverTick;
    private int _historyReuseCursor;

    private IReadOnlyList<CaptureRect> _hoverChain = [];
    private int _hoverChainIndex;

    private CaptureAnnotationTool _activeTool = CaptureAnnotationTool.None;
    private Color _activeColor = Color.FromRgb(0xE0, 0x31, 0x31);
    private double _activeThickness = 3.0;
    private int _stepCounter = 1;

    private readonly Stack<UIElement> _undoStack = new();
    private readonly Stack<UIElement> _redoStack = new();
    private UIElement? _activeShape;
    private Point _shapeStartDip;
    private Polyline? _activePolyline;
    private TextBox? _activeTextBox;

    private readonly WriteableBitmap _magnifierBitmap = new(15, 15, 96, 96, PixelFormats.Bgra32, null);
    private readonly byte[] _magnifierBuffer = new byte[15 * 15 * 4];

    internal CaptureOverlayWindow(
        CapturedScreen screen,
        CaptureRegionHistory regionHistory,
        Action<BitmapSource> onCopy,
        Action<BitmapSource, double, double> onPin,
        Action<BitmapSource> onSave)
    {
        _screen = screen;
        _regionHistory = regionHistory;
        _onCopy = onCopy;
        _onPin = onPin;
        _onSave = onSave;

        InitializeComponent();
        DesktopImage.Source = BitmapSource.Create(
            screen.Width, screen.Height, 96, 96, PixelFormats.Bgra32, null, screen.BgraPixels, screen.Stride);
        MagnifierImage.Source = _magnifierBitmap;

        if (screen.Cursor is { } cur)
        {
            CursorLayer.Source = BitmapSource.Create(
                cur.Width, cur.Height, 96, 96, PixelFormats.Bgra32, null, cur.BgraPixels, cur.Width * 4);
        }

        SourceInitialized += (_, _) =>
        {
            var ps = PresentationSource.FromVisual(this);
            _scaleX = ps?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            _scaleY = ps?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
            Left = _screen.VirtualLeft * _scaleX;
            Top = _screen.VirtualTop * _scaleY;
            Width = _screen.Width * _scaleX;
            Height = _screen.Height * _scaleY;
            UpdateOverlayVisuals();
        };
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            UpdateUndoRedoButtons();
            // 唤起瞬间立刻探测当前光标位置，无需先移动鼠标即可自动吸附。
            var (cx, cy) = ScreenCapture.GetCursorPosition();
            var localX = Math.Clamp(cx - _screen.VirtualLeft, 0, _screen.Width - 1);
            var localY = Math.Clamp(cy - _screen.VirtualTop, 0, _screen.Height - 1);
            UpdateHoverTarget(localX, localY);
            UpdateMagnifier(localX, localY, new Point(localX * _scaleX, localY * _scaleY));
        };
    }

    private (int X, int Y) DipToPhysical(Point dip) =>
        (Math.Clamp((int)Math.Round(dip.X / _scaleX), 0, _screen.Width),
         Math.Clamp((int)Math.Round(dip.Y / _scaleY), 0, _screen.Height));

    private Rect PhysicalToDipRect(CaptureRect rect) =>
        new(rect.X * _scaleX, rect.Y * _scaleY, rect.Width * _scaleX, rect.Height * _scaleY);

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var dip = e.GetPosition(RootGrid);
        var (px, py) = DipToPhysical(dip);

        if (_mode == InteractionMode.Hovering)
        {
            UpdateHoverTarget(px, py);
            UpdateMagnifier(px, py, dip);
            return;
        }

        if (_mode == InteractionMode.DraggingNew)
        {
            _selection = CaptureRect.FromPoints(_dragStartPhysX, _dragStartPhysY, px, py)
                .ClampTo(0, 0, _screen.Width, _screen.Height);
            UpdateOverlayVisuals();
            UpdateMagnifier(px, py, dip);
            return;
        }

        if (_mode == InteractionMode.MovingSelection)
        {
            var dx = px - _dragStartPhysX;
            var dy = py - _dragStartPhysY;
            _selection = _dragOriginSelection.MoveBy(dx, dy, 0, 0, _screen.Width, _screen.Height);
            UpdateOverlayVisuals();
            return;
        }

        if (_mode == InteractionMode.ResizingSelection)
        {
            _selection = ComputeResizedRect(_dragOriginSelection, _resizeEdge, px - _dragStartPhysX, py - _dragStartPhysY);
            UpdateOverlayVisuals();
            UpdateMagnifier(px, py, dip);
            return;
        }

        if (_mode == InteractionMode.DrawingAnnotation && _activeShape != null)
        {
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);
            UpdateActiveAnnotation(localDip);
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOverToolbar(e.OriginalSource as DependencyObject)) return;
        CommitActiveTextBox();

        var dip = e.GetPosition(RootGrid);
        var (px, py) = DipToPhysical(dip);

        if (_mode == InteractionMode.Hovering)
        {
            _dragStartPhysX = px;
            _dragStartPhysY = py;
            _mode = InteractionMode.DraggingNew;
            CaptureMouse();
            return;
        }

        if (_selection.IsEmpty) return;

        // 优先检测 8 个缩放手柄（仅在未激活绘图工具或点中手柄时）
        var edge = HitTestHandle(dip);
        if (edge != ResizeEdge.None)
        {
            _resizeEdge = edge;
            _dragOriginSelection = _selection;
            _dragStartPhysX = px;
            _dragStartPhysY = py;
            _mode = InteractionMode.ResizingSelection;
            CaptureMouse();
            return;
        }

        if (_activeTool != CaptureAnnotationTool.None && _selection.Contains(px, py))
        {
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);
            StartAnnotation(localDip);
            return;
        }

        if (_selection.Contains(px, py))
        {
            if (e.ClickCount == 2)
            {
                ExecuteCopy();
                return;
            }
            _dragOriginSelection = _selection;
            _dragStartPhysX = px;
            _dragStartPhysY = py;
            _mode = InteractionMode.MovingSelection;
            CaptureMouse();
        }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_mode == InteractionMode.DraggingNew)
        {
            ReleaseMouseCapture();
            if (_selection.Width < 4 || _selection.Height < 4)
            {
                // 单击未拖出选区：直接选中当前悬停探测到的窗口/元素
                if (_hoverChain.Count > 0)
                    _selection = _hoverChain[Math.Clamp(_hoverChainIndex, 0, _hoverChain.Count - 1)];
            }
            FinalizeSelectionOrReset();
            return;
        }

        if (_mode is InteractionMode.MovingSelection or InteractionMode.ResizingSelection)
        {
            ReleaseMouseCapture();
            _mode = InteractionMode.Hovering; // 暂借状态流转
            FinalizeSelectionOrReset();
            return;
        }

        if (_mode == InteractionMode.DrawingAnnotation)
        {
            ReleaseMouseCapture();
            _activeShape = null;
            _activePolyline = null;
            _mode = InteractionMode.Hovering;
            FinalizeSelectionOrReset();
        }
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activeTextBox != null)
        {
            CommitActiveTextBox();
            return;
        }
        if (!_selection.IsEmpty)
        {
            // 右键先重置回自由悬停探测（类似 PixPin 右键重选），再次右键退出截图。
            _selection = default;
            _activeTool = CaptureAnnotationTool.None;
            AnnotationCanvas.Children.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _mode = InteractionMode.Hovering;
            UpdateOverlayVisuals();
            return;
        }
        Close();
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mode == InteractionMode.Hovering && _selection.IsEmpty && _hoverChain.Count > 1)
        {
            _hoverChainIndex = Math.Clamp(_hoverChainIndex + (e.Delta > 0 ? 1 : -1), 0, _hoverChain.Count - 1);
            UpdateOverlayVisuals();
            e.Handled = true;
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_activeTextBox != null)
        {
            if (e.Key == Key.Escape)
            {
                AnnotationCanvas.Children.Remove(_activeTextBox);
                _activeTextBox = null;
                e.Handled = true;
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
            {
                CommitActiveTextBox();
                e.Handled = true;
            }
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        if (key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (key == Key.Enter && !_selection.IsEmpty)
        {
            e.Handled = true;
            ExecuteCopy();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.T && !_selection.IsEmpty)
        {
            e.Handled = true;
            ExecutePin();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.S && !_selection.IsEmpty)
        {
            e.Handled = true;
            ExecuteSave();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.Z)
        {
            e.Handled = true;
            UndoAnnotation();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.Y)
        {
            e.Handled = true;
            RedoAnnotation();
            return;
        }

        // 悬停探测快捷键
        if (key == Key.Tab && _selection.IsEmpty)
        {
            _detectElements = !_detectElements;
            _lastHoverPhysX = int.MinValue;
            _lastHoverTick = 0;
            var (cx, cy) = ScreenCapture.GetCursorPosition();
            UpdateHoverTarget(cx - _screen.VirtualLeft, cy - _screen.VirtualTop);
            e.Handled = true;
            return;
        }
        if (key == Key.Oem3) // ` 键开关光标图层
        {
            _showCursor = !_showCursor;
            UpdateCursorLayer();
            e.Handled = true;
            return;
        }
        if (key == Key.H)
        {
            ShortcutHintCard.Visibility = ShortcutHintCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            e.Handled = true;
            return;
        }
        if (key == Key.P)
        {
            _showRelativeCoords = !_showRelativeCoords;
            UpdateSizeBadge();
            e.Handled = true;
            return;
        }
        if (key == Key.R && _regionHistory.Count > 0)
        {
            var idx = (mods & ModifierKeys.Shift) != 0
                ? (_historyReuseCursor + 1) % _regionHistory.Count
                : 0;
            _historyReuseCursor = idx;
            if (_regionHistory.GetAt(idx) is { } hist)
            {
                _selection = hist.ClampTo(0, 0, _screen.Width, _screen.Height);
                FinalizeSelectionOrReset();
            }
            e.Handled = true;
            return;
        }
        if (key is Key.LeftShift or Key.RightShift && _selection.IsEmpty)
        {
            _colorFormat = _colorFormat == CaptureColorFormat.Hex ? CaptureColorFormat.Rgb : CaptureColorFormat.Hex;
            var dip = Mouse.GetPosition(RootGrid);
            var (px, py) = DipToPhysical(dip);
            UpdateMagnifier(px, py, dip);
            return;
        }
        if (key == Key.C && _selection.IsEmpty)
        {
            var (px, py) = DipToPhysical(Mouse.GetPosition(RootGrid));
            var (r, g, b) = _screen.GetPixel(px, py);
            Clipboard.SetText(CaptureFormatting.FormatColor(r, g, b, _colorFormat));
            e.Handled = true;
            return;
        }
        if (mods == ModifierKeys.None && key is Key.W or Key.A or Key.S or Key.D)
        {
            var (dx, dy) = key switch { Key.W => (0, -1), Key.S => (0, 1), Key.A => (-1, 0), _ => (1, 0) };
            ScreenCapture.MoveCursorBy(dx, dy);
            e.Handled = true;
        }
    }

    private void FinalizeSelectionOrReset()
    {
        if (_selection.Width >= 4 && _selection.Height >= 4)
        {
            _mode = InteractionMode.MovingSelection; // 标记为已选区状态，允许调工具和拖拽
            _mode = (InteractionMode)99; // 已选定空闲态（不处于拖拽中）
            MagnifierPanel.Visibility = Visibility.Collapsed;
            UpdateOverlayVisuals();
        }
        else
        {
            _selection = default;
            _mode = InteractionMode.Hovering;
            UpdateOverlayVisuals();
        }
    }

    private void UpdateHoverTarget(int px, int py)
    {
        var now = Environment.TickCount64;
        if (_hoverChain.Count > 0 && Math.Abs(px - _lastHoverPhysX) <= 3 && Math.Abs(py - _lastHoverPhysY) <= 3)
            return;
        if (_hoverChain.Count > 0 && now - _lastHoverTick < 25)
            return;
        _lastHoverPhysX = px;
        _lastHoverPhysY = py;
        _lastHoverTick = now;
        _hoverChain = _inspector.HitTestHierarchy(_screen, px, py, _detectElements);
        _hoverChainIndex = 0;
        UpdateOverlayVisuals();
    }

    protected override void OnClosed(EventArgs e)
    {
        _inspector.Dispose();
        base.OnClosed(e);
    }

    private void UpdateCursorLayer()
    {
        if (!_showCursor || _screen.Cursor is not { } cur)
        {
            CursorLayer.Visibility = Visibility.Collapsed;
            return;
        }
        CursorLayer.Width = cur.Width * _scaleX;
        CursorLayer.Height = cur.Height * _scaleY;
        CursorLayer.HorizontalAlignment = HorizontalAlignment.Left;
        CursorLayer.VerticalAlignment = VerticalAlignment.Top;
        CursorLayer.Margin = new Thickness(cur.X * _scaleX, cur.Y * _scaleY, 0, 0);
        CursorLayer.Visibility = Visibility.Visible;
    }

    private void UpdateOverlayVisuals()
    {
        var activeRect = !_selection.IsEmpty
            ? _selection
            : (_hoverChain.Count > 0 ? _hoverChain[Math.Clamp(_hoverChainIndex, 0, _hoverChain.Count - 1)] : default);

        var fullDip = new Rect(0, 0, _screen.Width * _scaleX, _screen.Height * _scaleY);
        if (activeRect.IsEmpty)
        {
            MaskPath.Data = new RectangleGeometry(fullDip);
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionBar.Visibility = Visibility.Collapsed;
            StyleBar.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            return;
        }

        var dipRect = PhysicalToDipRect(activeRect);
        MaskPath.Data = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(fullDip),
            new RectangleGeometry(dipRect));

        Canvas.SetLeft(SelectionBorder, dipRect.Left);
        Canvas.SetTop(SelectionBorder, dipRect.Top);
        SelectionBorder.Width = dipRect.Width;
        SelectionBorder.Height = dipRect.Height;
        SelectionBorder.Visibility = Visibility.Visible;

        AnnotationCanvas.HorizontalAlignment = HorizontalAlignment.Left;
        AnnotationCanvas.VerticalAlignment = VerticalAlignment.Top;
        AnnotationCanvas.Margin = new Thickness(dipRect.Left, dipRect.Top, 0, 0);
        AnnotationCanvas.Width = dipRect.Width;
        AnnotationCanvas.Height = dipRect.Height;

        UpdateSizeBadge(activeRect, dipRect);

        var selectedIdle = !_selection.IsEmpty && _mode != InteractionMode.DraggingNew;
        SetHandlesVisibility(selectedIdle ? Visibility.Visible : Visibility.Collapsed, dipRect);
        PositionToolbars(selectedIdle, dipRect);
    }

    private void UpdateSizeBadge(CaptureRect? rectOpt = null, Rect? dipOpt = null)
    {
        var rect = rectOpt ?? (!_selection.IsEmpty ? _selection : (_hoverChain.Count > 0 ? _hoverChain[Math.Clamp(_hoverChainIndex, 0, _hoverChain.Count - 1)] : default));
        if (rect.IsEmpty) { SizeBadge.Visibility = Visibility.Collapsed; return; }
        var dip = dipOpt ?? PhysicalToDipRect(rect);
        var x = _showRelativeCoords ? rect.X : rect.X + _screen.VirtualLeft;
        var y = _showRelativeCoords ? rect.Y : rect.Y + _screen.VirtualTop;
        var modeTag = _selection.IsEmpty && _hoverChain.Count > 0
            ? (_detectElements ? $"智能 {_hoverChainIndex + 1}/{_hoverChain.Count} · " : $"窗口 {_hoverChainIndex + 1}/{_hoverChain.Count} · ")
            : "";
        SizeText.Text = $"{modeTag}{x},{y}  {rect.Width} × {rect.Height} px";
        SizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var top = dip.Top - SizeBadge.DesiredSize.Height - 6;
        if (top < 4) top = dip.Top + 6;
        Canvas.SetLeft(SizeBadge, Math.Clamp(dip.Left, 4, Math.Max(4, Width - SizeBadge.DesiredSize.Width - 4)));
        Canvas.SetTop(SizeBadge, top);
        SizeBadge.Visibility = Visibility.Visible;
    }

    private void SetHandlesVisibility(Visibility vis, Rect dipRect = default)
    {
        var handles = new[] { HandleNW, HandleN, HandleNE, HandleE, HandleSE, HandleS, HandleSW, HandleW };
        if (vis != Visibility.Visible)
        {
            foreach (var h in handles) h.Visibility = Visibility.Collapsed;
            return;
        }
        var pts = new[]
        {
            new Point(dipRect.Left, dipRect.Top),
            new Point(dipRect.Left + dipRect.Width / 2, dipRect.Top),
            new Point(dipRect.Right, dipRect.Top),
            new Point(dipRect.Right, dipRect.Top + dipRect.Height / 2),
            new Point(dipRect.Right, dipRect.Bottom),
            new Point(dipRect.Left + dipRect.Width / 2, dipRect.Bottom),
            new Point(dipRect.Left, dipRect.Bottom),
            new Point(dipRect.Left, dipRect.Top + dipRect.Height / 2)
        };
        for (var i = 0; i < handles.Length; i++)
        {
            handles[i].Visibility = Visibility.Visible;
            Canvas.SetLeft(handles[i], pts[i].X - 4);
            Canvas.SetTop(handles[i], pts[i].Y - 4);
        }
    }

    private void PositionToolbars(bool show, Rect dipRect)
    {
        if (!show)
        {
            ActionBar.Visibility = Visibility.Collapsed;
            StyleBar.Visibility = Visibility.Collapsed;
            return;
        }
        ActionBar.Visibility = Visibility.Visible;
        ActionBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var barW = ActionBar.DesiredSize.Width;
        var barH = ActionBar.DesiredSize.Height;

        var left = Math.Clamp(dipRect.Right - barW, 8, Math.Max(8, Width - barW - 8));
        var below = dipRect.Bottom + 8;
        var above = dipRect.Top - barH - 8;
        var top = below + barH <= Height - 8 ? below : (above >= 8 ? above : Math.Max(8, dipRect.Bottom - barH - 8));
        Canvas.SetLeft(ActionBar, left);
        Canvas.SetTop(ActionBar, top);

        if (_activeTool is not (CaptureAnnotationTool.None or CaptureAnnotationTool.Eraser))
        {
            StyleBar.Visibility = Visibility.Visible;
            StyleBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var styleTop = top + barH + 6 <= Height - 8 ? top + barH + 6 : top - StyleBar.DesiredSize.Height - 6;
            Canvas.SetLeft(StyleBar, Math.Clamp(left, 8, Math.Max(8, Width - StyleBar.DesiredSize.Width - 8)));
            Canvas.SetTop(StyleBar, styleTop);
        }
        else
        {
            StyleBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateMagnifier(int px, int py, Point dip)
    {
        const int half = 7;
        for (var dy = -half; dy <= half; dy++)
        {
            for (var dx = -half; dx <= half; dx++)
            {
                var (r, g, b) = _screen.GetPixel(px + dx, py + dy);
                var idx = ((dy + half) * 15 + (dx + half)) * 4;
                _magnifierBuffer[idx] = b;
                _magnifierBuffer[idx + 1] = g;
                _magnifierBuffer[idx + 2] = r;
                _magnifierBuffer[idx + 3] = 255;
            }
        }
        _magnifierBitmap.WritePixels(new Int32Rect(0, 0, 15, 15), _magnifierBuffer, 15 * 4, 0);

        var (cr, cg, cb) = _screen.GetPixel(px, py);
        MagCoordText.Text = $"({px + _screen.VirtualLeft}, {py + _screen.VirtualTop})";
        MagColorSwatch.Background = new SolidColorBrush(Color.FromRgb(cr, cg, cb));
        MagColorText.Text = CaptureFormatting.FormatColor(cr, cg, cb, _colorFormat);

        MagnifierPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var mw = MagnifierPanel.DesiredSize.Width;
        var mh = MagnifierPanel.DesiredSize.Height;
        var left = dip.X + 18 + mw <= Width ? dip.X + 18 : dip.X - mw - 18;
        var top = dip.Y + 18 + mh <= Height ? dip.Y + 18 : dip.Y - mh - 18;
        Canvas.SetLeft(MagnifierPanel, Math.Max(4, left));
        Canvas.SetTop(MagnifierPanel, Math.Max(4, top));
        MagnifierPanel.Visibility = Visibility.Visible;
    }

    private ResizeEdge HitTestHandle(Point dip)
    {
        var rect = PhysicalToDipRect(_selection);
        const double hit = 9;
        bool Near(double a, double b) => Math.Abs(a - b) <= hit;
        if (Near(dip.X, rect.Left) && Near(dip.Y, rect.Top)) return ResizeEdge.NW;
        if (Near(dip.X, rect.Right) && Near(dip.Y, rect.Top)) return ResizeEdge.NE;
        if (Near(dip.X, rect.Right) && Near(dip.Y, rect.Bottom)) return ResizeEdge.SE;
        if (Near(dip.X, rect.Left) && Near(dip.Y, rect.Bottom)) return ResizeEdge.SW;
        if (Near(dip.X, rect.Left + rect.Width / 2) && Near(dip.Y, rect.Top)) return ResizeEdge.N;
        if (Near(dip.X, rect.Right) && Near(dip.Y, rect.Top + rect.Height / 2)) return ResizeEdge.E;
        if (Near(dip.X, rect.Left + rect.Width / 2) && Near(dip.Y, rect.Bottom)) return ResizeEdge.S;
        if (Near(dip.X, rect.Left) && Near(dip.Y, rect.Top + rect.Height / 2)) return ResizeEdge.W;
        return ResizeEdge.None;
    }

    private CaptureRect ComputeResizedRect(CaptureRect orig, ResizeEdge edge, int dx, int dy)
    {
        var left = orig.X;
        var top = orig.Y;
        var right = orig.Right;
        var bottom = orig.Bottom;
        if (edge is ResizeEdge.NW or ResizeEdge.W or ResizeEdge.SW) left = Math.Min(right - 4, left + dx);
        if (edge is ResizeEdge.NE or ResizeEdge.E or ResizeEdge.SE) right = Math.Max(left + 4, right + dx);
        if (edge is ResizeEdge.NW or ResizeEdge.N or ResizeEdge.NE) top = Math.Min(bottom - 4, top + dy);
        if (edge is ResizeEdge.SW or ResizeEdge.S or ResizeEdge.SE) bottom = Math.Max(top + 4, bottom + dy);
        return new CaptureRect(left, top, right - left, bottom - top).ClampTo(0, 0, _screen.Width, _screen.Height);
    }

    private void StartAnnotation(Point localDip)
    {
        _shapeStartDip = localDip;
        if (_activeTool == CaptureAnnotationTool.Eraser)
        {
            var hit = VisualTreeHelper.HitTest(AnnotationCanvas, localDip)?.VisualHit;
            for (var cur = hit; cur != null && !ReferenceEquals(cur, AnnotationCanvas); cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is UIElement elem && AnnotationCanvas.Children.Contains(elem))
                {
                    AnnotationCanvas.Children.Remove(elem);
                    UpdateUndoRedoButtons();
                    break;
                }
            }
            return;
        }

        if (_activeTool == CaptureAnnotationTool.NumberStep)
        {
            var badge = new Grid { Width = 24, Height = 24 };
            badge.Children.Add(new Ellipse { Fill = new SolidColorBrush(_activeColor), Stroke = Brushes.White, StrokeThickness = 1.5 });
            badge.Children.Add(new TextBlock { Text = (_stepCounter++).ToString(), Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            Canvas.SetLeft(badge, localDip.X - 12);
            Canvas.SetTop(badge, localDip.Y - 12);
            AddAnnotationElement(badge);
            return;
        }

        if (_activeTool == CaptureAnnotationTool.Text)
        {
            var box = new TextBox
            {
                Background = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                Foreground = new SolidColorBrush(_activeColor),
                BorderBrush = new SolidColorBrush(_activeColor),
                BorderThickness = new Thickness(1),
                FontSize = 14 + _activeThickness * 1.5,
                FontWeight = FontWeights.SemiBold,
                MinWidth = 80,
                AcceptsReturn = true
            };
            Canvas.SetLeft(box, localDip.X);
            Canvas.SetTop(box, localDip.Y);
            AnnotationCanvas.Children.Add(box);
            _activeTextBox = box;
            box.LostKeyboardFocus += (_, _) => CommitActiveTextBox();
            box.Focus();
            return;
        }

        _mode = InteractionMode.DrawingAnnotation;
        CaptureMouse();
        var brush = new SolidColorBrush(_activeColor);

        if (_activeTool == CaptureAnnotationTool.Rectangle)
        {
            var rect = new Rectangle { Stroke = brush, StrokeThickness = _activeThickness, Fill = Brushes.Transparent };
            Canvas.SetLeft(rect, localDip.X);
            Canvas.SetTop(rect, localDip.Y);
            _activeShape = rect;
            AddAnnotationElement(rect);
        }
        else if (_activeTool == CaptureAnnotationTool.Ellipse)
        {
            var ellipse = new Ellipse { Stroke = brush, StrokeThickness = _activeThickness, Fill = Brushes.Transparent };
            Canvas.SetLeft(ellipse, localDip.X);
            Canvas.SetTop(ellipse, localDip.Y);
            _activeShape = ellipse;
            AddAnnotationElement(ellipse);
        }
        else if (_activeTool == CaptureAnnotationTool.Pen)
        {
            _activePolyline = new Polyline { Stroke = brush, StrokeThickness = _activeThickness, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            _activePolyline.Points.Add(localDip);
            _activeShape = _activePolyline;
            AddAnnotationElement(_activePolyline);
        }
        else if (_activeTool == CaptureAnnotationTool.Arrow)
        {
            var path = new System.Windows.Shapes.Path { Fill = brush, Stroke = brush, StrokeThickness = 1 };
            _activeShape = path;
            AddAnnotationElement(path);
        }
        else if (_activeTool == CaptureAnnotationTool.Mosaic)
        {
            var img = new Image { Stretch = Stretch.Fill };
            Canvas.SetLeft(img, localDip.X);
            Canvas.SetTop(img, localDip.Y);
            _activeShape = img;
            AddAnnotationElement(img);
        }
    }

    private void UpdateActiveAnnotation(Point localDip)
    {
        var x = Math.Min(_shapeStartDip.X, localDip.X);
        var y = Math.Min(_shapeStartDip.Y, localDip.Y);
        var w = Math.Max(1, Math.Abs(localDip.X - _shapeStartDip.X));
        var h = Math.Max(1, Math.Abs(localDip.Y - _shapeStartDip.Y));

        if (_activeShape is Rectangle rect)
        {
            Canvas.SetLeft(rect, x); Canvas.SetTop(rect, y); rect.Width = w; rect.Height = h;
        }
        else if (_activeShape is Ellipse ellipse)
        {
            Canvas.SetLeft(ellipse, x); Canvas.SetTop(ellipse, y); ellipse.Width = w; ellipse.Height = h;
        }
        else if (_activePolyline != null)
        {
            _activePolyline.Points.Add(localDip);
        }
        else if (_activeShape is System.Windows.Shapes.Path arrow && _activeTool == CaptureAnnotationTool.Arrow)
        {
            arrow.Data = BuildArrowGeometry(_shapeStartDip, localDip, 8 + _activeThickness * 2);
        }
        else if (_activeShape is Image mosaic && _activeTool == CaptureAnnotationTool.Mosaic)
        {
            Canvas.SetLeft(mosaic, x);
            Canvas.SetTop(mosaic, y);
            mosaic.Width = w;
            mosaic.Height = h;
            mosaic.Source = BuildMosaicPatch(x, y, w, h, Math.Max(6, (int)(_activeThickness * 3)));
        }
    }

    private BitmapSource? BuildMosaicPatch(double localX, double localY, double w, double h, int blockSize)
    {
        var physRect = new CaptureRect(
            _selection.X + (int)Math.Round(localX / _scaleX),
            _selection.Y + (int)Math.Round(localY / _scaleY),
            Math.Max(1, (int)Math.Round(w / _scaleX)),
            Math.Max(1, (int)Math.Round(h / _scaleY))).ClampTo(0, 0, _screen.Width, _screen.Height);
        if (physRect.IsEmpty) return null;

        var pixels = new byte[physRect.Width * physRect.Height * 4];
        for (var by = 0; by < physRect.Height; by += blockSize)
        {
            for (var bx = 0; bx < physRect.Width; bx += blockSize)
            {
                var sampleX = Math.Min(physRect.X + bx + blockSize / 2, _screen.Width - 1);
                var sampleY = Math.Min(physRect.Y + by + blockSize / 2, _screen.Height - 1);
                var (r, g, b) = _screen.GetPixel(sampleX, sampleY);
                var maxY = Math.Min(physRect.Height, by + blockSize);
                var maxX = Math.Min(physRect.Width, bx + blockSize);
                for (var py = by; py < maxY; py++)
                {
                    for (var px = bx; px < maxX; px++)
                    {
                        var idx = (py * physRect.Width + px) * 4;
                        pixels[idx] = b; pixels[idx + 1] = g; pixels[idx + 2] = r; pixels[idx + 3] = 255;
                    }
                }
            }
        }
        return BitmapSource.Create(physRect.Width, physRect.Height, 96, 96, PixelFormats.Bgra32, null, pixels, physRect.Width * 4);
    }

    private static Geometry BuildArrowGeometry(Point start, Point end, double headSize)
    {
        var vec = end - start;
        var len = vec.Length;
        if (len < 2) return Geometry.Empty;
        var dir = vec / len;
        var perp = new Vector(-dir.Y, dir.X);
        var neck = end - dir * headSize;
        var shaftHalf = Math.Max(1.2, headSize * 0.16);
        var wingHalf = headSize * 0.42;

        var fig = new PathFigure { StartPoint = start + perp * shaftHalf, IsClosed = true };
        fig.Segments.Add(new LineSegment(neck + perp * shaftHalf, true));
        fig.Segments.Add(new LineSegment(neck + perp * wingHalf, true));
        fig.Segments.Add(new LineSegment(end, true));
        fig.Segments.Add(new LineSegment(neck - perp * wingHalf, true));
        fig.Segments.Add(new LineSegment(neck - perp * shaftHalf, true));
        fig.Segments.Add(new LineSegment(start - perp * shaftHalf, true));
        return new PathGeometry([fig]);
    }

    private void CommitActiveTextBox()
    {
        if (_activeTextBox == null) return;
        var box = _activeTextBox;
        _activeTextBox = null;
        var text = box.Text.Trim();
        var left = Canvas.GetLeft(box);
        var top = Canvas.GetTop(box);
        AnnotationCanvas.Children.Remove(box);
        if (text.Length == 0) return;

        var label = new TextBlock
        {
            Text = text,
            Foreground = box.Foreground,
            FontSize = box.FontSize,
            FontWeight = box.FontWeight
        };
        Canvas.SetLeft(label, left);
        Canvas.SetTop(label, top);
        AddAnnotationElement(label);
    }

    private void AddAnnotationElement(UIElement elem)
    {
        AnnotationCanvas.Children.Add(elem);
        _undoStack.Push(elem);
        _redoStack.Clear();
        UpdateUndoRedoButtons();
    }

    private void UndoAnnotation()
    {
        if (_undoStack.Count == 0) return;
        var elem = _undoStack.Pop();
        AnnotationCanvas.Children.Remove(elem);
        _redoStack.Push(elem);
        UpdateUndoRedoButtons();
    }

    private void RedoAnnotation()
    {
        if (_redoStack.Count == 0) return;
        var elem = _redoStack.Pop();
        AnnotationCanvas.Children.Add(elem);
        _undoStack.Push(elem);
        UpdateUndoRedoButtons();
    }

    private void UpdateUndoRedoButtons()
    {
        BtnUndo.IsEnabled = _undoStack.Count > 0;
        BtnRedo.IsEnabled = _redoStack.Count > 0;
    }

    private BitmapSource RenderFinalSelection()
    {
        CommitActiveTextBox();
        _regionHistory.Record(_selection);

        var rtb = new RenderTargetBitmap(_selection.Width, _selection.Height, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // 1. 先绘制原始像素裁剪（1:1 物理像素）
            var cropped = new CroppedBitmap((BitmapSource)DesktopImage.Source, new Int32Rect(_selection.X, _selection.Y, _selection.Width, _selection.Height));
            dc.DrawImage(cropped, new Rect(0, 0, _selection.Width, _selection.Height));

            // 2. 若开启光标显示，绘制光标
            if (_showCursor && _screen.Cursor is { } cur && CursorLayer.Source is BitmapSource curImg)
                dc.DrawImage(curImg, new Rect(cur.X - _selection.X, cur.Y - _selection.Y, cur.Width, cur.Height));

            // 3. 将标注画布从 DIP 缩放到物理像素叠加渲染
            if (AnnotationCanvas.Children.Count > 0)
            {
                dc.PushTransform(new ScaleTransform(1.0 / _scaleX, 1.0 / _scaleY));
                var brush = new VisualBrush(AnnotationCanvas) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
                dc.DrawRectangle(brush, null, new Rect(0, 0, AnnotationCanvas.Width, AnnotationCanvas.Height));
                dc.Pop();
            }
        }
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private void ExecuteCopy()
    {
        if (_selection.IsEmpty) return;
        var bmp = RenderFinalSelection();
        Close();
        _onCopy(bmp);
    }

    private void ExecutePin()
    {
        if (_selection.IsEmpty) return;
        var bmp = RenderFinalSelection();
        var leftDip = (_screen.VirtualLeft + _selection.X) * _scaleX;
        var topDip = (_screen.VirtualTop + _selection.Y) * _scaleY;
        Close();
        _onPin(bmp, leftDip, topDip);
    }

    private void ExecuteSave()
    {
        if (_selection.IsEmpty) return;
        var bmp = RenderFinalSelection();
        Close();
        _onSave(bmp);
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<CaptureAnnotationTool>(tag, out var tool)) return;
        _activeTool = _activeTool == tool ? CaptureAnnotationTool.None : tool;
        var map = new (Button Btn, CaptureAnnotationTool Tool)[]
        {
            (BtnRect, CaptureAnnotationTool.Rectangle), (BtnEllipse, CaptureAnnotationTool.Ellipse),
            (BtnArrow, CaptureAnnotationTool.Arrow), (BtnPen, CaptureAnnotationTool.Pen),
            (BtnText, CaptureAnnotationTool.Text), (BtnStep, CaptureAnnotationTool.NumberStep),
            (BtnMosaic, CaptureAnnotationTool.Mosaic), (BtnEraser, CaptureAnnotationTool.Eraser)
        };
        foreach (var (b, t) in map)
            b.Background = _activeTool == t ? new SolidColorBrush(Color.FromRgb(221, 233, 253)) : Brushes.Transparent;

        AnnotationCanvas.IsHitTestVisible = _activeTool != CaptureAnnotationTool.None;
        PositionToolbars(true, PhysicalToDipRect(_selection));
    }

    private void OnColorPick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string hex })
            _activeColor = (Color)ColorConverter.ConvertFromString(hex);
    }

    private void OnThicknessPick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string s } && double.TryParse(s, out var v))
            _activeThickness = v;
    }

    private void OnUndoClick(object sender, RoutedEventArgs e) => UndoAnnotation();
    private void OnRedoClick(object sender, RoutedEventArgs e) => RedoAnnotation();
    private void OnPinClick(object sender, RoutedEventArgs e) => ExecutePin();
    private void OnSaveClick(object sender, RoutedEventArgs e) => ExecuteSave();
    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
    private void OnCopyClick(object sender, RoutedEventArgs e) => ExecuteCopy();

    private bool IsOverToolbar(DependencyObject? source)
    {
        for (; source != null; source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
            if (ReferenceEquals(source, ActionBar) || ReferenceEquals(source, StyleBar)) return true;
        return false;
    }
}
