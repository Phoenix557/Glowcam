# Glowcam for Windows

*by Phoenix557*

A desktop program that turns your phone into a real Windows camera called **Glowcam**. It appears in every app's camera list (Discord, Zoom, Teams, OBS, MC Skin VTuber Studio, the Windows Camera app, Settings → Cameras) with no OBS in between.

Needs **Windows 11**, because virtual cameras are a Windows 11 feature.

```
Phone ──WebRTC──▶ Glowcam.exe ──shared memory──▶ GlowcamCamera.dll ──▶ any app
                  (tray app)                       (loaded by Windows' camera service)
```

## Install

```powershell
cd desktop
.\build.ps1      # builds into desktop\dist
.\install.ps1    # asks for admin; installs to C:\Program Files\Glowcam
```

Then start **Glowcam** from the Start menu (`.\install.ps1 -Autostart` also starts it at sign-in).

1. Scan the QR code in the Glowcam window with your phone and tap **Start camera**.
2. In any app, choose the **Glowcam** camera.

**Ring light for night streams:** click **💡 Ring light** in the toolbar (or press **N**, or use the tray menu) to make a **white** or **warm** (about 3000 K) glow around the Glowcam window. Brightness and size are adjustable. Put the window next to your camera and it lights your face like a ring light. The glow is click-through, follows the window as you move it, hides with it in the tray, and goes inside the window's edges when it's maximized.

**Beauty filters:** **✨ Beauty** (or **B**) has three sliders: **Smooth skin**, **Brighten** and **Whiten teeth**. They apply to the preview *and* to the Glowcam camera, so Discord and other apps get the filtered picture. Face tracking (Google MediaPipe, bundled, runs on this PC) keeps the smoothing on your skin only, away from eyes, brows, lips and background, and the whitening inside your mouth only. Brighten lifts shadows over the whole picture. Settings are remembered.

**Status light:** the Glowcam icon at the left of the toolbar glows **green** when a phone is connected and video is flowing well, pulses **yellow** while connecting or when the video struggles (low frame rate, freezes, packet loss, lag), and turns **grey** when no phone is connected or the server is offline. Hover it for details, including the Glowcam camera's state.

**Settings (⚙ in the title bar, or tray → Settings…):**

| Setting | What it does |
|---|---|
| Start with Windows | Opens Glowcam when you sign in (your own startup entry, no admin needed) |
| Start in the tray | When Windows starts Glowcam, it stays hidden in the tray |
| Close button | ✕ either minimizes to the tray (camera keeps working) or quits Glowcam |
| Ring light | On at startup, colour, brightness, size (shared with the 💡 menu) |
| Beauty filters | On at startup, plus the three levels (shared with the ✨ menu) |

Settings live in `%LOCALAPPDATA%\Glowcam\settings.json`.

The window has Glowcam's own title bar (drag it, double-click to maximize, minimize to tray, close) and the toolbar along the bottom.

Closing the window keeps Glowcam running in the tray, so the camera keeps working. To exit, right-click the tray icon → **Quit Glowcam**. The camera disappears from apps when Glowcam isn't running.

To remove everything: `.\uninstall.ps1`.

> The Node version (`npm start` in the repo root) and this app use the same ports (8443/8080), so run only one of them.

## What's inside

| Part | Language | Job |
|---|---|---|
| `camera/` → `GlowcamCamera.dll` | C++ (WRL, Media Foundation) | The camera itself: a virtual camera media source. Windows' Frame Server loads it into its own service. Offers NV12/RGB32 at 1280×720, 1920×1080, 640×480 and 640×360, 30 fps |
| `app/` → `Glowcam.exe` | C# .NET 10 (WinForms, WebView2, Kestrel) | Phone server (port of `server.js`), receiver and preview window, tray icon. Registers the camera while running (`MFCreateVirtualCamera`, session lifetime) |
| `../public/` | JS | The same web pages as the Node version. With `?app=1` the viewer also renders frames for the camera |

**Frame path:** the viewer draws the phone picture (rotated, fitted and mirrored like the preview) onto a canvas at the size the consuming app asked for. It copies the pixels into a WebView2 shared buffer; Glowcam.exe copies them into the `Global\GlowcamCamera` shared memory (seqlock, layout in `camera/SharedFrame.h`), and the camera converts them to NV12/RGB32.

That work only happens while some app is actually using the camera. When Glowcam isn't feeding it, the camera shows a "waiting for phone" picture.

## Troubleshooting

| Problem | Fix |
|---|---|
| "Camera not installed" in the window | Run `install.ps1`. The DLL must be registered and live under Program Files, because the camera service can't read your user folders |
| Glowcam camera missing in an app | Make sure Glowcam is running, then fully restart the app; most apps only look for cameras at startup |
| "Device in use" / camera busy in a second app | Like most webcams, only one app at a time gets the picture. Close it in the other app |
| Phone can't load the page | `install.ps1` adds a firewall rule for private networks. Check that your Wi-Fi is set to *Private* in Windows |
| Updating | Run `build.ps1` and `install.ps1` again. The installer stops Glowcam and frees the old DLL itself |
| Debugging the page | Set `GLOWCAM_DEVTOOLS_PORT=9333` before starting, then open `chrome://inspect` |
