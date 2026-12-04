using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NexusVirtualCamera.App.Services;

public sealed class SharedFrameWriter : IDisposable
{
    private const uint FrameMagic = 0x4E564331; // 'NVC1'
    private const uint FrameVersion = 1;
    private static readonly int HeaderSize = Marshal.SizeOf<SharedFrameHeader>();

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SharedFrameHeader
    {
        public uint Magic;
        public uint Version;
        public uint Width;
        public uint Height;
        public uint Stride;
        public uint Active;
        public ulong Sequence;
    }

    private readonly object _lock = new();
    private FileStream? _fileStream;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private uint _width;
    private uint _height;
    private ulong _sequence;
    private bool _disposed;

    private static string GetSharedFramePath()
    {
        var publicDir = Environment.GetEnvironmentVariable("PUBLIC");
        if (string.IsNullOrWhiteSpace(publicDir))
            publicDir = @"C:\Users\Public";

        var dir = Path.Combine(publicDir, "NexusVirtualCamera");
        var dirInfo = Directory.CreateDirectory(dir);
        try
        {
            var sec = dirInfo.GetAccessControl();
            var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            sec.AddAccessRule(new FileSystemAccessRule(
                localService,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(sec);
        }
        catch
        {
            // Ignore ACL adjustment errors on restricted volumes
        }
        return Path.Combine(dir, "frame_buffer.bin");
    }

    public void EnsureConfigured(int width, int height, bool active)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            var w = (uint)Math.Clamp(width & ~1, 160, 3840);
            var h = (uint)Math.Clamp(height & ~1, 120, 2160);
            EnsureMappingLocked(w, h);

            var header = new SharedFrameHeader
            {
                Magic = FrameMagic,
                Version = FrameVersion,
                Width = w,
                Height = h,
                Stride = w * 4,
                Active = active ? 1u : 0u,
                Sequence = ++_sequence
            };
            _accessor?.Write(0, ref header);
            _accessor?.Flush();
        }
    }

    public void WriteFrame(int width, int height, byte[] bgraPixels)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            var w = (uint)Math.Clamp(width & ~1, 160, 3840);
            var h = (uint)Math.Clamp(height & ~1, 120, 2160);
            var stride = w * 4;
            var expectedBytes = checked((int)(stride * h));
            if (bgraPixels.Length < expectedBytes)
                return;

            EnsureMappingLocked(w, h);
            if (_accessor is null)
                return;

            _accessor.WriteArray(HeaderSize, bgraPixels, 0, expectedBytes);

            var header = new SharedFrameHeader
            {
                Magic = FrameMagic,
                Version = FrameVersion,
                Width = w,
                Height = h,
                Stride = stride,
                Active = 1u,
                Sequence = ++_sequence
            };
            _accessor.Write(0, ref header);
        }
    }

    public void MarkInactive()
    {
        lock (_lock)
        {
            if (_disposed || _accessor is null || _width == 0 || _height == 0)
                return;

            var header = new SharedFrameHeader
            {
                Magic = FrameMagic,
                Version = FrameVersion,
                Width = _width,
                Height = _height,
                Stride = _width * 4,
                Active = 0u,
                Sequence = ++_sequence
            };
            _accessor.Write(0, ref header);
            _accessor.Flush();
        }
    }

    private void EnsureMappingLocked(uint width, uint height)
    {
        var totalSize = checked((long)HeaderSize + (long)width * height * 4);
        if (_accessor is not null && _width == width && _height == height)
            return;

        DisposeMappingLocked();

        var path = GetSharedFramePath();
        _fileStream = new FileStream(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);
        if (_fileStream.Length < totalSize)
            _fileStream.SetLength(totalSize);

        _mmf = MemoryMappedFile.CreateFromFile(
            _fileStream,
            null,
            totalSize,
            MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None,
            leaveOpen: false);
        _accessor = _mmf.CreateViewAccessor(0, totalSize, MemoryMappedFileAccess.ReadWrite);
        _width = width;
        _height = height;
    }

    private void DisposeMappingLocked()
    {
        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
        _fileStream?.Dispose();
        _fileStream = null;
        _width = 0;
        _height = 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            MarkInactive();
            DisposeMappingLocked();
            _disposed = true;
        }
    }
}
