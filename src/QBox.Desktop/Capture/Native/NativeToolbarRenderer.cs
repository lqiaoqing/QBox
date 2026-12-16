using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using QBox.Core.Capture;

namespace QBox.Desktop.Capture;

/// <summary>
/// 方案 B 原生矢量 UI 渲染器：采用数学级光学居中引擎与精致轻盈卡片视觉体系，
/// 直接绘制到原生画布 DIB 上，实现高质感截图工具栏并保持低内存与零额外窗口开销。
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

    private readonly record struct IconMetric(GraphicsPath Path, float CenterX, float CenterY);

    // 主工具栏 15 个矢量图标（统一 18x18 设计坐标，运行时按真实包围盒光学居中）
    private static readonly (ActionItemId Id, string? PathData, string Tip, bool NeedsService)[] ActionDefs =
    [
        (ActionItemId.Rectangle, "M3.5,4.5 H14.5 A1.2,1.2 0 0 1 15.7,5.7 V12.3 A1.2,1.2 0 0 1 14.5,13.5 H3.5 A1.2,1.2 0 0 1 2.3,12.3 V5.7 A1.2,1.2 0 0 1 3.5,4.5 Z", "矩形标注", false),
        (ActionItemId.Ellipse, "M9,3 A6,6 0 1 1 8.99,3 Z", "椭圆标注", false),
        (ActionItemId.Arrow, "M3.5,14.5 L14.5,3.5 M8.5,3.5 H14.5 V9.5", "箭头标注", false),
        (ActionItemId.Pen, "M3.5,14.5 L4.5,10.5 L12.5,2.5 L15.5,5.5 L7.5,13.5 Z M10.5,4.5 L13.5,7.5", "画笔", false),
        (ActionItemId.Text, "M4,4 H14 M9,4 V14.5 M6.5,14.5 H11.5", "文字标注", false),
        (ActionItemId.NumberStep, "M9,2.5 A6.5,6.5 0 1 1 8.99,2.5 Z", "序号标注", false),
        (ActionItemId.Mosaic, "M3.5,3.5 H14.5 A1,1 0 0 1 15.5,4.5 V13.5 A1,1 0 0 1 14.5,14.5 H3.5 A1,1 0 0 1 2.5,13.5 V4.5 A1,1 0 0 1 3.5,3.5 Z", "马赛克", false),
        (ActionItemId.Eraser, "M7.2,14 L14.8,6.4 L10.8,2.4 L3.2,10 L6.4,14 H14.8 M6.2,7 L10.2,11", "橡皮擦（点击删除标注）", false),
        (ActionItemId.Undo, "M5.5,6.5 H11.5 A3.8,3.8 0 0 1 11.5,14.1 H7.5 M5.5,6.5 L8,4 M5.5,6.5 L8,9", "撤销 (Ctrl+Z)", false),
        (ActionItemId.Redo, "M12.5,6.5 H6.5 A3.8,3.8 0 0 0 6.5,14.1 H10.5 M12.5,6.5 L10,4 M12.5,6.5 L10,9", "重做 (Ctrl+Y)", false),
        (ActionItemId.Ocr, "M2.5,5.5 V2.5 H5.5 M12.5,2.5 H15.5 V5.5 M15.5,12.5 V15.5 H12.5 M5.5,15.5 H2.5 V12.5", "识别图中文字 (Ctrl+O · Shift+C直接复制)", true),
        (ActionItemId.Pin, "M7,3.5 L14.5,3.5 L12.5,7.5 L14.5,9.5 L13.5,10.5 L9.5,9.5 L5,14 L4,13 L8.5,8.5 L7.5,4.5 Z", "贴图到桌面 (Ctrl+T)", true),
        (ActionItemId.Save, "M9,3 V11.5 M5.5,8 L9,11.5 L12.5,8 M3.5,14.5 H14.5", "保存图片 (Ctrl+S)", false),
        (ActionItemId.Cancel, "M4.5,4.5 L13.5,13.5 M13.5,4.5 L4.5,13.5", "取消 (Esc)", false),
        (ActionItemId.Copy, "M3.5,9.5 L7.2,13.2 L14.5,5", "复制到剪贴板 (Enter)", false),
    ];

    private static readonly (SideItemId Id, string PathData, string Tip)[] SideDefs =
    [
        (SideItemId.Reselect, "M3,6 V3 H6 M12,3 H15 V6 M15,12 V15 H12 M6,15 H3 V12", "重新选择区域 (右键)"),
        (SideItemId.FullScreen, "M2.5,7 V2.5 H7 M11,2.5 H15.5 V7 M15.5,11 V15.5 H11 M7,15.5 H2.5 V11 M2.5,2.5 L6.5,6.5 M15.5,2.5 L11.5,6.5 M2.5,15.5 L6.5,11.5 M15.5,15.5 L11.5,11.5", "全屏选区 (Ctrl+A)"),
        (SideItemId.ToggleCursor, "M4.5,2.5 L4.5,13.5 L7.5,10.7 L9.8,15.2 L11.6,14.3 L9.3,9.8 L13.2,9.8 Z", "显示/隐藏捕获光标 (`)"),
        (SideItemId.ReuseRegion, "M3.2,8.2 A5.8,5.8 0 1 1 5.2,12.6 M3.2,4.5 V8.5 H7.2", "复用上次截图区域 (R)"),
        (SideItemId.PrevHistory, "M9,4.5 V9 L12.2,11 M3.2,9 A5.8,5.8 0 1 1 9,14.8 A5.8,5.8 0 0 1 3.2,9 Z", "回溯上一张历史截图 (, / .)"),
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

    private static readonly Dictionary<ActionItemId, IconMetric> ActionIcons = InitActionIcons();
    private static readonly Dictionary<SideItemId, IconMetric> SideIcons = InitSideIcons();
    private static readonly IconMetric NumberGlyphIcon = CreateGlyphMetric("1", 10.5f, FontStyle.Bold);
    private static readonly IconMetric OcrGlyphIcon = CreateGlyphMetric("文", 9.0f, FontStyle.Bold);
    private static readonly GraphicsPath MosaicCheckerPath = InitMosaicCheckerPath();

    private static IconMetric ToMetric(GraphicsPath path)
    {
        var b = path.GetBounds();
        return new IconMetric(path, b.X + b.Width / 2f, b.Y + b.Height / 2f);
    }

    private static IconMetric CreateGlyphMetric(string text, float emSize, FontStyle style)
    {
        var path = new GraphicsPath();
        using var family = new FontFamily("Microsoft YaHei UI");
        path.AddString(text, family, (int)style, emSize, PointF.Empty, StringFormat.GenericTypographic);
        return ToMetric(path);
    }

    private static GraphicsPath InitMosaicCheckerPath()
    {
        // 3x3 棋盘格 5 个实心方格（设计坐标以 9,9 为中心，边长 10）
        var path = new GraphicsPath();
        const float cell = 3.2f;
        const float ox = 4.2f;
        const float oy = 4.2f;
        (int gx, int gy)[] cells = [(0, 0), (2, 0), (1, 1), (0, 2), (2, 2)];
        foreach (var (gx, gy) in cells)
            path.AddRectangle(new RectangleF(ox + gx * cell, oy + gy * cell, cell, cell));
        return path;
    }

    private static Dictionary<ActionItemId, IconMetric> InitActionIcons()
    {
        var d = new Dictionary<ActionItemId, IconMetric>();
        foreach (var (id, data, _, _) in ActionDefs)
            if (data != null) d[id] = ToMetric(NativeVectorPath.Parse(data));
        return d;
    }

    private static Dictionary<SideItemId, IconMetric> InitSideIcons()
    {
        var d = new Dictionary<SideItemId, IconMetric>();
        foreach (var (id, data, _) in SideDefs)
            d[id] = ToMetric(NativeVectorPath.Parse(data));
        return d;
    }

    private float cachedScale = -1f;
    private Font? font10, font11, font11Semi, font12, font12Badge;
    private Bitmap? cachedActionPlate, cachedStylePlate, cachedMagPlate, cachedHintPlate;
    private Size cachedPlateSize, cachedStylePlateSize, cachedMagSize, cachedHintSize;
    private int cachedPlateSurface, cachedPlateBorder;
    private int cachedStyleSurface, cachedStyleBorder;
    private int cachedPlatePadX, cachedPlatePadTop;
    private int cachedStylePadX, cachedStylePadTop;
    private double cachedMagScale = -1, cachedHintScale = -1;
    private int cachedHexWidth = -1;
    private double cachedHexScale = -1;
    private readonly SolidBrush workBrush = new(Color.Black);
    private readonly Pen workPen = new(Color.Black, 1f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
    private readonly StringFormat fmtCenter = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private readonly StringFormat fmtCenterTypo = new(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
    private readonly StringFormat fmtCenterTop = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };

    private void EnsureFonts(float scale)
    {
        if (Math.Abs(cachedScale - scale) < 0.01f) return;
        DisposeFonts();
        cachedScale = scale;
    }

    private Font GetFont(ref Font? slot, float dip, FontStyle style = FontStyle.Regular, string family = "Microsoft YaHei UI") =>
        slot ??= new Font(family, Math.Max(8f, dip * cachedScale), style, GraphicsUnit.Pixel);

    private Font Font10 => GetFont(ref font10, 10f);
    private Font Font11 => GetFont(ref font11, 11f);
    private Font Font11Semi => GetFont(ref font11Semi, 11f, FontStyle.Bold);
    private Font Font12 => GetFont(ref font12, 12f);
    private Font Font12Badge => GetFont(ref font12Badge, 12f, FontStyle.Regular, "Segoe UI");

    private void DisposeFonts()
    {
        font10?.Dispose(); font11?.Dispose(); font11Semi?.Dispose();
        font12?.Dispose(); font12Badge?.Dispose();
        font10 = font11 = font11Semi = font12 = font12Badge = null;
    }

    public void Dispose()
    {
        DisposeFonts();
        cachedActionPlate?.Dispose(); cachedActionPlate = null;
        cachedStylePlate?.Dispose(); cachedStylePlate = null;
        cachedMagPlate?.Dispose(); cachedMagPlate = null;
        cachedHintPlate?.Dispose(); cachedHintPlate = null;
        workBrush.Dispose();
        workPen.Dispose();
        fmtCenter.Dispose();
        fmtCenterTypo.Dispose();
        fmtCenterTop.Dispose();
    }

    private static Color ThemeColor(string key)
    {
        var c = QBoxTheme.Current[key];
        return Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    private static bool IsDarkTheme() => ThemeColor("Surface").R < 128;

    private static Color WithAlpha(Color c, int alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    private void DrawSoftShadow(Graphics g, Rectangle bounds, float radius, float scale)
    {
        (float pad, float dy, int alpha)[] layers =
        [
            (7.5f * scale, 5.0f * scale, 6),
            (5.5f * scale, 3.5f * scale, 9),
            (3.5f * scale, 2.0f * scale, 13),
            (2.0f * scale, 1.0f * scale, 16),
            (0.8f * scale, 0.5f * scale, 18)
        ];
        foreach (var (pad, dy, alpha) in layers)
        {
            var r = new RectangleF(bounds.X - pad, bounds.Y - pad + dy, bounds.Width + pad * 2f, bounds.Height + pad * 2f);
            using var path = NativeVectorPath.CreateRoundedRect(r, radius + pad * 0.45f);
            workBrush.Color = Color.FromArgb(alpha, 15, 23, 42);
            g.FillPath(workBrush, path);
        }
    }

    internal Size MeasureActionBar(bool hasService, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int padX = (int)Math.Round(6 * s);
        int padY = (int)Math.Round(4 * s);
        int btnW = (int)Math.Round(32 * s);
        int btnH = (int)Math.Round(30 * s);
        int marginX = (int)Math.Round(1.5f * s);
        int sepSpace = (int)Math.Round(11 * s);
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
        int padX = (int)Math.Round(6 * s) + 1;
        int padY = (int)Math.Round(4 * s) + 1;
        int btnW = (int)Math.Round(32 * s);
        int btnH = (int)Math.Round(30 * s);
        int marginX = (int)Math.Round(1.5f * s);
        int sepSpace = (int)Math.Round(11 * s);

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
        bool dark = IsDarkTheme();
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;

        var surfaceColor = dark ? Color.FromArgb(0xF5, 0x22, 0x25, 0x2A) : Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF);
        var borderColor = dark ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x0F, 0x17, 0x2A);
        int padX = (int)Math.Round(10 * s);
        int padTop = (int)Math.Round(8 * s);
        int padBottom = (int)Math.Round(14 * s);
        if (cachedActionPlate == null || cachedPlateSize != barRect.Size ||
            cachedPlateSurface != surfaceColor.ToArgb() || cachedPlateBorder != borderColor.ToArgb())
        {
            cachedActionPlate?.Dispose();
            cachedPlateSize = barRect.Size;
            cachedPlateSurface = surfaceColor.ToArgb();
            cachedPlateBorder = borderColor.ToArgb();
            cachedPlatePadX = padX;
            cachedPlatePadTop = padTop;
            cachedActionPlate = new Bitmap(barRect.Width + padX * 2, barRect.Height + padTop + padBottom, PixelFormat.Format32bppPArgb);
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

        var ink = dark ? Color.FromArgb(0xE5, 0xE7, 0xEB) : Color.FromArgb(0x1F, 0x29, 0x37);
        var hoverBg = dark ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x0F, 0x17, 0x2A);
        var selectedBg = dark ? Color.FromArgb(0x3D, 0x3B, 0x82, 0xF6) : Color.FromArgb(0x24, 0x3B, 0x82, 0xF6);
        var selectedInk = dark ? Color.FromArgb(0x60, 0xA5, 0xFA) : Color.FromArgb(0x25, 0x63, 0xEB);
        var copyInk = dark ? Color.FromArgb(0x22, 0xC5, 0x5E) : Color.FromArgb(0x16, 0xA3, 0x4A);
        var sepColor = dark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x0F, 0x17, 0x2A);

        int sepH = (int)Math.Round(16 * s);
        int sepY = barRect.Y + (barRect.Height - sepH) / 2;
        foreach (var slot in slots)
        {
            var id = (ActionItemId)slot.Id;
            if (id is ActionItemId.Undo or ActionItemId.Ocr || (!hasService && id == ActionItemId.Save))
            {
                int sepX = slot.Bounds.Left - (int)Math.Round(7 * s);
                workBrush.Color = sepColor;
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
                if (pressedId == slot.Id || isSelected) bg = selectedBg;
                else if (hoveredId == slot.Id) bg = hoverBg;
            }
            if (bg is { } btnBg)
            {
                using var btnPath = NativeVectorPath.CreateRoundedRect(slot.Bounds, 6f * s);
                workBrush.Color = btnBg;
                g.FillPath(workBrush, btnPath);
            }

            var fg = id == ActionItemId.Copy ? copyInk : (isSelected ? selectedInk : ink);
            if (!slot.Enabled) fg = WithAlpha(fg, 80);

            float cx = slot.Bounds.X + slot.Bounds.Width / 2f;
            float cy = slot.Bounds.Y + slot.Bounds.Height / 2f;
            float iconScale = 0.92f * s;

            workPen.Color = fg;
            workPen.Width = id == ActionItemId.Copy ? 2.1f : 1.65f;

            if (ActionIcons.TryGetValue(id, out var metric))
            {
                var st = g.Save();
                g.TranslateTransform(cx, cy);
                g.ScaleTransform(iconScale, iconScale);
                g.TranslateTransform(-metric.CenterX, -metric.CenterY);
                g.DrawPath(workPen, metric.Path);
                if (id == ActionItemId.Mosaic)
                {
                    workBrush.Color = fg;
                    g.FillPath(workBrush, MosaicCheckerPath);
                }
                g.Restore(st);

                if (id == ActionItemId.NumberStep)
                    DrawCenteredGlyph(g, NumberGlyphIcon, cx, cy, iconScale, fg);
                else if (id == ActionItemId.Ocr)
                    DrawCenteredGlyph(g, OcrGlyphIcon, cx, cy, iconScale, fg);
            }
        }
        g.Restore(state);
    }

    private void DrawCenteredGlyph(Graphics g, IconMetric glyph, float cx, float cy, float scale, Color color)
    {
        var st = g.Save();
        g.TranslateTransform(cx, cy);
        g.ScaleTransform(scale, scale);
        g.TranslateTransform(-glyph.CenterX, -glyph.CenterY);
        workBrush.Color = color;
        g.FillPath(workBrush, glyph.Path);
        g.Restore(st);
    }

    internal Size MeasureLeftSideBar(double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int size = (int)Math.Round(34 * s);
        int gap = (int)Math.Round(8 * s);
        return new Size(size, SideDefs.Length * size + (SideDefs.Length - 1) * gap);
    }

    internal List<ButtonSlot> LayoutLeftSideBar(Rectangle sideRect, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int size = (int)Math.Round(34 * s);
        int gap = (int)Math.Round(8 * s);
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
            Color bg = Color.FromArgb(0xC8, 0x2A, 0x2C, 0x30);
            if (pressedId == slot.Id) bg = Color.FromArgb(0xF0, 0x25, 0x63, 0xEB);
            else if (hoveredId == slot.Id || (id == SideItemId.ToggleCursor && showCursor))
                bg = Color.FromArgb(0xE6, 0x3B, 0x82, 0xF6);

            // 轻微底层阴影提升悬浮层次感
            workBrush.Color = Color.FromArgb(0x28, 0x00, 0x00, 0x00);
            g.FillEllipse(workBrush, slot.Bounds.X, slot.Bounds.Y + 1.5f * s, slot.Bounds.Width, slot.Bounds.Height);

            workBrush.Color = bg;
            g.FillEllipse(workBrush, slot.Bounds);

            workPen.Color = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
            workPen.Width = Math.Max(1f, s);
            g.DrawEllipse(workPen, slot.Bounds);

            if (SideIcons.TryGetValue(id, out var metric))
            {
                float cx = slot.Bounds.X + slot.Bounds.Width / 2f;
                float cy = slot.Bounds.Y + slot.Bounds.Height / 2f;
                float iconScale = 0.88f * s;
                workPen.Color = Color.White;
                workPen.Width = 1.65f;
                var st = g.Save();
                g.TranslateTransform(cx, cy);
                g.ScaleTransform(iconScale, iconScale);
                g.TranslateTransform(-metric.CenterX, -metric.CenterY);
                g.DrawPath(workPen, metric.Path);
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
        int colorSlot = (int)Math.Round(22 * s);
        int margin = (int)Math.Round(2 * s);
        int sep = (int)Math.Round(13 * s);
        int thick = (int)Math.Round(26 * s);
        int w = padX * 2 + PaletteColors.Length * (colorSlot + margin * 2) + sep + ThicknessStops.Length * (thick + margin * 2);
        int h = padY * 2 + thick;
        return new Size(w, h);
    }

    internal (List<ButtonSlot> Colors, List<ButtonSlot> Thickness) LayoutStyleBar(Rectangle styleRect, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        int padX = (int)Math.Round(8 * s) + 1;
        int colorSlot = (int)Math.Round(22 * s);
        int margin = (int)Math.Round(2 * s);
        int sep = (int)Math.Round(13 * s);
        int thick = (int)Math.Round(26 * s);

        var colors = new List<ButtonSlot>(PaletteColors.Length);
        var thks = new List<ButtonSlot>(ThicknessStops.Length);
        int x = styleRect.X + padX;
        int cy = styleRect.Y + (styleRect.Height - colorSlot) / 2;
        for (int i = 0; i < PaletteColors.Length; i++)
        {
            x += margin;
            colors.Add(new ButtonSlot(i, new Rectangle(x, cy, colorSlot, colorSlot), PaletteColors[i].Hex, true));
            x += colorSlot + margin;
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
        bool dark = IsDarkTheme();
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var surfaceColor = dark ? Color.FromArgb(0xF5, 0x22, 0x25, 0x2A) : Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF);
        var borderColor = dark ? Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x0F, 0x17, 0x2A);
        int padX = (int)Math.Round(10 * s);
        int padTop = (int)Math.Round(8 * s);
        int padBottom = (int)Math.Round(12 * s);
        if (cachedStylePlate == null || cachedStylePlateSize != styleRect.Size ||
            cachedStyleSurface != surfaceColor.ToArgb() || cachedStyleBorder != borderColor.ToArgb())
        {
            cachedStylePlate?.Dispose();
            cachedStylePlateSize = styleRect.Size;
            cachedStyleSurface = surfaceColor.ToArgb();
            cachedStyleBorder = borderColor.ToArgb();
            cachedStylePadX = padX;
            cachedStylePadTop = padTop;
            cachedStylePlate = new Bitmap(styleRect.Width + padX * 2, styleRect.Height + padTop + padBottom, PixelFormat.Format32bppPArgb);
            using var pg = Graphics.FromImage(cachedStylePlate);
            pg.SmoothingMode = SmoothingMode.AntiAlias;
            var localRect = new Rectangle(padX, padTop, styleRect.Width, styleRect.Height);
            DrawSoftShadow(pg, localRect, 9f * s, s);
            using var bgPath = NativeVectorPath.CreateRoundedRect(localRect, 9f * s);
            workBrush.Color = surfaceColor;
            workPen.Color = borderColor;
            workPen.Width = Math.Max(1f, s);
            pg.FillPath(workBrush, bgPath);
            pg.DrawPath(workPen, bgPath);
        }
        g.DrawImageUnscaled(cachedStylePlate, styleRect.X - cachedStylePadX, styleRect.Y - cachedStylePadTop);

        // 圆形色点
        float dotDiameter = 16f * s;
        foreach (var slot in colorSlots)
        {
            var c = PaletteColors[slot.Id].Color;
            bool active = c.ToArgb() == activeColor.ToArgb();
            float cx = slot.Bounds.X + slot.Bounds.Width / 2f;
            float cy = slot.Bounds.Y + slot.Bounds.Height / 2f;
            float r = dotDiameter / 2f;
            workBrush.Color = c;
            g.FillEllipse(workBrush, cx - r, cy - r, dotDiameter, dotDiameter);

            if (active)
            {
                float ringR = r + 2.2f * s;
                workPen.Color = Color.FromArgb(0x3B, 0x82, 0xF6);
                workPen.Width = 1.8f * s;
                g.DrawEllipse(workPen, cx - ringR, cy - ringR, ringR * 2f, ringR * 2f);
            }
            else if (slot.Id == 5 || (dark && slot.Id == 4))
            {
                workPen.Color = dark ? Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x40, 0x64, 0x74, 0x8B);
                workPen.Width = Math.Max(1f, s);
                g.DrawEllipse(workPen, cx - r, cy - r, dotDiameter, dotDiameter);
            }
        }

        if (colorSlots.Count > 0 && thickSlots.Count > 0)
        {
            int sepX = (colorSlots[^1].Bounds.Right + thickSlots[0].Bounds.Left) / 2;
            int sepH = (int)Math.Round(16 * s);
            workBrush.Color = dark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x0F, 0x17, 0x2A);
            g.FillRectangle(workBrush, sepX, styleRect.Y + (styleRect.Height - sepH) / 2, Math.Max(1, (int)Math.Round(s)), sepH);
        }

        // 圆形粗细点（5 / 8 / 11 DIP）
        var hoverBg = dark ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x0F, 0x17, 0x2A);
        var selectedBg = dark ? Color.FromArgb(0x3D, 0x3B, 0x82, 0xF6) : Color.FromArgb(0x24, 0x3B, 0x82, 0xF6);
        var dotDefault = dark ? Color.FromArgb(0xCB, 0xD5, 0xE1) : Color.FromArgb(0x47, 0x55, 0x69);
        var dotActive = dark ? Color.FromArgb(0x60, 0xA5, 0xFA) : Color.FromArgb(0x25, 0x63, 0xEB);
        for (int i = 0; i < thickSlots.Count; i++)
        {
            var slot = thickSlots[i];
            bool active = slot.Id == activeThickness;
            if (active || hoveredThick == slot.Id)
            {
                using var path = NativeVectorPath.CreateRoundedRect(slot.Bounds, 6f * s);
                workBrush.Color = active ? selectedBg : hoverBg;
                g.FillPath(workBrush, path);
            }
            float d = (i == 0 ? 5f : i == 1 ? 8f : 11f) * s;
            float cx = slot.Bounds.X + slot.Bounds.Width / 2f;
            float cy = slot.Bounds.Y + slot.Bounds.Height / 2f;
            workBrush.Color = active ? dotActive : dotDefault;
            g.FillEllipse(workBrush, cx - d / 2f, cy - d / 2f, d, d);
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
        if (cachedHintPlate == null || cachedHintSize != cardRect.Size || Math.Abs(cachedHintScale - dipScale) > 0.001)
        {
            cachedHintPlate?.Dispose();
            cachedHintSize = cardRect.Size;
            cachedHintScale = dipScale;
            cachedHintPlate = new Bitmap(cardRect.Width, cardRect.Height, PixelFormat.Format32bppPArgb);
            using var pg = Graphics.FromImage(cachedHintPlate);
            pg.SmoothingMode = SmoothingMode.AntiAlias;
            pg.TextRenderingHint = TextRenderingHint.AntiAlias;

            var localRect = new Rectangle(0, 0, cardRect.Width - 1, cardRect.Height - 1);
            using (var bgPath = NativeVectorPath.CreateRoundedRect(localRect, 8f * s))
            {
                workBrush.Color = Color.FromArgb(0xDB, 0x1E, 0x20, 0x24);
                workPen.Color = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
                workPen.Width = Math.Max(1f, s);
                pg.FillPath(workBrush, bgPath);
                pg.DrawPath(workPen, bgPath);
            }

            int padX = (int)Math.Round(14 * s);
            int padY = (int)Math.Round(12 * s);
            int keyColRight = padX + (int)Math.Round(96 * s);
            int descX = keyColRight + (int)Math.Round(10 * s);
            int rowH = (int)Math.Round(25 * s);
            int keyPadX = (int)Math.Round(6 * s);
            int keyPadY = (int)Math.Round(2 * s);

            using var keyBg = new SolidBrush(Color.White);
            using var keyInk = new SolidBrush(Color.FromArgb(0x1E, 0x20, 0x24));
            using var textInk = new SolidBrush(Color.FromArgb(0xE2, 0xE8, 0xF0));
            using var mutedInk = new SolidBrush(Color.FromArgb(0x94, 0xA3, 0xB8));
            using var fmtLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

            for (int i = 0; i < HintRows.Length; i++)
            {
                var (key, desc) = HintRows[i];
                int y = padY + i * rowH;
                var keySize = pg.MeasureString(key, Font11Semi);
                int kw = (int)Math.Ceiling(keySize.Width) + keyPadX * 2;
                int kh = (int)Math.Ceiling(keySize.Height) + keyPadY * 2;
                var keyRect = new Rectangle(keyColRight - kw, y, kw, kh);
                using (var kp = NativeVectorPath.CreateRoundedRect(keyRect, 4f * s))
                    pg.FillPath(keyBg, kp);
                pg.DrawString(key, Font11Semi, keyInk, keyRect, fmtCenter);
                pg.DrawString(desc, Font12, i == HintRows.Length - 1 ? mutedInk : textInk,
                    new RectangleF(descX, y, cardRect.Width - descX - padX, kh), fmtLeft);
            }
        }
        g.DrawImageUnscaled(cachedHintPlate, cardRect.X, cardRect.Y);
    }

    internal Size MeasureSizeBadge(Graphics g, string text, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var sz = g.MeasureString(text, Font12Badge, PointF.Empty, fmtCenterTypo);
        return new Size((int)Math.Ceiling(sz.Width) + (int)Math.Round(20 * s),
            (int)Math.Ceiling(sz.Height) + (int)Math.Round(10 * s));
    }

    internal void DrawSizeBadge(Graphics g, Rectangle badgeRect, string text, double dipScale)
    {
        float s = (float)(1.0 / dipScale);
        EnsureFonts(s);
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using (var path = NativeVectorPath.CreateRoundedRect(badgeRect, 8f * s))
        {
            workBrush.Color = Color.FromArgb(0xCC, 0x24, 0x26, 0x2A);
            workPen.Color = Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF);
            workPen.Width = Math.Max(1f, s);
            g.FillPath(workBrush, path);
            g.DrawPath(workPen, path);
        }
        g.DrawString(text, Font12Badge, Brushes.White,
            new RectangleF(badgeRect.X, badgeRect.Y + 0.5f * s, badgeRect.Width, badgeRect.Height), fmtCenterTypo);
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
            cachedMagPlate = new Bitmap(magRect.Width, magRect.Height, PixelFormat.Format32bppPArgb);
            using var pg = Graphics.FromImage(cachedMagPlate);
            pg.SmoothingMode = SmoothingMode.AntiAlias;
            pg.TextRenderingHint = TextRenderingHint.AntiAlias;
            var localRect = new Rectangle(0, 0, magRect.Width - 1, magRect.Height - 1);
            using var bgPath = NativeVectorPath.CreateRoundedRect(localRect, 8f * s);
            workBrush.Color = Color.FromArgb(0xDB, 0x1E, 0x20, 0x24);
            workPen.Color = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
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
        workBrush.Color = Color.FromArgb(0x88, 0x3B, 0x82, 0xF6);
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
