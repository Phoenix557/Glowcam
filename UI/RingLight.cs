using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Glowcam.UI;

/// <summary>The ring's live state (persisted via AppSettings.Ring by MainForm).</summary>
public sealed record RingSettings
{
    /// <summary>"off", "white" or "warm".</summary>
    public string Mode { get; init; } = "off";
    /// <summary>Last colour used, so toggling on brings it back.</summary>
    public string Color { get; init; } = "white";
    /// <summary>Brightness, 10–100 %.</summary>
    public int Level { get; init; } = 100;
    /// <summary>Ring thickness as % of the window's shorter side, 2–25.</summary>
    public int Size { get; init; } = 8;

    public RingSettings Normalized() => this with
    {
        Mode = Mode is "white" or "warm" ? Mode : "off",
        Color = Color is "warm" ? "warm" : "white",
        Level = Math.Clamp(Level, 10, 100),
        Size = Math.Clamp(Size, 2, 25),
    };
}

/// <summary>
/// A ring light around the Glowcam window: a white or warm glow that
/// spreads out from the window's edges and lights your face at night.
///
/// It's a separate click-through, per-pixel-alpha window owned by the main
/// window, so it moves with it and stays just above it in the window stack
/// (not above everything). When the app is maximised there's no room
/// outside, so the glow is drawn just inside the window's edges instead.
/// </summary>
public sealed class RingLight : IDisposable
{
    /// <summary>RGB at full brightness. Warm ≈ 3000 K (household bulb); white = neutral.</summary>
    private static readonly Dictionary<string, (int R, int G, int B)> Colors = new()
    {
        ["white"] = (255, 255, 255),
        ["warm"] = (255, 197, 143),
    };

    private readonly Form _owner;
    private RingWindow? _window;
    private Rectangle _appBounds;
    private bool _appMaximized;

    public RingSettings Settings { get; private set; }

    public RingLight(Form owner, RingSettings initial)
    {
        _owner = owner;
        Settings = initial.Normalized();
    }

    /// <summary>New settings from the page or the tray.</summary>
    public void Apply(RingSettings settings)
    {
        var s = settings.Normalized();
        if (s.Mode != "off") s = s with { Color = s.Mode };
        Settings = s;
        Update();
    }

    /// <summary>The app window moved, resized or hid (empty bounds = hidden in the tray).</summary>
    public void Follow(Rectangle appBounds, bool maximized)
    {
        _appBounds = appBounds;
        _appMaximized = maximized;
        Update();
    }

    private void Update()
    {
        var s = Settings;
        if (s.Mode == "off" || _appBounds.IsEmpty)
        {
            _window?.Hide();
            return;
        }
        _window ??= new RingWindow(_owner);
        var (r, g, b) = Colors[s.Mode];
        double k = s.Level / 100.0;
        var color = Color.FromArgb((int)(r * k), (int)(g * k), (int)(b * k));
        int thickness = Math.Clamp(Math.Min(_appBounds.Width, _appBounds.Height) * s.Size / 100, 6, 400);
        _window.Show(_appBounds, _appMaximized, color, thickness);
    }


    public void Dispose() => _window?.Dispose();

    // ─── The overlay window ─────────────────────────────────────────────────

    private sealed class RingWindow : Form
    {
        private const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x8000000;

        /// <summary>What the current bitmap was drawn for; moving alone needs no redraw.</summary>
        private (Size Size, bool Inside, Color Color, int Thickness) _drawn;
        private Bitmap? _bitmap;

        public RingWindow(Form owner)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Glowcam ring light";
            Owner = owner; // stays directly above the app and minimises with it
        }

        // Layered (per-pixel alpha), click-through, never focused, not in Alt+Tab.
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        /// <param name="app">The app window's bounds.</param>
        /// <param name="inside">Draw within the app's edges (maximised) instead of around them.</param>
        public void Show(Rectangle app, bool inside, Color color, int thickness)
        {
            var bounds = inside ? app : Rectangle.Inflate(app, thickness, thickness);
            var key = (bounds.Size, inside, color, thickness);
            if (_bitmap is null || key != _drawn || !Visible)
            {
                if (_bitmap is null || key != _drawn)
                {
                    _bitmap?.Dispose();
                    _bitmap = Draw(bounds.Size, inside, color, thickness);
                    _drawn = key;
                }
                if (!Visible) Show();
                Push(_bitmap, bounds.Location);
            }
            else
            {
                // Same picture, new place (the app is being dragged): just move.
                const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
                SetWindowPos(Handle, IntPtr.Zero, bounds.X, bounds.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        /// <summary>
        /// The glow is brightest against the app's edge and eases out to
        /// nothing: outward when around the window, inward when inside it.
        /// </summary>
        private static Bitmap Draw(Size size, bool inside, Color color, int thickness)
        {
            var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            int solid = (int)(thickness * 0.35); // fully lit band hugging the app
            const float appRadius = 8;            // Windows 11 window corners

            for (int i = thickness - 1; i >= 0; i--)
            {
                // i = distance from the app's edge (0 = touching it).
                float t = i < solid ? 0 : (i - solid + 1f) / (thickness - solid + 1f);
                int alpha = (int)(255 * Math.Pow(1 - t, 2));
                if (alpha <= 0) continue;

                // Around: rings grow outward from the app's edge (which sits at
                // `thickness` from the bitmap's border). Inside: they shrink inward.
                float inset = inside ? i : thickness - i;
                var rect = new RectangleF(inset, inset, size.Width - 2 * inset, size.Height - 2 * inset);
                if (rect.Width <= 2 || rect.Height <= 2) continue;
                float radius = inside ? Math.Max(2, appRadius - i / 4f) : appRadius + i;
                using var pen = new Pen(Color.FromArgb(alpha, color), 1.6f);
                using var path = RoundedRect(rect, radius);
                g.DrawPath(pen, path);
            }
            return bmp;
        }

        private static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _bitmap?.Dispose();
            base.Dispose(disposing);
        }

        // ── UpdateLayeredWindow: per-pixel alpha ────────────────────────────

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int Cx, Cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION { public byte Op, Flags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);

        private void Push(Bitmap bmp, Point location)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            // GetHbitmap with a transparent background yields the premultiplied
            // 32-bit DIB that UpdateLayeredWindow's ULW_ALPHA expects.
            IntPtr hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = SelectObject(memDc, hBitmap);
            try
            {
                var size = new SIZE { Cx = bmp.Width, Cy = bmp.Height };
                var src = new POINT();
                var dst = new POINT { X = location.X, Y = location.Y };
                var blend = new BLENDFUNCTION { Op = 0 /* AC_SRC_OVER */, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
            }
            finally
            {
                SelectObject(memDc, old);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }
}
