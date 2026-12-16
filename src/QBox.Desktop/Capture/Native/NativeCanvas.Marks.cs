using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using Tool = QBox.Core.Capture.CaptureAnnotationTool;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    // 标注坐标相对选区左上角。移动选区不修改对象，已撤销的标注也能在新位置重做。
    private sealed record Mark(Tool Kind, Rectangle Bounds, Point A, Point B,
        Point[]? Stroke = null, string? Label = null, Color Ink = default, int Weight = 4);
    private readonly record struct Edit(int Index, Mark Item, bool Added, Mark? Before = null);
    private readonly List<Mark> marks = [];
    private readonly Stack<Edit> undo = new(), redo = new();
    private readonly List<Point> stroke = [];
    private Mark? preview;
    private TextBox? editor;
    private TextBox? textInput;
    private readonly Pen drawPen = new(Color.Red, 4) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
    private readonly SolidBrush drawBrush = new(Color.Red);
    private readonly StringFormat centered = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private Font? labelFont;
    private Font LabelFont => labelFont ??= new Font("Microsoft YaHei UI", Unit(17), FontStyle.Regular, GraphicsUnit.Pixel);
    private Point Local(Point p) => new(p.X - selection.X, p.Y - selection.Y);
    private Rectangle OnCanvas(Mark item, Rectangle area)
    {
        var r = item.Bounds;
        r.Offset(area.Location);
        return r;
    }

    private void ClearMarks()
    {
        selected = -1;
        moving = null;
        EndText(false);
        marks.Clear();
        undo.Clear();
        redo.Clear();
        stroke.Clear();
        preview = null;
    }

    private static void Damage(Region dirty, Mark item, Rectangle r)
    {
        if (item.Kind == Tool.Rectangle) AddEdges(dirty, r, 6);
        else dirty.Union(Rectangle.Inflate(r, 6, 6));
    }

    private void Redraw(Mark item)
    {
        using var dirty = new Region(Rectangle.Empty);
        Damage(dirty, item, OnCanvas(item, selection));
        dirty.Intersect(selection);
        RefreshRegion(dirty, true);
    }

    private void Apply(Edit change, bool forward)
    {
        SelectMark(-1);
        if (change.Before is { } previous)
        {
            marks[change.Index] = forward ? change.Item : previous;
            Redraw(previous);
        }
        else if (change.Added == forward) marks.Insert(change.Index, change.Item);
        else marks.RemoveAt(change.Index);
        Redraw(change.Item);
    }

    private void Record(Edit change)
    {
        Apply(change, true);
        undo.Push(change);
        redo.Clear();
    }

    internal void Undo()
    {
        if (!undo.TryPop(out var change)) return;
        Apply(change, false);
        redo.Push(change);
    }

    internal void Redo()
    {
        if (!redo.TryPop(out var change)) return;
        Apply(change, true);
        undo.Push(change);
    }

    private void PreviewMark(Point start, Point end)
    {
        var a = Local(start);
        var b = Local(end);
        b = new Point(Math.Clamp(b.X, 0, selection.Width - 1), Math.Clamp(b.Y, 0, selection.Height - 1));
        var kind = tool == Tool.None ? Tool.Rectangle : tool;
        var previousMosaic = preview?.Bounds;
        using var dirty = new Region(Rectangle.Empty);
        if (preview != null && kind != Tool.Pen) Damage(dirty, preview, OnCanvas(preview, selection));
        var rect = Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        if (kind == Tool.Pen)
        {
            if (stroke.Count == 0) stroke.Add(a);
            var last = stroke[^1];
            if (last == b && preview != null) return;
            if (last != b) stroke.Add(b);
            // 手绘只恢复新增线段，避免每次移动都擦掉整条笔迹。
            var segment = Rectangle.FromLTRB(Math.Min(last.X, b.X), Math.Min(last.Y, b.Y),
                Math.Max(last.X, b.X) + 1, Math.Max(last.Y, b.Y) + 1);
            rect = preview == null ? segment : Rectangle.Union(preview.Bounds, segment);
            segment.Offset(selection.Location);
            dirty.Union(Rectangle.Inflate(segment, 4, 4));
            preview = new Mark(kind, rect, a, b, Ink: ink, Weight: weight);
        }
        else
        {
            bool valid = kind == Tool.Arrow ? a != b : rect.Width > 0 && rect.Height > 0;
            if (kind == Tool.Arrow) rect.Inflate(12, 12);
            preview = valid ? new Mark(kind, rect, a, b, Ink: ink, Weight: weight) : null;
            if (preview != null) Damage(dirty, preview, OnCanvas(preview, selection));
        }
        dirty.Intersect(selection);
        if (kind == Tool.Mosaic && previousMosaic is { } old && old.Location == rect.Location)
        {
            // 同一起点拖动时完整格子的采样不变，只更新边缘的残块与新增或移除的区域。
            var common = Rectangle.Intersect(old, rect);
            int block = Unit(weight * 3);
            common.Width -= common.Width % block;
            common.Height -= common.Height % block;
            common.Offset(selection.Location);
            dirty.Exclude(common);
        }
        RefreshRegion(dirty, true);
    }

    private void CommitPreview()
    {
        if (preview == null) return;
        var item = preview.Kind == Tool.Pen ? preview with { Stroke = stroke.ToArray() } : preview;
        preview = null;
        stroke.Clear();
        // 预览已写入画布，提交仅保存几何信息，不保存位图快照。
        undo.Push(new Edit(marks.Count, item, true));
        redo.Clear();
        marks.Add(item);
    }

    private void Stamp(Point p)
    {
        var at = Local(p);
        int size = Unit(26);
        int next = marks.Where(m => m.Kind == Tool.NumberStep).Select(m => int.Parse(m.Label!)).DefaultIfEmpty().Max() + 1;
        Record(new Edit(marks.Count, new Mark(Tool.NumberStep, new Rectangle(at.X - size / 2,
            at.Y - size / 2, size, size), at, at, Label: next.ToString(), Ink: ink, Weight: weight), true));
    }

    private static PointF[] Arrow(Point a, Point b, int weight)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        dx /= length;
        dy /= length;
        float head = Math.Min(10 + weight * 2, length * 0.65f);
        float shaft = weight * 0.5f, wing = weight + 4;
        PointF Offset(float back, float side) => new(b.X - dx * back - dy * side, b.Y - dy * back + dx * side);
        return [Offset(length, shaft), Offset(head, shaft), Offset(head, wing), b, Offset(head, -wing), Offset(head, -shaft), Offset(length, -shaft)];
    }

    private static GraphicsPath PathFor(Mark item)
    {
        var path = new GraphicsPath();
        switch (item.Kind)
        {
            case Tool.Rectangle: path.AddRectangle(item.Bounds); break;
            case Tool.Ellipse: path.AddEllipse(item.Bounds); break;
            case Tool.Arrow: path.AddPolygon(Arrow(item.A, item.B, item.Weight)); break;
            case Tool.Pen when item.Stroke is { Length: > 1 }: path.AddLines(item.Stroke); break;
            default: path.AddRectangle(item.Bounds); break;
        }
        return path;
    }

    private int HitMark(Point p)
    {
        if (marks.Count == 0) return -1;
        var at = Local(p);
        using var hit = new Pen(Color.Black, Unit(8));
        for (int i = marks.Count - 1; i >= 0; i--)
        {
            var item = marks[i];
            if (!Rectangle.Inflate(item.Bounds, Unit(5), Unit(5)).Contains(at)) continue;
            using var path = PathFor(item);
            if (!path.IsOutlineVisible(at, hit) &&
                (item.Kind is Tool.Rectangle or Tool.Ellipse or Tool.Pen || !path.IsVisible(at))) continue;
            return i;
        }
        return -1;
    }

    private void Erase(Point p)
    {
        int i = HitMark(p);
        if (i >= 0) Record(new Edit(i, marks[i], false));
    }

    private void DrawMarks(Graphics g, bool exporting)
    {
        if (marks.Count == 0 && preview == null) return;
        var state = g.Save();
        if (!exporting) g.TranslateTransform(selection.X, selection.Y);
        g.SetClip(new Rectangle(Point.Empty, selection.Size), CombineMode.Intersect);
        var pen = drawPen;
        var brush = drawBrush;
        foreach (var item in marks) Draw(item);
        if (!exporting && preview != null) Draw(preview);
        g.Restore(state);

        void Draw(Mark item)
        {
            var r = item.Bounds;
            if (!g.IsVisible(Rectangle.Inflate(r, 6, 6))) return;
            pen.Color = item.Ink;
            pen.Width = item.Weight;
            brush.Color = item.Ink;
            switch (item.Kind)
            {
                case Tool.Rectangle: g.DrawRectangle(pen, r); break;
                case Tool.Ellipse: g.DrawEllipse(pen, r); break;
                case Tool.Arrow: g.FillPolygon(brush, Arrow(item.A, item.B, item.Weight)); break;
                case Tool.Pen:
                    IReadOnlyList<Point> points = item.Stroke ?? (IReadOnlyList<Point>)stroke;
                    if (points.Count == 1) g.FillEllipse(brush, points[0].X - pen.Width / 2, points[0].Y - pen.Width / 2, pen.Width, pen.Width);
                    for (int i = 1; i < points.Count; i++) g.DrawLine(pen, points[i - 1], points[i]);
                    break;
                case Tool.Mosaic:
                    source!.Pixelate(g, Rectangle.Intersect(new Rectangle(Point.Empty, selection.Size), r),
                        selection.Location, Unit(item.Weight * 3));
                    break;
                case Tool.NumberStep:
                    g.FillEllipse(brush, r);
                    g.DrawString(item.Label, LabelFont, Brushes.White, r, centered);
                    break;
                case Tool.Text:
                    g.DrawString(item.Label, TextFont(item.Weight), brush, r.Location);
                    break;
            }
        }
    }

    private void StartText(Point p)
    {
        // 复用原生输入框和字体句柄，提交后清空文本及系统编辑历史。
        editor = textInput ??= CreateInput();
        editor.ForeColor = ink;
        editor.Font = TextFont(weight);
        editor.Bounds = new Rectangle(p.X, p.Y, Math.Min(Unit(300), selection.Right - p.X), Math.Min(Unit(90), selection.Bottom - p.Y));
        editor.Show();
        editor.Focus();
    }

    private TextBox CreateInput()
    {
        var box = new TextBox
        {
            Multiline = true, AcceptsReturn = true, WordWrap = false, Font = LabelFont, ForeColor = Color.Red,
            ImeMode = ImeMode.On, BorderStyle = BorderStyle.FixedSingle, Visible = false
        };
        box.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape && e.KeyData != (Keys.Control | Keys.Enter)) return;
            e.SuppressKeyPress = true;
            EndText(e.KeyCode != Keys.Escape);
        };
        Controls.Add(box);
        return box;
    }

    private void EndText(bool commit)
    {
        var box = editor;
        if (box == null) return;
        editor = null;
        var label = box.Text;
        var at = Local(box.Location);
        box.Hide();
        box.Clear();
        box.ClearUndo();
        if (interactive && Visible) Focus();
        var index = editing;
        editing = -1;
        if (!commit || string.IsNullOrWhiteSpace(label)) return;
        Size size;
        using (var graphics = Frame.Draw()) size = Size.Ceiling(graphics.MeasureString(label, box.Font));
        var item = new Mark(Tool.Text, new Rectangle(at, size), at, at, Label: label, Ink: ink, Weight: weight);
        if (index >= 0) Record(new Edit(index, item, true, marks[index]));
        else Record(new Edit(marks.Count, item, true));
    }
}
