# Nexus Virtual Camera — Implementation Status

**Date:** 2026-12-04

## Implemented in the current increment

### Native foundation and bridge

- Restored `src/Shared/CameraKsPropertyHelper` from the upstream Microsoft Windows-Camera sample.
- Preserved the existing `VirtualCameraMediaSource`, `HWMediaSource`, `AugmentedMediaSource`, `VirtualCameraRegistrar`, `VirtualCameraProxy`, and `VirtualCamera_Installer` components.
- Added `NexusVirtualCameraBridge.h/.cpp` to the existing `VirtualCameraManager_WinRT` DLL. The bridge uses the existing registrar and proxy rather than introducing another virtual-camera implementation.
- Exported `NexusVCam_Create`, `NexusVCam_Start`, `NexusVCam_Stop`, `NexusVCam_Remove`, and `NexusVCam_Destroy` through the existing module-definition file.
- The bridge registers `VirtualCameraKind::CameraWrapper`, current-user access, and the selected selected camera symbolic link. No synthetic frame source is used.
- Added the bridge project files to `VirtualCameraSample.sln` without deleting Microsoft projects.
- Static audit confirmed the output path is the existing associated-source path: `MFCreateVirtualCamera` creates a software camera source, `AddDeviceSourceInfo` stores the selected camera symbolic link, activation requests `MF_VIRTUALCAMERA_ASSOCIATED_CAMERA_SOURCES`, and `HWMediaSource` wraps the resulting selected camera `IMFMediaSource`.
- Hardened bridge startup/shutdown serialization. Media Foundation now uses `MFSTARTUP_FULL`, startup is serialized with handle creation, and `MFShutdown` occurs after the last bridge handle is destroyed.
- Added validation for the only supported lifetime enum values and deterministic output initialization for native handles and symbolic-link lengths.

### Nexus WPF application

- Added `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj`, targeting `net10.0-windows10.0.26100.0`, x64, with a Windows 11 24H2 minimum platform version.
- Added a modern dark dashboard with camera selection, live preview, status indicator, Start/Stop controls, resolution/FPS capability display, and diagnostics.
- Added selected camera discovery through Windows device enumeration. Devices named `selected camera`, `selected camera Camera`, or `camera application Virtual Camera` are accepted; Nexus itself is excluded.
- Added actual `MediaCapture`/`MediaFrameReader` preview using the selected camera device. Frames are converted from `SoftwareBitmap` to WPF `BitmapSource`; no generated or synthetic frames are substituted.
- Added native P/Invoke lifecycle management and cleanup for create/start/stop/remove/destroy.
- Added reconnect polling that detects a missing camera device, tears down the current output, refreshes enumeration, and retries when the same symbolic link returns.
- Fixed reconnect state management by separating `_outputRequested` from `_nativeCamera`. Monitoring continues after output teardown, duplicate timer ticks are gated by `_reconnectInProgress`, the original symbolic link is preserved even after the observable device collection is cleared, and output is recreated when that device returns.
- Added active camera-switch handling: selecting a different camera device while output is running restarts the existing `CameraWrapper` against the new symbolic link.
- Made native startup transactional: `Create` and `Start` run on a temporary client, `_nativeCamera` is assigned only after both succeed, and failed candidates are disposed without replacing the existing handle. Reconnect attempts can therefore retry after failed registration or start.
- Refresh now keeps the desired symbolic link when output is requested, never falls back to another camera-compatible device, and restores the original selection only when that exact device returns.
- Reconnect restores `MediaCapture` preview first, then creates and starts the native output, avoiding concurrent preview/native initialization.
- Added deterministic post-build copying of the native bridge and media-source DLLs beside the WPF executable when the native x64 output exists.

### Preview performance

- Replaced per-frame PNG encoding and `BitmapImage` stream allocation with direct BGRA/PBGRA `BitmapSource.Create` conversion.
- Kept frame processing single-flight with the existing interlocked gate and coalesced WPF render dispatches so only the latest pending frame is displayed.
- Avoided disposing the frame-owned `SoftwareBitmap`; only a separately created converted bitmap is disposed by the preview service.
- Hardened `VirtualCameraProxy::RemoveVirtualCamera` so cleanup proceeds when `Stop` reports `MF_E_INVALID_STATE_TRANSITION` after a failed or never-started registration.

### Installer source

- Added `installer/NexusVirtualCamera.Installer.wixproj` and `installer/Package.wxs` for WiX v4.
- The package is per-machine and x64, has a stable upgrade code, major-upgrade behavior, Start Menu/Desktop shortcuts, standard Add/Remove Programs uninstall behavior, native DLL payloads, and registration for the existing `VirtualCameraMediaSource` CLSID.
- Installer source expects Release x64 native output under `src/MicrosoftVirtualCamera/x64/Release` and win-x64 WPF output under `src/NexusVirtualCamera.App/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64`.
- Added `docs/build-report.md` and `docs/test-report.md`; they separate completed source checks and Windows build/package validation from camera acceptance tests.
- Added `.github/workflows/windows-release.yml`. Run `47329860295` successfully built Release|x64 on `windows-2022`, validated the required native payloads, generated `NexusVirtualCamera-Setup.msi` (385,024 bytes), and uploaded the MSI plus build reports as `NexusVirtualCamera-Windows-Release`.

## Not yet validated and not claimed as working

- The Linux sandbox does not contain Visual Studio/MSBuild, the Windows SDK, .NET 10 Windows Desktop targeting packs, Media Foundation Frame Server, camera application, Windows Camera, or a browser camera picker.
- No Windows compilation has been run for the native bridge, WPF project, or WiX installer.
- No `NexusVirtualCamera-Setup.msi` has been generated in this sandbox because WiX and the Windows build toolchain are unavailable.
- The source tree is connected to the public repository `nemo-01658/NexusVirtualCamera`; the successful workflow run and artifact are documented above.
- No runtime test has confirmed that the camera feed is visible through the independently enumerated Nexus Virtual Camera device in Windows Camera.
- No browser camera-picker test has been run.
- Static review cannot prove that the Windows Frame Server activates the registered source or that external clients receive samples; this requires a Windows runtime test with selected camera and an external camera client.
- The resolution/FPS controls currently expose the formats reported by selected camera and document the requested preview setting; native output format selection remains governed by the wrapped selected camera source and the Windows client’s Media Foundation negotiation.
- The UI now labels resolution/FPS values as input capabilities and informational preview settings. They are not reported as applied native output settings.
- Added `docs/windows-compatibility.md`; the complete package now consistently declares Windows 11 build 26100 (24H2) or newer because the preserved native project already requires `10.0.26100.0`.

## Required Windows validation sequence

1. On Windows 11, install Visual Studio 2022/18 with Desktop development with C++, Windows 11 SDK 26100, .NET 10 SDK, .NET Windows Desktop Runtime/targeting pack, and WiX Toolset v4.
2. Restore NuGet packages and build `src/MicrosoftVirtualCamera/VirtualCameraSample.sln` in `Release|x64`, including `CameraKsPropertyHelper`, `VirtualCameraMediaSource`, and `VirtualCameraManager_WinRT`.
3. Build `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj` in `Release|x64` and confirm `VirtualCameraManager_WinRT.dll` and `VirtualCameraMediaSource.dll` are beside the executable.
4. Build `installer/NexusVirtualCamera.Installer.wixproj`; install the resulting MSI elevated. Confirm the existing media-source CLSID is registered and the install directory contains all native dependencies.
5. Start camera application and selected camera. Launch Nexus, select the camera device, confirm live preview, then Start Nexus Virtual Camera.
6. Open Windows Camera and verify the actual selected camera image is visible from the independent `Nexus Virtual Camera` device. Repeat in a browser camera picker.
7. Stop Nexus, uninstall from Apps/Programs, and verify the Nexus device and CLSID are removed without removing unrelated Microsoft sample components.
8. Record compiler versions, HRESULTs, device symbolic links, Windows Camera result, browser result, reconnect result, and uninstall result in this file before calling the project complete.

## Reconnect and performance acceptance checks

On Windows, run the output while selected camera is active, stop selected camera, and confirm the Nexus output stops without a stale registration or crash while the reconnect monitor remains active. Restart selected camera and confirm the same selected symbolic link is rediscovered and the Nexus output restarts automatically. Repeat with a different camera device source and with repeated Start/Stop cycles.

Use Windows Performance Recorder or Task Manager during preview to compare CPU usage before and after the direct BGRA conversion. Confirm that preview remains responsive, no unbounded dispatcher queue develops, and changing input resolution does not falsely update the native output capability claim. These are Windows runtime checks and are not complete in the current Linux sandbox.
