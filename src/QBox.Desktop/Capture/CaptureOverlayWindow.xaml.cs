using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 全屏截图选区与标注窗口：支持多屏高 DPI 冻结、窗口/UI 元素探测、丝滑过渡动画、放大镜取色、矢量标注与贴图输出。
/// </summary>
public partial class CaptureOverlayWindow : Window
{
    private enum InteractionMode { Hovering, DraggingNew, Selected, MovingSelection, ResizingSelection, DrawingAnnotation }
    private enum ResizeEdge { None, NW, N, NE, E, SE, S, SW, W }

    private readonly CapturedScreen _screen;
    private readonly CaptureRegionHistory _regionHistory;
    private readonly UiElementInspector _inspector = new();
    private readonly Action<BitmapSource> _onCopy;
    private readonly Action<string> _onCopyColor;
    private readonly Action<BitmapSource, double, double, double, double> _onPin;
    private readonly Action<BitmapSource> _onSave;

    private double _scaleX = 1.0, _scaleY = 1.0;
    private bool _detectElements = true;
    private bool _showRelativeCoords;
    private bool _showCursor;
    private bool? _hintCardManualOverride;
    private CaptureColorFormat _colorFormat = CaptureColorFormat.Hex;

    private InteractionMode _mode = InteractionMode.Hovering;
    private ResizeEdge _resizeEdge = ResizeEdge.None;
    private CaptureRect _selection;
    private CaptureRect _dragOriginSelection;
    private int _dragStartPhysX, _dragStartPhysY;
    private bool _dragThresholdExceeded;
    private int _lastHoverPhysX = int.MinValue, _lastHoverPhysY = int.MinValue;
    private long _lastHoverTick;
    private int _historyReuseCursor;

    private IReadOnlyList<CaptureRect> _hoverChain = [];
    private int _hoverChainIndex;

    // 选区切换 VSync 丝滑插值动画状态
    private Rect _currentDipRect;
    private Rect _targetDipRect;
    private bool _hasAnimatedRect;
    private bool _animating;
    private long _lastAnimTick;

    private CaptureAnnotationTool _activeTool = CaptureAnnotationTool.None;
    private Color _activeColor = Color.FromRgb(0xE0, 0x31, 0x31);
    private double _activeThickness = 4.0;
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
        Action<string> onCopyColor,
        Action<BitmapSource, double, double, double, double> onPin,
        Action<BitmapSource> onSave)
    {
        _screen = screen;
        _regionHistory = regionHistory;
        _onCopy = onCopy;
        _onCopyColor = onCopyColor;
        _onPin = onPin;
        _onSave = onSave;

        InitializeComponent();
        Cursor = Cursors.Cross;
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
            UpdateOverlayVisuals(immediate: true);
        };
        Loaded += (_, _) =>
        {
            ForceForegroundFocus();
            UpdateUndoRedoButtons();
            // 唤起瞬间立刻探测当前光标位置，无需先移动鼠标即可自动吸附。
            var (cx, cy) = ScreenCapture.GetCursorPosition();
            var localX = Math.Clamp(cx - _screen.VirtualLeft, 0, _screen.Width - 1);
            var localY = Math.Clamp(cy - _screen.VirtualTop, 0, _screen.Height - 1);
            UpdateHoverTarget(localX, localY, immediate: true);
            UpdateMagnifier(localX, localY, new Point(localX * _scaleX, localY * _scaleY));
        };
    }

    /// <summary>
    /// 通过 Win32 AttachThreadInput 强制将截图遮罩提升为前台键盘焦点窗口，确保全局热键唤起后立刻响应 Enter/Ctrl+T/Esc。
    /// </summary>
    internal void ForceForegroundFocus()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            var fg = GetForegroundWindow();
            var curThread = GetCurrentThreadId();
            var fgThread = fg != 0 && fg != hwnd ? GetWindowThreadProcessId(fg, out _) : 0;
            if (fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true))
            {
                try
                {
                    BringWindowToTop(hwnd);
                    SetForegroundWindow(hwnd);
                    SetFocus(hwnd);
                }
                finally { AttachThreadInput(curThread, fgThread, false); }
            }
            else
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                SetFocus(hwnd);
            }
        }
        Activate();
        Focus();
        Keyboard.Focus(this);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible || _activeTextBox != null) return;
            Activate();
            Focus();
            Keyboard.Focus(this);
        });
    }

    private CaptureRect GetEffectiveSelection() =>
        !_selection.IsEmpty
            ? _selection
            : (_hoverChain.Count > 0 ? _hoverChain[Math.Clamp(_hoverChainIndex, 0, _hoverChain.Count - 1)] : default);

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
            Cursor = Cursors.Cross;
            UpdateHoverTarget(px, py);
            UpdateMagnifier(px, py, dip);
            return;
        }

        if (_mode == InteractionMode.DraggingNew)
        {
            Cursor = Cursors.Cross;
            if (!_dragThresholdExceeded)
            {
                if (Math.Abs(px - _dragStartPhysX) >= 5 || Math.Abs(py - _dragStartPhysY) >= 5)
                    _dragThresholdExceeded = true;
                else
                {
                    UpdateMagnifier(px, py, dip);
                    return;
                }
            }
            _selection = CaptureRect.FromPoints(_dragStartPhysX, _dragStartPhysY, px, py)
                .ClampTo(0, 0, _screen.Width, _screen.Height);
            UpdateOverlayVisuals(immediate: true);
            UpdateMagnifier(px, py, dip);
            return;
        }

        if (_mode == InteractionMode.MovingSelection)
        {
            Cursor = Cursors.SizeAll;
            var dx = px - _dragStartPhysX;
            var dy = py - _dragStartPhysY;
            _selection = _dragOriginSelection.MoveBy(dx, dy, 0, 0, _screen.Width, _screen.Height);
            UpdateOverlayVisuals(immediate: true);
            return;
        }

        if (_mode == InteractionMode.ResizingSelection)
        {
            _selection = ComputeResizedRect(_dragOriginSelection, _resizeEdge, px - _dragStartPhysX, py - _dragStartPhysY);
            UpdateOverlayVisuals(immediate: true);
            UpdateMagnifier(px, py, dip);
            return;
        }

        if (_mode == InteractionMode.DrawingAnnotation && _activeShape != null)
        {
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);
            UpdateActiveAnnotation(localDip);
            return;
        }

        UpdateCursorShape(dip, px, py);
    }

    private void UpdateCursorShape(Point dip, int px, int py)
    {
        if (IsOverToolbar(Mouse.DirectlyOver as DependencyObject))
        {
            Cursor = Cursors.Arrow;
            return;
        }
        if (_selection.IsEmpty)
        {
            Cursor = Cursors.Cross;
            return;
        }
        var edge = HitTestHandle(dip);
        if (edge != ResizeEdge.None)
        {
            Cursor = edge switch
            {
                ResizeEdge.NW or ResizeEdge.SE => Cursors.SizeNWSE,
                ResizeEdge.NE or ResizeEdge.SW => Cursors.SizeNESW,
                ResizeEdge.N or ResizeEdge.S => Cursors.SizeNS,
                _ => Cursors.SizeWE
            };
            return;
        }
        if (_selection.Contains(px, py))
        {
            Cursor = _activeTool switch
            {
                CaptureAnnotationTool.None => Cursors.SizeAll,
                CaptureAnnotationTool.Text => Cursors.IBeam,
                _ => Cursors.Cross
            };
            return;
        }
        Cursor = Cursors.Arrow;
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsOverToolbar(e.OriginalSource as DependencyObject)) return;
        CommitActiveTextBox();

        var dip = e.GetPosition(RootGrid);
        var (px, py) = DipToPhysical(dip);

        // 双击左键：无论在自动悬停态还是已锁定选区态，直接复制当前有效选区到剪贴板并完成截图。
        if (e.ClickCount == 2 && !GetEffectiveSelection().IsEmpty)
        {
            e.Handled = true;
            ExecuteCopy();
            return;
        }

        if (_mode == InteractionMode.Hovering)
        {
            _dragStartPhysX = px;
            _dragStartPhysY = py;
            _dragThresholdExceeded = false;
            _mode = InteractionMode.DraggingNew;
            CaptureMouse();
            return;
        }

        if (_selection.IsEmpty) return;

        // 优先检测 8 个缩放手柄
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
            if (!_dragThresholdExceeded || _selection.Width < 4 || _selection.Height < 4)
            {
                // 单击（含 <=4px 微抖）：直接锁定当前悬停探测到的窗口/UI 元素选区
                if (_hoverChain.Count > 0)
                    _selection = _hoverChain[Math.Clamp(_hoverChainIndex, 0, _hoverChain.Count - 1)];
            }
            FinalizeSelectionOrReset();
            return;
        }

        if (_mode is InteractionMode.MovingSelection or InteractionMode.ResizingSelection)
        {
            ReleaseMouseCapture();
            FinalizeSelectionOrReset();
            return;
        }

        if (_mode == InteractionMode.DrawingAnnotation)
        {
            ReleaseMouseCapture();
            _activeShape = null;
            _activePolyline = null;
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
            ResetToHoverMode();
            return;
        }
        Close();
    }

    private void ResetToHoverMode()
    {
        CommitActiveTextBox();
        _selection = default;
        _activeTool = CaptureAnnotationTool.None;
        ResetToolButtonsHighlight();
        AnnotationCanvas.Children.Clear();
        AnnotationCanvas.IsHitTestVisible = false;
        _undoStack.Clear();
        _redoStack.Clear();
        _stepCounter = 1;
        UpdateUndoRedoButtons();
        _mode = InteractionMode.Hovering;
        Cursor = Cursors.Cross;
        var (cx, cy) = ScreenCapture.GetCursorPosition();
        var localX = Math.Clamp(cx - _screen.VirtualLeft, 0, _screen.Width - 1);
        var localY = Math.Clamp(cy - _screen.VirtualTop, 0, _screen.Height - 1);
        _lastHoverPhysX = int.MinValue;
        _lastHoverTick = 0;
        UpdateHoverTarget(localX, localY);
        UpdateMagnifier(localX, localY, new Point(localX * _scaleX, localY * _scaleY));
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mode == InteractionMode.Hovering && _selection.IsEmpty && _hoverChain.Count > 1)
        {
            _hoverChainIndex = Math.Clamp(_hoverChainIndex + (e.Delta > 0 ? 1 : -1), 0, _hoverChain.Count - 1);
            UpdateOverlayVisuals(immediate: false);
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
                ForceForegroundFocus();
                e.Handled = true;
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
            {
                CommitActiveTextBox();
                ForceForegroundFocus();
                e.Handled = true;
            }
            return;
        }

        // 兼容中文输入法激活态：解包 Key.ImeProcessed 与 Key.System，避免字母快捷键被 IME 吞掉。
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key
        };
        var mods = Keyboard.Modifiers;
        var effective = GetEffectiveSelection();

        if (key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if ((key == Key.Enter || (mods == ModifierKeys.Control && key == Key.C)) && !effective.IsEmpty)
        {
            e.Handled = true;
            ExecuteCopy();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.T && !effective.IsEmpty)
        {
            e.Handled = true;
            ExecutePin();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.S && !effective.IsEmpty)
        {
            e.Handled = true;
            ExecuteSave();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.A)
        {
            e.Handled = true;
            SelectFullScreen();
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
            ToggleCapturedCursor();
            e.Handled = true;
            return;
        }
        if (key == Key.H)
        {
            var nextVis = ShortcutHintCard.Visibility != Visibility.Visible;
            _hintCardManualOverride = nextVis;
            ShortcutHintCard.Visibility = nextVis ? Visibility.Visible : Visibility.Collapsed;
            e.Handled = true;
            return;
        }
        if (key == Key.P)
        {
            _showRelativeCoords = !_showRelativeCoords;
            UpdateSizeBadge();
            if (_selection.IsEmpty)
            {
                var dip = Mouse.GetPosition(RootGrid);
                var (px, py) = DipToPhysical(dip);
                UpdateMagnifier(px, py, dip);
            }
            e.Handled = true;
            return;
        }
        if (key == Key.R && _regionHistory.Count > 0)
        {
            ReuseHistoryRegion((mods & ModifierKeys.Shift) != 0);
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
        if (mods == ModifierKeys.None && key == Key.C && _selection.IsEmpty)
        {
            var (px, py) = DipToPhysical(Mouse.GetPosition(RootGrid));
            var (r, g, b) = _screen.GetPixel(px, py);
            var colorText = CaptureFormatting.FormatColor(r, g, b, _colorFormat);
            Close();
            _onCopyColor(colorText);
            e.Handled = true;
            return;
        }
        if (key is Key.W or Key.A or Key.S or Key.D or Key.Up or Key.Down or Key.Left or Key.Right)
        {
            var step = (mods & ModifierKeys.Shift) != 0 ? 10 : 1;
            var (dx, dy) = key switch
            {
                Key.W or Key.Up => (0, -step),
                Key.S or Key.Down => (0, step),
                Key.A or Key.Left => (-step, 0),
                _ => (step, 0)
            };
            if (_selection.IsEmpty)
            {
                ScreenCapture.MoveCursorBy(dx, dy);
                var (cx, cy) = ScreenCapture.GetCursorPosition();
                var localX = Math.Clamp(cx - _screen.VirtualLeft, 0, _screen.Width - 1);
                var localY = Math.Clamp(cy - _screen.VirtualTop, 0, _screen.Height - 1);
                _lastHoverPhysX = int.MinValue;
                _lastHoverTick = 0;
                UpdateHoverTarget(localX, localY);
                UpdateMagnifier(localX, localY, new Point(localX * _scaleX, localY * _scaleY));
            }
            else if ((mods & ModifierKeys.Control) != 0)
            {
                var nextW = Math.Max(4, _selection.Width + dx);
                var nextH = Math.Max(4, _selection.Height + dy);
                _selection = new CaptureRect(_selection.X, _selection.Y, nextW, nextH).ClampTo(0, 0, _screen.Width, _screen.Height);
                UpdateOverlayVisuals(immediate: true);
            }
            else
            {
                _selection = _selection.MoveBy(dx, dy, 0, 0, _screen.Width, _screen.Height);
                UpdateOverlayVisuals(immediate: true);
            }
            e.Handled = true;
        }
    }

    private void SelectFullScreen()
    {
        _selection = new CaptureRect(0, 0, _screen.Width, _screen.Height);
        FinalizeSelectionOrReset();
    }

    private void ReuseHistoryRegion(bool cycleNext)
    {
        if (_regionHistory.Count == 0) return;
        var idx = cycleNext ? (_historyReuseCursor + 1) % _regionHistory.Count : 0;
        _historyReuseCursor = idx;
        if (_regionHistory.GetAt(idx) is { } hist)
        {
            _selection = hist.ClampTo(0, 0, _screen.Width, _screen.Height);
            FinalizeSelectionOrReset();
        }
    }

    private void ToggleCapturedCursor()
    {
        _showCursor = !_showCursor;
        BtnToggleCursorSide.Background = _showCursor
            ? new SolidColorBrush(Color.FromArgb(0xE6, 0x24, 0x66, 0xD1))
            : new SolidColorBrush(Color.FromArgb(0xCC, 0x1E, 0x29, 0x3B));
        UpdateCursorLayer();
    }

    private void FinalizeSelectionOrReset()
    {
        if (_selection.Width >= 4 && _selection.Height >= 4)
        {
            _mode = InteractionMode.Selected;
            MagnifierPanel.Visibility = Visibility.Collapsed;
            UpdateOverlayVisuals(immediate: true);
        }
        else
        {
            _selection = default;
            _mode = InteractionMode.Hovering;
            UpdateOverlayVisuals(immediate: false);
        }
    }

    private void UpdateHoverTarget(int px, int py, bool immediate = false)
    {
        var now = Environment.TickCount64;
        if (!immediate && _hoverChain.Count > 0 && Math.Abs(px - _lastHoverPhysX) <= 3 && Math.Abs(py - _lastHoverPhysY) <= 3)
            return;
        if (!immediate && _hoverChain.Count > 0 && now - _lastHoverTick < 25)
            return;
        _lastHoverPhysX = px;
        _lastHoverPhysY = py;
        _lastHoverTick = now;
        _hoverChain = _inspector.HitTestHierarchy(_screen, px, py, _detectElements);
        _hoverChainIndex = 0;
        UpdateOverlayVisuals(immediate: immediate);
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRectAnimation();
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

    private void UpdateOverlayVisuals(bool immediate = false)
    {
        var activeRect = GetEffectiveSelection();
        var fullDip = new Rect(0, 0, _screen.Width * _scaleX, _screen.Height * _scaleY);

        if (_hintCardManualOverride == null)
        {
            ShortcutHintCard.Visibility = _selection.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        }

        if (activeRect.IsEmpty)
        {
            StopRectAnimation();
            _hasAnimatedRect = false;
            MaskPath.Data = new RectangleGeometry(fullDip);
            SelectionBorder.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionBar.Visibility = Visibility.Collapsed;
            StyleBar.Visibility = Visibility.Collapsed;
            LeftSideBar.Visibility = Visibility.Collapsed;
            SetHandlesVisibility(Visibility.Collapsed);
            return;
        }

        var targetDip = PhysicalToDipRect(activeRect);
        var shouldAnimate = !immediate && _hasAnimatedRect && _mode == InteractionMode.Hovering && _selection.IsEmpty;

        if (!shouldAnimate)
        {
            StopRectAnimation();
            _currentDipRect = targetDip;
            _targetDipRect = targetDip;
            _hasAnimatedRect = true;
            ApplyVisualRect(activeRect, _currentDipRect);
            return;
        }

        _targetDipRect = targetDip;
        if (IsRectClose(_currentDipRect, _targetDipRect))
        {
            StopRectAnimation();
            _currentDipRect = _targetDipRect;
            ApplyVisualRect(activeRect, _currentDipRect);
            return;
        }

        ApplyVisualRect(activeRect, _currentDipRect);
        StartRectAnimation();
    }

    private void StartRectAnimation()
    {
        if (_animating) return;
        _animating = true;
        _lastAnimTick = Environment.TickCount64;
        CompositionTarget.Rendering += OnRectAnimationRendering;
    }

    private void StopRectAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnRectAnimationRendering;
    }

    private void OnRectAnimationRendering(object? sender, EventArgs e)
    {
        if (!_animating) return;
        var now = Environment.TickCount64;
        var dt = Math.Clamp((now - _lastAnimTick) / 1000.0, 0.002, 0.050);
        _lastAnimTick = now;

        // 帧率无关指数缓出插值（约 100ms 丝滑过渡到目标矩形）
        var factor = 1.0 - Math.Exp(-dt * 30.0);
        var l = _currentDipRect.Left + (_targetDipRect.Left - _currentDipRect.Left) * factor;
        var t = _currentDipRect.Top + (_targetDipRect.Top - _currentDipRect.Top) * factor;
        var r = _currentDipRect.Right + (_targetDipRect.Right - _currentDipRect.Right) * factor;
        var b = _currentDipRect.Bottom + (_targetDipRect.Bottom - _currentDipRect.Bottom) * factor;
        _currentDipRect = new Rect(new Point(l, t), new Point(Math.Max(l + 1, r), Math.Max(t + 1, b)));

        if (IsRectClose(_currentDipRect, _targetDipRect))
        {
            _currentDipRect = _targetDipRect;
            StopRectAnimation();
        }

        ApplyVisualRect(GetEffectiveSelection(), _currentDipRect);
    }

    private static bool IsRectClose(Rect a, Rect b) =>
        Math.Abs(a.Left - b.Left) < 0.6 &&
        Math.Abs(a.Top - b.Top) < 0.6 &&
        Math.Abs(a.Right - b.Right) < 0.6 &&
        Math.Abs(a.Bottom - b.Bottom) < 0.6;

    private void ApplyVisualRect(CaptureRect activeRect, Rect dipRect)
    {
        var fullDip = new Rect(0, 0, _screen.Width * _scaleX, _screen.Height * _scaleY);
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
        var rect = rectOpt ?? GetEffectiveSelection();
        if (rect.IsEmpty) { SizeBadge.Visibility = Visibility.Collapsed; return; }
        var dip = dipOpt ?? (_hasAnimatedRect ? _currentDipRect : PhysicalToDipRect(rect));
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
            LeftSideBar.Visibility = Visibility.Collapsed;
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

        LeftSideBar.Visibility = Visibility.Visible;
        LeftSideBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var sideW = LeftSideBar.DesiredSize.Width;
        var sideH = LeftSideBar.DesiredSize.Height;
        var sideLeft = dipRect.Left - sideW - 10 >= 6 ? dipRect.Left - sideW - 10 : Math.Min(Width - sideW - 6, dipRect.Left + 10);
        var sideTop = Math.Clamp(dipRect.Top + 4, 8, Math.Max(8, Height - sideH - 8));
        Canvas.SetLeft(LeftSideBar, sideLeft);
        Canvas.SetTop(LeftSideBar, sideTop);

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
        if (_hintCardManualOverride == null && _selection.IsEmpty)
        {
            ShortcutHintCard.Visibility = dip.X < 310 ? Visibility.Collapsed : Visibility.Visible;
        }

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
        var active = GetEffectiveSelection();
        MagCoordText.Text = _showRelativeCoords && !active.IsEmpty
            ? $"Δ({px - active.X}, {py - active.Y})"
            : $"({px + _screen.VirtualLeft}, {py + _screen.VirtualTop})";
        MagColorSwatch.Background = new SolidColorBrush(Color.FromRgb(cr, cg, cb));
        MagColorText.Text = CaptureFormatting.FormatColor(cr, cg, cb, _colorFormat);

        MagnifierPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var mw = MagnifierPanel.DesiredSize.Width;
        var mh = MagnifierPanel.DesiredSize.Height;
        var left = dip.X + 20 + mw <= Width ? dip.X + 20 : dip.X - mw - 20;
        var top = dip.Y + 22 + mh <= Height ? dip.Y + 22 : dip.Y - mh - 20;

        // 避让顶部尺寸胶囊 SizeBadge，防止两者重叠遮挡文字
        if (SizeBadge.Visibility == Visibility.Visible)
        {
            var badgeRect = new Rect(
                Canvas.GetLeft(SizeBadge) - 4,
                Canvas.GetTop(SizeBadge) - 4,
                SizeBadge.DesiredSize.Width + 8,
                SizeBadge.DesiredSize.Height + 8);
            var magRect = new Rect(left, top, mw, mh);
            if (badgeRect.IntersectsWith(magRect))
            {
                if (badgeRect.Bottom + 6 + mh <= Height)
                    top = badgeRect.Bottom + 6;
                else if (badgeRect.Right + 8 + mw <= Width)
                    left = badgeRect.Right + 8;
            }
        }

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
            var badge = new Grid { Width = 24, Height = 24, Tag = "StepBadge" };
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
                Background = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)),
                Foreground = new SolidColorBrush(_activeColor),
                BorderBrush = new SolidColorBrush(_activeColor),
                BorderThickness = new Thickness(1),
                FontSize = 14 + _activeThickness * 1.5,
                FontWeight = FontWeights.SemiBold,
                MinWidth = 84,
                Padding = new Thickness(4, 2, 4, 2),
                AcceptsReturn = true
            };
            InputMethod.SetIsInputMethodEnabled(box, true);
            Canvas.SetLeft(box, localDip.X);
            Canvas.SetTop(box, localDip.Y);
            AnnotationCanvas.Children.Add(box);
            _activeTextBox = box;
            box.LostKeyboardFocus += (_, _) => CommitActiveTextBox();
            box.Focus();
            Keyboard.Focus(box);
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
        if (elem is Grid { Tag: "StepBadge" })
            _stepCounter = Math.Max(1, _stepCounter - 1);
        AnnotationCanvas.Children.Remove(elem);
        _redoStack.Push(elem);
        UpdateUndoRedoButtons();
    }

    private void RedoAnnotation()
    {
        if (_redoStack.Count == 0) return;
        var elem = _redoStack.Pop();
        if (elem is Grid { Tag: "StepBadge" })
            _stepCounter++;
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
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        _selection = target;
        var bmp = RenderFinalSelection();
        Close();
        _onCopy(bmp);
    }

    private void ExecutePin()
    {
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        _selection = target;
        var bmp = RenderFinalSelection();
        var leftDip = (_screen.VirtualLeft + _selection.X) * _scaleX;
        var topDip = (_screen.VirtualTop + _selection.Y) * _scaleY;
        var widthDip = _selection.Width * _scaleX;
        var heightDip = _selection.Height * _scaleY;
        Close();
        _onPin(bmp, leftDip, topDip, widthDip, heightDip);
    }

    private void ExecuteSave()
    {
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        _selection = target;
        var bmp = RenderFinalSelection();
        Close();
        _onSave(bmp);
    }

    private void ResetToolButtonsHighlight()
    {
        foreach (var b in new[] { BtnRect, BtnEllipse, BtnArrow, BtnPen, BtnText, BtnStep, BtnMosaic, BtnEraser })
            b.Background = Brushes.Transparent;
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<CaptureAnnotationTool>(tag, out var tool)) return;
        if (_selection.IsEmpty)
        {
            var effective = GetEffectiveSelection();
            if (effective.IsEmpty) return;
            _selection = effective;
            _mode = InteractionMode.Selected;
        }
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
        if (sender is not Button { Tag: string hex } clicked) return;
        _activeColor = (Color)ColorConverter.ConvertFromString(hex);
        foreach (var b in new[] { ColorBtnRed, ColorBtnOrange, ColorBtnBlue, ColorBtnGreen, ColorBtnDark, ColorBtnWhite })
        {
            var active = ReferenceEquals(b, clicked);
            b.BorderThickness = new Thickness(active ? 2.2 : 1.0);
            b.BorderBrush = active
                ? new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A))
                : new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        }
    }

    private void OnThicknessPick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string s } clicked || !double.TryParse(s, out var v)) return;
        _activeThickness = v;
        foreach (var b in new[] { ThickBtnThin, ThickBtnMid, ThickBtnBold })
        {
            b.Background = ReferenceEquals(b, clicked)
                ? new SolidColorBrush(Color.FromRgb(0xDD, 0xE9, 0xFD))
                : Brushes.Transparent;
        }
    }

    private void OnReselectClick(object sender, RoutedEventArgs e) => ResetToHoverMode();
    private void OnFullScreenSelectClick(object sender, RoutedEventArgs e) => SelectFullScreen();
    private void OnToggleCursorClick(object sender, RoutedEventArgs e) => ToggleCapturedCursor();
    private void OnReuseHistoryClick(object sender, RoutedEventArgs e) => ReuseHistoryRegion(cycleNext: true);

    private void OnUndoClick(object sender, RoutedEventArgs e) => UndoAnnotation();
    private void OnRedoClick(object sender, RoutedEventArgs e) => RedoAnnotation();
    private void OnPinClick(object sender, RoutedEventArgs e) => ExecutePin();
    private void OnSaveClick(object sender, RoutedEventArgs e) => ExecuteSave();
    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
    private void OnCopyClick(object sender, RoutedEventArgs e) => ExecuteCopy();

    private bool IsOverToolbar(DependencyObject? source)
    {
        for (; source != null; source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
        {
            if (ReferenceEquals(source, ActionBar) || ReferenceEquals(source, StyleBar) || ReferenceEquals(source, LeftSideBar))
                return true;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hwnd);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
