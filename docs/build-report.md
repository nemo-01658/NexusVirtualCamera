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

## Local build limitation

No Release build was executed in the Linux sandbox because it does not provide Visual Studio, MSBuild, the Windows SDK, .NET Windows Desktop targeting packs, or WiX Toolset v4. The absence of those tools is an environment limitation, not a successful-build result.

## GitHub Actions attempt

Run `47324125259` reached the Windows 2025 runner but failed during the native NuGet restore step with `NU1213`: the explicit `Microsoft.Windows.SDK.NET.Ref` package reference was rejected as a `DotnetPlatform` package. The WPF project has since been corrected to use the Windows-version-qualified target framework `net10.0-windows10.0.26100.0` and the `WindowsSdkPackageVersion` property instead of an explicit package reference.

Run `47324609761` confirmed that restore then passed, but native compilation failed on the Windows 2025/Visual Studio 18 image because the preserved UWP projects require the Visual Studio 2022 `v143` UWP toolchain. The workflow now uses `windows-2022`, which supplies that toolchain. No compiler, MSI, or runtime result was produced by either failed run.

Run `47325102495` used the VS2022 image and reached the native sources. It exposed one source-level error: `MF_E_INVALID_STATE_TRANSITION` was used by the existing cleanup hardening without including `mferror.h`. The missing include has been added; the async-method message and .NET 10/Visual Studio compatibility message were warnings, while the undeclared identifier caused the failure.

Run `47326088979` passed the native source compilation checks for the Nexus components but the complete legacy solution subsequently failed in `VirtualCameraManager_App` because its sample temporary signing certificate is absent. The release workflow now builds only `CameraKsPropertyHelper`, `VirtualCameraMediaSource`, and `VirtualCameraManager_WinRT`, which are the required native DLL projects for Nexus, and skips unrelated sample packaging/MSI projects.

Run `47326678450` successfully completed the focused native build and WPF restore, then failed because the restore did not include the `win-x64` runtime target requested by the build (`NETSDK1047`). The workflow now restores the WPF project with `--runtime win-x64`.

Run `47327139737` confirmed the runtime restore correction but the .NET CLI attempted to evaluate the VCXPROJ project reference and could not find `Microsoft.Cpp.Default.props`. The WPF project now supports disabling native project-reference evaluation for the workflow after the native DLLs have already been built; the normal project-reference path remains available for Visual Studio builds.

Run `47327603163` successfully completed both native compilation and WPF compilation. Verification failed because the release build's `win-x64` runtime output directory was not included in the expected path. The workflow verifier and WiX `AppOutputDir` now include that directory.

Run `47328084727` confirmed the corrected runtime directory but showed that the WPF post-build copy target did not place the native DLLs beside the executable in the CLI build. The workflow now copies the two already-verified native DLLs from `src/MicrosoftVirtualCamera/x64/Release` into the WPF runtime directory before checking the payload.

Run `47328592376` showed that direct MSBuild placed `VirtualCameraManager_WinRT.dll` under `src/MicrosoftVirtualCamera/x64/Release/VirtualCameraManager_WinRT`, while `VirtualCameraMediaSource.dll` remained at the release root. The workflow now normalizes the manager DLL into the existing shared native payload directory before verification and WiX packaging.

## Required Windows Release build

On Windows 11 24H2 build 26100 or newer, install Visual Studio with Desktop development with C++, Windows SDK 26100, .NET 10 Windows Desktop tooling, and WiX Toolset v4. Restore packages, build `src/MicrosoftVirtualCamera/VirtualCameraSample.sln` in Release|x64, build `src/NexusVirtualCamera.App/NexusVirtualCamera.App.csproj` in Release|x64, then build `installer/NexusVirtualCamera.Installer.wixproj`.

The Windows build report must record compiler/tool versions, native linker output, WPF publish/build output, native DLL locations, MSI path, and any warnings or errors. This report intentionally does not claim that `NexusVirtualCamera-Setup.msi` exists until that Windows build is executed.

## Automated Windows workflow

`.github/workflows/windows-release.yml` provides the requested Windows build path. On a Windows runner it restores the legacy native NuGet packages, restores and builds the WPF project, verifies `NexusVirtualCamera.exe`, `VirtualCameraManager_WinRT.dll`, and `VirtualCameraMediaSource.dll`, builds WiX, requires `NexusVirtualCamera-Setup.msi`, copies the MSI and reports into `Release/NexusVirtualCamera`, and uploads the release directory and build binary logs as GitHub Actions artifacts. A corrected workflow run is still required after the restore fix.
