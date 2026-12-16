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
    private Form? ocrPanel;
    private BitmapSource? ocrImage;
    private CaptureOcrResult? ocrResult;

    private bool ClickLine(Point p)
    {
        if (ocrResult == null) return false;
        var at = Local(p);
        foreach (var line in ocrResult.Lines)
        {
            if (!line.Bounds.Contains(at.X, at.Y)) continue;
            service?.CopyOcrText(line.Text);
            if (ocrPanel != null) ocrPanel.Text = "已复制单行文本";
            return true;
        }
        return false;
    }

    private void CloseRecognition()
    {
        if (ocrPanel == null) return;
        var panel = ocrPanel;
        ocrPanel = null;
        ocrGate.Cancel();
        ocrImage = null;
        ocrResult = null;
        panel.Dispose();
        if (Visible && frame != null) RefreshRegion(null);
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
            var panel = ocrPanel = new Form
            {
                Text = "正在识别文字…", FormBorderStyle = FormBorderStyle.FixedToolWindow,
                StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, KeyPreview = true,
                TopMost = true, ClientSize = new Size(Unit(420), Unit(240)), BackColor = Color.White
            };
            // 基于选区所在显示器定位，允许用户拖开面板查看被覆盖的识别行。
            var screen = RectangleToScreen(selection);
            var work = Screen.FromRectangle(screen).WorkingArea;
            int left = screen.Right + Unit(10);
            if (left + panel.Width > work.Right) left = screen.Left - panel.Width - Unit(10);
            panel.Location = new Point(Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - panel.Width)),
                Math.Clamp(screen.Top, work.Top, Math.Max(work.Top, work.Bottom - panel.Height)));
            var output = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None, Font = Font, ImeMode = ImeMode.On };
            var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
            var layout = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Unit(104) };
            layout.Items.AddRange(["智能分段", "合并换行", "保留换行"]);
            layout.SelectedIndex = 0;
            var spaces = new CheckBox { Text = "去空格", AutoSize = true };
            actions.Controls.AddRange([layout, spaces]);
            void Format()
            {
                if (ocrResult == null) return;
                output.Text = CaptureFormatting.FormatOcrResult(ocrResult, new CaptureOcrLayoutOptions(
                    (CaptureOcrParagraphMode)layout.SelectedIndex, spaces.Checked, CaptureOcrPunctuationMode.KeepOriginal));
            }
            layout.SelectedIndexChanged += (_, _) => Format();
            spaces.CheckedChanged += (_, _) => Format();
            void Add(string title, Action<string> click, bool needsText = true)
            {
                var button = new Button { Text = title, AutoSize = true, Width = Unit(54), Height = Unit(26) };
                button.Click += (_, _) =>
                {
                    var value = output.Text.Trim();
                    if (!needsText || value.Length > 0) click(value);
                };
                actions.Controls.Add(button);
            }
            var owner = service;
            Add("复制全部", value => { owner.CopyOcrText(value); panel.Text = "已复制全部文本"; });
            Add("翻译", value => { owner.CopyOcrText(value); Close(); owner.TranslateRecognition(value); });
            Add("存入速记", value => { owner.NoteRecognition(value); panel.Text = "已存入速记"; });
            Add("排版面板", _ => Complete(ActionKind.Panel), false);
            panel.Controls.Add(output);
            panel.Controls.Add(actions);
            panel.FormClosed += (_, _) => { if (ocrPanel == panel) CloseRecognition(); };
            panel.KeyDown += (_, e) =>
            {
                if (e.KeyCode != Keys.Escape && e.KeyData != (Keys.Control | Keys.O)) return;
                e.SuppressKeyPress = true;
                CloseRecognition();
            };
            panel.Show(this);
            var result = await NativeWinRtOcr.RecognizeForLanguageAsync(image, null, null, request.Token);
            if (ocrPanel != panel || !ocrGate.IsCurrent(request)) return;
            ocrResult = result;
            panel.Text = result.IsEmpty ? "未识别到文字" : $"识字 · 共 {result.Lines.Count} 行 · 点击原图行复制";
            Format();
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
