using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Glowcam.Server;

/// <summary>
/// Runtime settings. Same environment variables as the Node server, so
/// existing setups keep working:
///   HTTPS_PORT (8443), HTTP_PORT (8080), GLOWCAM_PIN, STUN ("off" to disable).
/// </summary>
public sealed record AppConfig(int HttpsPort, int HttpPort, string Pin, string? Stun)
{
    /// <summary>%LOCALAPPDATA%\Glowcam – certificate, WebView2 profile.</summary>
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Glowcam");

    public static AppConfig FromEnvironment()
    {
        static int Port(string name, int fallback) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), out var p) && p is > 0 and < 65536 ? p : fallback;

        var stun = (Environment.GetEnvironmentVariable("STUN") ?? "stun:stun.l.google.com:19302").Trim();
        return new AppConfig(
            HttpsPort: Port("HTTPS_PORT", 8443),
            HttpPort: Port("HTTP_PORT", 8080),
            // GLOWCAM_PIN; the pre-rename PHONELINK_PIN still works.
            Pin: (Environment.GetEnvironmentVariable("GLOWCAM_PIN") ?? Environment.GetEnvironmentVariable("PHONELINK_PIN") ?? "").Trim(),
            Stun: stun.Length == 0 || stun.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : stun);
    }

    /// <summary>Address the phone should open, e.g. https://192.168.1.20:8443/camera.html</summary>
    public string PhoneUrl => $"https://{Network.LanAddresses().FirstOrDefault() ?? "localhost"}:{HttpsPort}/camera.html";

    public string ViewerUrl => $"http://localhost:{HttpPort}/viewer.html";
}

public static partial class Network
{
    // Adapters that are almost never the Wi-Fi/Ethernet the phone is on.
    [GeneratedRegex("vEthernet|VirtualBox|VMware|WSL|Hyper-V|Loopback|Tailscale|ZeroTier|Hamachi|docker|TAP", RegexOptions.IgnoreCase)]
    private static partial Regex VirtualAdapter();

    /// <summary>This PC's IPv4 LAN addresses, best guess first.</summary>
    public static IReadOnlyList<string> LanAddresses()
    {
        var found = new List<(string Address, int Score)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var name = nic.Name + " " + nic.Description;
            foreach (var addr in nic.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr.Address)) continue;
                var b = addr.Address.GetAddressBytes();
                bool isPrivate = b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and <= 31);
                if (b[0] == 169 && b[1] == 254) continue; // link-local: no DHCP, useless
                int score = (VirtualAdapter().IsMatch(name) ? 0 : 2) + (isPrivate ? 1 : 0);
                found.Add((addr.Address.ToString(), score));
            }
        }
        return found.OrderByDescending(f => f.Score).Select(f => f.Address).Distinct().ToList();
    }
}
