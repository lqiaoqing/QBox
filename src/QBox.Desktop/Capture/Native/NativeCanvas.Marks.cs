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
    private NativeTextEditorWindow? wpfEditor;
    private bool wpfEditing;
    private Point textEditOrigin;
    private readonly Pen drawPen = new(Color.FromArgb(0xE0, 0x31, 0x31), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
    private readonly SolidBrush drawBrush = new(Color.FromArgb(0xE0, 0x31, 0x31));
    private readonly StringFormat centered = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private Font? labelFont;
    private Font LabelFont => labelFont ??= new Font("Microsoft YaHei UI", Math.Max(8f, 12f / (float)DipScale), FontStyle.Bold, GraphicsUnit.Pixel);
    internal NativeTextEditorWindow? WpfTextEditor => wpfEditing ? wpfEditor : null;
    private bool IsTextEditing => editor != null || wpfEditing;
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
            int block = Math.Max(6, weight * 3);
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
        if (interactive) SelectMark(marks.Count - 1);
    }

    private void Stamp(Point p)
    {
        var at = Local(p);
        int size = Unit(24);
        int next = marks.Where(m => m.Kind == Tool.NumberStep).Select(m => int.Parse(m.Label!)).DefaultIfEmpty().Max() + 1;
        Record(new Edit(marks.Count, new Mark(Tool.NumberStep, new Rectangle(at.X - size / 2,
            at.Y - size / 2, size, size), at, at, Label: next.ToString(), Ink: ink, Weight: weight), true));
        if (interactive) SelectMark(marks.Count - 1);
    }

    private PointF[] Arrow(Point a, Point b, int weight)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 2f) return [];
        dx /= length;
        dy /= length;
        float s = (float)(1.0 / DipScale);
        float headSize = Math.Min((8f + weight * 2f) * s, length * 0.8f);
        float shaftHalf = Math.Max(1.2f * s, headSize * 0.16f);
        float wingHalf = headSize * 0.42f;
        PointF Offset(float back, float side) => new(b.X - dx * back - dy * side, b.Y - dy * back + dx * side);
        return [Offset(length, shaftHalf), Offset(headSize, shaftHalf), Offset(headSize, wingHalf), b,
            Offset(headSize, -wingHalf), Offset(headSize, -shaftHalf), Offset(length, -shaftHalf)];
    }

    private GraphicsPath PathFor(Mark item)
    {
        var path = new GraphicsPath();
        switch (item.Kind)
        {
            case Tool.Rectangle: path.AddRectangle(item.Bounds); break;
            case Tool.Ellipse: path.AddEllipse(item.Bounds); break;
            case Tool.Arrow:
                var poly = Arrow(item.A, item.B, item.Weight);
                if (poly.Length >= 3) path.AddPolygon(poly);
                else path.AddRectangle(item.Bounds);
                break;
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
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        var pen = drawPen;
        var brush = drawBrush;
        float s = (float)(1.0 / DipScale);
        for (int idx = 0; idx < marks.Count; idx++)
        {
            // 二次编辑文字期间隐藏旧文字，防止编辑框与原文字重叠。
            if (!exporting && wpfEditing && idx == editing) continue;
            Draw(marks[idx]);
        }
        if (!exporting && preview != null) Draw(preview);
        g.Restore(state);

        void Draw(Mark item)
        {
            var r = item.Bounds;
            if (!g.IsVisible(Rectangle.Inflate(r, Unit(8), Unit(8)))) return;
            pen.Color = item.Ink;
            pen.Width = Math.Max(1f, item.Weight * s);
            brush.Color = item.Ink;
            switch (item.Kind)
            {
                case Tool.Rectangle:
                    g.SmoothingMode = SmoothingMode.None;
                    g.DrawRectangle(pen, r);
                    break;
                case Tool.Ellipse:
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawEllipse(pen, r);
                    break;
                case Tool.Arrow:
                    var poly = Arrow(item.A, item.B, item.Weight);
                    if (poly.Length >= 3)
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.FillPolygon(brush, poly);
                    }
                    break;
                case Tool.Pen:
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    IReadOnlyList<Point> points = item.Stroke ?? (IReadOnlyList<Point>)stroke;
                    if (points.Count == 1) g.FillEllipse(brush, points[0].X - pen.Width / 2, points[0].Y - pen.Width / 2, pen.Width, pen.Width);
                    else if (points.Count > 1)
                    {
                        var pts = points as Point[] ?? points.ToArray();
                        g.DrawLines(pen, pts);
                    }
                    break;
                case Tool.Mosaic:
                    g.SmoothingMode = SmoothingMode.None;
                    source!.Pixelate(g, Rectangle.Intersect(new Rectangle(Point.Empty, selection.Size), r),
                        selection.Location, Math.Max(6, item.Weight * 3));
                    break;
                case Tool.NumberStep:
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(brush, r);
                    pen.Color = Color.White;
                    pen.Width = Math.Max(1f, 1.5f * s);
                    g.DrawEllipse(pen, r);
                    g.DrawString(item.Label, LabelFont, Brushes.White, r, centered);
                    break;
                case Tool.Text:
                    g.DrawString(item.Label, TextFont(item.Weight), brush, r.Location);
                    break;
            }
        }
    }

    private void StartText(Point p, string initialText = "")
    {
        if (interactive)
        {
            textEditOrigin = p;
            wpfEditing = true;
            if (wpfEditor == null)
            {
                wpfEditor = new NativeTextEditorWindow(Handle);
                wpfEditor.Committed += text => CommitWpfText(text);
                wpfEditor.Cancelled += () => CancelWpfText();
            }
            var dipScale = DipScale;
            var screenPt = PointToScreen(p);
            double maxW = Math.Max(84.0, (selection.Right - p.X) * dipScale);
            double maxH = Math.Max(32.0, (selection.Bottom - p.Y) * dipScale);
            if (editing >= 0) Redraw(marks[editing]);
            wpfEditor.BeginEdit(initialText, ink, weight, screenPt.X * dipScale, screenPt.Y * dipScale, maxW, maxH);
            return;
        }
        // 离屏合成测试路径保留 WinForms TextBox 同步兼容。
        editor = textInput ??= CreateInput();
        editor.ForeColor = ink;
        editor.Font = TextFont(weight);
        editor.Bounds = new Rectangle(p.X, p.Y, Math.Min(Unit(300), selection.Right - p.X), Math.Min(Unit(90), selection.Bottom - p.Y));
        editor.Text = initialText;
        editor.Show();
        editor.Focus();
    }

    private void CommitWpfText(string label)
    {
        if (!wpfEditing) return;
        wpfEditing = false;
        var at = Local(textEditOrigin);
        var index = editing;
        editing = -1;
        if (interactive && Visible) FocusCapture();
        var trimmed = label.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (index >= 0) Redraw(marks[index]);
            return;
        }
        Size size;
        using (var graphics = Frame.Draw()) size = Size.Ceiling(graphics.MeasureString(trimmed, TextFont(weight)));
        var item = new Mark(Tool.Text, new Rectangle(at, size), at, at, Label: trimmed, Ink: ink, Weight: weight);
        if (index >= 0)
        {
            Record(new Edit(index, item, true, marks[index]));
            SelectMark(index);
        }
        else
        {
            Record(new Edit(marks.Count, item, true));
            SelectMark(marks.Count - 1);
        }
    }

    private void CancelWpfText()
    {
        if (!wpfEditing) return;
        wpfEditing = false;
        var index = editing;
        editing = -1;
        if (index >= 0) Redraw(marks[index]);
        if (interactive && Visible) FocusCapture();
    }

    private TextBox CreateInput()
    {
        var box = new TextBox
        {
            Multiline = true, AcceptsReturn = true, WordWrap = false, Font = LabelFont, ForeColor = Color.FromArgb(0xE0, 0x31, 0x31),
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
        if (wpfEditing)
        {
            if (commit) wpfEditor?.CommitNow();
            else wpfEditor?.CancelNow();
            return;
        }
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
