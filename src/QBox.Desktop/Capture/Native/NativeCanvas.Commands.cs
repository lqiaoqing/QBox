using System;
using System.Drawing;
using System.Windows.Forms;
using QBox.Core.Capture;
using QBox.Windows.Capture;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    private bool detect = true, relative, hints;
    private CaptureColorFormat formatMode;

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
    private void ToggleHints() { hints = !hints; RefreshRegion(null); }
    private void ToggleCoordinates() { relative = !relative; RefreshRegion(null); }

    private void Reuse(bool cycle)
    {
        if (service == null || service.Regions.Count == 0) return;
        reuseIndex = cycle ? (reuseIndex + 1) % service.Regions.Count : 0;
        if (service.Regions.GetAt(reuseIndex) is { } area) SelectArea(area);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (interactive && editor == null && gesture == Gesture.Idle &&
            (keyData & Keys.KeyCode) is Keys.Tab or Keys.Enter or Keys.Escape or Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {
            OnKeyDown(new KeyEventArgs(keyData));
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (e.KeyData == (Keys.Control | Keys.A)) { FullScreen(); return true; }
        if (e.KeyCode == Keys.H) { ToggleHints(); return true; }
        if (e.KeyCode == Keys.Oemtilde) { CloseRecognition(); TogglePointer(); return true; }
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
            if (e.KeyData == (Keys.Control | Keys.O)) { ToggleRecognition(); return true; }
            if (e.KeyData == (Keys.Control | Keys.T)) { Complete(ActionKind.Pin); return true; }
            if (e.KeyData == (Keys.Shift | Keys.C)) { Complete(ActionKind.Quick); return true; }
            if (e.KeyData == (Keys.Control | Keys.S)) { Complete(ActionKind.Save); return true; }
            if (e.KeyCode == Keys.Enter || e.KeyData == (Keys.Control | Keys.C)) { Complete(ActionKind.Copy); return true; }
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
            using var pen = new Pen(Color.DodgerBlue) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            g.DrawRectangle(pen, Rectangle.Inflate(OnCanvas(marks[selected], selection), 2, 2));
        }
        if (ocrResult == null) return;
        using var fill = new SolidBrush(Color.FromArgb(42, 36, 102, 209));
        foreach (var line in ocrResult.Lines)
        {
            var r = line.Bounds;
            var box = new Rectangle(selection.X + r.X, selection.Y + r.Y, r.Width, r.Height);
            g.FillRectangle(fill, box);
            g.DrawRectangle(Pens.DodgerBlue, box);
        }
    }

    private Rectangle Badge => new(badgeOrigin, new Size(Unit(300), Unit(hints ? 170 : 25)));
    private Point badgeOrigin;

    private void DrawBadge(Graphics g)
    {
        var badge = new Rectangle(badgeOrigin, new Size(Unit(300), Unit(25)));
        var prefix = locked ? "" : (detect ? "智能" : "窗口") + $" {level + 1}/{chain.Count}   ";
        int x = selection.X + (relative ? 0 : desktop.X), y = selection.Y + (relative ? 0 : desktop.Y);
        g.FillRectangle(Brushes.Black, badge);
        g.DrawString($"{prefix}{selection.Width} × {selection.Height}    ({x}, {y})    H 帮助", Font, Brushes.White, badge);
        if (!hints) return;
        var help = new Rectangle(badge.Left, badge.Bottom, badge.Width, Unit(145));
        g.FillRectangle(Brushes.Black, help);
        g.DrawString("滚轮 切换层级    Tab 控件探测    C 取色\nShift 切换色值    P 坐标    ` 光标\nR 复用选区    , . 历史    Ctrl+A 全屏\n方向键 微调    Ctrl 缩放    Shift 十像素\nCtrl+O 识字    Shift+C 快速识字\nCtrl+T 贴图    Ctrl+S 保存    Enter 复制\n右键 重选    Esc 退出    H 收起帮助", Font, Brushes.White, help);
    }
}
