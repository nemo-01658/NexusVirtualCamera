using NexusVirtualCamera.App.Models;
using System.Collections.Generic;
using System.Linq;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace NexusVirtualCamera.App.Services;

public sealed class CameraDiscoveryService
{
    private static readonly string[] ObsNames =
    [
        "OBS Virtual Camera",
        "OBS Camera",
        "OBS Studio Virtual Camera"
    ];

    public async Task<IReadOnlyList<CameraDeviceModel>> FindObsCamerasAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetVideoCaptureSelector());
        cancellationToken.ThrowIfCancellationRequested();

        return devices
            .Where(device => !string.IsNullOrWhiteSpace(device.Id))
            .Where(device => !device.Name.Contains("Nexus Virtual Camera", StringComparison.OrdinalIgnoreCase))
            .Select(device => new CameraDeviceModel(
                device.Id,
                device.Name,
                ObsNames.Any(name => device.Name.Contains(name, StringComparison.OrdinalIgnoreCase))))
            .Where(device => device.IsObsVirtualCamera)
            .GroupBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    public async Task<bool> IsPresentAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetVideoCaptureSelector());
        return devices.Any(device => string.Equals(device.Id, deviceId, StringComparison.OrdinalIgnoreCase));
    }
}
