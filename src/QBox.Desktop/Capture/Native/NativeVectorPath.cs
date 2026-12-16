using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;

namespace QBox.Desktop.Capture;

/// <summary>
/// 将原版 XAML Path Mini-Language 矢量图标解析为可复用的 GDI+ GraphicsPath，
/// 用于在原生画布上按任意 DPI 高精度绘制与原版一致的图标。
/// </summary>
internal static class NativeVectorPath
{
    internal static GraphicsPath Parse(string data)
    {
        var path = new GraphicsPath();
        var tokens = Tokenize(data);
        int i = 0;
        float cx = 0, cy = 0, sx = 0, sy = 0;
        char cmd = '\0';

        float NextFloat() => float.Parse(tokens[i++], CultureInfo.InvariantCulture);

        while (i < tokens.Count)
        {
            var tok = tokens[i];
            if (tok.Length == 1 && char.IsLetter(tok[0]))
            {
                cmd = tok[0];
                i++;
                if (cmd is 'Z' or 'z')
                {
                    path.CloseFigure();
                    cx = sx;
                    cy = sy;
                    continue;
                }
            }

            switch (cmd)
            {
                case 'M':
                    path.StartFigure();
                    cx = sx = NextFloat();
                    cy = sy = NextFloat();
                    cmd = 'L';
                    break;
                case 'L':
                    {
                        float nx = NextFloat(), ny = NextFloat();
                        path.AddLine(cx, cy, nx, ny);
                        cx = nx; cy = ny;
                        break;
                    }
                case 'H':
                    {
                        float nx = NextFloat();
                        path.AddLine(cx, cy, nx, cy);
                        cx = nx;
                        break;
                    }
                case 'V':
                    {
                        float ny = NextFloat();
                        path.AddLine(cx, cy, cx, ny);
                        cy = ny;
                        break;
                    }
                case 'A':
                    {
                        float rx = NextFloat(), ry = NextFloat();
                        float angle = NextFloat();
                        bool largeArc = NextFloat() != 0;
                        bool sweep = NextFloat() != 0;
                        float nx = NextFloat(), ny = NextFloat();
                        AddSvgArc(path, cx, cy, rx, ry, angle, largeArc, sweep, nx, ny);
                        cx = nx; cy = ny;
                        break;
                    }
                default:
                    throw new NotSupportedException($"Unsupported SVG path command: {cmd}");
            }
        }
        return path;
    }

    internal static GraphicsPath CreateRoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static List<string> Tokenize(string s)
    {
        var list = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c) || c == ',') { i++; continue; }
            if (char.IsLetter(c)) { list.Add(c.ToString()); i++; continue; }
            int start = i;
            if (c is '-' or '+') i++;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
            list.Add(s[start..i]);
        }
        return list;
    }

    private static void AddSvgArc(GraphicsPath path, float x0, float y0, float rx, float ry,
        float angleDeg, bool largeArc, bool sweep, float x, float y)
    {
        if (Math.Abs(x0 - x) < 1e-4f && Math.Abs(y0 - y) < 1e-4f) return;
        rx = Math.Abs(rx);
        ry = Math.Abs(ry);
        if (rx < 1e-4f || ry < 1e-4f) { path.AddLine(x0, y0, x, y); return; }

        double phi = angleDeg * Math.PI / 180.0;
        double cosPhi = Math.Cos(phi), sinPhi = Math.Sin(phi);
        double dx2 = (x0 - x) / 2.0, dy2 = (y0 - y) / 2.0;
        double x1p = cosPhi * dx2 + sinPhi * dy2;
        double y1p = -sinPhi * dx2 + cosPhi * dy2;

        double rx2 = rx * rx, ry2 = ry * ry;
        double x1p2 = x1p * x1p, y1p2 = y1p * y1p;
        double lambda = x1p2 / rx2 + y1p2 / ry2;
        if (lambda > 1.0)
        {
            double s = Math.Sqrt(lambda);
            rx *= (float)s; ry *= (float)s;
            rx2 = rx * rx; ry2 = ry * ry;
        }

        double sign = largeArc == sweep ? -1.0 : 1.0;
        double num = Math.Max(0.0, rx2 * ry2 - rx2 * y1p2 - ry2 * x1p2);
        double den = rx2 * y1p2 + ry2 * x1p2;
        double factor = den < 1e-9 ? 0.0 : sign * Math.Sqrt(num / den);
        double cxp = factor * (rx * y1p / ry);
        double cyp = factor * -(ry * x1p / rx);

        double cx = cosPhi * cxp - sinPhi * cyp + (x0 + x) / 2.0;
        double cy = sinPhi * cxp + cosPhi * cyp + (y0 + y) / 2.0;

        static double VecAngle(double ux, double uy, double vx, double vy)
        {
            double dot = ux * vx + uy * vy;
            double len = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
            double a = Math.Acos(Math.Clamp(dot / Math.Max(1e-9, len), -1.0, 1.0));
            return (ux * vy - uy * vx) < 0 ? -a : a;
        }

        double theta1 = VecAngle(1, 0, (x1p - cxp) / rx, (y1p - cyp) / ry);
        double dTheta = VecAngle((x1p - cxp) / rx, (y1p - cyp) / ry, (-x1p - cxp) / rx, (-y1p - cyp) / ry);
        if (!sweep && dTheta > 0) dTheta -= 2 * Math.PI;
        if (sweep && dTheta < 0) dTheta += 2 * Math.PI;

        int segs = Math.Max(1, (int)Math.Ceiling(Math.Abs(dTheta) / (Math.PI / 12.0)));
        double delta = dTheta / segs;
        var pts = new PointF[segs + 1];
        for (int k = 0; k <= segs; k++)
        {
            double t = theta1 + k * delta;
            double px = rx * Math.Cos(t), py = ry * Math.Sin(t);
            pts[k] = new PointF((float)(cosPhi * px - sinPhi * py + cx), (float)(sinPhi * px + cosPhi * py + cy));
        }
        pts[0] = new PointF(x0, y0);
        pts[^1] = new PointF(x, y);
        path.AddLines(pts);
    }
}
