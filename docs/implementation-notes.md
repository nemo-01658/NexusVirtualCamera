# Implementation notes

## Native virtual-camera path

The device layer uses the Windows 11 Media Foundation virtual-camera API. `MFCreateVirtualCamera` creates the software camera object, while the registered native custom media source provides the associated real Windows camera source. The application does not use screen capture, generated frames, or a second frame-copy pipeline.

The native implementation is based on Microsoft's Windows-Camera sample and preserves the sample's native foundation, registration helper, media source, proxy, and manager structure. Nexus adds a small bridge with explicit create, start, stop, remove, and destroy lifecycle operations.

## Standalone application path

The WPF dashboard enumerates Windows video capture devices through `Windows.Devices.Enumeration`, starts a real `MediaCapture` preview for the selected source, queries its supported formats, and passes the selected device symbolic link to the native bridge. The same selected source is used for the Nexus virtual-camera output.

The app excludes its own Nexus device from the input list, remembers the selected symbolic link while output is requested, and does not silently switch to another device after a disconnect. A reconnect timer re-enumerates devices and recreates the output when the original source returns.

## Internal scene manager

Scenes are standalone Nexus objects stored as JSON under the current user's local application-data directory. Each scene can remember a camera source, a video-file preview path, volume, and mute state. Switching to a camera scene updates the selected input and therefore the preview/output source. Video files currently play in the WPF preview with local volume/mute controls; the native virtual-camera bridge still accepts real camera sources only, so video-file output requires a future Media Foundation file-source implementation. Audio playback remains application-local until a separate virtual-audio device layer is added.

## Installer upgrade path

The WiX package is per-machine and x64. It retains a stable `UpgradeCode` (`2B6B3B0A-5C0A-4A38-9AA0-1CE67B8B4FA6`) and uses `MajorUpgrade` so a newer MSI replaces the existing product. Release builds pass a monotonic MSI version to `Package.wxs`.

The in-app updater downloads the latest release MSI and invokes `msiexec.exe` with the installer path. The app closes before installation starts, and Windows can request administrator approval for the per-machine upgrade.

## Validation gate

Release acceptance requires all of the following on a clean Windows 11 machine:

1. The native media-source DLL is registered by the installer.
2. Start/Stop creates and removes or disables the device as designed.
3. Windows Camera enumerates `Nexus Virtual Camera`.
4. The selected real camera feed is visible through the Nexus device.
5. Disconnect and reconnect recover without leaving a stale helper process.
6. Chrome, Edge, Discord, Zoom, and another camera client can independently select the device.
7. Uninstall removes the virtual-camera registration and native COM registration.
8. Updating from the previous MSI replaces the existing installation without creating a duplicate entry.

## References

- Microsoft, `IMFVirtualCamera`: https://learn.microsoft.com/en-us/windows/win32/api/mfvirtualcamera/nn-mfvirtualcamera-imfvirtualcamera
- Microsoft, `MFCreateVirtualCamera`: https://learn.microsoft.com/en-us/windows/win32/api/mfvirtualcamera/nf-mfvirtualcamera-mfcreatevirtualcamera
- Microsoft, Windows-Camera Virtual Camera sample: https://github.com/microsoft/Windows-Camera
