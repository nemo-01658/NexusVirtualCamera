using NexusVirtualCamera.App.Models;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace NexusVirtualCamera.App.Services;

public sealed class CameraDiscoveryService
{
    public async Task<IReadOnlyList<CameraDeviceModel>> FindCameraDevicesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Query both WinRT DeviceClass.VideoCapture and MediaDevice selector so physical cameras
        // as well as FrameServer virtual cameras (such as OBS Virtual Camera) are discovered reliably.
        var classDevices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        cancellationToken.ThrowIfCancellationRequested();

        DeviceInformationCollection? selectorDevices = null;
        try
        {
            selectorDevices = await DeviceInformation.FindAllAsync(MediaDevice.GetVideoCaptureSelector());
        }
        catch
        {
            // Fallback gracefully to classDevices only if selector fails on any OS build
        }
        cancellationToken.ThrowIfCancellationRequested();

        var combined = classDevices.Concat(selectorDevices ?? Enumerable.Empty<DeviceInformation>());

        return combined
            .Where(device => !string.IsNullOrWhiteSpace(device.Id))
            .Where(device => !(device.Name ?? string.Empty).Contains("Nexus Virtual Camera", StringComparison.OrdinalIgnoreCase))
            .GroupBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var d = group.First();
                return new CameraDeviceModel(d.Id, d.Name);
            })
            .OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<bool> IsPresentAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = await FindCameraDevicesAsync(cancellationToken);
        return devices.Any(device => string.Equals(device.Id, deviceId, StringComparison.OrdinalIgnoreCase));
    }
}
