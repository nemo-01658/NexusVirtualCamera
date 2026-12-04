//
// Copyright (C) Microsoft Corporation. All rights reserved.
//
#include "pch.h"
#include <algorithm>
#include <cstring>

namespace
{
    void BuildSharedFramePath(_Out_writes_(MAX_PATH) WCHAR* pathOut)
    {
        WCHAR publicDir[MAX_PATH] = { 0 };
        DWORD copied = GetEnvironmentVariableW(L"PUBLIC", publicDir, MAX_PATH);
        if (copied == 0 || copied >= MAX_PATH)
        {
            wcscpy_s(publicDir, MAX_PATH, L"C:\\Users\\Public");
        }
        swprintf_s(pathOut, MAX_PATH, L"%s\\NexusVirtualCamera\\frame_buffer.bin", publicDir);
    }
}

SimpleFrameGenerator::~SimpleFrameGenerator()
{
    _CloseSharedBuffer();
}

void SimpleFrameGenerator::_CloseSharedBuffer()
{
    if (m_pMappedView != nullptr)
    {
        UnmapViewOfFile(m_pMappedView);
        m_pMappedView = nullptr;
    }
    if (m_hMapping != nullptr)
    {
        CloseHandle(m_hMapping);
        m_hMapping = nullptr;
    }
    if (m_hFile != INVALID_HANDLE_VALUE)
    {
        CloseHandle(m_hFile);
        m_hFile = INVALID_HANDLE_VALUE;
    }
    m_mappedSize = 0;
}

bool SimpleFrameGenerator::_EnsureSharedBufferMapped()
{
    if (m_pMappedView != nullptr)
    {
        const auto* header = reinterpret_cast<const NexusSharedFrameHeader*>(m_pMappedView);
        if (header->magic == NEXUS_FRAME_MAGIC && header->width > 0 && header->height > 0 &&
            header->width <= 3840 && header->height <= 2160)
        {
            const SIZE_T needed = sizeof(NexusSharedFrameHeader) + static_cast<SIZE_T>(header->stride) * header->height;
            if (needed <= m_mappedSize)
            {
                return true;
            }
        }
        _CloseSharedBuffer();
    }

    WCHAR path[MAX_PATH] = { 0 };
    BuildSharedFramePath(path);

    HANDLE hFile = CreateFileW(
        path,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE)
    {
        return false;
    }

    LARGE_INTEGER fileSize{};
    if (!GetFileSizeEx(hFile, &fileSize) || fileSize.QuadPart < static_cast<LONGLONG>(sizeof(NexusSharedFrameHeader)))
    {
        CloseHandle(hFile);
        return false;
    }

    HANDLE hMap = CreateFileMappingW(hFile, nullptr, PAGE_READONLY, 0, 0, nullptr);
    if (hMap == nullptr)
    {
        CloseHandle(hFile);
        return false;
    }

    const void* view = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, 0);
    if (view == nullptr)
    {
        CloseHandle(hMap);
        CloseHandle(hFile);
        return false;
    }

    m_hFile = hFile;
    m_hMapping = hMap;
    m_pMappedView = static_cast<const BYTE*>(view);
    m_mappedSize = static_cast<SIZE_T>(fileSize.QuadPart);
    return true;
}

bool SimpleFrameGenerator::TryReadConfiguredDimensions(_Out_ UINT32& width, _Out_ UINT32& height)
{
    width = 0;
    height = 0;

    WCHAR path[MAX_PATH] = { 0 };
    BuildSharedFramePath(path);

    HANDLE hFile = CreateFileW(
        path,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE)
    {
        return false;
    }

    NexusSharedFrameHeader header{};
    DWORD bytesRead = 0;
    const BOOL ok = ReadFile(hFile, &header, sizeof(header), &bytesRead, nullptr);
    CloseHandle(hFile);

    if (!ok || bytesRead < sizeof(header) || header.magic != NEXUS_FRAME_MAGIC)
    {
        return false;
    }

    if (header.width >= 160 && header.width <= 3840 && header.height >= 120 && header.height <= 2160)
    {
        width = header.width;
        height = header.height;
        return true;
    }
    return false;
}

HRESULT SimpleFrameGenerator::Initialize(_In_ IMFMediaType* pMediaType)
{
    RETURN_HR_IF_NULL(E_INVALIDARG, pMediaType);

    RETURN_IF_FAILED(pMediaType->GetGUID(MF_MT_SUBTYPE, &m_subType));
    if (m_subType != MFVideoFormat_RGB32 && m_subType != MFVideoFormat_NV12)
    {
        RETURN_HR_MSG(MF_E_UNSUPPORTED_FORMAT, "Unsupported format: %s", winrt::to_hstring(m_subType).data());
    }
    MFGetAttributeSize(pMediaType, MF_MT_FRAME_SIZE, &m_width, &m_height);

    return S_OK;
}

HRESULT SimpleFrameGenerator::CreateFrame(
    _Inout_updates_bytes_(len) BYTE* pBuf,
    _In_ DWORD len,
    _In_ LONG pitch,
    _In_ ULONG rgbMask)
{
    if (m_subType == MFVideoFormat_RGB32)
    {
        RETURN_IF_FAILED(_CreateRGB32Frame(pBuf, len, pitch, m_width, m_height, rgbMask));
    }
    else if (m_subType == MFVideoFormat_NV12)
    {
        DWORD frameBuffLen = m_width * m_height * 4;
        wil::unique_cotaskmem_ptr<BYTE[]> spBuff = wil::make_unique_cotaskmem_nothrow<BYTE[]>(frameBuffLen);
        RETURN_IF_NULL_ALLOC(spBuff.get());

        RETURN_IF_FAILED(_CreateRGB32Frame(spBuff.get(), frameBuffLen, m_width * 4, m_width, m_height, rgbMask));
        RETURN_IF_FAILED(RGB32ToNV12Frame(spBuff.get(), frameBuffLen, m_width * 4, m_width, m_height, pBuf, len, pitch));
    }
    else
    {
        return MF_E_UNSUPPORTED_FORMAT;
    }

    return S_OK;
}

HRESULT SimpleFrameGenerator::_CreateRGB32Frame(
    _Inout_updates_bytes_(len) BYTE* pBuf,
    _In_ DWORD len,
    _In_ LONG pitch,
    _In_ DWORD width,
    _In_ DWORD height,
    _In_ ULONG rgbMask)
{
    RETURN_HR_IF_NULL(E_INVALIDARG, pBuf);
    const LONG absPitch = pitch < 0 ? -pitch : pitch;
    if (len < (static_cast<DWORD>(absPitch) * height))
    {
        return HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
    }

    if (_EnsureSharedBufferMapped() && m_pMappedView != nullptr)
    {
        const auto* header = reinterpret_cast<const NexusSharedFrameHeader*>(m_pMappedView);
        if (header->magic == NEXUS_FRAME_MAGIC &&
            header->active == 1 &&
            header->width >= 160 && header->width <= 3840 &&
            header->height >= 120 && header->height <= 2160 &&
            header->stride >= header->width * 4)
        {
            const SIZE_T needed = sizeof(NexusSharedFrameHeader) + static_cast<SIZE_T>(header->stride) * header->height;
            if (needed <= m_mappedSize)
            {
                const BYTE* srcBase = m_pMappedView + sizeof(NexusSharedFrameHeader);
                const DWORD srcW = header->width;
                const DWORD srcH = header->height;
                const DWORD srcStride = header->stride;

                if (srcW == width && srcH == height)
                {
                    const DWORD copyBytes = width * 4;
                    for (DWORD r = 0; r < height; r++)
                    {
                        std::memcpy(pBuf + (static_cast<ptrdiff_t>(r) * pitch), srcBase + (static_cast<SIZE_T>(r) * srcStride), copyBytes);
                    }
                    return S_OK;
                }

                // Aspect-preserving letterbox/pillarbox scaling so output never stretches or distorts
                for (DWORD r = 0; r < height; r++)
                {
                    std::memset(pBuf + (static_cast<ptrdiff_t>(r) * pitch), 0, width * 4);
                }

                const double srcAspect = static_cast<double>(srcW) / static_cast<double>(srcH);
                const double dstAspect = static_cast<double>(width) / static_cast<double>(height);
                DWORD drawW = width;
                DWORD drawH = height;
                if (srcAspect > dstAspect)
                {
                    drawH = (std::max)(1UL, static_cast<DWORD>(width / srcAspect));
                }
                else
                {
                    drawW = (std::max)(1UL, static_cast<DWORD>(height * srcAspect));
                }
                const DWORD offX = (width - drawW) / 2;
                const DWORD offY = (height - drawH) / 2;

                for (DWORD dy = 0; dy < drawH; dy++)
                {
                    const DWORD sy = (std::min)(srcH - 1, (dy * srcH) / drawH);
                    const uint32_t* srcRow = reinterpret_cast<const uint32_t*>(srcBase + (static_cast<SIZE_T>(sy) * srcStride));
                    uint32_t* dstRow = reinterpret_cast<uint32_t*>(pBuf + (static_cast<ptrdiff_t>(offY + dy) * pitch)) + offX;
                    for (DWORD dx = 0; dx < drawW; dx++)
                    {
                        const DWORD sx = (std::min)(srcW - 1, (dx * srcW) / drawW);
                        dstRow[dx] = srcRow[sx];
                    }
                }
                return S_OK;
            }
        }
    }

    // Idle fallback frame (dark Nexus slate) when no live composited buffer is active yet
    for (unsigned int r = 0; r < height; r++)
    {
        uint32_t* p = reinterpret_cast<uint32_t*>(pBuf + (static_cast<ptrdiff_t>(r) * pitch));
        for (unsigned int c = 0; c < width; c++)
        {
            *p = 0xFF0E1014 & (rgbMask | 0xFF000000);
            p++;
        }
    }

    return S_OK;
}

//////////////////////////////////////////////////
// pixelFormatConverter

void SimpleFrameGenerator::RGB24ToYUY2(int R, int G, int B, BYTE* pY, BYTE* pU, BYTE* pV)
{
    *pY = ((66 * R + 129 * G + 25 * B + 128) >> 8) + 16;
    *pU = ((-38 * R - 74 * G + 112 * B + 128) >> 8) + 128;
    *pV = ((112 * R - 94 * G - 18 * B + 128) >> 8) + 128;
}

void SimpleFrameGenerator::RGB24ToY(int R, int G, int B, BYTE* pY)
{
    *pY = ((66 * R + 129 * G + 25 * B + 128) >> 8) + 16;
}

void SimpleFrameGenerator::RGB32ToNV12(BYTE RGB1[8], BYTE RGB2[8], BYTE* pY1, BYTE* pY2, BYTE* pUV)
{
    RGB24ToYUY2(RGB1[2], RGB1[1], RGB1[0], pY1, pUV, pUV + 1);
    RGB24ToY(RGB1[6], RGB1[5], RGB1[4], pY1 + 1);
    RGB24ToYUY2(RGB2[2], RGB2[1], RGB2[0], pY2, pUV, pUV + 1);
    RGB24ToY(RGB2[6], RGB2[5], RGB2[4], pY2 + 1);
}

//////////////////////////////////////////////////
// FrameFormatConverter

HRESULT SimpleFrameGenerator::RGB32ToNV12Frame(_Inout_updates_bytes_(len) BYTE* pbBuff, ULONG cbBuff, long stride, UINT width, UINT height, BYTE* pbBuffOut, ULONG cbBuffOut, long strideOut)
{
    do
    {
        RETURN_HR_IF(E_UNEXPECTED, width * 4 * height > cbBuff);
        RETURN_HR_IF(E_UNEXPECTED, width * 1.5 * height > cbBuffOut);
        RETURN_HR_IF_NULL(E_INVALIDARG, pbBuff);

        RETURN_HR_IF_NULL(E_INVALIDARG, pbBuffOut);
        for (DWORD h = 0; h < height - 1; h += 2)
        {
            BYTE* pRGB1 = h * stride + pbBuff;
            BYTE* pRGB2 = (h + 1) * stride + pbBuff;
            BYTE* pY1 = h * strideOut + pbBuffOut;
            BYTE* pY2 = (h + 1) * strideOut + pbBuffOut;
            BYTE* pUV = (h / 2 + height) * strideOut + pbBuffOut;

            for (DWORD w = 0; w < width; w += 2)
            {
                RGB32ToNV12(pRGB1, pRGB2, pY1, pY2, pUV);
                pRGB1 += 8;
                pRGB2 += 8;
                pY1 += 2;
                pY2 += 2;
                pUV += 2;
            }
        }
    } while (FALSE);

    return S_OK;
}
