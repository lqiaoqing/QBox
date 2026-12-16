using System;
using System.Drawing;

namespace QBox.Desktop.Capture;

/// <summary>
/// 纯计算布局器：统一计算原生截图各浮层组件在虚拟桌面/显示器可视区内的物理像素坐标，
/// 支持任意 DPI、多屏错位与负坐标，便于画布渲染与自动化布局校验。
/// </summary>
internal static class NativeOverlayLayout
{
    internal static int ScaleDip(int dip, double dipScale) => Math.Max(1, (int)Math.Round(dip / dipScale));
    internal static float ScaleDipF(float dip, double dipScale) => (float)(dip / dipScale);

    internal static Rectangle ComputeActionBarRect(Rectangle selection, Rectangle viewport, Size barSize, double dipScale)
    {
        int margin = ScaleDip(8, dipScale);
        int gap = ScaleDip(8, dipScale);
        int x = Math.Clamp(selection.Right - barSize.Width, viewport.Left + margin,
            Math.Max(viewport.Left + margin, viewport.Right - barSize.Width - margin));
        int below = selection.Bottom + gap;
        int above = selection.Top - barSize.Height - gap;
        int y = below + barSize.Height <= viewport.Bottom - margin
            ? below
            : (above >= viewport.Top + margin ? above : Math.Max(viewport.Top + margin, selection.Bottom - barSize.Height - gap));
        return new Rectangle(x, y, barSize.Width, barSize.Height);
    }

    internal static Rectangle ComputeStyleBarRect(Rectangle actionBar, Rectangle viewport, Size styleSize, double dipScale)
    {
        int margin = ScaleDip(8, dipScale);
        int gap = ScaleDip(6, dipScale);
        int below = actionBar.Bottom + gap;
        int y = below + styleSize.Height <= viewport.Bottom - margin
            ? below
            : actionBar.Top - styleSize.Height - gap;
        int x = Math.Clamp(actionBar.Left, viewport.Left + margin,
            Math.Max(viewport.Left + margin, viewport.Right - styleSize.Width - margin));
        return new Rectangle(x, y, styleSize.Width, styleSize.Height);
    }

    internal static Rectangle ComputeLeftSideBarRect(Rectangle selection, Rectangle viewport, Size sideSize, double dipScale)
    {
        int gap = ScaleDip(10, dipScale);
        int edgeMargin = ScaleDip(6, dipScale);
        int topMargin = ScaleDip(8, dipScale);
        int topOffset = ScaleDip(4, dipScale);
        int x = selection.Left - sideSize.Width - gap >= viewport.Left + edgeMargin
            ? selection.Left - sideSize.Width - gap
            : Math.Min(viewport.Right - sideSize.Width - edgeMargin, selection.Left + gap);
        int y = Math.Clamp(selection.Top + topOffset, viewport.Top + topMargin,
            Math.Max(viewport.Top + topMargin, viewport.Bottom - sideSize.Height - topMargin));
        return new Rectangle(x, y, sideSize.Width, sideSize.Height);
    }

    internal static Rectangle ComputeSizeBadgeRect(Rectangle selection, Rectangle viewport, Size badgeSize, double dipScale)
    {
        int margin = ScaleDip(4, dipScale);
        int gap = ScaleDip(6, dipScale);
        int y = selection.Top - badgeSize.Height - gap;
        if (y < viewport.Top + margin) y = selection.Top + gap;
        int x = Math.Clamp(selection.Left, viewport.Left + margin,
            Math.Max(viewport.Left + margin, viewport.Right - badgeSize.Width - margin));
        return new Rectangle(x, y, badgeSize.Width, badgeSize.Height);
    }

    internal static Rectangle ComputeMagnifierRect(Point cursor, Rectangle viewport, Rectangle? sizeBadge, Size magSize, double dipScale)
    {
        int offsetX = ScaleDip(20, dipScale);
        int offsetY = ScaleDip(22, dipScale);
        int flipY = ScaleDip(20, dipScale);
        int margin = ScaleDip(4, dipScale);

        int x = cursor.X + offsetX + magSize.Width <= viewport.Right ? cursor.X + offsetX : cursor.X - magSize.Width - offsetX;
        int y = cursor.Y + offsetY + magSize.Height <= viewport.Bottom ? cursor.Y + offsetY : cursor.Y - magSize.Height - flipY;

        if (sizeBadge is { IsEmpty: false } badge)
        {
            var badgeInflated = Rectangle.Inflate(badge, margin, margin);
            var magRect = new Rectangle(x, y, magSize.Width, magSize.Height);
            if (badgeInflated.IntersectsWith(magRect))
            {
                int gapY = ScaleDip(6, dipScale);
                int gapX = ScaleDip(8, dipScale);
                if (badgeInflated.Bottom + gapY + magSize.Height <= viewport.Bottom)
                    y = badgeInflated.Bottom + gapY;
                else if (badgeInflated.Right + gapX + magSize.Width <= viewport.Right)
                    x = badgeInflated.Right + gapX;
                else if (badgeInflated.Left - gapX - magSize.Width >= viewport.Left + margin)
                    x = badgeInflated.Left - gapX - magSize.Width;
                else if (badgeInflated.Top - gapY - magSize.Height >= viewport.Top + margin)
                    y = badgeInflated.Top - gapY - magSize.Height;
            }
        }

        x = Math.Max(viewport.Left + margin, x);
        y = Math.Max(viewport.Top + margin, y);
        return new Rectangle(x, y, magSize.Width, magSize.Height);
    }

    internal static Rectangle ComputeOcrPanelRect(Rectangle selection, Rectangle actionBar, Rectangle viewport, Size panelSize, double dipScale)
    {
        int gap = ScaleDip(10, dipScale);
        int edgeMargin = ScaleDip(6, dipScale);
        int margin = ScaleDip(8, dipScale);

        bool fitsRight = selection.Right + gap + panelSize.Width <= viewport.Right - edgeMargin;
        int x = fitsRight
            ? selection.Right + gap
            : Math.Clamp(selection.Right - panelSize.Width, viewport.Left + margin,
                Math.Max(viewport.Left + margin, viewport.Right - panelSize.Width - margin));
        int y = fitsRight
            ? Math.Clamp(selection.Top, viewport.Top + margin, Math.Max(viewport.Top + margin, viewport.Bottom - panelSize.Height - margin))
            : Math.Clamp(actionBar.Bottom + margin, viewport.Top + margin, Math.Max(viewport.Top + margin, viewport.Bottom - panelSize.Height - margin));
        return new Rectangle(x, y, panelSize.Width, panelSize.Height);
    }
}
