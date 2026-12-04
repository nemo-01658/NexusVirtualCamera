# Nexus Virtual Camera — Source-Code Gap Analysis

**Audit target:** `/home/ubuntu/NexusVirtualCamera`

**Audit date:** 2026-12-04

**Audit scope:** Native Media Foundation virtual-camera source, registrar/proxy, sample manager UI, installer projects, tests, project configuration, selected camera integration feasibility, and requested Nexus product requirements.

## Findings at a glance

The package contains the Microsoft Windows-Camera virtual-camera sample and its native associated-camera-source implementation. The important native foundation is present and should be preserved:

- `VirtualCameraMediaSource/VirtualCameraMediaSourceActivate.cpp` receives `MF_VIRTUALCAMERA_ASSOCIATED_CAMERA_SOURCES` when available and activates the associated source.
- `HWMediaSource` forwards the wrapped device source without synthesizing frames.
- `AugmentedMediaSource` selects a color capture or preview stream, forwards source events, and negotiates the current media type with the wrapped camera.
- `VirtualCameraRegistrar` calls `MFCreateVirtualCamera` and `AddDeviceSourceInfo`.
- `VirtualCameraProxy` implements start, stop, remove, and symbolic-link discovery.
- `VirtualCameraTest` contains native sample tests for synthetic, basic wrapper, and augmented wrapper modes.

The package is **not yet a complete Nexus application**. The visible application is a UWP sample, not a .NET 10 WPF desktop dashboard. The installer executable is an interactive sample/test harness, not a branded product installer. There is no Nexus-specific application layer that owns camera selection, preview, settings, reconnection, diagnostics, or release validation.

## Existing components and disposition

### Preserve unchanged unless a targeted bug fix is demonstrated

| Component | Current role | Disposition |
|---|---|---|
| `VirtualCameraMediaSource` | Native COM Media Foundation source and activation factory | Preserve. Add only targeted fixes required for Nexus format negotiation, logging, or recovery. |
| `HWMediaSource` | Basic passthrough wrapper | Preserve and use for the camera output path initially. |
| `AugmentedMediaSource` | One-stream color wrapper with media-type filtering and custom DDI sample code | Preserve as the optional path if Nexus needs filtering or custom controls. |
| `VirtualCameraMediaSourceActivate` | Chooses the associated-camera source or explicit symbolic-link fallback | Preserve. Validate both Windows 11 22621+ and the fallback path on the target OS. |
| `VirtualCameraRegistrar` | Creates a virtual camera and supplies `AddDeviceSourceInfo` | Reuse behind a Nexus service boundary. Add product-safe validation and lifecycle handling. |
| `VirtualCameraProxy` | Start/stop/remove wrapper around `IMFVirtualCamera` | Reuse, but audit idempotency and error cleanup before exposing it to WPF. |
| `VirtualCameraTest` | Native unit and stream tests | Preserve, extend with source-specific acceptance tests on Windows. |

### Replace or supersede at the application layer

| Component | Current state | Gap |
|---|---|---|
| `VirtualCameraManager_App` | UWP/XAML sample UI, package manifest, and sample controls | Does not satisfy the requested WPF/.NET 10 desktop application, branding, settings, or dashboard requirements. |
| `VirtualCameraSystray` | .NET Framework sample full-trust tray sidekick | Uses sample names and pipe identifiers. It is not integrated with a Nexus WPF lifecycle or settings model. |
| `VirtualCamera_Installer/main.cpp` | Interactive console menu for sample registration, testing, and removal | Not a product installer and not suitable as the primary Nexus UI or installer entry point. |
| `VirtualCamera_MSI/*.vdproj` | Sample MSI projects | Requires Nexus branding, product files, native COM registration, clean uninstall, upgrade behavior, architecture decisions, and validation. |

## Detailed requirement gaps

### 1. Proper Nexus-branded Windows desktop application — missing

There is no WPF project. The current app project is `VirtualCameraManager_App/VirtualCameraManager_App.csproj`, with `TargetPlatformIdentifier` set to `UAP`, `OutputType` set to `AppContainerExe`, and a UWP XAML target. It is not a .NET 10 WPF project and uses the sample identity `VirtualCameraManager_App`.

Required work:

- Add a separate Nexus WPF project targeting `net10.0-windows` with `<UseWPF>true</UseWPF>` and x64 runtime configuration.
- Keep the native sample projects and WinRT projection as dependencies rather than rewriting them.
- Add Nexus branding, application icon, dark dashboard, settings page, tray behavior, and structured MVVM-style view models.
- Add a product-specific application service that owns camera discovery, registration, preview, persistence, logging, and reconnect policy.

### 2. selected camera input selection — partial sample capability, product behavior missing

The sample UWP page calls `DeviceInformation.FindAllAsync(MediaDevice.GetVideoCaptureSelector())` and allows wrapping a generic camera. It does not:

- Identify selected camera reliably by friendly name plus device metadata.
- Prefer or remember the selected camera device.
- Reject Nexus itself and other virtual-camera cycles.
- Expose a Nexus input model with symbolic link, friendly name, capabilities, and availability state.
- Handle duplicate or stale camera device entries.

Required work:

- Enumerate camera devices through Windows device enumeration APIs in the WPF-facing layer.
- Detect selected camera using stable device properties where available, with friendly-name matching only as a fallback.
- Persist the selected symbolic link and revalidate it before registration.
- Exclude Nexus Virtual Camera and any device already owned by the current Nexus instance.

### 3. selected camera-to-native output path — native path exists, Nexus ownership missing

The existing architecture can use `VirtualCameraKind::CameraWrapper` with `AddDeviceSourceInfo`. `VirtualCameraMediaSourceActivate` first attempts to retrieve the associated camera source from Frame Server and then constructs `HWMediaSource`, which forwards samples from the wrapped source. This is the correct non-synthetic path and does not require copying frames through WPF.

The missing product work is the lifecycle around it:

- The WPF service must pass the selected selected camera symbolic link to `VirtualCameraRegistrar`.
- Nexus must always select `CameraWrapper` for a real camera output; `Synthetic` must not be exposed as a production output mode.
- Activation must be tested with the actual selected camera, not merely with the sample's synthetic mode or a physical camera.
- The product must surface activation failures from the native source with actionable diagnostics.

No separate WPF-to-native frame-copy pipeline should be added unless Windows testing proves the associated-source path cannot consume selected camera. Adding a second frame transport would add latency and unnecessary copies.

### 4. Start/Stop and registration lifecycle — native primitive exists, product lifecycle incomplete

`VirtualCameraRegistrar` calls `MFCreateVirtualCamera`, sets the wrapper kind, calls `AddDeviceSourceInfo`, and returns a `VirtualCameraProxy`. `VirtualCameraProxy` exposes `EnableVirtualCamera`, `DisableVirtualCamera`, and `RemoveVirtualCamera`.

Gaps:

- No Nexus service serializes concurrent start/stop/remove operations.
- Stop and remove are not treated as idempotent product operations.
- Failure between `Start`, symbolic-link retrieval, and preview initialization can leave an active device without a corresponding UI state.
- The app does not have a product-owned persisted registration record.
- Reopening an existing system-lifetime camera is tied to the sample's UWP state model.
- The UWP IDL hides `AllUsers`; a desktop app can choose current-user or all-users deliberately, but the installer and elevation policy are not implemented.

Required work:

- Define a state machine such as `Disconnected`, `InputAvailable`, `Registering`, `Running`, `Stopping`, `ReconnectPending`, and `Faulted`.
- Use a single asynchronous command gate for registration and cleanup.
- On partial failure, stop, remove, and shut down the native object before reporting failure.
- Use current-user/session access by default and request elevation only for explicit all-user installation behavior.

### 5. Live preview — sample output preview only, Nexus dashboard missing

`VirtualCameraControl.xaml.cs` previews the already-created virtual camera through `MediaCapture` and `MediaPlayer`. It does not provide a Nexus dashboard preview of the selected camera input before output registration, nor does it manage preview ownership in a desktop WPF lifecycle.

Required work:

- Provide a WPF preview for the selected camera input using Windows MediaCapture/Media Foundation-compatible desktop APIs.
- Keep preview initialization separate from virtual-camera output registration so preview failure cannot silently be mistaken for output success.
- Make preview shutdown deterministic before device removal.
- Test that the output device remains usable by another application while the dashboard preview is open.

### 6. Resolution and FPS — native negotiation exists, UI and capability model missing

`AugmentedMediaSource::Start` reads the requested output media type and calls `SetCurrentMediaType` on the wrapped source handler. The sample does not expose a product-level list of supported resolution/FPS combinations, nor does it guarantee that selected camera exposes every requested combination.

Required work:

- Query media types from the selected selected camera source.
- Present only combinations supported by the source and the wrapper path.
- Use exact frame-size and frame-rate attributes when starting the output.
- If the source rejects the requested type, fall back to the closest supported type and report the actual active format.
- Verify 480p, 720p, 1080p and 15/30/60 FPS combinations on the target selected camera build rather than assuming support.

### 7. Automatic reconnection — missing

The native sources forward `MEError` and source events, but there is no Nexus reconnect controller. `HWMediaSource` and `AugmentedMediaSource` do not independently recreate a disconnected camera device or re-register the virtual camera. The current sample UI refreshes lists after generic failures but has no bounded retry policy.

Required work:

- Monitor source/device arrival and removal events.
- Detect camera disconnect, restart, and symbolic-link changes.
- Stop the old virtual-camera source cleanly after a terminal source error.
- Re-enumerate selected camera, select the persisted device or a unique replacement, recreate the virtual-camera object with the same product identity, and start it.
- Use bounded exponential backoff with cancellation and a visible retry status.
- Avoid reconnect loops when the user explicitly pressed Stop.

### 8. Native error handling and diagnostics — partial

The native code uses WIL failure macros and debug logging, which is useful during development. However:

- There is no Nexus log sink or per-session diagnostic file.
- The sample contains intentional unsupported `E_NOTIMPL` paths in custom KS method/event handling and a `SimpleMediaSource` service path. These must be classified as intentionally unsupported or removed from the production path; they must not be treated as complete feature implementations.
- Some event error paths only queue `MEError`; the application has no structured translation from HRESULT to user-visible state.
- The source startup code attempts to open a sample-named pipe, `\\.\pipe\pipe\ContosoVCamPipeStart`, but the Nexus app does not own or consume that protocol.

Required work:

- Replace sample pipe names and sample diagnostics in the product path.
- Add a native/application diagnostic bridge with HRESULT, stage, source device, and retry context.
- Preserve useful WIL logging while adding a Nexus log file and Windows Event Log option if needed.
- Audit every `E_NOTIMPL` occurrence against the production interface contract.

### 9. Installer and uninstaller — sample infrastructure only

`VirtualCamera_MSI_x64.vdproj` and `VirtualCamera_MSI_arm64.vdproj` exist, but the package is a sample solution. `VirtualCamera_Installer` is a console test/install tool that presents interactive menus and includes sample test code. It is not a complete Nexus installer.

Required work:

- Decide x64-first release scope and keep ARM64 separate until x64 is validated.
- Package the native media-source DLL, required native dependencies, Nexus WPF application, configuration, and any tray component.
- Register the media-source CLSID with the correct architecture and threading model.
- Install the application and create shortcuts/startup behavior without requiring administrator rights unless needed.
- Uninstall active Nexus virtual-camera instances before removing the native COM registration.
- Remove persisted device registrations, services, tray processes, logs, and application files according to uninstall policy.
- Test install, upgrade, repair, rollback, and uninstall on a clean Windows 11 machine.

### 10. Build integrity — currently incomplete in the delivered package

The copied sample solution references `..\Shared\CameraKsPropertyHelper\CameraKsPropertyHelper.vcxproj`, but the delivered package contains no `src/Shared` directory. The package therefore cannot be assumed to build as delivered.

Additional configuration concerns:

- The native project files currently use Windows SDK `10.0.26100.0` in several places, while the documented minimum runtime is Windows 11 22000. The build SDK version and minimum runtime need to be intentionally separated and validated.
- `VirtualCameraMediaSource.vcxproj` contains an old `TargetFrameworkVersion` value even though it is a native project; this should be reviewed on Windows rather than changed blindly.
- The existing UWP project uses `Microsoft.NETCore.UniversalWindowsPlatform` and is not a usable .NET 10 WPF base.
- No Nexus solution/project includes the requested WPF application or product installer integration.

## Recommended implementation order

1. On Windows 11, restore the missing shared sample dependency and build the untouched native sample projects and native tests.
2. Create the separate `NexusVirtualCamera.App` WPF/.NET 10 project without changing the native Media Foundation classes.
3. Add a desktop interop/service layer over `VirtualCameraRegistrar` and `VirtualCameraProxy`.
4. Implement camera enumeration and camera selection, explicitly choosing `CameraWrapper` for production output.
5. Implement preview and format capability discovery.
6. Implement guarded start/stop/remove state transitions and persisted settings.
7. Add source/device event monitoring and bounded selected camera reconnection.
8. Replace the sample installer experience with a branded installer that deploys the native COM media source and WPF app.
9. Run native tests, then the complete camera-to-Nexus acceptance matrix on Windows 11.
10. Only after Windows Camera and at least one browser picker display the actual camera feed should the project be marked complete.

## Verification status in the current session

The current execution environment is a Linux sandbox. It has no Visual Studio, Windows SDK, .NET SDK, camera application, Windows camera frame server, or Windows Camera application. Therefore:

- No Windows compilation has been performed.
- No native DLL has been registered.
- No camera device has been enumerated.
- No Nexus device has been created in Windows.
- No Windows Camera/browser end-to-end test has passed.

This report is a static source audit only. It does not claim any runtime feature is working.
