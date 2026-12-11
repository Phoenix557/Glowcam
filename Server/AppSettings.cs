using System.Text.Json;
using Microsoft.Win32;

namespace Glowcam.Server;

/// <summary>Ring light preferences. The ring menu and the settings page share these.</summary>
public sealed record RingPrefs
{
    public bool OnAtStartup { get; init; }
    public string Color { get; init; } = "white"; // "white" | "warm"
    public int Level { get; init; } = 100;        // 10–100 %
    public int Size { get; init; } = 8;           // 2–25 % of the window's shorter side

    public RingPrefs Normalized() => this with
    {
        Color = Color == "warm" ? "warm" : "white",
        Level = Math.Clamp(Level, 10, 100),
        Size = Math.Clamp(Size, 2, 25),
    };
}

/// <summary>Beauty filter preferences (0–100 each).</summary>
public sealed record BeautyPrefs
{
    public bool OnAtStartup { get; init; }
    public int Smooth { get; init; } = 40;
    public int Bright { get; init; } = 20;
    public int Teeth { get; init; } = 50;

    public BeautyPrefs Normalized() => this with
    {
        Smooth = Math.Clamp(Smooth, 0, 100),
        Bright = Math.Clamp(Bright, 0, 100),
        Teeth = Math.Clamp(Teeth, 0, 100),
    };
}

/// <summary>
/// Desktop app settings, saved in %LOCALAPPDATA%\Glowcam\settings.json.
/// "Start with Windows" isn't stored here: the Run key in the registry is the
/// truth (see <see cref="Autostart"/>), so it can't drift out of sync.
/// </summary>
public sealed record AppSettings
{
    /// <summary>When Windows starts Glowcam, go straight to the tray.</summary>
    public bool StartInTray { get; init; } = true;
    /// <summary>"tray" = the close button hides to the tray; "quit" = it exits.</summary>
    public string CloseAction { get; init; } = "tray";
    public RingPrefs Ring { get; init; } = new();
    public BeautyPrefs Beauty { get; init; } = new();

    private static readonly string FilePath = Path.Combine(AppConfig.DataDirectory, "settings.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public AppSettings Normalized() => this with
    {
        CloseAction = CloseAction == "quit" ? "quit" : "tray",
        Ring = (Ring ?? new()).Normalized(),
        Beauty = (Beauty ?? new()).Normalized(),
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new()).Normalized();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.DataDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// "Start with Windows": a per-user Run entry (no admin needed). Started that
/// way, Glowcam gets --autostart so it can open quietly in the tray.
/// </summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Glowcam";
    public const string Argument = "--autostart";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    /// <summary>Remove a startup entry left by an older name; true if there was one.</summary>
    public static bool ReplaceLegacyEntry(string legacyName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(legacyName) is not string) return false;
        key.DeleteValue(legacyName, throwOnMissingValue: false);
        return true;
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {Argument}");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
