using System;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using QBox.Core.Capture;
using QBox.Core.Search;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    private readonly LatestQueryGate ocrGate = new();
    private NativeOcrPanelWindow? ocrPanel;
    private BitmapSource? ocrImage;
    private CaptureOcrResult? ocrResult;
    private int hoveredOcrLine = -1;

    internal NativeOcrPanelWindow? OcrPanel => ocrPanel;

    private int HitOcrLine(Point p)
    {
        if (ocrResult == null || ocrResult.IsEmpty) return -1;
        var at = Local(p);
        for (int i = 0; i < ocrResult.Lines.Count; i++)
        {
            if (ocrResult.Lines[i].Bounds.Contains(at.X, at.Y)) return i;
        }
        return -1;
    }

    private bool ClickLine(Point p)
    {
        int idx = HitOcrLine(p);
        if (idx < 0 || ocrResult == null) return false;
        service?.CopyOcrText(ocrResult.Lines[idx].Text);
        if (ocrPanel != null) ocrPanel.StatusText = "✓ 已复制单行文本";
        return true;
    }

    private void UpdateOcrHover(Point p)
    {
        int next = HitOcrLine(p);
        if (next >= 0 && ocrResult != null)
            UpdateTip("点击复制该行：" + ocrResult.Lines[next].Text);
        if (next == hoveredOcrLine) return;
        int prev = hoveredOcrLine;
        hoveredOcrLine = next;
        if (ocrResult == null) return;
        using var dirty = new Region(Rectangle.Empty);
        if (prev >= 0 && prev < ocrResult.Lines.Count)
        {
            var r = ocrResult.Lines[prev].Bounds;
            dirty.Union(new Rectangle(selection.X + r.X - 2, selection.Y + r.Y - 2, r.Width + 4, r.Height + 4));
        }
        if (next >= 0 && next < ocrResult.Lines.Count)
        {
            var r = ocrResult.Lines[next].Bounds;
            dirty.Union(new Rectangle(selection.X + r.X - 2, selection.Y + r.Y - 2, r.Width + 4, r.Height + 4));
        }
        using var check = Frame.Draw();
        if (!dirty.IsEmpty(check)) RefreshRegion(dirty, true);
    }

    private void CloseRecognition()
    {
        if (ocrPanel == null && ocrImage == null) return;
        var panel = ocrPanel;
        ocrPanel = null;
        hoveredOcrLine = -1;
        ocrGate.Cancel();
        ocrImage = null;
        ocrResult = null;
        if (panel != null)
        {
            panel.Close();
        }
        if (locked && !bar.IsEmpty) SetBar(true);
        if (Visible && frame != null)
        {
            RefreshRegion(null);
            if (interactive) FocusCapture();
        }
    }

    private void PositionOcrPanel()
    {
        if (ocrPanel == null) return;
        var vp = CurrentViewport(new Point(Math.Max(0, selection.Right - 1), Math.Max(0, selection.Bottom - 1)));
        var dipScale = DipScale;
        var szDip = ocrPanel.ContentSizeDip;
        var szPhys = new Size(Math.Max(1, (int)Math.Round(szDip.Width / dipScale)),
            Math.Max(1, (int)Math.Round(szDip.Height / dipScale)));
        var rect = NativeOverlayLayout.ComputeOcrPanelRect(selection, bar, vp, szPhys, dipScale);
        var pt = PointToScreen(rect.Location);
        ocrPanel.MoveContentDip(pt.X * dipScale, pt.Y * dipScale);
    }

    private async void ToggleRecognition()
    {
        if (ocrPanel != null) { CloseRecognition(); return; }
        if (service == null || selection.IsEmpty) return;
        if (!locked) SelectArea(new CaptureRect(selection.X, selection.Y, selection.Width, selection.Height));
        SelectMark(-1);
        using var request = ocrGate.Begin();
        try
        {
            var image = ocrImage = FreezeResult();
            var panel = ocrPanel = new NativeOcrPanelWindow(Handle);
            var owner = service;
            panel.OpenWorkbenchRequested += () => Complete(ActionKind.Panel);
            panel.CopyAllRequested += value => { owner.CopyOcrText(value); panel.StatusText = "✓ 已复制全部文本"; };
            panel.TranslateRequested += value => { owner.CopyOcrText(value); Close(); owner.TranslateRecognition(value); };
            panel.SaveNotesRequested += value => { owner.NoteRecognition(value); panel.StatusText = "✓ 已存入速记"; };
            panel.CloseRequested += CloseRecognition;
            panel.Closed += (_, _) => { if (ocrPanel == panel) CloseRecognition(); };
            PositionOcrPanel();
            panel.Show();
            SetBar(true);

            var result = await NativeWinRtOcr.RecognizeForLanguageAsync(image, null, null, request.Token);
            if (ocrPanel != panel || !ocrGate.IsCurrent(request) || !Visible) return;
            ocrResult = result;
            panel.SetResult(result);
            PositionOcrPanel();
            RefreshRegion(null);
        }
        catch (OperationCanceledException) when (request.Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            service?.LogNative(error);
            if (ocrGate.IsCurrent(request)) CloseRecognition();
        }
    }
}
