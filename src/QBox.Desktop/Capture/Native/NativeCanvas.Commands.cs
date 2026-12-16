using System;
using System.Drawing;
using System.Windows.Forms;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    private bool detect = true, relative;
    private bool? hintsOverride;
    private CaptureColorFormat formatMode;

    private bool ShouldShowHintCard()
    {
        if (hintsOverride is { } manual) return manual;
        if (service == null || !interactive) return false;
        return !locked && cursor.X >= Unit(310);
    }

    private string FormatSizeBadgeText()
    {
        int x = selection.X + (relative ? 0 : desktop.X);
        int y = selection.Y + (relative ? 0 : desktop.Y);
        var histTag = service != null && historyIndex >= 0 && historyIndex < history.Length
            ? $"历史 {historyIndex + 1}/{history.Length} ({history[historyIndex].CapturedAt:HH:mm:ss}) · "
            : "";
        var modeTag = !locked && chain.Count > 0
            ? (detect ? $"智能 {level + 1}/{chain.Count} · " : $"窗口 {level + 1}/{chain.Count} · ")
            : "";
        return $"{histTag}{modeTag}{x},{y}  {selection.Width} × {selection.Height} px";
    }

    private void SelectArea(CaptureRect area, bool clear = false)
    {
        var rect = area.ClampTo(0, 0, Frame.Width, Frame.Height);
        if (rect.Width < 4 || rect.Height < 4) { Reselect(cursor); return; }
        CloseRecognition();
        if (clear) { ResetInput(); ClearMarks(); }
        if (!bar.IsEmpty) SetBar(false);
        locked = true;
        ChangeSelection(new Rectangle(rect.X, rect.Y, rect.Width, rect.Height), cursor, false, clear);
        SetBar(true, true);
    }

    private void FullScreen() => SelectArea(new CaptureRect(0, 0, Frame.Width, Frame.Height));
    private void TogglePointer() { showPointer = !showPointer; RefreshRegion(null); }
    private void ToggleHints() { hintsOverride = !ShouldShowHintCard(); RefreshRegion(null); }
    private void ToggleCoordinates() { relative = !relative; RefreshRegion(null); }

    private void Reuse(bool cycle)
    {
        if (service == null || service.Regions.Count == 0) return;
        reuseIndex = cycle ? (reuseIndex + 1) % service.Regions.Count : 0;
        if (service.Regions.GetAt(reuseIndex) is { } area) SelectArea(area);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (interactive && !IsTextEditing && gesture == Gesture.Idle &&
            (keyData & Keys.KeyCode) is Keys.Tab or Keys.Enter or Keys.Escape or Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {
            OnKeyDown(new KeyEventArgs(keyData));
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    private void CommitHoverTargetForAction()
    {
        if (locked || targetHoverRect.IsEmpty) return;
        StopHoverAnimation();
        selection = targetHoverRect;
    }

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (e.KeyData == (Keys.Control | Keys.A)) { FullScreen(); return true; }
        if (e.KeyCode == Keys.H) { ToggleHints(); return true; }
        if (e.KeyCode == Keys.Oemtilde) { CloseRecognition(); TogglePointer(); if (locked) SetBar(true); return true; }
        if (!locked && e.KeyCode == Keys.Tab) { detect = !detect; Hover(cursor, true); return true; }
        if (!locked && e.KeyCode == Keys.ShiftKey)
        {
            formatMode = formatMode == CaptureColorFormat.Hex ? CaptureColorFormat.Rgb : CaptureColorFormat.Hex;
            RefreshRegion(null);
            return true;
        }
        if (selected >= 0 && e.KeyCode is Keys.Delete or Keys.Back)
        {
            CloseRecognition();
            Record(new Edit(selected, marks[selected], false));
            if (locked) SetBar(true);
            return true;
        }
        if (service != null)
        {
            if (e.KeyData == Keys.Oemcomma) { SwitchHistory(historyIndex + 1); return true; }
            if (e.KeyData == Keys.OemPeriod) { SwitchHistory(historyIndex - 1); return true; }
            if (e.KeyCode == Keys.R) { Reuse(e.Shift); return true; }
            if (e.KeyCode == Keys.P) { ToggleCoordinates(); return true; }
            if (e.KeyData == Keys.C && !locked)
            {
                var owner = service;
                var c = source!.GetPixel(cursor.X, cursor.Y);
                Close();
                owner.CopyColorText(CaptureFormatting.FormatColor(c.R, c.G, c.B, formatMode));
                return true;
            }
            if (e.KeyData == (Keys.Control | Keys.O)) { CommitHoverTargetForAction(); ToggleRecognition(); return true; }
            if (e.KeyData == (Keys.Control | Keys.T)) { CommitHoverTargetForAction(); Complete(ActionKind.Pin); return true; }
            if (e.KeyData == (Keys.Shift | Keys.C)) { CommitHoverTargetForAction(); Complete(ActionKind.Quick); return true; }
            if (e.KeyData == (Keys.Control | Keys.S)) { CommitHoverTargetForAction(); Complete(ActionKind.Save); return true; }
            if (e.KeyCode == Keys.Enter || e.KeyData == (Keys.Control | Keys.C)) { CommitHoverTargetForAction(); Complete(ActionKind.Copy); return true; }
        }
        if (e.Control && e.KeyCode is Keys.Z or Keys.Y) CloseRecognition();
        int step = e.Shift ? 10 : 1;
        (int dx, int dy) = e.KeyCode switch
        {
            Keys.Left => (-step, 0), Keys.Right => (step, 0), Keys.Up => (0, -step), Keys.Down => (0, step),
            Keys.A when service != null => (-step, 0), Keys.D when service != null => (step, 0),
            Keys.W when service != null => (0, -step), Keys.S when service != null => (0, step),
            _ => (0, 0)
        };
        if (dx == 0 && dy == 0) return false;
        CloseRecognition();
        if (selected >= 0) { moving = marks[selected]; MoveMark(dx, dy); CommitMove(); }
        else if (!locked)
        {
            ScreenCapture.MoveCursorBy(dx, dy);
            var (x, y) = ScreenCapture.GetCursorPosition();
            Hover(new Point(x - desktop.X, y - desktop.Y), true);
        }
        else
        {
            var r = new CaptureRect(selection.X, selection.Y, selection.Width, selection.Height);
            SelectArea(e.Control ? new CaptureRect(r.X, r.Y, Math.Max(4, r.Width + dx), Math.Max(4, r.Height + dy))
                : r.MoveBy(dx, dy, 0, 0, Frame.Width, Frame.Height));
        }
        return true;
    }

    private void DrawExtras(Graphics g)
    {
        if (selected >= 0)
        {
            using var pen = new Pen(SelectionBlue, Math.Max(1f, 1.5f / (float)DipScale))
            {
                DashPattern = [3f, 2f]
            };
            g.DrawRectangle(pen, Rectangle.Inflate(OnCanvas(marks[selected], selection), Unit(4), Unit(4)));
        }
        if (ocrResult == null) return;
        using var fill = new SolidBrush(Color.FromArgb(42, 36, 102, 209));
        using var hoverFill = new SolidBrush(Color.FromArgb(88, 36, 102, 209));
        using var borderPen = new Pen(Color.FromArgb(200, 36, 102, 209), 1f);
        for (int i = 0; i < ocrResult.Lines.Count; i++)
        {
            var r = ocrResult.Lines[i].Bounds;
            var box = new Rectangle(selection.X + r.X, selection.Y + r.Y, r.Width, r.Height);
            g.FillRectangle(i == hoveredOcrLine ? hoverFill : fill, box);
            g.DrawRectangle(borderPen, box);
        }
    }
}
