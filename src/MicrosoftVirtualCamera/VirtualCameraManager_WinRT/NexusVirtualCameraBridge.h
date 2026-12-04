#pragma once

#include <cstdint>
#include <windows.h>

extern "C"
{
    // Creates a CameraWrapper virtual camera using the existing
    // VirtualCameraRegistrar implementation. The source symbolic link must
    // identify the selected camera (or another real capture device).
    __declspec(dllexport) HRESULT NexusVCam_Create(
        _In_ LPCWSTR friendlyName,
        _In_ LPCWSTR wrappedCameraSymbolicLink,
        _In_ int32_t lifetime,
        _Out_ uint64_t* handle);

    // Creates a software-composited virtual camera backed by SimpleMediaSource
    // reading live frames from the shared Nexus frame buffer.
    __declspec(dllexport) HRESULT NexusVCam_CreateComposited(
        _In_ LPCWSTR friendlyName,
        _In_ int32_t lifetime,
        _Out_ uint64_t* handle);

    __declspec(dllexport) HRESULT NexusVCam_Start(
        _In_ uint64_t handle,
        _Out_writes_to_(symbolicLinkCapacity, *symbolicLinkLength) LPWSTR symbolicLink,
        _In_ uint32_t symbolicLinkCapacity,
        _Out_ uint32_t* symbolicLinkLength);

    __declspec(dllexport) HRESULT NexusVCam_Stop(_In_ uint64_t handle);
    __declspec(dllexport) HRESULT NexusVCam_Remove(_In_ uint64_t handle);
    __declspec(dllexport) HRESULT NexusVCam_Destroy(_In_ uint64_t handle);
}
