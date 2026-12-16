using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

// 画布使用虚拟桌面的物理像素。窗口可复用，整屏像素只在一次框选期间有效。
internal sealed partial class NativeCanvas : Form
{
    private Surface? source, frame;
    private Rectangle selection, lens;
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
        selection = lens = Rectangle.Empty;
        cursor = Point.Empty;
        if (!initialHover) RefreshRegion(null);
    }

    internal void End()
    {
        Hide();
        ReleaseSession();
        ResetInput();
        Capture = false;
        inspector?.Dispose();
        inspector = null;
        windows = [];
        ClearMarks();
        frame?.Dispose();
        source?.Dispose();
        source = frame = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && source != null) End();
        if (disposing)
        {
            hoverRetry.Dispose();
            ocrGate.Dispose();
            textInput?.Dispose();
            labelFont?.Dispose();
            foreach (var font in textFonts.Values) font.Dispose();
            textFonts.Clear();
            drawPen.Dispose();
            drawBrush.Dispose();
            centered.Dispose();
        }
        base.Dispose(disposing);
    }

    internal void Drag(Point start, Point end, bool annotation)
    {
        var r = CaptureRect.FromPoints(start.X, start.Y, end.X, end.Y)
            .ClampTo(0, 0, Frame.Width, Frame.Height);
        var rect = r.IsEmpty ? Rectangle.Empty : new Rectangle(r.X, r.Y, r.Width, r.Height);
        if (!annotation) { ChangeSelection(rect, end); return; }
        PreviewMark(start, end);
    }

    private void ChangeSelection(Rectangle rect, Point end, bool magnify = true, bool full = false)
    {
        // 交叠部分只修复边框、标注和放大镜，避免拖动时反复重绘整屏。
        using var dirty = new Region(selection);
        dirty.Xor(rect);
        int margin = locked ? Unit(6) : 3;
        AddEdges(dirty, selection, margin);
        AddEdges(dirty, rect, margin);
        if (selection != rect)
        {
            foreach (var mark in marks)
            {
                // 缩小选区会改变马赛克边缘残块的采样位置，即使左上角不动也要更新。
                if (selection.Location == rect.Location && mark.Kind != CaptureAnnotationTool.Mosaic) continue;
                Damage(dirty, mark, OnCanvas(mark, selection));
                Damage(dirty, mark, OnCanvas(mark, rect));
            }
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
        CommitPreview();
        if (lens.IsEmpty) return;
        using var old = new Region(lens);
        lens = Rectangle.Empty;
        RefreshRegion(old);
    }

    private Rectangle badgeSelection;
    private bool badgeLocked;

    private void RefreshRegion(Region? dirty, bool inside = false)
    {
        Frame.Restore(source!, dirty);
        using var g = Frame.Draw();
        if (dirty != null && showPointer) g.SetClip(dirty, CombineMode.Replace);
        DrawPointer(g, false);
        if (!inside)
        {
            using var outside = dirty?.Clone() ?? new Region(new Rectangle(0, 0, Frame.Width, Frame.Height));
            outside.Exclude(selection);
            using var mask = new SolidBrush(Color.FromArgb(122, 0, 0, 0));
            g.FillRegion(mask, outside);
        }
        if (dirty != null && !showPointer) g.SetClip(dirty, CombineMode.Replace);
        if (!selection.IsEmpty)
        {
            g.DrawRectangle(Pens.DodgerBlue, selection);
            DrawMarks(g, false);
            DrawExtras(g);
            if (locked) DrawControls(g);
        }
        if (!lens.IsEmpty) DrawLens(g);
        if (service != null && (dirty == null || badgeSelection != selection || badgeLocked != locked || dirty.IsVisible(Badge)))
        {
            badgeSelection = selection;
            badgeLocked = locked;
            // 在内存 DC 上合成文字，避免窗口 DC 在每次拖动时回读桌面像素。
            g.ResetClip();
            DrawBadge(g);
            Invalidate(Badge);
        }
        if (dirty == null) Invalidate(); else Invalidate(dirty);
    }

    private void DrawLens(Graphics g)
    {
        int x = lens.Left + 6, y = lens.Top + 6;
        g.FillRectangle(Brushes.Black, lens);
        source!.Zoom(g, cursor, x, y);
        g.DrawRectangle(Pens.White, x + 69, y + 69, 11, 11);
        var color = source!.GetPixel(cursor.X, cursor.Y);
        var hex = CaptureFormatting.FormatColor(color.R, color.G, color.B, formatMode);
        if (service != null) hex += $"  {(relative ? cursor.X - selection.X : cursor.X + desktop.X)},{(relative ? cursor.Y - selection.Y : cursor.Y + desktop.Y)}";
        g.DrawString(hex, Font, Brushes.White, x, y + 152);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (frame == null) return;
        frame.Paint(e.Graphics, e.ClipRectangle);
    }
}
