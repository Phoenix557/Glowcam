using System.Drawing.Drawing2D;

namespace Glowcam.UI;

/// <summary>The Glowcam mark (phone outline + lens), drawn at runtime for the window and tray.</summary>
public static class AppIcon
{
    public static Icon Create(int size = 64)
    {
        using var bmp = Draw(size);
        return Icon.FromHandle(bmp.GetHicon());
    }

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        float s = size / 32f;
        var green = Color.FromArgb(0x4A, 0xDE, 0x80);
        using var body = RoundedRect(new RectangleF(7 * s, 2 * s, 18 * s, 28 * s), 4 * s);
        using var fill = new SolidBrush(Color.FromArgb(0x16, 0x1A, 0x20));
        using var pen = new Pen(green, Math.Max(1.5f, 2 * s));
        using var dot = new SolidBrush(green);
        g.FillPath(fill, body);
        g.DrawPath(pen, body);
        g.DrawEllipse(pen, 11 * s, 8 * s, 10 * s, 10 * s);
        g.FillEllipse(dot, 14.2f * s, 11.2f * s, 3.6f * s, 3.6f * s);
        return bmp;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
