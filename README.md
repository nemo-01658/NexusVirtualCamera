# Nexus Virtual Camera

Nexus Virtual Camera is a Windows 11 virtual-camera application that exposes a selected camera source, including OBS Virtual Camera, as an independent Windows camera device.

## Architecture

The device layer uses the Windows 11 Media Foundation virtual-camera API (`MFCreateVirtualCamera` / `IMFVirtualCamera`) and a registered native custom Media Foundation media source. This is required because a normal WPF process cannot register itself as a webcam. The native source is based on Microsoft's official Windows-Camera Virtual Camera sample and uses the associated-camera-source path to wrap the selected input without a screen-capture workaround.

The current source snapshot contains:

- `src/MicrosoftVirtualCamera`: the native Media Foundation custom media source, registration helper, test project, and MSI project from Microsoft's official sample.
- `src/Shared/CameraKsPropertyHelper`: the shared native dependency referenced by the existing solution and WinRT manager projects.
- `docs/implementation-notes.md`: the Nexus-specific architecture, OBS input path, version behavior, and release validation gate.
- `docs/source-code-gap-analysis.md` and `docs/implementation-status.md`: the file-level audit and incremental implementation record.
- `docs/windows-compatibility.md`: the supported Windows build floor and rationale.
- `src/NexusVirtualCamera.App`: the .NET 10 WPF dashboard targeting `net10.0-windows10.0.26100.0`, with OBS preview, reconnect logic, and native bridge client.
- `installer`: the WiX v4 source for the Nexus MSI.

The source implementation and installer definition are present. Windows compilation and MSI generation have been completed by the public GitHub Actions workflow; device registration and end-to-end camera validation remain Windows runtime gates and are not claimed as complete here.

## Requirements

- Windows 11 build 26100 or newer (Windows 11 24H2), x64.
- Visual Studio with Desktop C++ workload, .NET 10 Windows Desktop tooling, Windows 11 SDK 26100, and WiX Toolset v4.
- OBS Studio with OBS Virtual Camera started before selecting the input.

## Build on Windows

1. Open `src/MicrosoftVirtualCamera/VirtualCameraSample.sln` in Visual Studio.
2. Restore NuGet packages and build the native Microsoft foundation, `VirtualCameraMediaSource`, `CameraKsPropertyHelper`, and `VirtualCameraManager_WinRT` in Release|x64.
3. Build `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj` in Release|x64. Confirm the native bridge and media-source DLLs are beside the application output.
4. Build `installer/NexusVirtualCamera.Installer.wixproj` with WiX v4. Install the resulting MSI elevated.
5. Start OBS Virtual Camera, launch Nexus, select the OBS device, and press **Start Camera**.
6. Verify the independent Nexus device in Windows Camera and Chrome. The WPF preview alone is not sufficient validation.
7. Test OBS shutdown/restart, reconnect, manual camera switching, repeated Start/Stop, upgrade, uninstall, and clean reinstall. Record results in `docs/implementation-status.md`.

## GitHub Actions Windows release

`.github/workflows/windows-release.yml` runs on a Windows runner for manual dispatch or a `v*` tag. It restores the native and WPF dependencies, builds Release|x64, verifies the native DLL payload, builds the WiX package, requires the exact `NexusVirtualCamera-Setup.msi` output, and uploads `NexusVirtualCamera-Windows-Release`. The workflow also uploads native and installer MSBuild binary logs. The public repository is [nemo-01658/NexusVirtualCamera](https://github.com/nemo-01658/NexusVirtualCamera), and successful run [47329860295](https://github.com/nemo-01658/NexusVirtualCamera/actions/runs/47329860295) produced and verified the MSI artifact.

## Important limitation of this repository snapshot

This source tree was prepared in a Linux sandbox that does not contain Visual Studio, MSBuild, the Windows SDK, .NET Windows Desktop tooling, WiX, OBS Studio, or a Windows camera frame-server environment. Compilation, MSI generation, and end-to-end device enumeration therefore must be performed on Windows. No claim is made here that release binaries exist or that the virtual device has been validated in Windows applications.

## Attribution

The native virtual-camera device implementation under `src/MicrosoftVirtualCamera` is derived from Microsoft's MIT-licensed Windows-Camera sample. See `src/MicrosoftVirtualCamera/README.md` and the repository license for attribution and the upstream build requirements.
