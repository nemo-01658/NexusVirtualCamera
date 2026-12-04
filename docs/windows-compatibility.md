# Nexus Virtual Camera — Windows Compatibility

## Supported minimum

The complete Nexus Virtual Camera package targets Windows 11 build **26100 or newer**. Build 26100 is the Windows 11 24H2 SDK/build family used by the existing native `VirtualCameraManager_WinRT` project.

The minimum is determined by the native Media Foundation virtual-camera implementation, not by the WPF dashboard alone. The native project declares both `WindowsTargetPlatformVersion` and `WindowsTargetPlatformMinVersion` as `10.0.26100.0`. The WPF project is aligned to the same `TargetPlatformMinVersion` so the installer does not present a package as supported on a Windows build where the preserved native foundation has not been validated.

The package is x64. The Windows test machine must therefore run a supported x64 Windows 11 build and have the matching Windows SDK, Visual Studio C++ toolchain, .NET 10 Windows Desktop targeting/runtime support, and camera application with selected camera.

## Why the target was not lowered

The WPF APIs used for discovery and preview may be available on earlier Windows 11 builds, but that does not establish compatibility for the complete package. The virtual-camera registration and associated-camera-source path depends on the existing native project and its declared SDK floor. Lowering only the WPF declaration would create a misleading compatibility claim and could allow installation on a system where the native component is unsupported or untested.

A future compatibility change would require a Windows build matrix covering native compilation, `MFCreateVirtualCamera`, associated-camera-source activation, selected camera frame delivery, Windows Camera, browser camera enumeration, device removal, and uninstall cleanup on each proposed minimum build.

## Acceptance environment

For final acceptance, use Windows 11 24H2 build 26100 or newer. Record the exact OS build, SDK version, Visual Studio version, .NET SDK/runtime version, selected camera version, architecture, installer version, and results for Windows Camera and Chrome. Do not report earlier Windows builds as supported without a separate native and runtime validation pass.
