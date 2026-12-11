using System.IO.MemoryMappedFiles;

namespace Glowcam.Camera;

/// <summary>What the camera's current user (Discord, a VTuber app…) wants.</summary>
public readonly record struct CameraDemand(bool Active, int Width, int Height);

/// <summary>
/// Producer side of the shared-memory frame channel. Layout is defined in
/// desktop/camera/SharedFrame.h; keep the two in sync.
///
/// The camera creates the mapping (only Windows' camera service may create
/// a Global\ object), so it exists only while some app is using
/// "Glowcam". We try to open it a few times a second, and keep it
/// open once we have it.
/// </summary>
public sealed unsafe class CameraFrameWriter : IDisposable
{
    private const string MappingName = @"Global\GlowcamCamera";
    private const uint Magic = 0x4D434C47; // "GLCM"
    private const int HeaderBytes = 4096;
    private const int MaxWidth = 1920, MaxHeight = 1080;

    // Field offsets inside the header.
    private const int OffMagic = 0, OffCapacity = 8, OffWantWidth = 12, OffWantHeight = 16,
        OffConsumerTick = 24, OffSeq = 32, OffWidth = 36, OffHeight = 40, OffProducerTick = 48;

    /// <summary>A consumer that hasn't asked for a frame for this long has gone.</summary>
    private const long ConsumerTimeoutMs = 1500;

    private MemoryMappedFile? _file;
    private MemoryMappedViewAccessor? _view;
    private byte* _base;
    private long _nextOpenAttempt;

    private bool TryOpen()
    {
        if (_base != null) return true;
        long now = Environment.TickCount64;
        if (now < _nextOpenAttempt) return false;
        _nextOpenAttempt = now + 500;
        try
        {
            _file = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            _view = _file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            p += _view.PointerOffset;
            if (*(uint*)(p + OffMagic) != Magic)
            {
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
                Close();
                return false;
            }
            _base = p;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or IOException)
        {
            Close(); // no consumer yet (or not installed)
            return false;
        }
    }

    /// <summary>Is an app using the camera right now, and at what size?</summary>
    public CameraDemand ReadDemand()
    {
        if (!TryOpen()) return default;
        long tick = Volatile.Read(ref *(long*)(_base + OffConsumerTick));
        bool active = tick != 0 && Environment.TickCount64 - tick < ConsumerTimeoutMs;
        int w = (int)Volatile.Read(ref *(uint*)(_base + OffWantWidth));
        int h = (int)Volatile.Read(ref *(uint*)(_base + OffWantHeight));
        if (w is <= 0 or > MaxWidth || h is <= 0 or > MaxHeight) (w, h) = (1280, 720);
        return new CameraDemand(active, w, h);
    }

    /// <summary>
    /// Publish one RGBA frame (top-down, width*4 bytes per row). Uses a
    /// seqlock: the sequence number is odd while writing, so the camera never
    /// shows a half-written frame.
    /// </summary>
    public bool Write(byte* rgba, int width, int height)
    {
        if (!TryOpen() || width <= 0 || height <= 0 || width > MaxWidth || height > MaxHeight) return false;
        long bytes = (long)width * height * 4;
        uint capacity = *(uint*)(_base + OffCapacity);
        if (bytes > capacity) return false;

        ref int seq = ref *(int*)(_base + OffSeq);
        Interlocked.Increment(ref seq); // odd: writing
        Buffer.MemoryCopy(rgba, _base + HeaderBytes, capacity, bytes);
        *(uint*)(_base + OffWidth) = (uint)width;
        *(uint*)(_base + OffHeight) = (uint)height;
        Interlocked.Increment(ref seq); // even: done (full barrier)
        Volatile.Write(ref *(long*)(_base + OffProducerTick), Environment.TickCount64);
        return true;
    }

    private void Close()
    {
        if (_base != null)
        {
            _view?.SafeMemoryMappedViewHandle.ReleasePointer();
            _base = null;
        }
        _view?.Dispose();
        _file?.Dispose();
        _view = null;
        _file = null;
    }

    public void Dispose() => Close();
}
