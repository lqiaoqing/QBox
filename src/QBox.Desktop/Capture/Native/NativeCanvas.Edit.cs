using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Tool = QBox.Core.Capture.CaptureAnnotationTool;

namespace QBox.Desktop.Capture;

internal sealed partial class NativeCanvas
{
    private Mark? moving;
    private Color ink = Color.Red;
    private int weight = 4, selected = -1, editing = -1;
    // 三档字号由画布持有，避免 WinForms 忽略等值赋值后仍引用已经释放的字体。
    private readonly Dictionary<float, Font> textFonts = [];
    private Font TextFont(int value)
    {
        float size = Unit(14) + value * 1.5f;
        if (!textFonts.TryGetValue(size, out var font))
            textFonts[size] = font = new Font("Microsoft YaHei UI", size, FontStyle.Regular, GraphicsUnit.Pixel);
        return font;
    }

    private void SelectMark(int index)
    {
        if (selected == index) return;
        var prior = selected;
        selected = index;
        if (prior >= 0) Redraw(marks[prior]);
        if (index < 0) return;
        var item = marks[index];
        ink = item.Ink;
        weight = item.Weight;
        Redraw(item);
    }

    internal void SetStyle(Color color, int thickness)
    {
        ink = color;
        weight = thickness;
        if (!bar.IsEmpty) SetBar(true);
        if (selected < 0) return;
        int index = selected;
        var old = marks[index];
        var item = old with { Ink = color, Weight = thickness };
        if (item.Kind == Tool.Text)
        {
            using var g = Frame.Draw();
            var font = TextFont(thickness);
            item = item with { Bounds = new Rectangle(old.Bounds.Location, Size.Ceiling(g.MeasureString(item.Label, font))) };
        }
        Record(new Edit(index, item, true, old));
        SelectMark(index);
    }

    private void EditText(int index)
    {
        SelectMark(index);
        editing = index;
        var item = marks[index];
        var at = OnCanvas(item, selection).Location;
        at.X = Math.Clamp(at.X, selection.Left, selection.Right - 1);
        at.Y = Math.Clamp(at.Y, selection.Top, selection.Bottom - 1);
        StartText(at);
        editor!.Text = item.Label;
        editor.SelectAll();
    }

    private static Mark OffsetMark(Mark item, int dx, int dy)
    {
        Point Offset(Point p) => new(p.X + dx, p.Y + dy);
        return item with
        {
            Bounds = new Rectangle(Offset(item.Bounds.Location), item.Bounds.Size),
            A = Offset(item.A), B = Offset(item.B), Stroke = item.Stroke?.Select(Offset).ToArray()
        };
    }

    private void MoveMark(int dx, int dy)
    {
        if (moving == null) return;
        var old = marks[selected];
        var r = moving.Bounds;
        dx = Math.Clamp(dx, 1 - r.Right, selection.Width - 1 - r.Left);
        dy = Math.Clamp(dy, 1 - r.Bottom, selection.Height - 1 - r.Top);
        var next = OffsetMark(moving, dx, dy);
        marks[selected] = next;
        Redraw(old);
        Redraw(next);
    }

    private void CommitMove()
    {
        if (moving == null) return;
        // 拖动过程中只预览，松开时整段位移计为一次撤销。
        if (marks[selected].Bounds != moving.Bounds)
        {
            undo.Push(new Edit(selected, marks[selected], true, moving));
            redo.Clear();
        }
        moving = null;
    }

    private void ShowMenu(bool styles)
    {
        var menu = new ContextMenuStrip();
        void Add(string name, Action action) => menu.Items.Add(name, null, (_, _) => action());
        if (styles)
        {
            foreach (var (name, rgb) in new[] { ("红", 0xE03131), ("橙", 0xF08C00), ("蓝", 0x2466D1),
                ("绿", 0x2F9E44), ("深灰", 0x1E293B), ("白", 0xFFFFFF) })
            {
                var color = Color.FromArgb(rgb | unchecked((int)0xff000000));
                Add("●  " + name, () => SetStyle(color, weight));
                menu.Items[menu.Items.Count - 1].ForeColor = color;
                if (rgb == 0xffffff) menu.Items[menu.Items.Count - 1].BackColor = Color.DimGray;
            }
            menu.Items.Add(new ToolStripSeparator());
            foreach (var (name, value) in new[] { ("细", 2), ("中", 4), ("粗", 7) })
                Add((weight == value ? "✓  " : "    ") + name, () => SetStyle(ink, value));
        }
        else
        {
            Add("全屏    Ctrl+A", FullScreen);
            Add("捕获光标    `", TogglePointer);
            Add("快捷键    H", ToggleHints);
            Add("相对坐标    P", ToggleCoordinates);
            if (service != null)
            {
                Add("上次选区    R", () => Reuse(false));
                Add("上一张截图    ,", () => SwitchHistory(historyIndex + 1));
                Add("下一张截图    .", () => SwitchHistory(historyIndex - 1));
                Add("快速识字    Shift+C", () => Complete(ActionKind.Quick));
            }
        }
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(this, new Point(bar.X + (styles ? 15 : ButtonCount - 1) * ButtonWidth, bar.Bottom));
    }
}
