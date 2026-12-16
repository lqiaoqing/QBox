using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using QBox.Core.Capture;

// 画布使用虚拟桌面的物理像素。窗口可复用，整屏像素只在一次框选期间有效。
internal sealed partial class NativeCanvas : Form
{
    private Surface? source, frame;
    private Rectangle selection, preview, lens;
    private readonly List<(Rectangle Bounds, bool Ellipse)> marks = [];
    private Point cursor;
    private readonly bool interactive;
    internal Rectangle Selection => selection;
    internal Surface Frame => frame ?? throw new InvalidOperationException();
    protected override bool ShowWithoutActivation => !interactive;

    internal NativeCanvas(bool interactive)
    {
        this.interactive = interactive;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Cursor = Cursors.Cross;
        ImeMode = ImeMode.Disable;
        // 鼠标停在节流间隔内时补一次命中，避免边界两侧仍显示上一个控件。
        hoverRetry.Tick += (_, _) =>
        {
            hoverRetry.Stop();
            if (!locked && gesture == Gesture.Idle && source != null) Hover(cursor, true);
        };
        SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint, true);
    }

    internal void Begin(Rectangle bounds, Surface original, bool initialHover = false)
    {
        End();
        source = original;
        Bounds = bounds;
        frame = new Surface(original.Width, original.Height);
        selection = preview = lens = Rectangle.Empty;
        cursor = Point.Empty;
        if (!initialHover) RefreshRegion(null);
    }

    internal void End()
    {
        Hide();
        ResetInput();
        Capture = false;
        inspector?.Dispose();
        inspector = null;
        windows = [];
        marks.Clear();
        frame?.Dispose();
        source?.Dispose();
        source = frame = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && source != null) End();
        if (disposing) hoverRetry.Dispose();
        base.Dispose(disposing);
    }

    internal void Drag(Point start, Point end, bool annotation)
    {
        var r = CaptureRect.FromPoints(start.X, start.Y, end.X, end.Y)
            .ClampTo(0, 0, Frame.Width, Frame.Height);
        var rect = r.IsEmpty ? Rectangle.Empty : new Rectangle(r.X, r.Y, r.Width, r.Height);
        if (!annotation) { ChangeSelection(rect, end); return; }
        rect.Intersect(selection);
        using var dirty = new Region(Rectangle.Empty);
        AddMark(dirty, preview, tool == CaptureAnnotationTool.Ellipse);
        AddMark(dirty, rect, tool == CaptureAnnotationTool.Ellipse);
        preview = rect;
        // 标注裁剪在选区内，选区外的遮罩和工具栏都不需要重绘。
        dirty.Intersect(selection);
        bool inside = lens.IsEmpty;
        dirty.Union(lens);
        lens = Rectangle.Empty;
        RefreshRegion(dirty, inside);
    }

    private static void AddMark(Region dirty, Rectangle r, bool ellipse)
    {
        if (ellipse) dirty.Union(Rectangle.Inflate(r, 3, 3));
        else AddEdges(dirty, r);
    }

    private void ChangeSelection(Rectangle rect, Point end, bool magnify = true, bool full = false)
    {
        // 交叠部分只修复边框、标注和放大镜，避免拖动时反复重绘整屏。
        using var dirty = new Region(selection);
        dirty.Xor(rect);
        int margin = locked ? Unit(6) : 3;
        AddEdges(dirty, selection, margin);
        AddEdges(dirty, rect, margin);
        var dx = rect.X - selection.X;
        var dy = rect.Y - selection.Y;
        for (int i = 0; i < marks.Count && (dx != 0 || dy != 0); i++)
        {
            var mark = marks[i];
            AddMark(dirty, mark.Bounds, mark.Ellipse);
            mark.Bounds.Offset(dx, dy);
            marks[i] = mark;
            AddMark(dirty, mark.Bounds, mark.Ellipse);
        }
        selection = rect;
        dirty.Union(lens);
        cursor = new Point(Math.Clamp(end.X, 0, Frame.Width - 1), Math.Clamp(end.Y, 0, Frame.Height - 1));
        lens = !magnify ? Rectangle.Empty : new Rectangle(
            Math.Max(0, cursor.X + 182 < Frame.Width ? cursor.X + 20 : cursor.X - 182),
            Math.Max(0, cursor.Y + 208 < Frame.Height ? cursor.Y + 20 : cursor.Y - 208), 162, 188);
        dirty.Union(lens);
        RefreshRegion(full ? null : dirty);
    }

    private static void AddEdges(Region dirty, Rectangle r, int margin = 3)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        using var border = new Region(Rectangle.Inflate(r, margin, margin));
        if (r.Width > margin * 2 && r.Height > margin * 2) border.Exclude(Rectangle.Inflate(r, -margin, -margin));
        dirty.Union(border);
    }

    internal void Finish()
    {
        if (preview.Width > 0 && preview.Height > 0) marks.Add((preview, tool == CaptureAnnotationTool.Ellipse));
        preview = Rectangle.Empty;
        if (lens.IsEmpty) return;
        using var old = new Region(lens);
        lens = Rectangle.Empty;
        RefreshRegion(old);
    }

    internal void Undo()
    {
        if (marks.Count == 0) return;
        using var dirty = new Region(Rectangle.Inflate(marks[^1].Bounds, 3, 3));
        marks.RemoveAt(marks.Count - 1);
        RefreshRegion(dirty);
    }

    private void RefreshRegion(Region? dirty, bool inside = false)
    {
        Frame.Restore(source!, dirty);
        using var g = Frame.Draw();
        if (dirty != null) g.SetClip(dirty, CombineMode.Replace);
        if (!inside)
        {
            using var outside = dirty?.Clone() ?? new Region(new Rectangle(0, 0, Frame.Width, Frame.Height));
            outside.Exclude(selection);
            using var identity = new Matrix();
            using var mask = new SolidBrush(Color.FromArgb(122, 0, 0, 0));
            foreach (var part in outside.GetRegionScans(identity)) g.FillRectangle(mask, part);
        }
        if (!selection.IsEmpty)
        {
            g.DrawRectangle(Pens.DodgerBlue, selection);
            var clip = g.Save();
            g.SetClip(selection, CombineMode.Intersect);
            using var pen = new Pen(Color.Red, 3);
            void Draw(Rectangle r, bool ellipse)
            {
                if (r.Width <= 0 || r.Height <= 0) return;
                if (ellipse) g.DrawEllipse(pen, r);
                else g.DrawRectangle(pen, r);
            }
            foreach (var mark in marks) Draw(mark.Bounds, mark.Ellipse);
            Draw(preview, tool == CaptureAnnotationTool.Ellipse);
            g.Restore(clip);
            if (locked) DrawControls(g);
        }
        if (!lens.IsEmpty) DrawLens(g);
        if (dirty == null) Invalidate(); else Invalidate(dirty);
    }

    private void DrawLens(Graphics g)
    {
        int x = lens.Left + 6, y = lens.Top + 6;
        g.FillRectangle(Brushes.Black, lens);
        source!.Zoom(g, cursor, x, y);
        g.DrawRectangle(Pens.White, x + 69, y + 69, 11, 11);
        var color = source!.GetPixel(cursor.X, cursor.Y);
        var hex = CaptureFormatting.FormatColor(color.R, color.G, color.B, CaptureColorFormat.Hex);
        g.DrawString(hex, Font, Brushes.White, x, y + 154);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (frame == null) return;
        frame.Paint(e.Graphics, e.ClipRectangle);
    }
}
