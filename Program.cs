using System.Net.Sockets;
using Glowcam.Camera;
using Glowcam.Server;
using Glowcam.UI;

namespace Glowcam;

internal static class Program
{
    private const string InstanceMutex = @"Local\Glowcam.SingleInstance";
    private const string ShowEvent = @"Local\Glowcam.Show";

    [STAThread]
    private static int Main(string[] args)
    {
        // Settings › Apps › Uninstall runs "Glowcam.exe --uninstall".
        if (args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase)) return RunUninstaller();

        // One Glowcam at a time. A second launch just brings the first to the front.
        using var mutex = new Mutex(initiallyOwned: true, InstanceMutex, out bool isFirst);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
        if (!isFirst)
        {
            showSignal.Set();
            return 0;
        }

        MigrateFromPhoneLink();
        ApplicationConfiguration.Initialize();
        var config = AppConfig.FromEnvironment();

        var server = new WebServer(config);
        try
        {
            server.StartAsync().GetAwaiter().GetResult();
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } || ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(
                $"Port {config.HttpsPort} or {config.HttpPort} is already in use.\n\n" +
                "Close the other Glowcam (e.g. the Node version: npm start) and try again.",
                "Glowcam", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        using var camera = new VirtualCamera();
        camera.Start();

        bool autostarted = args.Contains(Autostart.Argument, StringComparer.OrdinalIgnoreCase);
        using var form = new MainForm(config, server, camera, autostarted);

        // Wake the window when a second copy is launched.
        var listener = new Thread(() =>
        {
            while (showSignal.WaitOne())
            {
                if (form.IsDisposed) return;
                try { form.BeginInvoke(form.ShowFromTray); } catch (InvalidOperationException) { return; }
            }
        }) { IsBackground = true, Name = "Glowcam.ShowListener" };
        listener.Start();

        Application.Run(form);

        server.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        return 0;
    }

    /// <summary>The styled uninstaller (same window as GlowcamSetup.exe). Needs admin.</summary>
    private static int RunUninstaller()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--uninstall")
                {
                    UseShellExecute = true,
                    Verb = "runas", // UAC prompt
                });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // The user said no to the admin prompt: nothing to do.
            }
            return 0;
        }
        ApplicationConfiguration.Initialize();
        var version = Application.ProductVersion.Split('+')[0];
        Application.Run(new Setup.SetupWindow(Setup.SetupMode.Uninstall, payload: null, version));
        return 0;
    }

    /// <summary>
    /// Glowcam used to be called PhoneLink. Carry its data over once:
    /// %LOCALAPPDATA%\PhoneLink → %LOCALAPPDATA%\Glowcam (settings, the phone's
    /// certificate so phones don't see the warning again, the WebView2
    /// profile), and an old "start with Windows" entry.
    /// </summary>
    private static void MigrateFromPhoneLink()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var oldDir = Path.Combine(local, "PhoneLink");
        var newDir = AppConfig.DataDirectory;
        try
        {
            if (Directory.Exists(oldDir) && !Directory.Exists(newDir))
            {
                try
                {
                    Directory.Move(oldDir, newDir);
                }
                catch (IOException)
                {
                    // Something still holds the old folder: take the small files that matter.
                    Directory.CreateDirectory(newDir);
                    foreach (var name in new[] { "settings.json", "phonelink.pfx" })
                    {
                        var from = Path.Combine(oldDir, name);
                        if (File.Exists(from)) File.Copy(from, Path.Combine(newDir, name), overwrite: false);
                    }
                }
            }
            var oldCert = Path.Combine(newDir, "phonelink.pfx");
            var newCert = Path.Combine(newDir, "glowcam.pfx");
            if (File.Exists(oldCert) && !File.Exists(newCert)) File.Move(oldCert, newCert);

            if (Autostart.ReplaceLegacyEntry("PhoneLink")) Autostart.Set(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not fatal: Glowcam just starts with default settings.
        }
    }
}
