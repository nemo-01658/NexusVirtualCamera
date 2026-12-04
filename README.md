# Nexus Virtual Camera

Nexus Virtual Camera is a standalone Windows 11 virtual-camera application. It wraps a selected Windows camera as an independent Nexus camera device for Windows Camera, Chrome, Discord, Zoom, and other camera clients.

## Standalone workflow

Nexus is its own WPF application, native Media Foundation camera bridge, and WiX installer. It does not require another application, plugin, project file, or external service.

1. Install Nexus Virtual Camera.
2. Connect the Windows camera you want to use.
3. Select the camera in the **Input source** panel.
4. Confirm the live preview.
5. Press **Start camera**.
6. Select **Nexus Virtual Camera** in the destination application.

The **Scenes** panel lets you create named scenes, assign a camera source, and switch between saved camera sources without leaving Nexus. Scenes are stored per user under the local application-data folder. A scene can also hold a video-file preview and sound settings; the current native virtual-camera bridge only outputs real camera devices, so video-file output requires the planned media-source bridge extension.

The app automatically refreshes camera devices, preserves the selected device during reconnects, and reports runtime activity in the expandable Diagnostics panel.

## Features

- Enumerates available Windows video capture devices.
- Shows a live preview from the selected real camera.
- Exposes the selected source as an independent Windows virtual-camera device.
- Handles camera disconnect, reconnect, and manual source switching.
- Displays input resolution and frame-rate capabilities.
- Provides internal scene management with camera source assignment.
- Provides video-file preview selection and per-scene volume/mute controls.
- Provides Start, Stop, Refresh, Update, and Diagnostics controls.
- Uses a stable MSI upgrade path so newer releases replace the existing installation instead of creating duplicate installations.

## Architecture

The device layer uses the Windows 11 Media Foundation virtual-camera API (`MFCreateVirtualCamera` / `IMFVirtualCamera`) and a registered native custom Media Foundation media source. The native source wraps the associated Windows camera source without screen capture or synthetic frames.

The repository contains:

- `src/MicrosoftVirtualCamera`: the native Media Foundation virtual-camera foundation, registration helper, and preserved sample projects.
- `src/Shared/CameraKsPropertyHelper`: the shared native dependency.
- `src/NexusVirtualCamera.App`: the .NET 10 WPF standalone dashboard.
- `installer`: the WiX v4 per-machine x64 installer.
- `docs`: architecture, build, compatibility, status, and test documentation.

## Requirements

- Windows 11 build 26100 or newer, x64.
- Visual Studio with Desktop C++ workload.
- .NET 10 Windows Desktop tooling.
- Windows 11 SDK 26100.
- WiX Toolset v4 for local MSI builds.
- A Windows camera device and permission for the application to access it.

## Updating an installed version

Use **Update app** to download the MSI from the latest GitHub release. The installer retains one stable WiX `UpgradeCode`, uses monotonic MSI versions, and runs through `msiexec.exe`. A newer release therefore performs a major upgrade over the existing installation instead of creating a duplicate installation. Accept the administrator approval prompt if Windows requests one.

## Build on Windows

1. Open `src/MicrosoftVirtualCamera/VirtualCameraSample.sln` in Visual Studio.
2. Restore packages and build the native projects in `Release|x64`.
3. Build `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj` in `Release|x64`.
4. Confirm the native bridge and media-source DLLs are beside the WPF executable.
5. Build `installer/NexusVirtualCamera.Installer.wixproj` with WiX v4.
6. Install the resulting MSI elevated.
7. Start Nexus, select a camera, press **Start camera**, and verify the device in Windows Camera and a browser camera picker.
8. Create two scenes, assign different camera sources, switch between them, and verify the preview/output follows the active scene.
9. Test disconnect/reconnect, manual camera switching, repeated Start/Stop, update, uninstall, and clean reinstall.

## GitHub Actions release

`.github/workflows/windows-release.yml` runs on a Windows runner for manual dispatch or a `v*` tag. It restores dependencies, builds Release|x64, verifies the native payload, builds the WiX MSI, validates `NexusVirtualCamera-Setup.msi`, and uploads the release artifact and build logs. MSI versions advance with release tags so WiX `MajorUpgrade` can replace the previous installation.

The current published release is [v0.1.2](https://github.com/nemo-01658/NexusVirtualCamera/releases/tag/v0.1.2). Download the installer from [NexusVirtualCamera-Setup.msi](https://github.com/nemo-01658/NexusVirtualCamera/releases/download/v0.1.2/NexusVirtualCamera-Setup.msi).

## Validation status

Windows compilation and MSI generation are validated by GitHub Actions. Actual camera registration, device enumeration, browser camera selection, reconnect behavior, and uninstall cleanup must still be verified on a Windows 11 machine with a real camera device.

The Linux sandbox does not contain Visual Studio, MSBuild, the Windows SDK, .NET Windows Desktop targeting packs, WiX, or a Windows camera frame-server environment.

## Attribution

The native virtual-camera device implementation under `src/MicrosoftVirtualCamera` is derived from Microsoft's MIT-licensed Windows-Camera sample. See `src/MicrosoftVirtualCamera/README.md` and the repository license for attribution and upstream build requirements.
