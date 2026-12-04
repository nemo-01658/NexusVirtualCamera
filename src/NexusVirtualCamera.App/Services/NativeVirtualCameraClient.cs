using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace NexusVirtualCamera.App.Services;

public sealed class NativeVirtualCameraClient : IDisposable
{
    private const string NativeDll = "VirtualCameraManager_WinRT.dll";
    private ulong _handle;
    private bool _removed;

    static NativeVirtualCameraClient()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeVirtualCameraClient).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, NativeDll, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        var path = Path.Combine(AppContext.BaseDirectory, NativeDll);
        if (!File.Exists(path))
            throw new DllNotFoundException($"Native bridge DLL was not found at '{path}'. Reinstall the latest Nexus Virtual Camera MSI.");

        return NativeLibrary.Load(path);
    }

    public bool IsCreated => _handle != 0;
    public string? SymbolicLink { get; private set; }

    public void Create(string friendlyName, string wrappedCameraSymbolicLink)
    {
        if (IsCreated)
            throw new InvalidOperationException("A virtual camera is already created.");

        var hr = NexusVCam_Create(friendlyName, wrappedCameraSymbolicLink, lifetime: 0, out var handle);
        ThrowIfFailed(hr, "create virtual camera");
        _handle = handle;
        _removed = false;
    }

    public void CreateComposited(string friendlyName)
    {
        if (IsCreated)
            throw new InvalidOperationException("A virtual camera is already created.");

        var hr = NexusVCam_CreateComposited(friendlyName, lifetime: 0, out var handle);
        ThrowIfFailed(hr, "create composited virtual camera");
        _handle = handle;
        _removed = false;
    }

    public void Start()
    {
        EnsureCreated();
        var buffer = new StringBuilder(1024);
        var hr = NexusVCam_Start(_handle, buffer, (uint)buffer.Capacity, out _);
        ThrowIfFailed(hr, "start virtual camera");
        SymbolicLink = buffer.ToString();
    }

    public void Stop()
    {
        if (!IsCreated || _removed)
            return;

        var hr = NexusVCam_Stop(_handle);
        if (hr < 0 && hr != HResultInvalidStateTransition)
            ThrowIfFailed(hr, "stop virtual camera");
    }

    public void Remove()
    {
        if (!IsCreated || _removed)
            return;

        var hr = NexusVCam_Remove(_handle);
        if (hr < 0 && hr != HResultNotFound)
            ThrowIfFailed(hr, "remove virtual camera");
        _removed = true;
    }

    public void Dispose()
    {
        if (_handle == 0)
            return;

        try
        {
            if (!_removed)
                Remove();
        }
        finally
        {
            _ = NexusVCam_Destroy(_handle);
            _handle = 0;
            SymbolicLink = null;
        }
    }

    private void EnsureCreated()
    {
        if (!IsCreated || _removed)
            throw new InvalidOperationException("The virtual camera has not been created.");
    }

    private static void ThrowIfFailed(int hresult, string operation)
    {
        if (hresult < 0)
            throw new Win32Exception(hresult, $"Failed to {operation} (0x{hresult:X8}).");
    }

    private const int HResultNotFound = unchecked((int)0x80070490);
    private const int HResultInvalidStateTransition = unchecked((int)0xC00D36B2);

    [DllImport(NativeDll, CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int NexusVCam_Create(string friendlyName, string wrappedCameraSymbolicLink, int lifetime, out ulong handle);

    [DllImport(NativeDll, CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int NexusVCam_CreateComposited(string friendlyName, int lifetime, out ulong handle);

    [DllImport(NativeDll, CharSet = CharSet.Unicode, ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int NexusVCam_Start(ulong handle, StringBuilder symbolicLink, uint symbolicLinkCapacity, out uint symbolicLinkLength);

    [DllImport(NativeDll, ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int NexusVCam_Stop(ulong handle);

    [DllImport(NativeDll, ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int NexusVCam_Remove(ulong handle);

    [DllImport(NativeDll, ExactSpelling = true, CallingConvention = CallingConvention.Winapi)]
    private static extern int NexusVCam_Destroy(ulong handle);
}
