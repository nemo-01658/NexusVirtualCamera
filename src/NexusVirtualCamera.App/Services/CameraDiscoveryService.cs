using NexusVirtualCamera.App.Models;
using System.Collections.Generic;
using System.Linq;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace NexusVirtualCamera.App.Services;

public sealed class CameraDiscoveryService
{
    public async Task<IReadOnlyList<CameraDeviceModel>> FindCameraDevicesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        cancellationToken.ThrowIfCancellationRequested();

        return devices
            .Where(device => !string.IsNullOrWhiteSpace(device.Id))
            .Where(device => !device.Name.Contains("Nexus Virtual Camera", StringComparison.OrdinalIgnoreCase))
            .Select(device => new CameraDeviceModel(
                device.Id,
                device.Name))
            .GroupBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    public async Task<bool> IsPresentAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
        return devices.Any(device => string.Equals(device.Id, deviceId, StringComparison.OrdinalIgnoreCase));
    }
}
