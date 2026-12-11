using System.Runtime.InteropServices;

namespace Glowcam.Camera;

public enum CameraStatus
{
    /// <summary>GlowcamCamera.dll is missing or not registered: run install.ps1.</summary>
    NotInstalled,
    /// <summary>"Glowcam" is registered with Windows and visible to apps.</summary>
    Running,
    /// <summary>Windows refused (e.g. Windows 10, which lacks virtual cameras).</summary>
    Failed,
}

/// <summary>
/// Registers "Glowcam" with Windows for as long as the app runs
/// (MFCreateVirtualCamera, session lifetime). The heavy lifting happens in
/// GlowcamCamera.dll, which Windows' camera service loads.
/// </summary>
public sealed partial class VirtualCamera : IDisposable
{
    private const string Dll = "GlowcamCamera.dll";

    [LibraryImport(Dll)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlowcamCamera_IsInstalled();

    [LibraryImport(Dll)]
    private static partial int GlowcamCamera_Start();

    [LibraryImport(Dll)]
    private static partial int GlowcamCamera_Stop();

    public CameraStatus Status { get; private set; } = CameraStatus.NotInstalled;
    public string? Error { get; private set; }

    public void Start()
    {
        try
        {
            if (!GlowcamCamera_IsInstalled())
            {
                Status = CameraStatus.NotInstalled;
                Error = "The camera driver isn't installed. Run install.ps1 as administrator.";
                return;
            }
            int hr = GlowcamCamera_Start();
            if (hr < 0)
            {
                Status = CameraStatus.Failed;
                Error = Marshal.GetExceptionForHR(hr)?.Message ?? $"0x{hr:X8}";
                if ((uint)hr == 0x80070032) Error = "This version of Windows doesn't support virtual cameras (Windows 11 required).";
                return;
            }
            Status = CameraStatus.Running;
            Error = null;
        }
        catch (DllNotFoundException)
        {
            Status = CameraStatus.NotInstalled;
            Error = "GlowcamCamera.dll is missing next to Glowcam.exe.";
        }
    }

    public void Dispose()
    {
        if (Status != CameraStatus.Running) return;
        try { GlowcamCamera_Stop(); } catch (DllNotFoundException) { }
        Status = CameraStatus.NotInstalled;
    }
}
