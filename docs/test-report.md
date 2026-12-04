# Nexus Virtual Camera — Test Report

**Status:** Build and MSI packaging passed; Windows runtime acceptance pending

## Static tests executed

The Linux sandbox successfully executed project XML parsing, source invariant checks, compatibility declaration checks, and final source-archive integrity checks. These checks verify source structure only; they do not activate Media Foundation or deliver video frames.

The first GitHub Actions Windows run (`47324125259`) failed during NuGet restore with `NU1213` before native compilation, WPF compilation, MSI generation, or runtime testing. This is recorded as a failed build attempt, not a passed test.

GitHub Actions run `47329860295` passed native compilation, WPF compilation, payload verification, WiX MSI compilation, and artifact upload on the Windows runner. The artifact contains a 385,024-byte `NexusVirtualCamera-Setup.msi`. This is not a runtime camera test.

## Tests not executed

The following require Windows 11 24H2 build 26100 or newer, x64, camera application, Media Foundation Frame Server, Windows Camera, and Chrome:

- Native Release compilation and linking.
- WiX MSI compilation.
- Clean installation and administrator elevation.
- Media-source CLSID registration and unregistration.
- camera device discovery through Windows device enumeration.
- Live selected camera `MediaCapture`/`MediaFrameReader` preview.
- Native CameraWrapper registration.
- Actual selected camera frames delivered through Nexus to Windows Camera.
- Nexus device visibility and actual video in Chrome.
- camera disconnect and restart recovery.
- Preservation of the original symbolic link with multiple camera-compatible devices.
- Manual camera switching.
- Repeated Start/Stop and failed Create/Start cleanup.
- Upgrade, uninstall, and clean reinstall.

No item in this section is marked passed. Final acceptance requires recording observed results, HRESULTs, device symbolic links, OS/build versions, selected camera version, Windows Camera result, Chrome result, and installer cleanup result in `docs/implementation-status.md`.
