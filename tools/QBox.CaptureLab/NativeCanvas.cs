using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using QBox.Core.Capture;

// 画布使用虚拟桌面的物理像素。窗口可复用，整屏像素只在一次框选期间有效。
internal sealed class NativeCanvas : Form
{
    private Surface? source, frame;
    private Rectangle selection, preview, lens;
    private readonly List<Rectangle> marks = [];
    private Point anchor, cursor;
    private bool dragging, annotating;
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
        SetStyle(ControlStyles.Opaque | ControlStyles.AllPaintingInWmPaint, true);
    }

    internal void Begin(Rectangle bounds, Surface original)
    {
        End();
        source = original;
        Bounds = bounds;
        frame = new Surface(original.Width, original.Height);
        selection = preview = lens = Rectangle.Empty;
        cursor = Point.Empty;
        RefreshRegion(null);
    }

    internal void End()
    {
        Hide();
        Capture = dragging = annotating = false;
        marks.Clear();
        frame?.Dispose();
        source?.Dispose();
        source = frame = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && source != null) End();
        base.Dispose(disposing);
    }

    internal void Drag(Point start, Point end, bool annotation)
    {
        var r = CaptureRect.FromPoints(start.X, start.Y, end.X, end.Y)
            .ClampTo(0, 0, Frame.Width, Frame.Height);
        var rect = r.IsEmpty ? Rectangle.Empty : new Rectangle(r.X, r.Y, r.Width, r.Height);
        using var dirty = new Region(Rectangle.Empty);
        if (annotation)
        {
            rect.Intersect(selection);
            AddEdges(dirty, preview);
            AddEdges(dirty, rect);
            preview = rect;
        }
        else
        {
            // 新旧选区的交集不变，另补上两条轮廓和放大镜移动前后的区域。
            dirty.Union(selection);
            dirty.Xor(rect);
            AddEdges(dirty, selection);
            AddEdges(dirty, rect);
            selection = rect;
        }
        dirty.Union(lens);
        cursor = new Point(Math.Clamp(end.X, 0, Frame.Width - 1), Math.Clamp(end.Y, 0, Frame.Height - 1));
        lens = annotation ? Rectangle.Empty : new Rectangle(
            Math.Max(0, cursor.X + 182 < Frame.Width ? cursor.X + 20 : cursor.X - 182),
            Math.Max(0, cursor.Y + 208 < Frame.Height ? cursor.Y + 20 : cursor.Y - 208), 162, 188);
        dirty.Union(lens);
        RefreshRegion(dirty);
    }

    private static void AddEdges(Region dirty, Rectangle r)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        using var border = new Region(Rectangle.Inflate(r, 3, 3));
        if (r.Width > 6 && r.Height > 6) border.Exclude(Rectangle.Inflate(r, -3, -3));
        dirty.Union(border);
    }

    internal void Finish()
    {
        if (preview.Width > 0 && preview.Height > 0) marks.Add(preview);
        preview = Rectangle.Empty;
        if (lens.IsEmpty) return;
        using var old = new Region(lens);
        lens = Rectangle.Empty;
        RefreshRegion(old);
    }

    internal void Undo()
    {
        if (marks.Count == 0) return;
        using var dirty = new Region(Rectangle.Inflate(marks[^1], 3, 3));
        marks.RemoveAt(marks.Count - 1);
        RefreshRegion(dirty);
    }

    private void RefreshRegion(Region? dirty)
    {
        Frame.Restore(source!, dirty);
        using var g = Frame.Draw();
        if (dirty != null) g.SetClip(dirty, CombineMode.Replace);
        using var outside = dirty?.Clone() ?? new Region(new Rectangle(0, 0, Frame.Width, Frame.Height));
        outside.Exclude(selection);
        using var identity = new Matrix();
        using var mask = new SolidBrush(Color.FromArgb(122, 0, 0, 0));
        foreach (var part in outside.GetRegionScans(identity)) g.FillRectangle(mask, part);
        if (!selection.IsEmpty)
        {
            g.DrawRectangle(Pens.DodgerBlue, selection);
            var clip = g.Save();
            g.SetClip(selection, CombineMode.Intersect);
            using var pen = new Pen(Color.Red, 3);
            foreach (var mark in marks) g.DrawRectangle(pen, mark);
            if (!preview.IsEmpty) g.DrawRectangle(pen, preview);
            g.Restore(clip);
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

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!interactive || source == null) return;
        if (e.Button == MouseButtons.Right)
        {
            marks.Clear();
            preview = selection = lens = Rectangle.Empty;
            Capture = dragging = false;
            RefreshRegion(null);
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        annotating = selection.Contains(e.Location);
        if (!annotating && marks.Count > 0) { marks.Clear(); RefreshRegion(null); }
        anchor = e.Location;
        Capture = dragging = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!interactive || source == null) return;
        if (dragging) Drag(anchor, e.Location, annotating);
        else if (selection.IsEmpty) Drag(e.Location, e.Location, false);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!dragging || e.Button != MouseButtons.Left) return;
        Drag(anchor, e.Location, annotating);
        Finish();
        Capture = dragging = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Close();
        else if (!dragging && e.Control && e.KeyCode == Keys.Z) Undo();
    }
}
