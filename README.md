# Nexus Virtual Camera

Nexus Virtual Camera is a standalone Windows 11 virtual-camera application. It exposes a selected Windows camera as an independent Nexus camera device and can optionally integrate with OBS Studio for scene and source control. OBS is not required to install or run the core application.

## Standalone project model

Nexus is its own application, native camera bridge, and WiX installer. It does not run inside OBS, require an OBS plugin, or depend on an OBS project file. The core workflow is:

1. Install Nexus Virtual Camera.
2. Select any available Windows camera in Nexus.
3. Start the Nexus virtual-camera output.
4. Select **Nexus Virtual Camera** in Windows Camera, Chrome, Discord, Zoom, or another camera client.

OBS Virtual Camera and the optional OBS WebSocket panel are supported integrations for users who want OBS scenes as their camera source; they are not required for the standalone workflow.

## Features

- Wraps a selected Windows camera, including OBS Virtual Camera, as an independent Nexus Virtual Camera device.
- Shows a live input preview and automatically reconnects when the selected camera is restarted.
- Connects to OBS Studio through OBS WebSocket 5 to switch scenes and enable or hide sources in the selected scene.
- Provides camera discovery, supported input formats, resolution/frame-rate capability display, Start/Stop controls, and an expandable Diagnostics panel.
- Downloads the latest MSI from the GitHub release channel through the **Update app** button.

## Architecture

The device layer uses the Windows 11 Media Foundation virtual-camera API (`MFCreateVirtualCamera` / `IMFVirtualCamera`) and a registered native custom Media Foundation media source. This is required because a normal WPF process cannot register itself as a webcam. The native source is based on Microsoft's official Windows-Camera Virtual Camera sample and uses the associated-camera-source path to wrap the selected input without a screen-capture workaround.

The current source snapshot contains:

- `src/MicrosoftVirtualCamera`: the native Media Foundation custom media source, registration helper, test project, and MSI project from Microsoft's official sample.
- `src/Shared/CameraKsPropertyHelper`: the shared native dependency referenced by the existing solution and WinRT manager projects.
- `docs/implementation-notes.md`: the Nexus-specific architecture, OBS input path, version behavior, and release validation gate.
- `docs/source-code-gap-analysis.md` and `docs/implementation-status.md`: the file-level audit and incremental implementation record.
- `docs/windows-compatibility.md`: the supported Windows build floor and rationale.
- `src/NexusVirtualCamera.App`: the .NET 10 WPF dashboard targeting `net10.0-windows10.0.26100.0`, with OBS preview, reconnect logic, and native bridge client.
- `src/NexusVirtualCamera.App/Services/ObsWebSocketService.cs`: the dependency-free OBS WebSocket 5 client used for scene and source management.
- `src/NexusVirtualCamera.App/Models/ObsModels.cs`: scene and scene-item models used by the OBS controls.
- `installer`: the WiX v4 source for the Nexus MSI.

The source implementation and installer definition are present. Windows compilation and MSI generation have been completed by the public GitHub Actions workflow; device registration and end-to-end camera validation remain Windows runtime gates and are not claimed as complete here.

## Requirements

- Windows 11 build 26100 or newer (Windows 11 24H2), x64.
- Visual Studio with Desktop C++ workload, .NET 10 Windows Desktop tooling, Windows 11 SDK 26100, and WiX Toolset v4.
- OBS Studio with OBS Virtual Camera started before selecting the input.

## OBS Studio setup

Nexus supports two OBS workflows. For a simple camera feed, start **OBS Virtual Camera** and select `OBS Virtual Camera` in the Nexus **Input source** panel. Nexus passes that real camera source through to the independent Nexus device; it does not capture the OBS window or generate synthetic frames.

For scene control, enable the OBS WebSocket server in OBS Studio:

1. Open **Tools > WebSocket Server Settings** in OBS Studio.
2. Enable **Enable WebSocket server**.
3. Keep the default port `4455`, or use the same port in Nexus.
4. If authentication is enabled, copy the OBS WebSocket password into Nexus.
5. In Nexus, open the **OBS Studio** panel, enter the host (normally `127.0.0.1`), port, and password, then select **Connect OBS**.

After connecting, Nexus loads the OBS scene list. Selecting a scene switches OBS to that scene and loads its sources. Use the checkboxes under **Visible sources in selected scene** to show or hide individual scene sources. The OBS WebSocket connection is optional; the normal Windows camera workflow works without it.

## Updating an installed version

Use **Update app** to download the MSI from the latest GitHub release. The installer keeps one stable WiX `UpgradeCode`, uses monotonic MSI versions, and runs through `msiexec.exe`, so a newer release performs a major upgrade over the existing installation instead of creating a duplicate installation. The app closes before installation starts. If Windows asks for administrator approval, accept the UAC prompt.

## Build on Windows

1. Open `src/MicrosoftVirtualCamera/VirtualCameraSample.sln` in Visual Studio.
2. Restore NuGet packages and build the native Microsoft foundation, `VirtualCameraMediaSource`, `CameraKsPropertyHelper`, and `VirtualCameraManager_WinRT` in Release|x64.
3. Build `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj` in Release|x64. Confirm the native bridge and media-source DLLs are beside the application output.
4. Build `installer/NexusVirtualCamera.Installer.wixproj` with WiX v4. Install the resulting MSI elevated.
5. Start OBS Virtual Camera, launch Nexus, select the OBS device, and press **Start Camera**.
6. Verify the independent Nexus device in Windows Camera and Chrome. The WPF preview alone is not sufficient validation.
7. Test OBS shutdown/restart, reconnect, manual camera switching, repeated Start/Stop, upgrade, uninstall, and clean reinstall. Record results in `docs/implementation-status.md`.

## GitHub Actions Windows release

`.github/workflows/windows-release.yml` runs on a Windows runner for manual dispatch or a `v*` tag. It restores the native and WPF dependencies, builds Release|x64, verifies the native DLL payload, builds the WiX package, requires the exact `NexusVirtualCamera-Setup.msi` output, and uploads `NexusVirtualCamera-Windows-Release`. MSI versions advance with release tags so WiX `MajorUpgrade` can replace the previous installation. The workflow also uploads native and installer MSBuild binary logs. The public repository is [nemo-01658/NexusVirtualCamera](https://github.com/nemo-01658/NexusVirtualCamera), and the current release is [v0.1.2](https://github.com/nemo-01658/NexusVirtualCamera/releases/tag/v0.1.2).

## v0.1.2 project delivery

The v0.1.2 release includes the OBS WebSocket scene/source controls, the collapsible Diagnostics panel, and the corrected MSI update path. The MSI was built and verified by GitHub Actions before publication. The release is available at [NexusVirtualCamera-Setup.msi](https://github.com/nemo-01658/NexusVirtualCamera/releases/download/v0.1.2/NexusVirtualCamera-Setup.msi).

## Important limitation of this repository snapshot

This source tree was prepared in a Linux sandbox that does not contain Visual Studio, MSBuild, the Windows SDK, .NET Windows Desktop tooling, WiX, OBS Studio, or a Windows camera frame-server environment. Compilation, MSI generation, and end-to-end device enumeration therefore must be performed on Windows. No claim is made here that release binaries exist or that the virtual device has been validated in Windows applications.

## Attribution

The native virtual-camera device implementation under `src/MicrosoftVirtualCamera` is derived from Microsoft's MIT-licensed Windows-Camera sample. See `src/MicrosoftVirtualCamera/README.md` and the repository license for attribution and the upstream build requirements.
