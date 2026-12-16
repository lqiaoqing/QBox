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
    private static readonly string[] Buttons = ["移动", "矩形", "椭圆", "箭头", "画笔", "文字", "序号", "马赛克", "橡皮", "撤销", "重做", "重选", "保存", "复制", "退出", "样式", "识字", "贴图", "更多"];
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
    private int Unit(int n) => Math.Max(1, (int)Math.Round(n * DeviceDpi / 96.0));
    private int ButtonWidth { get; set; }
    private int ButtonCount => service == null ? 17 : Buttons.Length;
    private int ButtonIndex(int i) => service == null && i == 16 ? 18 : i;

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

    private void ResetInput()
    {
        hoverRetry.Stop();
        gesture = Gesture.Idle;
        locked = threshold = false;
        tool = CaptureAnnotationTool.None;
        chain = [];
        bar = Rectangle.Empty;
        level = 0;
        Cursor = Cursors.Cross;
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
        ChangeSelection(new Rectangle(r.X, r.Y, r.Width, r.Height), p, full: full);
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
        int radius = Unit(4);
        if (handles) foreach (var e in Handles)
        {
            var p = Grip(e);
            var grip = new Rectangle(p.X - radius, p.Y - radius, radius * 2, radius * 2);
            g.FillRectangle(Brushes.White, grip);
            g.DrawRectangle(Pens.DodgerBlue, grip);
        }
        if (bar.IsEmpty || !g.IsVisible(bar)) return;
        using var background = new SolidBrush(Color.FromArgb(253, 250, 248));
        using var accent = new SolidBrush(Color.FromArgb(167, 73, 47));
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.FillRectangle(background, bar);
        var active = (int)tool;
        for (int i = 0; i < ButtonCount; i++)
        {
            var item = new Rectangle(bar.X + i * ButtonWidth, bar.Y, ButtonWidth, bar.Height);
            if (active == i || i == 13) g.FillRectangle(accent, item);
            if (i == 15)
            {
                using var swatch = new SolidBrush(ink);
                g.FillRectangle(swatch, item.X + 4, item.Bottom - weight - 1, item.Width - 8, weight);
            }
            g.DrawString(Buttons[ButtonIndex(i)], Font, active == i || i == 13 ? Brushes.White : Brushes.Black, item, format);
        }
        g.DrawRectangle(Pens.Gray, bar.X, bar.Y, bar.Width - 1, bar.Height - 1);
    }

    private void SetBar(bool visible, bool firstSelection = false)
    {
        if (!visible)
        {
            using var dirty = new Region(bar);
            bar = Rectangle.Empty;
            RefreshRegion(dirty);
            return;
        }
        var viewport = new Rectangle(0, 0, Frame.Width, Frame.Height);
        if (service != null)
        {
            // 工具条留在选区末端所在屏内，避免显示器高低错位时落入虚拟桌面空洞。
            var monitor = Screen.FromPoint(PointToScreen(new Point(selection.Right - 1, selection.Bottom - 1))).Bounds;
            var part = Rectangle.Intersect(viewport, RectangleToClient(monitor));
            if (part.Width >= ButtonCount && part.Height >= Unit(50)) viewport = part;
        }
        ButtonWidth = Math.Min(Unit(48), Math.Max(1, viewport.Width / ButtonCount));
        int width = ButtonWidth * ButtonCount, height = Unit(34), gap = Unit(12);
        int y = selection.Bottom + gap;
        if (y + height > viewport.Bottom) y = selection.Top - height - gap;
        if (y < viewport.Top) y = Math.Max(viewport.Top, viewport.Bottom - height - gap);
        bar = new Rectangle(Math.Clamp(selection.Right - width, viewport.Left, Math.Max(viewport.Left, viewport.Right - width)), y, width, height);
        // 工具栏完全不透明，切换工具只覆盖原区域，无需重建整圈选区。
        using var g = Frame.Draw();
        DrawControls(g, firstSelection);
        if (service != null && firstSelection) { DrawBadge(g); Invalidate(Badge); }
        Invalidate(bar);
        if (firstSelection)
        {
            int margin = Unit(6);
            foreach (var handle in Handles)
                Invalidate(Rectangle.Inflate(new Rectangle(Grip(handle), Size.Empty), margin, margin));
        }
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
            case 9: Undo(); return;
            case 10: Redo(); return;
            case 11: Reselect(cursor); return;
            case 12: Output(true); return;
            case 13: Output(false); return;
            case 14: Close(); return;
            case 15: ShowMenu(true); return;
            case 16: ToggleRecognition(); return;
            case 17: Complete(ActionKind.Pin); return;
            case 18: ShowMenu(false); return;
        }
        SetBar(true);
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
        if (bar.Contains(p)) { Choose(ButtonIndex((p.X - bar.Left) / ButtonWidth)); return; }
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
                Cursor = bar.Contains(p) ? Cursors.Hand : Hit(p) switch
                {
                    Edge.Top or Edge.Bottom => Cursors.SizeNS,
                    Edge.Left or Edge.Right => Cursors.SizeWE,
                    (Edge.Top | Edge.Left) or (Edge.Bottom | Edge.Right) => Cursors.SizeNWSE,
                    Edge.None => selection.Contains(p) && tool == CaptureAnnotationTool.None ? Cursors.SizeAll : Cursors.Cross,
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
            // 拖出再回到起点、单向微抖与单击一样锁定悬停目标，保留滚轮选中的层级。
            bool cached = chain.Count > 0 && chain[level].Contains(anchor.X, anchor.Y) &&
                Math.Abs(anchor.X - lastHit.X) <= 3 && Math.Abs(anchor.Y - lastHit.Y) <= 3;
            Hover(anchor, force: !cached, keepLevel: cached);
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
        if (e.Button == MouseButtons.Right && editor != null) { EndText(true); return; }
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
        if (e.Clicks == 2 && service != null && !bar.Contains(e.Location) && selection.Contains(e.Location))
        {
            int hit = HitMark(e.Location);
            if (hit >= 0 && marks[hit].Kind == CaptureAnnotationTool.Text) EditText(hit);
            else Complete(ActionKind.Copy);
            return;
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
        if (editor != null) return;
        if (e.KeyCode == Keys.Escape && ocrPanel != null) { CloseRecognition(); return; }
        if (gesture == Gesture.Idle && HandleShortcut(e)) { e.SuppressKeyPress = true; return; }
        if (e.KeyCode == Keys.Escape) Close();
        else if (gesture == Gesture.Idle && locked)
        {
            if (e.Control && e.KeyCode == Keys.Z) Undo();
            else if (e.Control && e.KeyCode == Keys.Y) Redo();
            else if (e.KeyData == (Keys.Control | Keys.S)) Output(true);
            else if (e.KeyData == (Keys.Control | Keys.C) || e.KeyData == Keys.Enter) Output(false);
            else if (e.Modifiers != Keys.None) return;
            else if (e.KeyCode == Keys.V) Choose(0);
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
