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
        if (wpfEditor != null)
        {
            var ed = wpfEditor;
            wpfEditor = null;
            wpfEditing = false;
            ed.Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && source != null) End();
        if (disposing)
        {
            hoverRetry.Dispose();
            animTimer?.Dispose();
            ocrGate.Dispose();
            textInput?.Dispose();
            buttonTip?.Dispose();
            ui.Dispose();
            maskBrush.Dispose();
            selectionPen.Dispose();
            gripFillBrush.Dispose();
            gripRingPen.Dispose();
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
        int margin = locked ? Unit(8) : 4;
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
        if (!lens.IsEmpty) dirty.Union(Rectangle.Inflate(lens, 2, 2));
        cursor = new Point(Math.Clamp(end.X, 0, Frame.Width - 1), Math.Clamp(end.Y, 0, Frame.Height - 1));
        if (!magnify) lens = Rectangle.Empty;
        else
        {
            var magSize = ui.MeasureMagnifier(DipScale);
            var vp = CurrentViewport(cursor);
            Rectangle? badgeHint = rect.IsEmpty ? null : NativeOverlayLayout.ComputeSizeBadgeRect(rect, vp,
                new Size(Unit(160), Unit(24)), DipScale);
            lens = NativeOverlayLayout.ComputeMagnifierRect(cursor, vp, badgeHint, magSize, DipScale);
        }
        if (!lens.IsEmpty) dirty.Union(Rectangle.Inflate(lens, 2, 2));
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
        using var old = new Region(Rectangle.Inflate(lens, 2, 2));
        lens = Rectangle.Empty;
        RefreshRegion(old);
    }

    private Rectangle badgeRect, hintRect;
    private string? lastBadgeText;
    private Size lastBadgeSize;
    private double lastBadgeScale = -1;
    private static readonly Color SelectionBlue = Color.FromArgb(0x3B, 0x82, 0xF6);
    private readonly SolidBrush maskBrush = new(Color.FromArgb(122, 0, 0, 0));
    private readonly Pen selectionPen = new(SelectionBlue, 2f);
    private readonly SolidBrush gripFillBrush = new(SelectionBlue);
    private readonly Pen gripRingPen = new(Color.White, 1.8f);

    private void RefreshRegion(Region? dirty, bool inside = false)
    {
        var nextHint = ShouldShowHintCard() ? ui.MeasureShortcutHintCard(CurrentViewport(cursor), DipScale) : Rectangle.Empty;
        Rectangle nextBadge = badgeRect;
        string? badgeText = lastBadgeText;
        if (!inside)
        {
            if (selection.IsEmpty)
            {
                nextBadge = Rectangle.Empty;
                badgeText = null;
            }
            else
            {
                badgeText = FormatSizeBadgeText();
                if (lastBadgeText == null || badgeText.Length != lastBadgeText.Length || Math.Abs(DipScale - lastBadgeScale) > 0.001)
                {
                    using var mg = Frame.Draw();
                    lastBadgeSize = ui.MeasureSizeBadge(mg, badgeText, DipScale);
                    lastBadgeScale = DipScale;
                }
                lastBadgeText = badgeText;
                nextBadge = NativeOverlayLayout.ComputeSizeBadgeRect(selection, CurrentViewport(selection.Location), lastBadgeSize, DipScale);
            }
        }

        if (dirty != null && !inside)
        {
            if (!badgeRect.IsEmpty) dirty.Union(Rectangle.Inflate(badgeRect, 2, 2));
            if (!nextBadge.IsEmpty) dirty.Union(Rectangle.Inflate(nextBadge, 2, 2));
            if (!hintRect.IsEmpty) dirty.Union(Rectangle.Inflate(hintRect, 2, 2));
            if (!nextHint.IsEmpty) dirty.Union(Rectangle.Inflate(nextHint, 2, 2));
        }

        Frame.Restore(source!, dirty);
        using var g = Frame.Draw();
        if (dirty != null && showPointer) g.SetClip(dirty, CombineMode.Replace);
        DrawPointer(g, false);
        if (!inside)
        {
            using var outside = dirty?.Clone() ?? new Region(new Rectangle(0, 0, Frame.Width, Frame.Height));
            outside.Exclude(selection);
            g.FillRegion(maskBrush, outside);
        }
        if (dirty != null && !showPointer) g.SetClip(dirty, CombineMode.Replace);
        if (!selection.IsEmpty)
        {
            selectionPen.Width = Math.Max(2f, 2.0f / (float)DipScale);
            g.DrawRectangle(selectionPen, Rectangle.Inflate(selection, 1, 1));
            DrawMarks(g, false);
            DrawExtras(g);
            if (locked) DrawControls(g);
        }
        if (!inside)
        {
            g.ResetClip();
            badgeRect = nextBadge;
            if (!badgeRect.IsEmpty && badgeText != null)
                ui.DrawSizeBadge(g, badgeRect, badgeText, DipScale);

            if (!lens.IsEmpty) DrawLens(g);

            hintRect = nextHint;
            if (!hintRect.IsEmpty)
                ui.DrawShortcutHintCard(g, hintRect, DipScale);
        }
        else if (dirty != null)
        {
            if (!badgeRect.IsEmpty && dirty.IsVisible(badgeRect) && badgeText != null)
                ui.DrawSizeBadge(g, badgeRect, badgeText, DipScale);
            if (!hintRect.IsEmpty && dirty.IsVisible(hintRect))
                ui.DrawShortcutHintCard(g, hintRect, DipScale);
        }
        if (dirty == null) Invalidate(); else Invalidate(dirty);
    }

    private void DrawLens(Graphics g)
    {
        var color = source!.GetPixel(cursor.X, cursor.Y);
        var colorText = CaptureFormatting.FormatColor(color.R, color.G, color.B, formatMode);
        string coordText = relative && !selection.IsEmpty
            ? $"Δ({cursor.X - selection.X}, {cursor.Y - selection.Y})"
            : $"({cursor.X + desktop.X}, {cursor.Y + desktop.Y})";
        ui.DrawMagnifier(g, source!, cursor, lens, coordText, color, colorText, DipScale);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (frame == null) return;
        frame.Paint(e.Graphics, e.ClipRectangle);
    }
}
