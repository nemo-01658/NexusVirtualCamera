# Nexus Virtual Camera — Release Build Report

**Environment:** Linux sandbox, ARM64

## Source and packaging checks completed

The following checks were executed against the current source tree:

- XML parsing passed for all `.csproj`, `.wixproj`, and `.wxs` files.
- Reconnect source checks passed for transactional native startup, exact symbolic-link preservation, reconnect gating, and preview-before-native recovery.
- Preview checks passed for direct `BitmapSource.Create` conversion, PNG encoder removal, and converted bitmap cleanup.
- Native lifecycle source checks passed for `MFSTARTUP_FULL`, `MFShutdown`, HRESULT handling, and failed-start removal handling.
- WPF and native project minimum platform declarations both target `10.0.26100.0`.
- Source archive integrity and required-file inclusion checks passed.

## Build not executed in this environment

No Release build was executed because the sandbox does not provide Visual Studio, MSBuild, the Windows SDK, .NET Windows Desktop targeting packs, or WiX Toolset v4. The absence of those tools is an environment limitation, not a successful-build result.

## Required Windows Release build

On Windows 11 24H2 build 26100 or newer, install Visual Studio with Desktop development with C++, Windows SDK 26100, .NET 10 Windows Desktop tooling, and WiX Toolset v4. Restore packages, build `src/MicrosoftVirtualCamera/VirtualCameraSample.sln` in Release|x64, build `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj` in Release|x64, then build `installer/NexusVirtualCamera.Installer.wixproj`.

The Windows build report must record compiler/tool versions, native linker output, WPF publish/build output, native DLL locations, MSI path, and any warnings or errors. This report intentionally does not claim that `NexusVirtualCamera-Setup.msi` exists until that Windows build is executed.

## Automated Windows workflow

`.github/workflows/windows-release.yml` provides the requested Windows build path. On a Windows runner it restores the legacy native NuGet packages, restores and builds the WPF project, verifies `NexusVirtualCamera.exe`, `VirtualCameraManager_WinRT.dll`, and `VirtualCameraMediaSource.dll`, builds WiX, requires `NexusVirtualCamera-Setup.msi`, copies the MSI and reports into `Release/NexusVirtualCamera`, and uploads the release directory and build binary logs as GitHub Actions artifacts. The workflow is source-configured but has not executed here because this directory is not a Git worktree and no GitHub Actions runner is available in the sandbox.
