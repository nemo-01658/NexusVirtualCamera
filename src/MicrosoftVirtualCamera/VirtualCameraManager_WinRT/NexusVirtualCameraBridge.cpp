#include "pch.h"
#include "NexusVirtualCameraBridge.h"
#include "VirtualCameraRegistrar.h"
#include "VirtualCameraProxy.h"
#include <mfapi.h>
#include <mutex>
#include <unordered_map>

namespace
{
    using Proxy = winrt::VirtualCameraManager_WinRT::VirtualCameraProxy;

    std::mutex g_mutex;
    std::unordered_map<uint64_t, Proxy> g_proxies;
    uint64_t g_nextHandle = 1;
    bool g_mediaFoundationStarted = false;

    HRESULT EnsureMediaFoundationLocked()
    {
        if (g_mediaFoundationStarted)
        {
            return S_OK;
        }

        const HRESULT result = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (SUCCEEDED(result))
        {
            g_mediaFoundationStarted = true;
        }
        return result;
    }

    HRESULT CopySymbolicLink(
        const Proxy& proxy,
        LPWSTR destination,
        uint32_t capacity,
        uint32_t* length)
    {
        if (destination == nullptr || length == nullptr || capacity == 0)
        {
            return E_INVALIDARG;
        }

        const auto value = proxy.SymbolicLink();
        const uint32_t required = static_cast<uint32_t>(value.size());
        *length = required;
        if (required + 1 > capacity)
        {
            destination[0] = L'\0';
            return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
        }

        wmemcpy(destination, value.c_str(), required);
        destination[required] = L'\0';
        return S_OK;
    }

    Proxy* FindProxy(uint64_t handle)
    {
        const auto iterator = g_proxies.find(handle);
        return iterator == g_proxies.end() ? nullptr : &iterator->second;
    }
}

extern "C" HRESULT NexusVCam_Create(
    LPCWSTR friendlyName,
    LPCWSTR wrappedCameraSymbolicLink,
    int32_t lifetime,
    uint64_t* handle)
{
    if (friendlyName == nullptr || wrappedCameraSymbolicLink == nullptr || handle == nullptr || friendlyName[0] == L'\0' || wrappedCameraSymbolicLink[0] == L'\0' || (lifetime != 0 && lifetime != 1))
    {
        return E_INVALIDARG;
    }

    *handle = 0;

    try
    {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
    }
    catch (const winrt::hresult_error& error)
    {
        // The P/Invoke thread may already have an apartment. RPC_E_CHANGED_MODE
        // is safe here because the existing apartment remains usable.
        if (error.code() != RPC_E_CHANGED_MODE)
        {
            return error.code();
        }
    }

    try
    {
        std::lock_guard lock(g_mutex);
        const HRESULT startupResult = EnsureMediaFoundationLocked();
        if (FAILED(startupResult))
        {
            return startupResult;
        }

        const auto proxy = winrt::VirtualCameraManager_WinRT::implementation::VirtualCameraRegistrar::RegisterNewVirtualCamera(
            winrt::VirtualCameraManager_WinRT::VirtualCameraKind::CameraWrapper,
            static_cast<winrt::VirtualCameraManager_WinRT::VirtualCameraLifetime>(lifetime),
            winrt::VirtualCameraManager_WinRT::VirtualCameraAccess::CurrentUser,
            winrt::hstring(friendlyName),
            winrt::hstring(wrappedCameraSymbolicLink));

        const uint64_t newHandle = g_nextHandle++;
        g_proxies.emplace(newHandle, proxy);
        *handle = newHandle;
        return S_OK;
    }
    catch (const winrt::hresult_error& error)
    {
        return error.code();
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" HRESULT NexusVCam_CreateComposited(
    LPCWSTR friendlyName,
    int32_t lifetime,
    uint64_t* handle)
{
    if (friendlyName == nullptr || handle == nullptr || friendlyName[0] == L'\0' || (lifetime != 0 && lifetime != 1))
    {
        return E_INVALIDARG;
    }

    *handle = 0;

    try
    {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
    }
    catch (const winrt::hresult_error& error)
    {
        if (error.code() != RPC_E_CHANGED_MODE)
        {
            return error.code();
        }
    }

    try
    {
        std::lock_guard lock(g_mutex);
        const HRESULT startupResult = EnsureMediaFoundationLocked();
        if (FAILED(startupResult))
        {
            return startupResult;
        }

        const auto proxy = winrt::VirtualCameraManager_WinRT::implementation::VirtualCameraRegistrar::RegisterNewVirtualCamera(
            winrt::VirtualCameraManager_WinRT::VirtualCameraKind::Synthetic,
            static_cast<winrt::VirtualCameraManager_WinRT::VirtualCameraLifetime>(lifetime),
            winrt::VirtualCameraManager_WinRT::VirtualCameraAccess::CurrentUser,
            winrt::hstring(friendlyName),
            winrt::hstring(L""));

        const uint64_t newHandle = g_nextHandle++;
        g_proxies.emplace(newHandle, proxy);
        *handle = newHandle;
        return S_OK;
    }
    catch (const winrt::hresult_error& error)
    {
        return error.code();
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" HRESULT NexusVCam_Start(
    uint64_t handle,
    LPWSTR symbolicLink,
    uint32_t symbolicLinkCapacity,
    uint32_t* symbolicLinkLength)
{
    if (symbolicLinkLength != nullptr)
    {
        *symbolicLinkLength = 0;
    }

    std::lock_guard lock(g_mutex);
    Proxy* proxy = FindProxy(handle);
    if (proxy == nullptr)
    {
        return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
    }

    try
    {
        proxy->EnableVirtualCamera();
        return CopySymbolicLink(*proxy, symbolicLink, symbolicLinkCapacity, symbolicLinkLength);
    }
    catch (const winrt::hresult_error& error)
    {
        return error.code();
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" HRESULT NexusVCam_Stop(uint64_t handle)
{
    std::lock_guard lock(g_mutex);
    Proxy* proxy = FindProxy(handle);
    if (proxy == nullptr)
    {
        return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
    }

    try
    {
        proxy->DisableVirtualCamera();
        return S_OK;
    }
    catch (const winrt::hresult_error& error)
    {
        return error.code();
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" HRESULT NexusVCam_Remove(uint64_t handle)
{
    std::lock_guard lock(g_mutex);
    Proxy* proxy = FindProxy(handle);
    if (proxy == nullptr)
    {
        return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
    }

    try
    {
        proxy->RemoveVirtualCamera();
        return S_OK;
    }
    catch (const winrt::hresult_error& error)
    {
        return error.code();
    }
    catch (...)
    {
        return E_FAIL;
    }
}

extern "C" HRESULT NexusVCam_Destroy(uint64_t handle)
{
    std::lock_guard lock(g_mutex);
    const auto iterator = g_proxies.find(handle);
    if (iterator == g_proxies.end())
    {
        return HRESULT_FROM_WIN32(ERROR_NOT_FOUND);
    }

    g_proxies.erase(iterator);
    if (g_proxies.empty() && g_mediaFoundationStarted)
    {
        MFShutdown();
        g_mediaFoundationStarted = false;
    }
    return S_OK;
}
