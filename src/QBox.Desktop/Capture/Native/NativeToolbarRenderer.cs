using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 方案 B 原生矢量 UI 渲染器：将原版 XAML 矢量图标路径、尺寸、圆角、阴影与 WarmTheme 配色
/// 直接绘制到原生画布 DIB 上，实现与原版一致的视觉效果且不引入额外的 WPF 窗口或图形资源开销。
/// </summary>
internal sealed class NativeToolbarRenderer : IDisposable
{
    internal enum ActionItemId
    {
        Rectangle, Ellipse, Arrow, Pen, Text, NumberStep, Mosaic, Eraser,
        Undo, Redo, Ocr, Pin, Save, Cancel, Copy
    }

    internal enum SideItemId
    {
        Reselect, FullScreen, ToggleCursor, ReuseRegion, PrevHistory
    }

    internal sealed record ButtonSlot(int Id, Rectangle Bounds, string ToolTip, bool Enabled);

    // 与 CaptureOverlayWindow.xaml 完全一致的 15 个主工具栏矢量图标
    private static readonly (ActionItemId Id, string? PathData, string Tip, bool NeedsService)[] ActionDefs =
    [
        (ActionItemId.Rectangle, "M3,4 H15 A1,1 0 0 1 16,5 V13 A1,1 0 0 1 15,14 H3 A1,1 0 0 1 2,13 V5 A1,1 0 0 1 3,4 Z", "矩形标注", false),
        (ActionItemId.Ellipse, "M9,3 A6,6 0 1 1 8.99,3 Z", "椭圆标注", false),
        (ActionItemId.Arrow, "M3,15 L15,3 M8,3 H15 V10", "箭头标注", false),
        (ActionItemId.Pen, "M3,15 L4,11 L13,2 L16,5 L7,14 Z M11,4 L14,7", "画笔", false),
        (ActionItemId.Text, "M4,4 H14 M9,4 V15 M6.5,15 H11.5", "文字标注", false),
        (ActionItemId.NumberStep, null, "序号标注", false),
        (ActionItemId.Mosaic, "M3,3 H15 V15 H3 Z M7,3 V15 M11,3 V15 M3,7 H15 M3,11 H15", "马赛克", false),
        (ActionItemId.Eraser, "M7,14 L15,6 L11,2 L3,10 L6,14 H15 M6,7 L10,11", "橡皮擦（点击删除标注）", false),
        (ActionItemId.Undo, "M6,6 H12 A4,4 0 0 1 12,14 H8 M6,6 L8.5,3.5 M6,6 L8.5,8.5", "撤销 (Ctrl+Z)", false),
        (ActionItemId.Redo, "M12,6 H6 A4,4 0 0 0 6,14 H10 M12,6 L9.5,3.5 M12,6 L9.5,8.5", "重做 (Ctrl+Y)", false),
        (ActionItemId.Ocr, "M2,5 V2 H5 M13,2 H16 V5 M16,13 V16 H13 M5,16 H2 V13", "识别图中文字 (Ctrl+O · Shift+C直接复制)", true),
        (ActionItemId.Pin, "M6,3 H12 L11,8 L14,10 V11 H9.5 V16 L8.5,16 V11 H4 V10 L7,8 Z", "贴图到桌面 (Ctrl+T)", true),
        (ActionItemId.Save, "M9,3 V12 M5.5,8.5 L9,12 L12.5,8.5 M3.5,14.5 H14.5", "保存图片 (Ctrl+S)", false),
        (ActionItemId.Cancel, "M4.5,4.5 L13.5,13.5 M13.5,4.5 L4.5,13.5", "取消 (Esc)", false),
        (ActionItemId.Copy, "M3.5,9.5 L7.2,13.2 L14.5,5", "复制到剪贴板 (Enter)", false),
    ];

    private static readonly (SideItemId Id, string PathData, string Tip)[] SideDefs =
    [
        (SideItemId.Reselect, "M3,6 V3 H6 M12,3 H15 V6 M15,12 V15 H12 M6,15 H3 V12", "重新选择区域 (右键)"),
        (SideItemId.FullScreen, "M2,7 V2 H7 M11,2 H16 V7 M16,11 V16 H11 M7,16 H2 V11 M2,2 L6.5,6.5 M16,2 L11.5,6.5 M2,16 L6.5,11.5 M16,16 L11.5,11.5", "全屏选区 (Ctrl+A)"),
        (SideItemId.ToggleCursor, "M4,2 L4,13 L7.2,10.2 L9.5,15 L11.3,14.1 L9,9.3 L13,9.3 Z", "显示/隐藏捕获光标 (`)"),
        (SideItemId.ReuseRegion, "M3,8 A6,6 0 1 1 5,12.5 M3,4.5 V8.5 H7", "复用上次截图区域 (R)"),
        (SideItemId.PrevHistory, "M9,4 V9 L12.5,11 M3,9 A6,6 0 1 1 9,15 A6,6 0 0 1 3,9 Z", "回溯上一张历史截图 (, / .)"),
    ];

    internal static readonly (Color Color, string Hex)[] PaletteColors =
    [
        (Color.FromArgb(0xE0, 0x31, 0x31), "#E03131"),
        (Color.FromArgb(0xF0, 0x8C, 0x00), "#F08C00"),
        (Color.FromArgb(0x24, 0x66, 0xD1), "#2466D1"),
        (Color.FromArgb(0x2F, 0x9E, 0x44), "#2F9E44"),
        (Color.FromArgb(0x1E, 0x29, 0x3B), "#1E293B"),
        (Color.FromArgb(0xFF, 0xFF, 0xFF), "#FFFFFF")
    ];

    internal static readonly (int Value, string Label)[] ThicknessStops =
    [
        (2, "细"), (4, "中"), (7, "粗")
    ];

    private static readonly (string Key, string Desc)[] HintRows =
    [
        ("W / A / S / D", "移动鼠标光标 1px"),
        ("鼠标滚轮", "切换上层/下层 UI 元素"),
        ("Shift+C", "检测文本并复制 (OCR)"),
        (", / .", "查看截图历史记录"),
        ("R / Shift+R", "复用上次截图区域"),
        ("Tab", "切换检测窗口或元素"),
        ("`", "显示或隐藏光标"),
        ("Ctrl+A", "全屏选区"),
        ("Ctrl+T", "贴图到桌面"),
        ("Enter / 双击", "复制到剪贴板"),
        ("H", "显示/隐藏此提示")
    ];

    private static readonly Dictionary<ActionItemId, GraphicsPath> ActionPaths = InitActionPaths();
    private static readonly Dictionary<SideItemId, GraphicsPath> SidePaths = InitSidePaths();

    private static Dictionary<ActionItemId, GraphicsPath> InitActionPaths()
    {
        var d = new Dictionary<ActionItemId, GraphicsPath>();
        foreach (var (id, data, _, _) in ActionDefs)
            if (data != null) d[id] = NativeVectorPath.Parse(data);
        return d;
    }

    private static Dictionary<SideItemId, GraphicsPath> InitSidePaths()
    {
        var d = new Dictionary<SideItemId, GraphicsPath>();
        foreach (var (id, data, _) in SideDefs)
            d[id] = NativeVectorPath.Parse(data);
        return d;
    }

    private float cachedScale = -1f;
    private Font? font10, font105, font11, font11Bold, font11Semi, font12, font12Medium;
    private Bitmap? cachedActionPlate, cachedMagPlate;
    private Size cachedPlateSize, cachedMagSize;
    private int cachedPlateSurface, cachedPlateBorder;
    private int cachedPlatePadX, cachedPlatePadTop;
    private double cachedMagScale = -1;
    private int cachedHexWidth = -1;
    private double cachedHexScale = -1;
    private readonly SolidBrush workBrush = new(Color.Black);
    private readonly Pen workPen = new(Color.Black, 1f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
    private readonly StringFormat fmtCenter = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private readonly StringFormat fmtCenterTop = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };
    private readonly StringFormat fmtLeft = new() { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

    private void EnsureFonts(float scale)
    {
        if (Math.Abs(cachedScale - scale) < 0.01f) return;
        DisposeFonts();
        cachedScale = scale;
    }

    private Font GetFont(ref Font? slot, float dip, FontStyle style = FontStyle.Regular) =>
        slot ??= new Font("Microsoft YaHei UI", Math.Max(8f, dip * cachedScale), style, GraphicsUnit.Pixel);

    private Font Font10 => GetFont(ref font10, 10f);
    private Font Font11 => GetFont(ref font11, 11f);
    private Font Font11Bold => GetFont(ref font11Bold, 11f, FontStyle.Bold);
    private Font Font11Semi => GetFont(ref font11Semi, 11f, FontStyle.Bold);
    private Font Font12 => GetFont(ref font12, 12f);
    private Font Font12Medium => GetFont(ref font12Medium, 12f, FontStyle.Bold);

    private void DisposeFonts()
    {
        font10?.Dispose(); font105?.Dispose(); font11?.Dispose();
        font11Bold?.Dispose(); font11Semi?.Dispose(); font12?.Dispose(); font12Medium?.Dispose();
        font10 = font105 = font11 = font11Bold = font11Semi = font12 = font12Medium = null;
    }

    public void Dispose()
    {
        DisposeFonts();
        cachedActionPlate?.Dispose();
        cachedActionPlate = null;
        cachedMagPlate?.Dispose();
        cachedMagPlate = null;
        workBrush.Dispose();
        workPen.Dispose();
        fmtCenter.Dispose();
        fmtCenterTop.Dispose();
        fmtLeft.Dispose();
    }

    private static Color ThemeColor(string key)
    {
        var c = QBoxTheme.Current[key];
        return Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    private static Color WithAlpha(Color c, int alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    private void DrawSoftShadow(Graphics g, Rectangle bounds, float radius, float scale)
    {
        (int pad, int dy, int alpha)[] layers =
        [
            ((int)Math.Round(5 * scale), (int)Math.Round(4 * scale), 10),
            ((int)Math.Round(3 * scale), (int)Math.Round(2 * scale), 18),
            ((int)Math.Round(1 * scale), (int)Math.Round(1 * scale), 26)
        ];
        foreach (var (pad, dy, alpha) in layers)
        {
            var r = new RectangleF(bounds.X - pad, bounds.Y - pad + dy, bounds.Width + pad * 2, bounds.Height + pad * 2);
            using var path = NativeVectorPath.CreateRoundedRect(r, radius + pad * 0.5f);
            workBrush.Color = Color.FromArgb(alpha, 15, 23, 42);
            g.FillPath(workBrush, path);
        }
    }

    internal Size MeasureActionBar(bool hasService, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int padX = (int)Math.Round(7 * s);
        int padY = (int)Math.Round(5 * s);
        int btnW = (int)Math.Round(36 * s);
        int btnH = (int)Math.Round(34 * s);
        int marginX = (int)Math.Round(2 * s);
        int sepSpace = (int)Math.Round(13 * s); // 1px + 6*2 margin
        int count = 0;
        foreach (var item in ActionDefs)
            if (hasService || !item.NeedsService) count++;
        int sepCount = 2;
        int w = padX * 2 + count * (btnW + marginX * 2) + sepCount * sepSpace + 2;
        int h = padY * 2 + btnH + 2;
        return new Size(w, h);
    }

    internal List<ButtonSlot> LayoutActionBar(Rectangle barRect, bool hasService, bool canUndo, bool canRedo, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int padX = (int)Math.Round(7 * s) + 1;
        int padY = (int)Math.Round(5 * s) + 1;
        int btnW = (int)Math.Round(36 * s);
        int btnH = (int)Math.Round(34 * s);
        int marginX = (int)Math.Round(2 * s);
        int sepSpace = (int)Math.Round(13 * s);

        var slots = new List<ButtonSlot>(15);
        int x = barRect.X + padX;
        int y = barRect.Y + padY;
        foreach (var (id, _, tip, needsService) in ActionDefs)
        {
            if (!hasService && needsService) continue;
            if (id is ActionItemId.Undo or ActionItemId.Ocr || (!hasService && id == ActionItemId.Save))
                x += sepSpace;
            x += marginX;
            bool enabled = id switch
            {
                ActionItemId.Undo => canUndo,
                ActionItemId.Redo => canRedo,
                _ => true
            };
            slots.Add(new ButtonSlot((int)id, new Rectangle(x, y, btnW, btnH), tip, enabled));
            x += btnW + marginX;
        }
        return slots;
    }

    internal void DrawActionBar(Graphics g, Rectangle barRect, List<ButtonSlot> slots,
        CaptureAnnotationTool activeTool, bool ocrActive, int hoveredId, int pressedId, bool hasService, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        var surfaceColor = ThemeColor("Surface");
        var borderColor = ThemeColor("Border");
        int padX = (int)Math.Round(6 * s);
        int padTop = (int)Math.Round(5 * s);
        int padBottom = (int)Math.Round(10 * s);
        if (cachedActionPlate == null || cachedPlateSize != barRect.Size ||
            cachedPlateSurface != surfaceColor.ToArgb() || cachedPlateBorder != borderColor.ToArgb())
        {
            cachedActionPlate?.Dispose();
            cachedPlateSize = barRect.Size;
            cachedPlateSurface = surfaceColor.ToArgb();
            cachedPlateBorder = borderColor.ToArgb();
            cachedPlatePadX = padX;
            cachedPlatePadTop = padTop;
            cachedActionPlate = new Bitmap(barRect.Width + padX * 2, barRect.Height + padTop + padBottom,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using var pg = Graphics.FromImage(cachedActionPlate);
            pg.SmoothingMode = SmoothingMode.AntiAlias;
            var localRect = new Rectangle(padX, padTop, barRect.Width, barRect.Height);
            DrawSoftShadow(pg, localRect, 10f * s, s);
            using var bgPath = NativeVectorPath.CreateRoundedRect(localRect, 10f * s);
            workBrush.Color = surfaceColor;
            workPen.Color = borderColor;
            workPen.Width = Math.Max(1f, s);
            pg.FillPath(workBrush, bgPath);
            pg.DrawPath(workPen, bgPath);
        }
        g.DrawImageUnscaled(cachedActionPlate, barRect.X - cachedPlatePadX, barRect.Y - cachedPlatePadTop);

        var ink = ThemeColor("Ink");
        var shell = ThemeColor("Shell");
        var selected = ThemeColor("Selected");
        var selectedText = ThemeColor("SelectedText");
        var border = ThemeColor("Border");

        // 分隔线
        int sepH = (int)Math.Round(20 * s);
        int sepY = barRect.Y + (barRect.Height - sepH) / 2;
        foreach (var slot in slots)
        {
            var id = (ActionItemId)slot.Id;
            if (id is ActionItemId.Undo or ActionItemId.Ocr || (!hasService && id == ActionItemId.Save))
            {
                int sepX = slot.Bounds.Left - (int)Math.Round(9 * s);
                workBrush.Color = border;
                g.FillRectangle(workBrush, sepX, sepY, Math.Max(1, (int)Math.Round(s)), sepH);
            }

            bool isSelected = id switch
            {
                ActionItemId.Rectangle => activeTool == CaptureAnnotationTool.Rectangle,
                ActionItemId.Ellipse => activeTool == CaptureAnnotationTool.Ellipse,
                ActionItemId.Arrow => activeTool == CaptureAnnotationTool.Arrow,
                ActionItemId.Pen => activeTool == CaptureAnnotationTool.Pen,
                ActionItemId.Text => activeTool == CaptureAnnotationTool.Text,
                ActionItemId.NumberStep => activeTool == CaptureAnnotationTool.NumberStep,
                ActionItemId.Mosaic => activeTool == CaptureAnnotationTool.Mosaic,
                ActionItemId.Eraser => activeTool == CaptureAnnotationTool.Eraser,
                ActionItemId.Ocr => ocrActive,
                _ => false
            };

            Color? bg = null;
            if (slot.Enabled)
            {
                if (pressedId == slot.Id || isSelected) bg = selected;
                else if (hoveredId == slot.Id) bg = shell;
            }
            if (bg is { } btnBg)
            {
                using var btnPath = NativeVectorPath.CreateRoundedRect(slot.Bounds, 7f * s);
                workBrush.Color = btnBg;
                g.FillPath(workBrush, btnPath);
            }

            var fg = id == ActionItemId.Copy ? selectedText : ink;
            if (!slot.Enabled) fg = WithAlpha(fg, 90);

            float iconSize = 18f * s;
            float ix = slot.Bounds.X + (slot.Bounds.Width - iconSize) / 2f;
            float iy = slot.Bounds.Y + (slot.Bounds.Height - iconSize) / 2f;
            float strokeW = (id == ActionItemId.Copy ? 2.0f : 1.6f) * s;

            workPen.Color = fg;
            workPen.Width = strokeW;

            if (id == ActionItemId.NumberStep)
            {
                float pad = 1.0f * s;
                g.DrawEllipse(workPen, ix + pad, iy + pad, iconSize - pad * 2, iconSize - pad * 2);
                workBrush.Color = fg;
                g.DrawString("1", Font11Bold, workBrush, new RectangleF(ix, iy - 0.5f * s, iconSize, iconSize), fmtCenter);
            }
            else if (ActionPaths.TryGetValue(id, out var vpath))
            {
                var st = g.Save();
                g.TranslateTransform(ix, iy);
                g.ScaleTransform(s, s);
                workPen.Width = id == ActionItemId.Copy ? 2.0f : 1.6f;
                g.DrawPath(workPen, vpath);
                g.Restore(st);
                if (id == ActionItemId.Ocr)
                {
                    workBrush.Color = fg;
                    g.DrawString("文", Font10, workBrush, new RectangleF(ix, iy - 0.5f * s, iconSize, iconSize), fmtCenter);
                }
            }
        }
        g.Restore(state);
    }

    internal Size MeasureLeftSideBar(double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int size = (int)Math.Round(32 * s);
        int gap = (int)Math.Round(7 * s);
        return new Size(size, SideDefs.Length * size + (SideDefs.Length - 1) * gap);
    }

    internal List<ButtonSlot> LayoutLeftSideBar(Rectangle sideRect, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int size = (int)Math.Round(32 * s);
        int gap = (int)Math.Round(7 * s);
        var slots = new List<ButtonSlot>(SideDefs.Length);
        int y = sideRect.Y;
        foreach (var (id, _, tip) in SideDefs)
        {
            slots.Add(new ButtonSlot((int)id, new Rectangle(sideRect.X, y, size, size), tip, true));
            y += size + gap;
        }
        return slots;
    }

    internal void DrawLeftSideBar(Graphics g, List<ButtonSlot> slots, bool showCursor, int hoveredId, int pressedId, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;

        foreach (var slot in slots)
        {
            var id = (SideItemId)slot.Id;
            Color bg = Color.FromArgb(0xCC, 0x1E, 0x29, 0x3B);
            if (pressedId == slot.Id) bg = Color.FromArgb(0xFF, 0x1D, 0x4E, 0xD8);
            else if (hoveredId == slot.Id || (id == SideItemId.ToggleCursor && showCursor)) bg = Color.FromArgb(0xE6, 0x24, 0x66, 0xD1);

            using (var b = new SolidBrush(bg)) g.FillEllipse(b, slot.Bounds);

            float iconSize = 15f * s;
            float ix = slot.Bounds.X + (slot.Bounds.Width - iconSize) / 2f;
            float iy = slot.Bounds.Y + (slot.Bounds.Height - iconSize) / 2f;
            if (SidePaths.TryGetValue(id, out var vpath))
            {
                using var pen = new Pen(Color.White, 1.5f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                var st = g.Save();
                g.TranslateTransform(ix, iy);
                g.ScaleTransform(s, s);
                g.DrawPath(pen, vpath);
                g.Restore(st);
            }
        }
        g.Restore(state);
    }

    internal Size MeasureStyleBar(double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int padX = (int)Math.Round(8 * s) + 1;
        int padY = (int)Math.Round(5 * s) + 1;
        int swatch = (int)Math.Round(18 * s);
        int swatchMargin = (int)Math.Round(2 * s);
        int sep = (int)Math.Round(17 * s); // 1px + 8*2
        int thick = (int)Math.Round(24 * s);
        int w = padX * 2 + PaletteColors.Length * (swatch + swatchMargin * 2) + sep + ThicknessStops.Length * (thick + swatchMargin * 2);
        int h = padY * 2 + thick;
        return new Size(w, h);
    }

    internal (List<ButtonSlot> Colors, List<ButtonSlot> Thickness) LayoutStyleBar(Rectangle styleRect, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int padX = (int)Math.Round(8 * s) + 1;
        int swatch = (int)Math.Round(18 * s);
        int margin = (int)Math.Round(2 * s);
        int sep = (int)Math.Round(17 * s);
        int thick = (int)Math.Round(24 * s);

        var colors = new List<ButtonSlot>(PaletteColors.Length);
        var thks = new List<ButtonSlot>(ThicknessStops.Length);
        int x = styleRect.X + padX;
        int cy = styleRect.Y + (styleRect.Height - swatch) / 2;
        for (int i = 0; i < PaletteColors.Length; i++)
        {
            x += margin;
            colors.Add(new ButtonSlot(i, new Rectangle(x, cy, swatch, swatch), PaletteColors[i].Hex, true));
            x += swatch + margin;
        }
        x += sep;
        int ty = styleRect.Y + (styleRect.Height - thick) / 2;
        for (int i = 0; i < ThicknessStops.Length; i++)
        {
            x += margin;
            thks.Add(new ButtonSlot(ThicknessStops[i].Value, new Rectangle(x, ty, thick, thick), ThicknessStops[i].Label, true));
            x += thick + margin;
        }
        return (colors, thks);
    }

    internal void DrawStyleBar(Graphics g, Rectangle styleRect, List<ButtonSlot> colorSlots, List<ButtonSlot> thickSlots,
        Color activeColor, int activeThickness, int hoveredThick, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        using (var bgPath = NativeVectorPath.CreateRoundedRect(styleRect, 8f * s))
        {
            workBrush.Color = ThemeColor("Surface");
            workPen.Color = ThemeColor("Border");
            workPen.Width = Math.Max(1f, s);
            g.FillPath(workBrush, bgPath);
            g.DrawPath(workPen, bgPath);
        }

        foreach (var slot in colorSlots)
        {
            var c = PaletteColors[slot.Id].Color;
            bool active = c.ToArgb() == activeColor.ToArgb();
            workBrush.Color = c;
            g.FillRectangle(workBrush, slot.Bounds);
            workPen.Color = active ? Color.FromArgb(0x0F, 0x17, 0x2A) : (slot.Id == 5 ? Color.FromArgb(0x94, 0xA3, 0xB8) : Color.FromArgb(0xCB, 0xD5, 0xE1));
            workPen.Width = (active ? 2.2f : 1.0f) * s;
            g.DrawRectangle(workPen, slot.Bounds);
        }

        if (colorSlots.Count > 0 && thickSlots.Count > 0)
        {
            int sepX = (colorSlots[^1].Bounds.Right + thickSlots[0].Bounds.Left) / 2;
            int sepH = (int)Math.Round(16 * s);
            workBrush.Color = ThemeColor("Border");
            g.FillRectangle(workBrush, sepX, styleRect.Y + (styleRect.Height - sepH) / 2, Math.Max(1, (int)Math.Round(s)), sepH);
        }

        var ink = ThemeColor("Ink");
        var shell = ThemeColor("Shell");
        var selected = ThemeColor("Selected");
        foreach (var slot in thickSlots)
        {
            bool active = slot.Id == activeThickness;
            if (active || hoveredThick == slot.Id)
            {
                using var path = NativeVectorPath.CreateRoundedRect(slot.Bounds, 7f * s);
                workBrush.Color = active ? selected : shell;
                g.FillPath(workBrush, path);
            }
            workBrush.Color = ink;
            g.DrawString(slot.ToolTip, Font11, workBrush, slot.Bounds, fmtCenter);
        }
        g.Restore(state);
    }

    internal Rectangle MeasureShortcutHintCard(Rectangle viewport, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int w = (int)Math.Round(268 * s);
        int h = (int)Math.Round(294 * s);
        int left = viewport.Left + (int)Math.Round(16 * s);
        int top = viewport.Top + Math.Max(0, (viewport.Height - h) / 2);
        return new Rectangle(left, top, w, h);
    }

    internal void DrawShortcutHintCard(Graphics g, Rectangle cardRect, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        using (var bgPath = NativeVectorPath.CreateRoundedRect(cardRect, 8f * s))
        using (var bg = new SolidBrush(Color.FromArgb(0xCC, 0x0F, 0x17, 0x2A)))
            g.FillPath(bg, bgPath);

        int padX = (int)Math.Round(14 * s);
        int padY = (int)Math.Round(12 * s);
        int keyColRight = cardRect.X + padX + (int)Math.Round(96 * s);
        int descX = keyColRight + (int)Math.Round(10 * s);
        int rowH = (int)Math.Round(25 * s);
        int keyPadX = (int)Math.Round(6 * s);
        int keyPadY = (int)Math.Round(2 * s);

        using var keyBg = new SolidBrush(Color.White);
        using var keyInk = new SolidBrush(Color.FromArgb(0x0F, 0x17, 0x2A));
        using var textInk = new SolidBrush(Color.FromArgb(0xE2, 0xE8, 0xF0));
        using var mutedInk = new SolidBrush(Color.FromArgb(0x94, 0xA3, 0xB8));
        using var fmtCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var fmtLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

        for (int i = 0; i < HintRows.Length; i++)
        {
            var (key, desc) = HintRows[i];
            int y = cardRect.Y + padY + i * rowH;
            var keySize = g.MeasureString(key, Font11Semi);
            int kw = (int)Math.Ceiling(keySize.Width) + keyPadX * 2;
            int kh = (int)Math.Ceiling(keySize.Height) + keyPadY * 2;
            var keyRect = new Rectangle(keyColRight - kw, y, kw, kh);
            using (var kp = NativeVectorPath.CreateRoundedRect(keyRect, 4f * s))
                g.FillPath(keyBg, kp);
            g.DrawString(key, Font11Semi, keyInk, keyRect, fmtCenter);
            g.DrawString(desc, Font12, i == HintRows.Length - 1 ? mutedInk : textInk,
                new RectangleF(descX, y, cardRect.Right - descX - padX, kh), fmtLeft);
        }
        g.Restore(state);
    }

    internal Size MeasureSizeBadge(Graphics g, string text, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var sz = g.MeasureString(text, Font12Medium);
        return new Size((int)Math.Ceiling(sz.Width) + (int)Math.Round(20 * s),
            (int)Math.Ceiling(sz.Height) + (int)Math.Round(8 * s));
    }

    internal void DrawSizeBadge(Graphics g, Rectangle badgeRect, string text, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using (var path = NativeVectorPath.CreateRoundedRect(badgeRect, 11f * s))
        {
            workBrush.Color = Color.FromArgb(0xD9, 0x1E, 0x29, 0x3B);
            g.FillPath(workBrush, path);
        }
        g.DrawString(text, Font12Medium, Brushes.White, badgeRect, fmtCenter);
        g.Restore(state);
    }

    internal Size MeasureMagnifier(double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        return new Size((int)Math.Round(136 * s), (int)Math.Round(158 * s));
    }

    internal void DrawMagnifier(Graphics g, Surface source, Point cursor, Rectangle magRect,
        string coordText, Color pixelColor, string colorText, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        int imgPad = Math.Max(1, (int)Math.Round(1 * s));
        int imgW = magRect.Width - imgPad * 2;
        int imgH = (int)Math.Round(96 * s);

        if (cachedMagPlate == null || cachedMagSize != magRect.Size || Math.Abs(cachedMagScale - dipScale) > 0.001)
        {
            cachedMagPlate?.Dispose();
            cachedMagSize = magRect.Size;
            cachedMagScale = dipScale;
            cachedMagPlate = new Bitmap(magRect.Width, magRect.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using var pg = Graphics.FromImage(cachedMagPlate);
            pg.SmoothingMode = SmoothingMode.AntiAlias;
            pg.TextRenderingHint = TextRenderingHint.AntiAlias;
            var localRect = new Rectangle(0, 0, magRect.Width - 1, magRect.Height - 1);
            using var bgPath = NativeVectorPath.CreateRoundedRect(localRect, 6f * s);
            workBrush.Color = Color.FromArgb(0xE6, 0x14, 0x1B, 0x26);
            workPen.Color = Color.FromArgb(0x47, 0x55, 0x69);
            workPen.Width = Math.Max(1f, s);
            pg.FillPath(workBrush, bgPath);
            pg.DrawPath(workPen, bgPath);

            int tipTop = imgPad + imgH + (int)Math.Round(40 * s);
            workBrush.Color = Color.FromArgb(0x94, 0xA3, 0xB8);
            pg.DrawString("Shift: 格式  C: 复制  P: 坐标", Font10, workBrush,
                new RectangleF(0, tipTop, magRect.Width, 16 * s), fmtCenterTop);
        }

        g.DrawImageUnscaled(cachedMagPlate, magRect.X, magRect.Y);
        var imgRect = new Rectangle(magRect.X + imgPad, magRect.Y + imgPad, imgW, imgH);
        source.DrawClampedMagnifier(g, cursor, imgRect);

        var state = g.Save();
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        workBrush.Color = Color.FromArgb(0x88, 0x24, 0x66, 0xD1);
        g.FillRectangle(workBrush, imgRect.X, imgRect.Y + imgRect.Height / 2, imgRect.Width, Math.Max(1, (int)Math.Round(s)));
        g.FillRectangle(workBrush, imgRect.X + imgRect.Width / 2, imgRect.Y, Math.Max(1, (int)Math.Round(s)), imgRect.Height);
        int cw = Math.Max(5, (int)Math.Round(9 * s));
        int ch = Math.Max(5, (int)Math.Round(7 * s));
        g.DrawRectangle(Pens.White, imgRect.X + (imgRect.Width - cw) / 2, imgRect.Y + (imgRect.Height - ch) / 2, cw, ch);

        int textTop = imgRect.Bottom + (int)Math.Round(5 * s);
        workBrush.Color = Color.FromArgb(0xE2, 0xE8, 0xF0);
        g.DrawString(coordText, Font11, workBrush, new RectangleF(magRect.X, textTop, magRect.Width, 16 * s), fmtCenterTop);

        int row2Top = textTop + (int)Math.Round(17 * s);
        int textW;
        if (colorText.Length == 7 && colorText[0] == '#')
        {
            if (cachedHexWidth < 0 || Math.Abs(cachedHexScale - dipScale) > 0.001)
            {
                cachedHexWidth = (int)Math.Ceiling(g.MeasureString("#000000", Font11Semi).Width);
                cachedHexScale = dipScale;
            }
            textW = cachedHexWidth;
        }
        else
        {
            textW = (int)Math.Ceiling(g.MeasureString(colorText, Font11Semi).Width);
        }
        int swatch = (int)Math.Round(11 * s);
        int gap = (int)Math.Round(5 * s);
        int totalW = swatch + gap + textW;
        int sx = magRect.X + (magRect.Width - totalW) / 2;
        var swatchRect = new Rectangle(sx, row2Top + (int)Math.Round(2 * s), swatch, swatch);
        workBrush.Color = pixelColor;
        workPen.Color = Color.FromArgb(0x94, 0xA3, 0xB8);
        workPen.Width = Math.Max(1f, s);
        g.FillRectangle(workBrush, swatchRect);
        g.DrawRectangle(workPen, swatchRect);
        g.DrawString(colorText, Font11Semi, Brushes.White, sx + swatch + gap, row2Top);
        g.Restore(state);
    }
}
