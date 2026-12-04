# Implementation notes

## Why Media Foundation virtual camera

Windows 11 exposes `IMFVirtualCamera` for user-mode software cameras. Calling `MFCreateVirtualCamera` creates a configuration object, while `IMFVirtualCamera::Start` makes the device discoverable and activatable. The caller supplies the CLSID of a custom Media Foundation media source. The native source must be installed and COM-registered before the virtual camera can be activated.

The device is created with `MFVirtualCameraType_SoftwareCameraSource`. The application should use session lifetime for temporary output or system lifetime when the installed product is responsible for restoring the device after restart. Current-user access avoids unnecessary administrator elevation; all-users access requires administrator rights.

The official Microsoft sample separates the native media source, installer, manager component, and tests. Its sample README requires Windows 11 build 22000 or newer and explains that the media source must be deployed and registered before a virtual camera can be created.

## OBS input path

OBS Virtual Camera is enumerated as a camera capture device. Nexus stores its symbolic link and passes it to `IMFVirtualCamera::AddDeviceSourceInfo`. On activation, the native media source receives the associated camera source from Frame Server and exposes a passthrough camera stream. This keeps the output a real Windows camera device and avoids preview-window or screen-recording fakery.

## OBS scene and source control

The WPF dashboard has an optional OBS WebSocket 5 client implemented in `Services/ObsWebSocketService.cs`. It connects to the OBS WebSocket server, authenticates with the OBS challenge/salt handshake when a password is configured, and exposes these operations:

- `GetSceneList` to populate the scene selector.
- `SetCurrentProgramScene` when the user selects a scene.
- `GetSceneItemList` to show the selected scene's sources.
- `SetSceneItemEnabled` when a source visibility checkbox changes.

This control channel is separate from the camera capture channel. OBS Virtual Camera can continue to be used without WebSocket enabled, while scene/source controls require the OBS WebSocket server to be enabled on the configured host and port.

## Installer upgrade path

The WiX package retains the stable `UpgradeCode` `2B6B3B0A-5C0A-4A38-9AA0-1CE67B8B4FA6`. Release builds pass a monotonic MSI version to `Package.wxs`, and `MajorUpgrade` replaces the existing per-machine installation. The in-app updater invokes `msiexec.exe` with the downloaded release MSI rather than launching the file through an ambiguous shell association.

## Version behavior

- Windows 11 build 22000 is the minimum API availability target.
- Windows 11 build 22621 introduced the associated-camera-source activation attribute used by the upstream sample. On earlier supported builds, the source may need to create the device source from the symbolic link itself.
- The OS camera privacy setting and per-app camera permission can cause `E_ACCESSDENIED` even when registration is correct.
- The friendly name supplied to `MFCreateVirtualCamera` is decorated by Windows with `Windows Virtual Camera`; exact display text should be verified on the target OS.

## Validation gate

Release acceptance requires all of the following on a clean Windows 11 machine:

1. The native media-source DLL is registered by the installer.
2. Start/stop creates and removes or disables the device as designed.
3. Windows Camera enumerates `Nexus Virtual Camera`.
4. The selected OBS feed is visible in the device, not only in the WPF preview.
5. OBS shutdown and restart recover without leaving a stale helper process.
6. Chrome, Edge, Discord, and Zoom can independently select the device.
7. Uninstall removes the virtual camera registration and native COM registration.

## References

- Microsoft, `IMFVirtualCamera`: https://learn.microsoft.com/en-us/windows/win32/api/mfvirtualcamera/nn-mfvirtualcamera-imfvirtualcamera
- Microsoft, `MFCreateVirtualCamera`: https://learn.microsoft.com/en-us/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-mfcreatevirtualcamera
- Microsoft, Windows-Camera Virtual Camera sample: https://github.com/microsoft/Windows-Camera/tree/master/Samples/VirtualCamera
- OBS Project, Virtual Camera Guide: https://obsproject.com/kb/virtual-camera-guide
