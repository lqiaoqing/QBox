using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using QBox.Core.Capture;
using QBox.Desktop.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    [Flags]
    private enum Edge { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }
    private enum Gesture { Idle, Select, Move, Resize, Draw, MoveMark }
    private static readonly Edge[] Handles =
    [
        Edge.Left | Edge.Top, Edge.Right | Edge.Top, Edge.Right | Edge.Bottom, Edge.Left | Edge.Bottom,
        Edge.Top, Edge.Right, Edge.Bottom, Edge.Left
    ];
    private readonly NativeToolbarRenderer ui = new();
    private ToolTip? buttonTip;
    private Rectangle sideBar, styleBar;
    private List<NativeToolbarRenderer.ButtonSlot> actionSlots = [], sideSlots = [], colorSlots = [], thickSlots = [];
    private int hoveredActionId = -1, hoveredSideId = -1, hoveredThickId = -1;
    private int pressedActionId = -1, pressedSideId = -1;
    private string lastTipText = "";
    private Gesture gesture;
    private Edge edge;
    private Point anchor;
    private Rectangle origin, bar;
    private bool locked, threshold;
    private CaptureAnnotationTool tool;
    private UiElementInspector? inspector;
    private IReadOnlyList<CaptureWindowTarget> windows = [];
    private IReadOnlyList<CaptureRect> chain = [];
    private int level;
    private Point lastHit;
    private long lastProbe;
    private CaptureRect desktop;
    private readonly System.Windows.Forms.Timer hoverRetry = new() { Interval = 25 };
    private System.Windows.Forms.Timer? animTimer;
    private Rectangle targetHoverRect;
    private double animL, animT, animR, animB;
    private bool hasVisualHover, animatingHover;
    private long lastAnimTick;
    private int Unit(int n) => Math.Max(1, (int)Math.Round(n * DeviceDpi / 96.0));
    private double DipScale => 96.0 / DeviceDpi;

    private Rectangle CurrentViewport(Point near)
    {
        var viewport = new Rectangle(0, 0, Frame.Width, Frame.Height);
        if (service == null) return viewport;
        var monitor = Screen.FromPoint(PointToScreen(near)).Bounds;
        var part = Rectangle.Intersect(viewport, RectangleToClient(monitor));
        return part.Width >= Unit(120) && part.Height >= Unit(50) ? part : viewport;
    }

    internal void OpenDesktop(Rectangle bounds, Rectangle? placement = null)
    {
        var snapshot = ScreenCapture.EnumerateWindowBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        Begin(placement ?? bounds, Surface.Grab(bounds), initialHover: true);
        CapturePointer(bounds);
        desktop = new CaptureRect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        windows = snapshot;
        inspector = new UiElementInspector();
        var p = System.Windows.Forms.Cursor.Position;
        Hover(new Point(p.X - bounds.Left, p.Y - bounds.Top), true, full: true);
    }

    private void StopHoverAnimation()
    {
        if (!animatingHover) return;
        animatingHover = false;
        animTimer?.Stop();
    }

    private void OnHoverAnimationTick(object? sender, EventArgs e)
    {
        if (!animatingHover || locked || gesture != Gesture.Idle || source == null)
        {
            StopHoverAnimation();
            return;
        }
        var now = Environment.TickCount64;
        var dt = Math.Clamp((now - lastAnimTick) / 1000.0, 0.002, 0.050);
        lastAnimTick = now;
        double factor = 1.0 - Math.Exp(-dt * 30.0);
        animL += (targetHoverRect.Left - animL) * factor;
        animT += (targetHoverRect.Top - animT) * factor;
        animR += (targetHoverRect.Right - animR) * factor;
        animB += (targetHoverRect.Bottom - animB) * factor;

        double tol = Math.Max(0.6, 0.6 / DipScale);
        bool done = Math.Abs(animL - targetHoverRect.Left) < tol &&
                    Math.Abs(animT - targetHoverRect.Top) < tol &&
                    Math.Abs(animR - targetHoverRect.Right) < tol &&
                    Math.Abs(animB - targetHoverRect.Bottom) < tol;
        Rectangle next;
        if (done)
        {
            StopHoverAnimation();
            animL = targetHoverRect.Left; animT = targetHoverRect.Top;
            animR = targetHoverRect.Right; animB = targetHoverRect.Bottom;
            next = targetHoverRect;
        }
        else
        {
            int l = (int)Math.Round(animL), t = (int)Math.Round(animT);
            int r = Math.Max(l + 1, (int)Math.Round(animR));
            int b = Math.Max(t + 1, (int)Math.Round(animB));
            next = Rectangle.FromLTRB(l, t, r, b);
        }
        ChangeSelection(next, cursor);
    }

    private void ResetInput()
    {
        hoverRetry.Stop();
        StopHoverAnimation();
        hasVisualHover = false;
        targetHoverRect = Rectangle.Empty;
        gesture = Gesture.Idle;
        locked = threshold = false;
        tool = CaptureAnnotationTool.None;
        chain = [];
        bar = sideBar = styleBar = Rectangle.Empty;
        actionSlots.Clear(); sideSlots.Clear(); colorSlots.Clear(); thickSlots.Clear();
        hoveredActionId = hoveredSideId = hoveredThickId = -1;
        pressedActionId = pressedSideId = -1;
        UpdateTip("");
        level = 0;
        Cursor = Cursors.Cross;
    }

    private void UpdateTip(string text)
    {
        if (lastTipText == text) return;
        lastTipText = text;
        if (!interactive || !IsHandleCreated) return;
        if (string.IsNullOrEmpty(text))
        {
            buttonTip?.SetToolTip(this, "");
            return;
        }
        buttonTip ??= new ToolTip { ShowAlways = true, InitialDelay = 400, ReshowDelay = 200 };
        buttonTip.SetToolTip(this, text);
    }

    private void Hover(Point p, bool force = false, bool keepLevel = false, bool full = false)
    {
        var now = Environment.TickCount64;
        if (!keepLevel && (force || chain.Count == 0 || (now - lastProbe >= 25 &&
            (Math.Abs(p.X - lastHit.X) > 3 || Math.Abs(p.Y - lastHit.Y) > 3))))
        {
            hoverRetry.Stop();
            chain = inspector?.HitTestHierarchy(desktop, windows, p.X, p.Y, detect)
                ?? [new CaptureRect(0, 0, Frame.Width, Frame.Height)];
            lastHit = p;
            lastProbe = now;
            level = 0;
        }
        else if (!keepLevel && p != lastHit && interactive) hoverRetry.Start();
        var r = chain[level];
        var nextTarget = new Rectangle(r.X, r.Y, r.Width, r.Height);
        targetHoverRect = nextTarget;
        if (!interactive || full || !hasVisualHover)
        {
            StopHoverAnimation();
            hasVisualHover = true;
            animL = nextTarget.Left; animT = nextTarget.Top;
            animR = nextTarget.Right; animB = nextTarget.Bottom;
            ChangeSelection(nextTarget, p, full: full);
            return;
        }
        double tol = Math.Max(0.6, 0.6 / DipScale);
        if (Math.Abs(animL - nextTarget.Left) < tol && Math.Abs(animT - nextTarget.Top) < tol &&
            Math.Abs(animR - nextTarget.Right) < tol && Math.Abs(animB - nextTarget.Bottom) < tol)
        {
            StopHoverAnimation();
            animL = nextTarget.Left; animT = nextTarget.Top;
            animR = nextTarget.Right; animB = nextTarget.Bottom;
            ChangeSelection(nextTarget, p);
            return;
        }
        if (!animatingHover)
        {
            animatingHover = true;
            lastAnimTick = Environment.TickCount64;
            if (animTimer == null)
            {
                animTimer = new System.Windows.Forms.Timer { Interval = 15 };
                animTimer.Tick += OnHoverAnimationTick;
            }
            animTimer.Start();
        }
        ChangeSelection(selection.IsEmpty ? nextTarget : selection, p);
    }

    private Point Grip(Edge e)
    {
        int x = (e & Edge.Left) != 0 ? selection.Left : (e & Edge.Right) != 0 ? selection.Right : selection.Left + selection.Width / 2;
        int y = (e & Edge.Top) != 0 ? selection.Top : (e & Edge.Bottom) != 0 ? selection.Bottom : selection.Top + selection.Height / 2;
        return new Point(Math.Min(x, Frame.Width - 1), Math.Min(y, Frame.Height - 1));
    }

    private Edge Hit(Point p)
    {
        var best = Edge.None;
        int distance = int.MaxValue;
        foreach (var e in Handles)
        {
            var point = Grip(e);
            int dx = Math.Abs(p.X - point.X), dy = Math.Abs(p.Y - point.Y);
            if (Math.Max(dx, dy) > Unit(7) || dx + dy >= distance) continue;
            best = e;
            distance = dx + dy;
        }
        return best;
    }

    private void DrawControls(Graphics g, bool handles = true)
    {
        if (!bar.IsEmpty && g.IsVisible(Rectangle.Inflate(bar, Unit(14), Unit(14))))
            ui.DrawActionBar(g, bar, actionSlots, tool, ocrPanel != null, hoveredActionId, pressedActionId, service != null, DipScale);
        if (!sideBar.IsEmpty && g.IsVisible(Rectangle.Inflate(sideBar, Unit(6), Unit(6))))
            ui.DrawLeftSideBar(g, sideSlots, showPointer, hoveredSideId, pressedSideId, DipScale);
        if (!styleBar.IsEmpty && g.IsVisible(Rectangle.Inflate(styleBar, Unit(12), Unit(12))))
            ui.DrawStyleBar(g, styleBar, colorSlots, thickSlots, ink, weight, hoveredThickId, DipScale);
        if (handles)
        {
            var prevMode = g.SmoothingMode;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float radius = 4.5f / (float)DipScale;
            float ringWidth = Math.Max(1.5f, 1.8f / (float)DipScale);
            gripRingPen.Width = ringWidth;
            foreach (var e in Handles)
            {
                var p = Grip(e);
                g.FillEllipse(gripFillBrush, p.X - radius, p.Y - radius, radius * 2f, radius * 2f);
                g.DrawEllipse(gripRingPen, p.X - radius, p.Y - radius, radius * 2f, radius * 2f);
            }
            g.SmoothingMode = prevMode;
        }
    }

    private void AddHandlesDirty(Region dirty)
    {
        if (selection.IsEmpty) return;
        int margin = Unit(8);
        foreach (var handle in Handles)
            dirty.Union(Rectangle.Inflate(new Rectangle(Grip(handle), Size.Empty), margin, margin));
    }

    private void SetBar(bool visible, bool firstSelection = false)
    {
        if (!visible)
        {
            using var dirty = new Region(Rectangle.Empty);
            if (!bar.IsEmpty) dirty.Union(Rectangle.Inflate(bar, Unit(14), Unit(14)));
            if (!sideBar.IsEmpty) dirty.Union(Rectangle.Inflate(sideBar, Unit(6), Unit(6)));
            if (!styleBar.IsEmpty) dirty.Union(Rectangle.Inflate(styleBar, Unit(12), Unit(12)));
            AddHandlesDirty(dirty);
            bar = sideBar = styleBar = Rectangle.Empty;
            actionSlots.Clear(); sideSlots.Clear(); colorSlots.Clear(); thickSlots.Clear();
            UpdateTip("");
            using var check = Frame.Draw();
            if (!dirty.IsEmpty(check)) RefreshRegion(dirty);
            return;
        }

        using var oldDirty = new Region(Rectangle.Empty);
        if (!bar.IsEmpty) oldDirty.Union(Rectangle.Inflate(bar, Unit(14), Unit(14)));
        if (!sideBar.IsEmpty) oldDirty.Union(Rectangle.Inflate(sideBar, Unit(6), Unit(6)));
        if (!styleBar.IsEmpty) oldDirty.Union(Rectangle.Inflate(styleBar, Unit(12), Unit(12)));

        var viewport = CurrentViewport(new Point(Math.Max(0, selection.Right - 1), Math.Max(0, selection.Bottom - 1)));
        var barSize = ui.MeasureActionBar(service != null, DipScale);
        bar = NativeOverlayLayout.ComputeActionBarRect(selection, viewport, barSize, DipScale);
        actionSlots = ui.LayoutActionBar(bar, service != null, undo.Count > 0, redo.Count > 0, DipScale);

        if (service != null)
        {
            var sideSize = ui.MeasureLeftSideBar(DipScale);
            sideBar = NativeOverlayLayout.ComputeLeftSideBarRect(selection, viewport, sideSize, DipScale);
            sideSlots = ui.LayoutLeftSideBar(sideBar, DipScale);
        }
        else
        {
            sideBar = Rectangle.Empty;
            sideSlots.Clear();
        }

        bool showStyle = tool is not (CaptureAnnotationTool.None or CaptureAnnotationTool.Eraser) || selected >= 0;
        if (showStyle)
        {
            var styleSize = ui.MeasureStyleBar(DipScale);
            styleBar = NativeOverlayLayout.ComputeStyleBarRect(bar, viewport, styleSize, DipScale);
            (colorSlots, thickSlots) = ui.LayoutStyleBar(styleBar, DipScale);
        }
        else
        {
            styleBar = Rectangle.Empty;
            colorSlots.Clear();
            thickSlots.Clear();
        }

        using var newDirty = new Region(Rectangle.Inflate(bar, Unit(14), Unit(14)));
        if (!sideBar.IsEmpty) newDirty.Union(Rectangle.Inflate(sideBar, Unit(6), Unit(6)));
        if (!styleBar.IsEmpty) newDirty.Union(Rectangle.Inflate(styleBar, Unit(12), Unit(12)));
        if (firstSelection)
        {
            AddEdges(newDirty, selection, Unit(4));
            AddHandlesDirty(newDirty);
        }
        newDirty.Union(oldDirty);
        RefreshRegion(newDirty);
    }

    internal void Choose(int index)
    {
        EndText(true);
        if (index != 16) CloseRecognition();
        switch (index)
        {
            case >= 0 and <= 8:
                SelectMark(-1);
                tool = service != null && (int)tool == index ? CaptureAnnotationTool.None : (CaptureAnnotationTool)index;
                break;
            case 9: Undo(); SetBar(true); return;
            case 10: Redo(); SetBar(true); return;
            case 11: Reselect(cursor); return;
            case 12: Output(true); return;
            case 13: Output(false); return;
            case 14: Close(); return;
            case 16: ToggleRecognition(); return;
            case 17: Complete(ActionKind.Pin); return;
        }
        SetBar(true);
    }

    private void TriggerActionItem(NativeToolbarRenderer.ActionItemId id)
    {
        switch (id)
        {
            case NativeToolbarRenderer.ActionItemId.Rectangle: Choose(1); break;
            case NativeToolbarRenderer.ActionItemId.Ellipse: Choose(2); break;
            case NativeToolbarRenderer.ActionItemId.Arrow: Choose(3); break;
            case NativeToolbarRenderer.ActionItemId.Pen: Choose(4); break;
            case NativeToolbarRenderer.ActionItemId.Text: Choose(5); break;
            case NativeToolbarRenderer.ActionItemId.NumberStep: Choose(6); break;
            case NativeToolbarRenderer.ActionItemId.Mosaic: Choose(7); break;
            case NativeToolbarRenderer.ActionItemId.Eraser: Choose(8); break;
            case NativeToolbarRenderer.ActionItemId.Undo: Choose(9); break;
            case NativeToolbarRenderer.ActionItemId.Redo: Choose(10); break;
            case NativeToolbarRenderer.ActionItemId.Ocr: Choose(16); break;
            case NativeToolbarRenderer.ActionItemId.Pin: Choose(17); break;
            case NativeToolbarRenderer.ActionItemId.Save: Choose(12); break;
            case NativeToolbarRenderer.ActionItemId.Cancel: Choose(14); break;
            case NativeToolbarRenderer.ActionItemId.Copy: Choose(13); break;
        }
    }

    private void TriggerSideItem(NativeToolbarRenderer.SideItemId id)
    {
        switch (id)
        {
            case NativeToolbarRenderer.SideItemId.Reselect: Reselect(cursor); break;
            case NativeToolbarRenderer.SideItemId.FullScreen: FullScreen(); break;
            case NativeToolbarRenderer.SideItemId.ToggleCursor: TogglePointer(); SetBar(true); break;
            case NativeToolbarRenderer.SideItemId.ReuseRegion: Reuse(true); break;
            case NativeToolbarRenderer.SideItemId.PrevHistory:
                if (history.Length > 0) SwitchHistory((historyIndex + 1) % history.Length);
                break;
        }
    }

    private bool IsOverUiBar(Point p) =>
        (!bar.IsEmpty && bar.Contains(p)) ||
        (!sideBar.IsEmpty && sideBar.Contains(p)) ||
        (!styleBar.IsEmpty && styleBar.Contains(p));

    private bool HandleUiPress(Point p)
    {
        if (!bar.IsEmpty && bar.Contains(p))
        {
            foreach (var slot in actionSlots)
            {
                if (!slot.Bounds.Contains(p)) continue;
                if (slot.Enabled) TriggerActionItem((NativeToolbarRenderer.ActionItemId)slot.Id);
                return true;
            }
            return true;
        }
        if (!sideBar.IsEmpty && sideBar.Contains(p))
        {
            foreach (var slot in sideSlots)
            {
                if (!slot.Bounds.Contains(p)) continue;
                TriggerSideItem((NativeToolbarRenderer.SideItemId)slot.Id);
                return true;
            }
            return true;
        }
        if (!styleBar.IsEmpty && styleBar.Contains(p))
        {
            foreach (var slot in colorSlots)
            {
                if (!slot.Bounds.Contains(p)) continue;
                SetStyle(NativeToolbarRenderer.PaletteColors[slot.Id].Color, weight);
                return true;
            }
            foreach (var slot in thickSlots)
            {
                if (!slot.Bounds.Contains(p)) continue;
                SetStyle(ink, slot.Id);
                return true;
            }
            return true;
        }
        return false;
    }

    private void UpdateToolbarHover(Point p)
    {
        int nextAct = -1, nextSide = -1, nextThick = -1;
        string tip = "";
        if (!bar.IsEmpty && bar.Contains(p))
        {
            foreach (var s in actionSlots)
                if (s.Bounds.Contains(p)) { nextAct = s.Id; tip = s.ToolTip; break; }
        }
        else if (!sideBar.IsEmpty && sideBar.Contains(p))
        {
            foreach (var s in sideSlots)
                if (s.Bounds.Contains(p)) { nextSide = s.Id; tip = s.ToolTip; break; }
        }
        else if (!styleBar.IsEmpty && styleBar.Contains(p))
        {
            foreach (var s in thickSlots)
                if (s.Bounds.Contains(p)) { nextThick = s.Id; break; }
        }

        UpdateTip(tip);
        if (nextAct == hoveredActionId && nextSide == hoveredSideId && nextThick == hoveredThickId) return;
        hoveredActionId = nextAct;
        hoveredSideId = nextSide;
        hoveredThickId = nextThick;
        using var dirty = new Region(Rectangle.Empty);
        if (!bar.IsEmpty) dirty.Union(bar);
        if (!sideBar.IsEmpty) dirty.Union(sideBar);
        if (!styleBar.IsEmpty) dirty.Union(styleBar);
        using var check = Frame.Draw();
        if (!dirty.IsEmpty(check))
        {
            using var g = Frame.Draw();
            g.SetClip(dirty, System.Drawing.Drawing2D.CombineMode.Replace);
            DrawControls(g, false);
            Invalidate(dirty);
        }
    }

    private void Reselect(Point p)
    {
        CloseRecognition();
        ResetInput();
        Capture = false;
        ClearMarks();
        selection = lens = Rectangle.Empty;
        Hover(p, true, full: true);
    }

    internal void Press(Point p)
    {
        if (gesture != Gesture.Idle) return;
        hoverRetry.Stop();
        EndText(true);
        if (HandleUiPress(p)) return;
        if (ClickLine(p)) return;
        CloseRecognition();
        edge = locked ? Hit(p) : Edge.None;
        anchor = p;
        origin = selection;
        threshold = false;
        if (edge != Edge.None) { SelectMark(-1); gesture = Gesture.Resize; }
        else if (locked && selection.Contains(p))
        {
            int hit = HitMark(p);
            if (tool != CaptureAnnotationTool.Eraser && hit >= 0 &&
                (tool == CaptureAnnotationTool.None || selected == hit || marks[hit].Kind is CaptureAnnotationTool.Text or CaptureAnnotationTool.NumberStep))
            {
                SelectMark(hit);
                moving = marks[hit];
                gesture = Gesture.MoveMark;
                SetBar(false);
                return;
            }
            SelectMark(-1);
            if (tool == CaptureAnnotationTool.Text) { StartText(p); return; }
            if (tool == CaptureAnnotationTool.NumberStep) { Stamp(p); return; }
            if (tool == CaptureAnnotationTool.Eraser) { Erase(p); return; }
            gesture = tool == CaptureAnnotationTool.None ? Gesture.Move : Gesture.Draw;
        }
        else
        {
            if (locked) Reselect(p);
            // 等松键后确认是单击再补探测，避免首次拖选前同步重画大块悬停区域。
            gesture = Gesture.Select;
        }
        if (!bar.IsEmpty) SetBar(false);
    }

    internal void Track(Point p)
    {
        int dx = p.X - anchor.X, dy = p.Y - anchor.Y;
        switch (gesture)
        {
            case Gesture.Idle:
                if (!locked) { Hover(p); return; }
                cursor = p;
                UpdateToolbarHover(p);
                UpdateOcrHover(p);
                Cursor = IsOverUiBar(p) || hoveredOcrLine >= 0 ? Cursors.Hand : Hit(p) switch
                {
                    Edge.Top or Edge.Bottom => Cursors.SizeNS,
                    Edge.Left or Edge.Right => Cursors.SizeWE,
                    (Edge.Top | Edge.Left) or (Edge.Bottom | Edge.Right) => Cursors.SizeNWSE,
                    Edge.None => selection.Contains(p) && tool == CaptureAnnotationTool.None ? Cursors.SizeAll :
                        (selection.Contains(p) && tool == CaptureAnnotationTool.Text ? Cursors.IBeam : Cursors.Cross),
                    _ => Cursors.SizeNESW
                };
                return;
            case Gesture.Select:
                threshold |= Math.Max(Math.Abs(dx), Math.Abs(dy)) >= 5;
                if (threshold) Drag(anchor, p, false);
                break;
            case Gesture.MoveMark: MoveMark(dx, dy); break;
            case Gesture.Move:
                var moved = new CaptureRect(origin.X, origin.Y, origin.Width, origin.Height)
                    .MoveBy(dx, dy, 0, 0, Frame.Width, Frame.Height);
                ChangeSelection(new Rectangle(moved.X, moved.Y, moved.Width, moved.Height), p, false);
                break;
            case Gesture.Resize:
                int l = origin.Left, t = origin.Top, r = origin.Right, b = origin.Bottom;
                if ((edge & Edge.Left) != 0) l = Math.Clamp(l + dx, 0, r - 4);
                if ((edge & Edge.Right) != 0) r = Math.Clamp(r + dx, l + 4, Frame.Width);
                if ((edge & Edge.Top) != 0) t = Math.Clamp(t + dy, 0, b - 4);
                if ((edge & Edge.Bottom) != 0) b = Math.Clamp(b + dy, t + 4, Frame.Height);
                ChangeSelection(Rectangle.FromLTRB(l, t, r, b), p);
                break;
            case Gesture.Draw: Drag(anchor, p, true); break;
        }
    }

    internal void ReleaseAt(Point p)
    {
        if (gesture == Gesture.Idle) return;
        Track(p);
        if (gesture == Gesture.Select && (!threshold || selection.Width < 4 || selection.Height < 4))
        {
            // 拖出再回到起点、单向微抖与单击一样锁定悬停真实目标（不截取动画中间帧），保留滚轮层级。
            bool cached = chain.Count > 0 && chain[level].Contains(anchor.X, anchor.Y) &&
                Math.Abs(anchor.X - lastHit.X) <= 3 && Math.Abs(anchor.Y - lastHit.Y) <= 3;
            Hover(anchor, force: !cached, keepLevel: cached, full: !interactive);
            if (!targetHoverRect.IsEmpty)
            {
                StopHoverAnimation();
                ChangeSelection(targetHoverRect, p, magnify: false);
            }
        }
        CommitMove();
        gesture = Gesture.Idle;
        if (selection.Width < 4 || selection.Height < 4) { Reselect(p); return; }
        Finish();
        var firstSelection = !locked;
        locked = true;
        SetBar(true, firstSelection);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!interactive || source == null) return;
        if (e.Button == MouseButtons.Right && IsTextEditing) { EndText(true); return; }
        if (e.Button == MouseButtons.Right)
        {
            if (gesture != Gesture.Idle) { Reselect(e.Location); return; }
            if (ocrPanel != null) CloseRecognition();
            else if (selected >= 0) SelectMark(-1);
            else if (locked) Reselect(e.Location);
            else Close();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (e.Clicks == 2 && service != null && !IsOverUiBar(e.Location))
        {
            if (locked && selection.Contains(e.Location))
            {
                int hit = HitMark(e.Location);
                if (hit >= 0 && marks[hit].Kind == CaptureAnnotationTool.Text) { EditText(hit); return; }
                Complete(ActionKind.Copy);
                return;
            }
            if (!locked && !targetHoverRect.IsEmpty)
            {
                StopHoverAnimation();
                selection = targetHoverRect;
                Complete(ActionKind.Copy);
                return;
            }
        }
        Press(e.Location);
        if (gesture != Gesture.Idle) Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (interactive && source != null) Track(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!interactive || e.Button != MouseButtons.Left || source == null) return;
        ReleaseAt(e.Location);
        Capture = false;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (!interactive || locked || gesture != Gesture.Idle || chain.Count < 2) return;
        hoverRetry.Stop();
        level = Math.Clamp(level + Math.Sign(e.Delta), 0, chain.Count - 1);
        lastHit = e.Location;
        Hover(e.Location, keepLevel: true);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!interactive) return;
        if (IsTextEditing) return;
        if (e.KeyCode == Keys.Escape && ocrPanel != null) { CloseRecognition(); return; }
        if (gesture == Gesture.Idle && HandleShortcut(e)) { e.SuppressKeyPress = true; return; }
        if (e.KeyCode == Keys.Escape) Close();
        else if (gesture == Gesture.Idle && locked)
        {
            if (e.Control && e.KeyCode == Keys.Z) Undo();
            else if (e.Control && e.KeyCode == Keys.Y) Redo();
            else if (e.KeyData == (Keys.Control | Keys.S)) Output(true);
            else if (e.KeyData == (Keys.Control | Keys.C) || e.KeyData == Keys.Enter) Output(false);
            else if (service == null && e.Modifiers == Keys.None)
            {
                if (e.KeyCode == Keys.V) Choose(0);
                else if (e.KeyCode == Keys.R) Choose(1);
                else if (e.KeyCode == Keys.E) Choose(2);
                else if (e.KeyCode == Keys.A) Choose(3);
                else if (e.KeyCode == Keys.P) Choose(4);
                else if (e.KeyCode == Keys.T) Choose(5);
                else if (e.KeyCode == Keys.N) Choose(6);
                else if (e.KeyCode == Keys.M) Choose(7);
                else if (e.KeyCode == Keys.X) Choose(8);
            }
        }
    }
}
