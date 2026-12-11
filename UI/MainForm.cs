using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Glowcam.Camera;
using Glowcam.Server;

namespace Glowcam.UI;

/// <summary>
/// The Glowcam window: the viewer page in WebView2 (preview, controls, QR
/// code) plus the tray icon. The page also renders frames for the camera:
///
///   page  ──writes RGBA──▶ WebView2 shared buffer ──"frame" message──▶ this form
///   form  ──copies──▶ CameraFrameWriter (shared memory) ──▶ the Glowcam camera
///
/// Closing the window only hides it; the camera keeps working from the tray.
/// </summary>
public sealed class MainForm : Form
{
    private const int FrameBufferBytes = 1920 * 1080 * 4;

    private readonly AppConfig _config;
    private readonly WebServer _server;
    private readonly VirtualCamera _camera;
    private readonly CameraFrameWriter _writer = new();
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 250 };
    private readonly RingLight _ring;
    private ToolStripMenuItem? _ringMenu;

    private CoreWebView2SharedBuffer? _frameBuffer;
    private string _lastStatusJson = "";
    private bool _exiting;
    private bool _hiddenToTray;
    private bool _trayHintShown;
    private Rectangle _restoreBounds;
    private long _framesSent;

    private AppSettings _settings = AppSettings.Load();
    /// <summary>Windows started us (Run key): open quietly in the tray if the user wants.</summary>
    private readonly bool _autostarted;
    /// <summary>Startup preferences (beauty filters) are handed to the page only once per run.</summary>
    private bool _startupPrefsSent;

    public MainForm(AppConfig config, WebServer server, VirtualCamera camera, bool autostarted = false)
    {
        _config = config;
        _autostarted = autostarted;
        _server = server;
        _camera = camera;

        Text = "Glowcam";
        Icon = AppIcon.Create();
        ClientSize = new Size(1120, 680);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0x16, 0x1A, 0x20); // = the page's title bar, shown while loading
        Controls.Add(_web);
        if (autostarted && _settings.StartInTray)
        {
            // Going straight to the tray: open invisible and off-screen (a
            // centred start position would park the invisible window over
            // your desktop), and remember a centred spot for "Open Glowcam".
            Opacity = 0;
            ShowInTaskbar = false;
            var area = Screen.PrimaryScreen!.WorkingArea;
            _restoreBounds = new Rectangle(
                area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2, Width, Height);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
        }

        var ring = _settings.Ring;
        _ring = new RingLight(this, new RingSettings
        {
            Mode = ring.OnAtStartup ? ring.Color : "off",
            Color = ring.Color,
            Level = ring.Level,
            Size = ring.Size,
        });
        _tray = new NotifyIcon { Icon = Icon, Text = "Glowcam", Visible = true, ContextMenuStrip = BuildTrayMenu() };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };

        _statusTimer.Tick += (_, _) => PushStatus();
        _server.Hub.StateChanged += () => BeginInvokeSafe(UpdateTrayText);
    }

    // ─── Startup ────────────────────────────────────────────────────────────

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        UseDarkTitleBar();
        try
        {
            // Keep rendering while the window is hidden in the tray: the
            // camera still needs frames then.
            var args = "--autoplay-policy=no-user-gesture-required " +
                       "--disable-background-timer-throttling --disable-renderer-backgrounding " +
                       "--disable-backgrounding-occluded-windows " +
                       "--disable-features=CalculateNativeWinOcclusion,BackgroundVideoTrackOptimization";
            // Developer aid: GLOWCAM_DEVTOOLS_PORT=9333 exposes the page to Chrome DevTools.
            if (int.TryParse(Environment.GetEnvironmentVariable("GLOWCAM_DEVTOOLS_PORT"), out var devPort) && devPort is > 1024 and < 65536)
                args += $" --remote-debugging-port={devPort}";
            var options = new CoreWebView2EnvironmentOptions(args);
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppConfig.DataDirectory, "WebView2"), options);
            await _web.EnsureCoreWebView2Async(env);

            var core = _web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.WebMessageReceived += OnWebMessage;
            // The window only ever shows the app viewer: anything else on our
            // server goes back to it, outside links open in the real browser.
            core.NavigationStarting += (_, args) =>
            {
                if (IsAppViewer(args.Uri)) return;
                args.Cancel = true;
                if (!IsOurServer(args.Uri)) OpenInBrowser(args.Uri);
                else BeginInvokeSafe(() => _web.CoreWebView2?.Navigate(AppViewerUrl));
            };
            // Links like the README open in the real browser, not in the app.
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                OpenInBrowser(args.Uri);
            };

            _frameBuffer = env.CreateSharedBuffer(FrameBufferBytes);
            core.Navigate(AppViewerUrl);
            _statusTimer.Start();
            if (_autostarted && _settings.StartInTray) HideToTray(quiet: true);
            else FollowRing(); // ring may be on at startup
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(this, "Glowcam needs the Microsoft Edge WebView2 Runtime.\n\nInstall it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and start Glowcam again.",
                "Glowcam", MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitApp();
        }
        UpdateTrayText();
    }

    // ─── Page ⇄ app messages ────────────────────────────────────────────────

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeProp)) return;

        switch (typeProp.GetString())
        {
            case "ready":
                // Page (re)loaded: hand it the frame buffer and current status.
                if (_frameBuffer is not null)
                {
                    _web.CoreWebView2.PostSharedBufferToScript(_frameBuffer, CoreWebView2SharedBufferAccess.ReadWrite,
                        JsonSerializer.Serialize(new { type = "frame-buffer", capacity = FrameBufferBytes }));
                }
                _lastStatusJson = "";
                PushStatus();
                PushWindowState();
                PushRingState();
                PushSettings();
                break;

            case "settings":
                if (root.TryGetProperty("patch", out var patch)) ApplySettingsPatch(patch);
                break;

            case "beauty-values":
                // The beauty menu changed: remember the levels for next time
                // (but not an all-zero "Reset", which just switches them off).
                var b = ReadBeauty(root, _settings.Beauty);
                if (b.Smooth + b.Bright + b.Teeth > 0) SaveSettings(_settings with { Beauty = b });
                break;

            case "ring":
                ApplyRing(new RingSettings
                {
                    Mode = root.TryGetProperty("mode", out var m) ? m.GetString() ?? "off" : _ring.Settings.Mode,
                    Color = _ring.Settings.Color,
                    Level = root.TryGetProperty("level", out var l) && l.TryGetInt32(out var lv) ? lv : _ring.Settings.Level,
                    Size = root.TryGetProperty("size", out var z) && z.TryGetInt32(out var zv) ? zv : _ring.Settings.Size,
                });
                break;

            case "window":
                if (root.TryGetProperty("action", out var action)) HandleWindowAction(action.GetString());
                break;

            case "frame":
                CopyFrameToCamera(root);
                // Let the page render the next one.
                _web.CoreWebView2.PostWebMessageAsJson("{\"type\":\"ack\"}");
                break;

            case "open":
                if (root.TryGetProperty("url", out var url)) OpenInBrowser(url.GetString());
                break;
        }
    }

    private unsafe void CopyFrameToCamera(JsonElement message)
    {
        if (_frameBuffer is null) return;
        int width = message.GetProperty("width").GetInt32();
        int height = message.GetProperty("height").GetInt32();
        if ((long)width * height * 4 > FrameBufferBytes) return;
        if (_writer.Write((byte*)_frameBuffer.Buffer, width, height)) _framesSent++;
    }

    /// <summary>Tell the page whether an app is using the camera (and at what size).</summary>
    private void PushStatus()
    {
        if (_web.CoreWebView2 is null) return;
        var demand = _writer.ReadDemand();
        var json = JsonSerializer.Serialize(new
        {
            type = "camera",
            status = _camera.Status.ToString(),
            error = _camera.Error,
            active = demand.Active,
            width = demand.Width,
            height = demand.Height,
        });
        if (json == _lastStatusJson) return;
        _lastStatusJson = json;
        _web.CoreWebView2.PostWebMessageAsJson(json);
        UpdateTrayText();
    }

    // ─── Tray ───────────────────────────────────────────────────────────────

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Glowcam", null, (_, _) => ShowFromTray());
        menu.Items.Add("Settings…", null, (_, _) =>
        {
            ShowFromTray();
            _web.CoreWebView2?.PostWebMessageAsJson("{\"type\":\"open-settings\"}");
        });
        menu.Items.Add("Copy phone link", null, (_, _) =>
        {
            Clipboard.SetText(_config.PhoneUrl);
            _tray.ShowBalloonTip(2000, "Glowcam", "Phone link copied. Open it on your phone.", ToolTipIcon.Info);
        });
        _ringMenu = new ToolStripMenuItem("Ring light");
        foreach (var (label, mode) in new[] { ("Off", "off"), ("White", "white"), ("Warm", "warm") })
        {
            _ringMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => ApplyRing(_ring.Settings with { Mode = mode }))
            {
                Tag = mode,
                Checked = mode == "off",
            });
        }
        menu.Items.Add(_ringMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Glowcam", null, (_, _) => ExitApp());
        return menu;
    }

    private void UpdateTrayText()
    {
        var (cameras, _) = _server.Hub.Counts;
        var phone = cameras > 0 ? "phone connected" : "no phone";
        var cam = _camera.Status switch
        {
            CameraStatus.Running => _writer.ReadDemand().Active ? "camera in use" : "camera ready",
            CameraStatus.NotInstalled => "camera not installed",
            _ => "camera error",
        };
        var text = $"Glowcam: {phone}, {cam}";
        _tray.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon limit
    }

    /// <summary>
    /// "Hide" without really hiding: a hidden or minimised window makes
    /// WebView2 pause video and throttle timers, which would freeze the
    /// camera. So the window goes transparent, off-screen and out of the taskbar.
    /// </summary>
    /// <param name="quiet">No "still running" balloon (e.g. started with Windows).</param>
    private void HideToTray(bool quiet = false)
    {
        if (_hiddenToTray) return;
        _hiddenToTray = true;
        if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
        if (Location.X > -30000) _restoreBounds = Bounds; // not when we start off-screen
        ShowInTaskbar = false;
        Opacity = 0;
        Location = new Point(-32000, -32000);
        FollowRing(); // the ring hides with the window
        if (!_trayHintShown && !quiet)
        {
            _trayHintShown = true;
            _tray.ShowBalloonTip(3000, "Glowcam is still running",
                "Your Glowcam camera keeps working. Click the tray icon to open it, or right-click → Quit.", ToolTipIcon.Info);
        }
    }

    public void ShowFromTray()
    {
        if (_hiddenToTray)
        {
            _hiddenToTray = false;
            Bounds = _restoreBounds;
            ShowInTaskbar = true;
            Opacity = 1;
        }
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // After maximise ↔ restore, recompute the frame once more with the
        // settled state so no part of the Windows caption can reappear.
        bool max = IsMaximized;
        if (max != _lastMaximized && IsHandleCreated)
        {
            _lastMaximized = max;
            BeginInvokeSafe(RefreshFrame);
        }
        PushWindowState();
        FollowRing();
        // Minimise = go to the tray (see HideToTray for why).
        if (WindowState == FormWindowState.Minimized && !_exiting) BeginInvokeSafe(() => HideToTray());
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            if (_settings.CloseAction == "quit")
            {
                _exiting = true; // Settings → "Close button: Quit Glowcam"
                _statusTimer.Stop();
                _tray.Visible = false;
            }
            else
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
        }
        base.OnFormClosing(e);
    }

    public void ExitApp()
    {
        _exiting = true;
        _statusTimer.Stop();
        _tray.Visible = false;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _statusTimer.Dispose();
            _ring.Dispose();
            _tray.Dispose();
            _frameBuffer?.Dispose();
            _writer.Dispose();
            _web.Dispose();
        }
        base.Dispose(disposing);
    }

    // ─── Custom title bar ───────────────────────────────────────────────────
    //
    // The page draws the title bar (viewer.html, #titlebar). Here we remove
    // Windows' caption while keeping the real frame, so the window still has
    // its shadow, rounded corners, resize edges and Snap. The left, right and
    // bottom resize edges stay native (outside the visible window). The top
    // edge is a thin strip in the page's title bar that asks us to start the
    // resize, so the title bar and its buttons reach right to the edge.

    private const int WM_NCCALCSIZE = 0x0083, WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int SM_CYFRAME = 33, SM_CXPADDEDBORDER = 92;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);

    /// <summary>
    /// Maximised, asked of Windows directly. WinForms' WindowState lags behind
    /// during WM_NCCALCSIZE on restore, which used to leave a sliver of the
    /// old Windows caption showing after un-maximising.
    /// </summary>
    private bool IsMaximized => IsHandleCreated && IsZoomed(Handle);
    private bool _lastMaximized;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RefreshFrame(); // WndProc removes the caption from now on
    }

    /// <summary>Make Windows recalculate the frame (re-runs WM_NCCALCSIZE).</summary>
    private void RefreshFrame()
    {
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
        {
            // Let Windows size the frame, then give the caption's space back to
            // the client area. A maximised window hangs its frame off-screen,
            // so keep that much inset at the top or the title bar is cut off.
            var before = Marshal.PtrToStructure<RECT>(m.LParam);
            base.WndProc(ref m);
            var after = Marshal.PtrToStructure<RECT>(m.LParam);
            int inset = 0;
            if (IsZoomed(Handle))
            {
                uint dpi = GetDpiForWindow(Handle);
                inset = GetSystemMetricsForDpi(SM_CYFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            }
            after.Top = before.Top + inset;
            Marshal.StructureToPtr(after, m.LParam, false);
            m.Result = IntPtr.Zero;
            return;
        }


        base.WndProc(ref m);
    }

    private void HandleWindowAction(string? action)
    {
        switch (action)
        {
            case "minimize":
                HideToTray(); // see HideToTray: a real minimise would pause the camera
                break;
            case "maximize":
                WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                break;
            case "close":
                Close(); // → OnFormClosing → tray
                break;
            case "drag":
                TitleBarPressed();
                break;
            case "resize-top":
            case "resize-topleft":
            case "resize-topright":
                // The page's top-edge strip was pressed: start Windows' resize loop.
                if (MouseButtons == MouseButtons.Left && !IsMaximized)
                {
                    int edge = action == "resize-top" ? HTTOP : action == "resize-topleft" ? HTTOPLEFT : HTTOPRIGHT;
                    var pos = Cursor.Position;
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, edge, (IntPtr)((pos.Y << 16) | (pos.X & 0xFFFF)));
                }
                break;
        }
    }

    private long _lastTitlePressTick;
    private Point _lastTitlePressPoint;

    /// <summary>
    /// The page's title bar was pressed. A second press within the system
    /// double-click time toggles maximise; otherwise start Windows' own move
    /// loop, as if our (removed) caption had been pressed, which also gives
    /// Aero Snap and drag-to-restore. The page can't detect the double-click
    /// itself: the move loop swallows its mouse-up.
    /// (WebView2's `app-region: drag` doesn't work for a windowed WebView2 in
    /// WinForms: it swallows the click without moving the window.)
    /// </summary>
    private void TitleBarPressed()
    {
        if (MouseButtons != MouseButtons.Left) return; // already released: no stuck drag
        var pos = Cursor.Position;
        long now = Environment.TickCount64;
        var slop = SystemInformation.DoubleClickSize;
        bool isDouble = now - _lastTitlePressTick <= SystemInformation.DoubleClickTime &&
                        Math.Abs(pos.X - _lastTitlePressPoint.X) <= slop.Width &&
                        Math.Abs(pos.Y - _lastTitlePressPoint.Y) <= slop.Height;
        _lastTitlePressTick = isDouble ? 0 : now;
        _lastTitlePressPoint = pos;

        if (isDouble)
        {
            HandleWindowAction("maximize");
            return;
        }
        ReleaseCapture();
        // lParam = the screen point where the drag starts.
        var lParam = (IntPtr)((pos.Y << 16) | (pos.X & 0xFFFF));
        SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, lParam);
    }

    // ─── Ring light ─────────────────────────────────────────────────────────

    private void ApplyRing(RingSettings settings)
    {
        FollowRing();
        _ring.Apply(settings);
        var r = _ring.Settings;
        if (r.Color != _settings.Ring.Color || r.Level != _settings.Ring.Level || r.Size != _settings.Ring.Size)
            SaveSettings(_settings with { Ring = _settings.Ring with { Color = r.Color, Level = r.Level, Size = r.Size } });
        PushRingState();
        UpdateRingMenu();
    }

    /// <summary>Keep the ring around the window; hide it while we're in the tray.</summary>
    private void FollowRing()
    {
        if (!IsHandleCreated) return;
        _ring.Follow(_hiddenToTray || WindowState == FormWindowState.Minimized ? Rectangle.Empty : VisibleBounds(), IsMaximized);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

    /// <summary>
    /// The window as you see it. Bounds also includes Windows' invisible
    /// resize border (~7 px left, right and bottom), which left a gap
    /// between the window and the ring light.
    /// </summary>
    private Rectangle VisibleBounds()
    {
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        if (DwmGetWindowAttribute(Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out var r, Marshal.SizeOf<RECT>()) == 0)
            return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        return Bounds;
    }

    // ─── Settings (the page's ⚙ panel) ──────────────────────────────────────

    private void SaveSettings(AppSettings settings)
    {
        _settings = settings.Normalized();
        _settings.Save();
        PushSettings();
    }

    private void PushSettings()
    {
        if (_web.CoreWebView2 is null) return;
        bool startup = !_startupPrefsSent;
        _startupPrefsSent = true;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "settings-state",
            settings = _settings,
            startWithWindows = Autostart.IsEnabled,
            applyStartup = startup, // first time this run: page applies "beauty on at startup"
            version = Application.ProductVersion.Split('+')[0],
        }, JsonSerializerOptions.Web));
    }

    /// <summary>Apply a partial update from the settings page.</summary>
    private void ApplySettingsPatch(JsonElement patch)
    {
        var s = _settings;
        if (patch.TryGetProperty("startWithWindows", out var sw) && sw.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            try { Autostart.Set(sw.GetBoolean()); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        if (patch.TryGetProperty("startInTray", out var st) && st.ValueKind is JsonValueKind.True or JsonValueKind.False)
            s = s with { StartInTray = st.GetBoolean() };
        if (patch.TryGetProperty("closeAction", out var ca) && ca.ValueKind == JsonValueKind.String)
            s = s with { CloseAction = ca.GetString()! };
        if (patch.TryGetProperty("ring", out var ring) && ring.ValueKind == JsonValueKind.Object)
        {
            s = s with
            {
                Ring = (s.Ring with
                {
                    OnAtStartup = ring.TryGetProperty("onAtStartup", out var o) && o.ValueKind is JsonValueKind.True or JsonValueKind.False ? o.GetBoolean() : s.Ring.OnAtStartup,
                    Color = ring.TryGetProperty("color", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : s.Ring.Color,
                    Level = ring.TryGetProperty("level", out var l) && l.TryGetInt32(out var lv) ? lv : s.Ring.Level,
                    Size = ring.TryGetProperty("size", out var z) && z.TryGetInt32(out var zv) ? zv : s.Ring.Size,
                }).Normalized(),
            };
        }
        if (patch.TryGetProperty("beauty", out var beauty) && beauty.ValueKind == JsonValueKind.Object)
        {
            s = s with
            {
                Beauty = ReadBeauty(beauty, s.Beauty) with
                {
                    OnAtStartup = beauty.TryGetProperty("onAtStartup", out var o) && o.ValueKind is JsonValueKind.True or JsonValueKind.False ? o.GetBoolean() : s.Beauty.OnAtStartup,
                },
            };
        }
        SaveSettings(s);

        // Ring colour/brightness/size changes show immediately if it's on.
        var live = _ring.Settings;
        var want = _settings.Ring;
        if (live.Color != want.Color || live.Level != want.Level || live.Size != want.Size)
        {
            _ring.Apply(live with { Mode = live.Mode == "off" ? "off" : want.Color, Color = want.Color, Level = want.Level, Size = want.Size });
            PushRingState();
            UpdateRingMenu();
        }
    }

    private static BeautyPrefs ReadBeauty(JsonElement e, BeautyPrefs current) => (current with
    {
        Smooth = e.TryGetProperty("smooth", out var a) && a.TryGetInt32(out var av) ? av : current.Smooth,
        Bright = e.TryGetProperty("bright", out var b) && b.TryGetInt32(out var bv) ? bv : current.Bright,
        Teeth = e.TryGetProperty("teeth", out var t) && t.TryGetInt32(out var tv) ? tv : current.Teeth,
    }).Normalized();

    protected override void OnMove(EventArgs e)
    {
        base.OnMove(e);
        FollowRing();
    }

    private void PushRingState()
    {
        if (_web.CoreWebView2 is null) return;
        var s = _ring.Settings;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "ring-state",
            mode = s.Mode,
            color = s.Color,
            level = s.Level,
            size = s.Size,
        }));
    }

    private void UpdateRingMenu()
    {
        if (_ringMenu is null) return;
        foreach (ToolStripMenuItem item in _ringMenu.DropDownItems) item.Checked = (string?)item.Tag == _ring.Settings.Mode;
    }

    private void PushWindowState()
    {
        if (_web.CoreWebView2 is null) return;
        _web.CoreWebView2.PostWebMessageAsJson(
            JsonSerializer.Serialize(new { type = "window-state", maximized = IsMaximized }));
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    private string AppViewerUrl => $"http://localhost:{_config.HttpPort}/viewer.html?app=1";

    private bool IsOurServer(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback && u.Port == _config.HttpPort;

    private bool IsAppViewer(string url) =>
        IsOurServer(url) && Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        u.AbsolutePath.Equals("/viewer.html", StringComparison.OrdinalIgnoreCase) &&
        u.Query.Contains("app=1", StringComparison.Ordinal);

    private void BeginInvokeSafe(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    private static void OpenInBrowser(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void UseDarkTitleBar()
    {
        int on = 1;
        DwmSetWindowAttribute(Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref on, sizeof(int));
        // Windows 11: a subtle border in the app's line colour instead of the accent colour.
        int border = 0x003B312A; // COLORREF 0x00BBGGRR = #2a313b
        DwmSetWindowAttribute(Handle, 34 /* DWMWA_BORDER_COLOR */, ref border, sizeof(int));
    }
}
