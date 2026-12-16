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
using QBox.Core.Search;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 全屏截图选区与标注窗口：支持多屏高 DPI 冻结、窗口/UI 元素探测、丝滑过渡动画、放大镜取色、离线 OCR、历史回溯、标注二次编辑与贴图输出。
/// </summary>
public partial class CaptureOverlayWindow : Window
{
    private enum InteractionMode
    {
        Hovering,
        DraggingNew,
        Selected,
        MovingSelection,
        ResizingSelection,
        DrawingAnnotation,
        MovingAnnotation
    }
    private enum ResizeEdge { None, NW, N, NE, E, SE, S, SW, W }
    private sealed record ArrowMetadata(Point Start, Point End);

    private readonly CapturedScreen _liveScreen;
    private CapturedScreen _screen;
    private readonly CaptureRegionHistory _regionHistory;
    private readonly CaptureHistoryEntry[] _history;
    private readonly Func<CaptureHistoryEntry, CapturedScreen?> _loadHistoryScreen;
    private readonly Action<CapturedScreen, CaptureRect, BitmapSource, BitmapSource?> _recordHistory;
    private readonly UiElementInspector _inspector = new();
    private readonly Action<BitmapSource> _onCopy;
    private readonly Action<string> _onCopyColor;
    private readonly Action<string> _onCopyOcr;
    private readonly Action<string>? _onTranslateOcr;
    private readonly Action<string>? _onSaveOcrToNotes;
    private readonly Action<BitmapSource, CaptureOcrResult?> _onOpenOcrPanel;
    private readonly Func<bool> _getPreferOpenOcrPanel;
    private readonly Action<BitmapSource, double, double, double, double> _onPin;
    private const string EmptyOcrPlaceholder = "（当前选区内未检测到可识别的文字）";
    private readonly Func<BitmapSource, bool> _onSave;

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
    private int _historySnapshotIndex = -1;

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
    private UIElement? _selectedAnnotation;
    private Point _annotDragStartLocalDip;
    private double _annotOriginLeft, _annotOriginTop;
    private Point _shapeStartDip;
    private Polyline? _activePolyline;
    private TextBox? _activeTextBox;

    private readonly LatestQueryGate _ocrGate = new();
    private BitmapSource? _latestOcrBitmap;
    private CaptureOcrResult? _latestOcrResult;
    private CaptureOcrParagraphMode _quickParagraphMode = CaptureOcrParagraphMode.SmartParagraphs;

    private readonly WriteableBitmap _magnifierBitmap = new(15, 15, 96, 96, PixelFormats.Bgra32, null);
    private readonly byte[] _magnifierBuffer = new byte[15 * 15 * 4];

    internal CaptureOverlayWindow(
        CapturedScreen screen,
        CaptureRegionHistory regionHistory,
        CaptureHistoryEntry[] history,
        Func<CaptureHistoryEntry, CapturedScreen?> loadHistoryScreen,
        Action<CapturedScreen, CaptureRect, BitmapSource, BitmapSource?> recordHistory,
        Action<BitmapSource> onCopy,
        Action<string> onCopyColor,
        Action<string> onCopyOcr,
        Action<string>? onTranslateOcr,
        Action<string>? onSaveOcrToNotes,
        Action<BitmapSource, CaptureOcrResult?> onOpenOcrPanel,
        Func<bool> getPreferOpenOcrPanel,
        Action<BitmapSource, double, double, double, double> onPin,
        Func<BitmapSource, bool> onSave,
        int initialHistoryIndex = -1)
    {
        _liveScreen = screen;
        _screen = screen;
        _regionHistory = regionHistory;
        // 后台可能在选区期间写入新快照，当前会话固定使用进入时的顺序。
        _history = history;
        _loadHistoryScreen = loadHistoryScreen;
        _recordHistory = recordHistory;
        _onCopy = onCopy;
        _onCopyColor = onCopyColor;
        _onCopyOcr = onCopyOcr;
        _onTranslateOcr = onTranslateOcr;
        _onSaveOcrToNotes = onSaveOcrToNotes;
        _onOpenOcrPanel = onOpenOcrPanel;
        _getPreferOpenOcrPanel = getPreferOpenOcrPanel;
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
            if (initialHistoryIndex >= 0 && initialHistoryIndex < _history.Length)
            {
                SwitchHistorySnapshot(initialHistoryIndex);
                return;
            }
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
        FocusCaptureHandle(new WindowInteropHelper(this).Handle);
        ActivateAndFocus();
    }

    internal static void FocusCaptureHandle(nint hwnd)
    {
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
    }

    private void ActivateAndFocus()
    {
        Activate();
        Focus();
        Keyboard.Focus(this);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible || _activeTextBox != null || OcrResultTextBox.IsKeyboardFocused) return;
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

        if (_mode == InteractionMode.MovingAnnotation && _selectedAnnotation != null)
        {
            Cursor = Cursors.SizeAll;
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);
            var dx = localDip.X - _annotDragStartLocalDip.X;
            var dy = localDip.Y - _annotDragStartLocalDip.Y;
            Canvas.SetLeft(_selectedAnnotation, _annotOriginLeft + dx);
            Canvas.SetTop(_selectedAnnotation, _annotOriginTop + dy);
            UpdateAnnotationSelectionBox();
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
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);
            if (_activeTool != CaptureAnnotationTool.Eraser && HitTestAnnotation(localDip) != null)
            {
                Cursor = Cursors.SizeAll;
                return;
            }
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
        CloseOcrOverlay();
        CommitActiveTextBox();

        var dip = e.GetPosition(RootGrid);
        var (px, py) = DipToPhysical(dip);

        // 若在已选定区域内点中已有文字标注并双击，进入文字二次编辑而非结束截图
        if (!_selection.IsEmpty && _selection.Contains(px, py))
        {
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);
            var hitAnnot = HitTestAnnotation(localDip);
            if (e.ClickCount == 2 && hitAnnot is TextBlock existingLabel)
            {
                e.Handled = true;
                BeginEditExistingTextAnnotation(existingLabel);
                return;
            }
        }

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
            CloseOcrOverlay();
            SelectAnnotation(null);
            _resizeEdge = edge;
            _dragOriginSelection = _selection;
            _dragStartPhysX = px;
            _dragStartPhysY = py;
            _mode = InteractionMode.ResizingSelection;
            CaptureMouse();
            return;
        }

        if (_selection.Contains(px, py))
        {
            var localDip = new Point(dip.X - _selection.X * _scaleX, dip.Y - _selection.Y * _scaleY);

            if (_activeTool == CaptureAnnotationTool.Eraser)
            {
                var hitErase = HitTestAnnotation(localDip);
                if (hitErase != null)
                {
                    RemoveAnnotationElement(hitErase);
                }
                return;
            }

            // 检测是否点中已绘制的标注对象（支持直接选中拖拽移动、改色、改粗细或 Delete 删除）
            var hit = HitTestAnnotation(localDip);
            if (hit != null && (_activeTool == CaptureAnnotationTool.None || ReferenceEquals(hit, _selectedAnnotation) || hit is TextBlock or Grid))
            {
                SelectAnnotation(hit);
                _annotDragStartLocalDip = localDip;
                _annotOriginLeft = GetSafeCanvasLeft(hit);
                _annotOriginTop = GetSafeCanvasTop(hit);
                _mode = InteractionMode.MovingAnnotation;
                CaptureMouse();
                return;
            }

            SelectAnnotation(null);

            if (_activeTool != CaptureAnnotationTool.None)
            {
                CloseOcrOverlay();
                StartAnnotation(localDip);
                return;
            }

            CloseOcrOverlay();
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

        if (_mode is InteractionMode.MovingSelection or InteractionMode.ResizingSelection or InteractionMode.MovingAnnotation)
        {
            ReleaseMouseCapture();
            FinalizeSelectionOrReset();
            return;
        }

        if (_mode == InteractionMode.DrawingAnnotation)
        {
            ReleaseMouseCapture();
            if (_activeShape != null)
                SelectAnnotation(_activeShape);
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
        if (OcrResultPanel.Visibility == Visibility.Visible)
        {
            CloseOcrOverlay();
            return;
        }
        if (_selectedAnnotation != null)
        {
            SelectAnnotation(null);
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
        CloseOcrOverlay();
        SelectAnnotation(null);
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

        if (OcrResultTextBox.IsKeyboardFocused)
        {
            if (e.Key == Key.Escape)
            {
                CloseOcrOverlay();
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
            if (OcrResultPanel.Visibility == Visibility.Visible)
            {
                CloseOcrOverlay();
                return;
            }
            Close();
            return;
        }
        if (key is Key.Delete or Key.Back && _selectedAnnotation != null)
        {
            e.Handled = true;
            RemoveAnnotationElement(_selectedAnnotation);
            return;
        }
        if ((key == Key.Enter || (mods == ModifierKeys.Control && key == Key.C)) && !effective.IsEmpty)
        {
            e.Handled = true;
            ExecuteCopy();
            return;
        }
        if (mods == ModifierKeys.Shift && key == Key.C && !effective.IsEmpty)
        {
            e.Handled = true;
            ExecuteSilentOcrCopy();
            return;
        }
        if (mods == ModifierKeys.Control && key == Key.O && !effective.IsEmpty)
        {
            e.Handled = true;
            _ = ToggleInteractiveOcrAsync();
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
        if (mods == ModifierKeys.None && key == Key.OemComma && _history.Length > 0)
        {
            e.Handled = true;
            NavigateHistorySnapshot(+1);
            return;
        }
        if (mods == ModifierKeys.None && key == Key.OemPeriod && _historySnapshotIndex >= 0)
        {
            e.Handled = true;
            NavigateHistorySnapshot(-1);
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
            CloseOcrOverlay();
            var step = (mods & ModifierKeys.Shift) != 0 ? 10 : 1;
            var (dx, dy) = key switch
            {
                Key.W or Key.Up => (0, -step),
                Key.S or Key.Down => (0, step),
                Key.A or Key.Left => (-step, 0),
                _ => (step, 0)
            };
            if (_selectedAnnotation != null)
            {
                Canvas.SetLeft(_selectedAnnotation, GetSafeCanvasLeft(_selectedAnnotation) + dx);
                Canvas.SetTop(_selectedAnnotation, GetSafeCanvasTop(_selectedAnnotation) + dy);
                UpdateAnnotationSelectionBox();
            }
            else if (_selection.IsEmpty)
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

    private void NavigateHistorySnapshot(int delta)
    {
        if (_history.Length == 0) return;
        var next = Math.Clamp(_historySnapshotIndex + delta, -1, _history.Length - 1);
        if (next != _historySnapshotIndex)
            SwitchHistorySnapshot(next);
    }

    private void SwitchHistorySnapshot(int index)
    {
        CloseOcrOverlay();
        SelectAnnotation(null);
        AnnotationCanvas.Children.Clear();
        _undoStack.Clear();
        _redoStack.Clear();
        _stepCounter = 1;
        UpdateUndoRedoButtons();

        if (index < 0)
        {
            _historySnapshotIndex = -1;
            _screen = _liveScreen;
            DesktopImage.Source = BitmapSource.Create(
                _screen.Width, _screen.Height, 96, 96, PixelFormats.Bgra32, null, _screen.BgraPixels, _screen.Stride);
            ResetToHoverMode();
            return;
        }

        var entry = _history.ElementAtOrDefault(index);
        if (entry == null) return;
        var loaded = _loadHistoryScreen(entry);
        if (loaded == null) return;

        _historySnapshotIndex = index;
        _screen = loaded;
        DesktopImage.Source = BitmapSource.Create(
            _screen.Width, _screen.Height, 96, 96, PixelFormats.Bgra32, null, _screen.BgraPixels, _screen.Stride);
        _selection = entry.Selection.ClampTo(0, 0, _screen.Width, _screen.Height);
        FinalizeSelectionOrReset();
    }

    private void SelectFullScreen()
    {
        CloseOcrOverlay();
        _selection = new CaptureRect(0, 0, _screen.Width, _screen.Height);
        FinalizeSelectionOrReset();
    }

    private void ReuseHistoryRegion(bool cycleNext)
    {
        CloseOcrOverlay();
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
        CloseOcrOverlay();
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
        _ocrGate.Dispose();
        StopRectAnimation();
        DesktopImage.Source = null;
        CursorLayer.Source = null;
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
            AnnotationSelectionBox.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            ActionBar.Visibility = Visibility.Collapsed;
            StyleBar.Visibility = Visibility.Collapsed;
            LeftSideBar.Visibility = Visibility.Collapsed;
            OcrResultPanel.Visibility = Visibility.Collapsed;
            OcrOverlayCanvas.Visibility = Visibility.Collapsed;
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

        Canvas.SetLeft(AnnotationFrame, dipRect.Left);
        Canvas.SetTop(AnnotationFrame, dipRect.Top);
        AnnotationFrame.Width = dipRect.Width;
        AnnotationFrame.Height = dipRect.Height;
        AnnotationCanvas.Width = dipRect.Width;
        AnnotationCanvas.Height = dipRect.Height;

        OcrOverlayCanvas.HorizontalAlignment = HorizontalAlignment.Left;
        OcrOverlayCanvas.VerticalAlignment = VerticalAlignment.Top;
        OcrOverlayCanvas.Margin = new Thickness(dipRect.Left, dipRect.Top, 0, 0);
        OcrOverlayCanvas.Width = dipRect.Width;
        OcrOverlayCanvas.Height = dipRect.Height;

        UpdateSizeBadge(activeRect, dipRect);
        UpdateAnnotationSelectionBox();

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
        var histTag = _historySnapshotIndex >= 0 && _history.ElementAtOrDefault(_historySnapshotIndex) is { } he
            ? $"历史 {_historySnapshotIndex + 1}/{_history.Length} ({he.CapturedAt:HH:mm:ss}) · "
            : "";
        var modeTag = _selection.IsEmpty && _hoverChain.Count > 0
            ? (_detectElements ? $"智能 {_hoverChainIndex + 1}/{_hoverChain.Count} · " : $"窗口 {_hoverChainIndex + 1}/{_hoverChain.Count} · ")
            : "";
        SizeText.Text = $"{histTag}{modeTag}{x},{y}  {rect.Width} × {rect.Height} px";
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

        var showStyle = _activeTool is not (CaptureAnnotationTool.None or CaptureAnnotationTool.Eraser) || _selectedAnnotation != null;
        if (showStyle)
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

        if (OcrResultPanel.Visibility == Visibility.Visible)
        {
            OcrResultPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var ow = OcrResultPanel.DesiredSize.Width;
            var oh = OcrResultPanel.DesiredSize.Height;
            var ocrLeft = dipRect.Right + 10 + ow <= Width - 6
                ? dipRect.Right + 10
                : Math.Clamp(dipRect.Right - ow, 8, Math.Max(8, Width - ow - 8));
            var ocrTop = dipRect.Right + 10 + ow <= Width - 6
                ? Math.Clamp(dipRect.Top, 8, Math.Max(8, Height - oh - 8))
                : Math.Clamp(top + barH + 8, 8, Math.Max(8, Height - oh - 8));
            Canvas.SetLeft(OcrResultPanel, ocrLeft);
            Canvas.SetTop(OcrResultPanel, ocrTop);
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
            var hit = HitTestAnnotation(localDip);
            if (hit != null)
                RemoveAnnotationElement(hit);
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
            SelectAnnotation(badge);
            return;
        }

        if (_activeTool == CaptureAnnotationTool.Text)
        {
            OpenTextAnnotationEditor(localDip.X, localDip.Y, string.Empty);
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
            Canvas.SetLeft(_activePolyline, 0);
            Canvas.SetTop(_activePolyline, 0);
            _activePolyline.Points.Add(localDip);
            _activeShape = _activePolyline;
            AddAnnotationElement(_activePolyline);
        }
        else if (_activeTool == CaptureAnnotationTool.Arrow)
        {
            var path = new System.Windows.Shapes.Path { Fill = brush, Stroke = brush, StrokeThickness = 1 };
            Canvas.SetLeft(path, 0);
            Canvas.SetTop(path, 0);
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

    private void OpenTextAnnotationEditor(double left, double top, string initialText)
    {
        var box = new TextBox
        {
            Text = initialText,
            Background = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)),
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
        Canvas.SetLeft(box, left);
        Canvas.SetTop(box, top);
        AnnotationCanvas.Children.Add(box);
        _activeTextBox = box;
        box.LostKeyboardFocus += (_, _) => CommitActiveTextBox();
        box.Focus();
        Keyboard.Focus(box);
        if (initialText.Length > 0)
            box.CaretIndex = initialText.Length;
    }

    private void BeginEditExistingTextAnnotation(TextBlock existing)
    {
        var left = GetSafeCanvasLeft(existing);
        var top = GetSafeCanvasTop(existing);
        var text = existing.Text;
        if (existing.Foreground is SolidColorBrush scb)
            _activeColor = scb.Color;
        SelectAnnotation(null);
        AnnotationCanvas.Children.Remove(existing);
        OpenTextAnnotationEditor(left, top, text);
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
            arrow.Tag = new ArrowMetadata(_shapeStartDip, localDip);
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

    private static double GetSafeCanvasLeft(UIElement elem)
    {
        var v = Canvas.GetLeft(elem);
        return double.IsNaN(v) ? 0.0 : v;
    }

    private static double GetSafeCanvasTop(UIElement elem)
    {
        var v = Canvas.GetTop(elem);
        return double.IsNaN(v) ? 0.0 : v;
    }

    private Rect GetAnnotationLocalBounds(UIElement elem)
    {
        var ox = GetSafeCanvasLeft(elem);
        var oy = GetSafeCanvasTop(elem);
        if (elem is Polyline poly && poly.Points.Count > 0)
        {
            var minX = poly.Points.Min(p => p.X);
            var minY = poly.Points.Min(p => p.Y);
            var maxX = poly.Points.Max(p => p.X);
            var maxY = poly.Points.Max(p => p.Y);
            return new Rect(ox + minX, oy + minY, Math.Max(4, maxX - minX), Math.Max(4, maxY - minY));
        }
        if (elem is System.Windows.Shapes.Path { Tag: ArrowMetadata meta })
        {
            var minX = Math.Min(meta.Start.X, meta.End.X);
            var minY = Math.Min(meta.Start.Y, meta.End.Y);
            var maxX = Math.Max(meta.Start.X, meta.End.X);
            var maxY = Math.Max(meta.Start.Y, meta.End.Y);
            return new Rect(ox + minX, oy + minY, Math.Max(6, maxX - minX), Math.Max(6, maxY - minY));
        }
        if (elem is FrameworkElement fe)
        {
            var w = !double.IsNaN(fe.Width) && fe.Width > 0 ? fe.Width : fe.ActualWidth;
            var h = !double.IsNaN(fe.Height) && fe.Height > 0 ? fe.Height : fe.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                fe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                w = Math.Max(w, fe.DesiredSize.Width);
                h = Math.Max(h, fe.DesiredSize.Height);
            }
            return new Rect(ox, oy, Math.Max(8, w), Math.Max(8, h));
        }
        return new Rect(ox, oy, 16, 16);
    }

    private UIElement? HitTestAnnotation(Point localDip)
    {
        for (var i = AnnotationCanvas.Children.Count - 1; i >= 0; i--)
        {
            var elem = AnnotationCanvas.Children[i];
            if (ReferenceEquals(elem, _activeTextBox)) continue;
            var bounds = GetAnnotationLocalBounds(elem);
            var inflated = Rect.Inflate(bounds, 7, 7);
            if (!inflated.Contains(localDip)) continue;

            if (elem is Rectangle && bounds.Width > 24 && bounds.Height > 24)
            {
                var inner = Rect.Inflate(bounds, -7, -7);
                if (inner.Contains(localDip)) continue;
            }
            return elem;
        }
        return null;
    }

    private void SelectAnnotation(UIElement? elem)
    {
        _selectedAnnotation = elem;
        UpdateAnnotationSelectionBox();
        if (!_selection.IsEmpty)
            PositionToolbars(true, PhysicalToDipRect(_selection));
    }

    private void UpdateAnnotationSelectionBox()
    {
        if (_selectedAnnotation == null || _selection.IsEmpty || !AnnotationCanvas.Children.Contains(_selectedAnnotation))
        {
            _selectedAnnotation = null;
            AnnotationSelectionBox.Visibility = Visibility.Collapsed;
            return;
        }
        var localBounds = GetAnnotationLocalBounds(_selectedAnnotation);
        var selLeft = _selection.X * _scaleX;
        var selTop = _selection.Y * _scaleY;
        Canvas.SetLeft(AnnotationSelectionBox, selLeft + localBounds.Left - 4);
        Canvas.SetTop(AnnotationSelectionBox, selTop + localBounds.Top - 4);
        AnnotationSelectionBox.Width = localBounds.Width + 8;
        AnnotationSelectionBox.Height = localBounds.Height + 8;
        AnnotationSelectionBox.Visibility = Visibility.Visible;
    }

    private void ApplyStyleToSelectedAnnotation()
    {
        if (_selectedAnnotation == null) return;
        var brush = new SolidColorBrush(_activeColor);
        if (_selectedAnnotation is Rectangle or Ellipse)
        {
            var shape = (Shape)_selectedAnnotation;
            shape.Stroke = brush;
            shape.StrokeThickness = _activeThickness;
        }
        else if (_selectedAnnotation is Polyline poly)
        {
            poly.Stroke = brush;
            poly.StrokeThickness = _activeThickness;
        }
        else if (_selectedAnnotation is System.Windows.Shapes.Path arrow && arrow.Tag is ArrowMetadata meta)
        {
            arrow.Fill = brush;
            arrow.Stroke = brush;
            arrow.Data = BuildArrowGeometry(meta.Start, meta.End, 8 + _activeThickness * 2);
        }
        else if (_selectedAnnotation is TextBlock tb)
        {
            tb.Foreground = brush;
            tb.FontSize = 14 + _activeThickness * 1.5;
        }
        else if (_selectedAnnotation is Grid { Tag: "StepBadge" } grid && grid.Children.OfType<Ellipse>().FirstOrDefault() is { } circle)
        {
            circle.Fill = brush;
        }
        else if (_selectedAnnotation is Image mosaic)
        {
            var left = GetSafeCanvasLeft(mosaic);
            var top = GetSafeCanvasTop(mosaic);
            mosaic.Source = BuildMosaicPatch(left, top, mosaic.Width, mosaic.Height, Math.Max(6, (int)(_activeThickness * 3)));
        }
        UpdateAnnotationSelectionBox();
    }

    private void RemoveAnnotationElement(UIElement elem)
    {
        if (!AnnotationCanvas.Children.Contains(elem)) return;
        if (ReferenceEquals(elem, _selectedAnnotation))
            SelectAnnotation(null);
        if (elem is Grid { Tag: "StepBadge" })
            _stepCounter = Math.Max(1, _stepCounter - 1);
        AnnotationCanvas.Children.Remove(elem);
        _redoStack.Push(elem);
        UpdateUndoRedoButtons();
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
        SelectAnnotation(label);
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
        CloseOcrOverlay();
        if (_undoStack.Count == 0) return;
        var elem = _undoStack.Pop();
        if (ReferenceEquals(elem, _selectedAnnotation))
            SelectAnnotation(null);
        if (elem is Grid { Tag: "StepBadge" })
            _stepCounter = Math.Max(1, _stepCounter - 1);
        AnnotationCanvas.Children.Remove(elem);
        _redoStack.Push(elem);
        UpdateUndoRedoButtons();
    }

    private void RedoAnnotation()
    {
        CloseOcrOverlay();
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

    private BitmapSource RenderSelectionBitmap(bool recordHistory)
    {
        CommitActiveTextBox();
        SelectAnnotation(null);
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

            // 3. 将标注画布从 DIP 缩放到物理像素叠加渲染（AnnotationCanvas 本身零 Margin，直接 Render 保证所有标注 1:1 零偏移）
            if (AnnotationCanvas.Children.Count > 0)
            {
                var annRtb = new RenderTargetBitmap(_selection.Width, _selection.Height, 96.0 / _scaleX, 96.0 / _scaleY, PixelFormats.Pbgra32);
                annRtb.Render(AnnotationCanvas);
                dc.DrawImage(annRtb, new Rect(0, 0, _selection.Width, _selection.Height));
            }
        }
        rtb.Render(visual);
        rtb.Freeze();

        if (recordHistory && _historySnapshotIndex < 0)
        {
            _recordHistory(_screen, _selection, rtb, (BitmapSource)DesktopImage.Source);
        }
        return rtb;
    }

    private void ExecuteCopy()
    {
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        _selection = target;
        var bmp = RenderSelectionBitmap(recordHistory: true);
        Close();
        _onCopy(bmp);
    }

    private void ExecuteSilentOcrCopy()
    {
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        _selection = target;
        var bmp = RenderSelectionBitmap(recordHistory: true);
        var openPanel = _getPreferOpenOcrPanel();
        Close();
        if (openPanel)
        {
            // 立即弹出排版面板并在面板内异步识别 + 自动复制，零弹出等待延迟
            _onOpenOcrPanel(bmp, null);
            return;
        }
        _ = CopyRecognizedTextAsync(bmp);
    }

    private async Task CopyRecognizedTextAsync(BitmapSource bmp)
    {
        // 识别内部已使用后台线程，回到原 Dispatcher 后再更新剪贴板与历史。
        var res = await NativeWinRtOcr.RecognizeAsync(bmp);
        if (!res.IsEmpty) _onCopyOcr(res.FullText);
    }

    private async Task ToggleInteractiveOcrAsync()
    {
        if (OcrResultPanel.Visibility == Visibility.Visible)
        {
            CloseOcrOverlay();
            return;
        }
        if (_mode is not (InteractionMode.Hovering or InteractionMode.Selected)) return;
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        if (_selection.IsEmpty)
        {
            _selection = target;
            FinalizeSelectionOrReset();
        }

        SelectAnnotation(null);
        BtnOcr.Background = (Brush)FindResource("WarmSelected");
        OcrOverlayCanvas.Children.Clear();
        OcrOverlayCanvas.Visibility = Visibility.Visible;
        OcrStatusText.Text = "正在识别文字…";
        OcrResultTextBox.Text = "";
        OcrResultPanel.Visibility = Visibility.Visible;
        PositionToolbars(true, PhysicalToDipRect(_selection));

        // 从开始识别起就绑定当前位图，等待期间跳到排版面板也不能复用上次选区。
        using var request = _ocrGate.Begin();
        _latestOcrResult = null;
        var bmp = _latestOcrBitmap = RenderSelectionBitmap(recordHistory: false);
        CaptureOcrResult res;
        try { res = await NativeWinRtOcr.RecognizeForLanguageAsync(bmp, null, null, request.Token); }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { return; }
        if (!_ocrGate.IsCurrent(request) || !IsVisible || OcrResultPanel.Visibility != Visibility.Visible) return;
        _latestOcrResult = res;

        if (res.IsEmpty)
        {
            OcrStatusText.Text = "OCR · 未识别到文字";
            OcrResultTextBox.Text = EmptyOcrPlaceholder;
            return;
        }

        RefreshQuickOcrText();

        foreach (var line in res.Lines)
        {
            var lineText = line.Text;
            var box = new Border
            {
                Width = Math.Max(8, line.Bounds.Width * _scaleX),
                Height = Math.Max(8, line.Bounds.Height * _scaleY),
                Background = new SolidColorBrush(Color.FromArgb(42, 36, 102, 209)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(200, 36, 102, 209)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Cursor = Cursors.Hand,
                ToolTip = "点击复制该行：" + lineText
            };
            Canvas.SetLeft(box, line.Bounds.X * _scaleX);
            Canvas.SetTop(box, line.Bounds.Y * _scaleY);
            box.MouseEnter += (_, _) => box.Background = new SolidColorBrush(Color.FromArgb(88, 36, 102, 209));
            box.MouseLeave += (_, _) => box.Background = new SolidColorBrush(Color.FromArgb(42, 36, 102, 209));
            box.MouseLeftButtonDown += (_, args) =>
            {
                args.Handled = true;
                _onCopyOcr(lineText);
                OcrStatusText.Text = "✓ 已复制单行文本";
            };
            OcrOverlayCanvas.Children.Add(box);
        }
        PositionToolbars(true, PhysicalToDipRect(_selection));
    }

    private void RefreshQuickOcrText()
    {
        if (_latestOcrResult == null || _latestOcrResult.IsEmpty) return;
        var opt = new CaptureOcrLayoutOptions(
            _quickParagraphMode,
            ChkOcrQuickRemoveSpace.IsChecked == true,
            CaptureOcrPunctuationMode.KeepOriginal);
        var formatted = CaptureFormatting.FormatOcrResult(_latestOcrResult, opt);
        OcrResultTextBox.Text = formatted;
        OcrStatusText.Text = $"OCR · 共 {_latestOcrResult.Lines.Count} 行";
    }

    private void CloseOcrOverlay()
    {
        if (_latestOcrBitmap == null && OcrResultPanel.Visibility != Visibility.Visible) return;
        _ocrGate.Cancel();
        _latestOcrBitmap = null;
        _latestOcrResult = null;
        OcrResultTextBox.Clear();
        OcrOverlayCanvas.Children.Clear();
        OcrOverlayCanvas.Visibility = Visibility.Collapsed;
        OcrResultPanel.Visibility = Visibility.Collapsed;
        BtnOcr.Background = Brushes.Transparent;
    }

    private void ExecutePin()
    {
        var target = GetEffectiveSelection();
        if (target.IsEmpty) return;
        _selection = target;
        var bmp = RenderSelectionBitmap(recordHistory: true);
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
        var bmp = RenderSelectionBitmap(recordHistory: false);
        Close();
        if (_onSave(bmp) && _historySnapshotIndex < 0)
            // 保存对话框打开前遮罩已关闭，不为等待用户选择路径而额外保留整屏位图。
            _recordHistory(_screen, target, bmp, null);
    }

    private void ResetToolButtonsHighlight()
    {
        foreach (var b in new[] { BtnRect, BtnEllipse, BtnArrow, BtnPen, BtnText, BtnStep, BtnMosaic, BtnEraser, BtnOcr })
            b.Background = Brushes.Transparent;
    }

    private void OnToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<CaptureAnnotationTool>(tag, out var tool)) return;
        CloseOcrOverlay();
        SelectAnnotation(null);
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
            b.Background = _activeTool == t ? (Brush)FindResource("WarmSelected") : Brushes.Transparent;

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
        ApplyStyleToSelectedAnnotation();
    }

    private void OnThicknessPick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string s } clicked || !double.TryParse(s, out var v)) return;
        _activeThickness = v;
        foreach (var b in new[] { ThickBtnThin, ThickBtnMid, ThickBtnBold })
        {
            b.Background = ReferenceEquals(b, clicked)
                ? (Brush)FindResource("WarmSelected")
                : Brushes.Transparent;
        }
        ApplyStyleToSelectedAnnotation();
    }

    private void OnReselectClick(object sender, RoutedEventArgs e) => ResetToHoverMode();
    private void OnFullScreenSelectClick(object sender, RoutedEventArgs e) => SelectFullScreen();
    private void OnToggleCursorClick(object sender, RoutedEventArgs e) => ToggleCapturedCursor();
    private void OnReuseHistoryClick(object sender, RoutedEventArgs e) => ReuseHistoryRegion(cycleNext: true);
    private void OnPrevHistorySnapshotClick(object sender, RoutedEventArgs e)
    {
        if (_history.Length == 0) return;
        var next = (_historySnapshotIndex + 1) % _history.Length;
        SwitchHistorySnapshot(next);
    }

    private void OnOcrClick(object sender, RoutedEventArgs e) => _ = ToggleInteractiveOcrAsync();

    private void OnOcrOpenWorkbenchClick(object sender, RoutedEventArgs e)
    {
        var bmp = _latestOcrBitmap ?? RenderSelectionBitmap(recordHistory: true);
        var res = _latestOcrResult;
        if (_historySnapshotIndex < 0 && _latestOcrBitmap != null)
            _recordHistory(_screen, _selection, bmp, (BitmapSource)DesktopImage.Source);
        Close();
        _onOpenOcrPanel(bmp, res);
    }

    private void OnOcrQuickLayoutClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } clicked || !Enum.TryParse<CaptureOcrParagraphMode>(tag, out var mode)) return;
        _quickParagraphMode = mode;
        foreach (var b in new[] { BtnOcrSmart, BtnOcrMerge, BtnOcrPreserve })
        {
            var active = ReferenceEquals(b, clicked);
            b.Background = active ? (Brush)FindResource("WarmSelected") : Brushes.Transparent;
            b.Foreground = active ? (Brush)FindResource("WarmSelectedText") : (Brush)FindResource("WarmInk");
        }
        RefreshQuickOcrText();
    }

    private void OnOcrQuickRemoveSpaceClick(object sender, RoutedEventArgs e) => RefreshQuickOcrText();

    private void OnOcrCopyAllClick(object sender, RoutedEventArgs e)
    {
        var text = OcrResultTextBox.Text.Trim();
        if (text.Length > 0 && text != EmptyOcrPlaceholder)
        {
            _onCopyOcr(text);
            OcrStatusText.Text = "✓ 已复制全部文本";
        }
    }

    private void OnOcrTranslateClick(object sender, RoutedEventArgs e)
    {
        var text = OcrResultTextBox.Text.Trim();
        if (text.Length == 0 || text == EmptyOcrPlaceholder) return;
        _onCopyOcr(text);
        Close();
        _onTranslateOcr?.Invoke(text);
    }

    private void OnOcrSaveNotesClick(object sender, RoutedEventArgs e)
    {
        var text = OcrResultTextBox.Text.Trim();
        if (text.Length == 0 || text == EmptyOcrPlaceholder) return;
        _onSaveOcrToNotes?.Invoke(text);
        OcrStatusText.Text = "✓ 已存入速记";
    }

    private void OnOcrCloseClick(object sender, RoutedEventArgs e) => CloseOcrOverlay();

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
            if (ReferenceEquals(source, ActionBar) ||
                ReferenceEquals(source, StyleBar) ||
                ReferenceEquals(source, LeftSideBar) ||
                ReferenceEquals(source, OcrResultPanel) ||
                ReferenceEquals(source, OcrOverlayCanvas))
            {
                return true;
            }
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
