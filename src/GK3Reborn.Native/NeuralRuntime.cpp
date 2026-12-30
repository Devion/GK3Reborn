// SPDX-License-Identifier: GPL-3.0-or-later
// GK3Reborn's Direct3D 12 NGX adapter for the optional neural rendering pass.
// It only uses the selected local module. Streamline owns the driver context.
#define WIN32_LEAN_AND_MEAN
#include <cstdint>
#include <d3d12.h>
#include <windows.h>
using Result = std::uint32_t;
using Init = Result(__cdecl *)(std::uint64_t, const wchar_t *, ID3D12Device *, unsigned, void *);
using End = Result(__cdecl *)(ID3D12Device *);
using Create = Result(__cdecl *)(ID3D12GraphicsCommandList *, unsigned, void *, void **);
using Evaluate = Result(__cdecl *)(ID3D12GraphicsCommandList *, void *, void *, void *);
using Release = Result(__cdecl *)(void *);
struct Session
{
    ID3D12Device *device;
    End stop;
    Create create;
    Evaluate evaluate;
    Release release;
};
static constexpr Result ok = 1, invalid = 0xBAD00005, missing = 0xBAD00004;
// Keep the application and ABI values used by the engine's original Ngx.cs.
static constexpr std::uint64_t applicationId = 141959980;
static constexpr unsigned apiVersion = 0x15;
static constexpr unsigned neuralFeature = 18;
#define API extern "C" __declspec(dllexport) Result __cdecl
API GK3NRStartup(HMODULE module, ID3D12Device *device, const wchar_t *directory, Session **result)
{
    if (!module || !device || !directory || !result)
        return invalid;
    *result = nullptr;
    auto init = reinterpret_cast<Init>(GetProcAddress(module, "NVSDK_NGX_D3D12_Init_Ext"));
    Session api{device, reinterpret_cast<End>(GetProcAddress(module, "NVSDK_NGX_D3D12_Shutdown1")),
                reinterpret_cast<Create>(GetProcAddress(module, "NVSDK_NGX_D3D12_CreateFeature")),
                reinterpret_cast<Evaluate>(GetProcAddress(module, "NVSDK_NGX_D3D12_EvaluateFeature")),
                reinterpret_cast<Release>(GetProcAddress(module, "NVSDK_NGX_D3D12_ReleaseFeature"))};
    if (!init || !api.stop || !api.create || !api.evaluate || !api.release)
        return missing;
    Session *owner = static_cast<Session *>(HeapAlloc(GetProcessHeap(), 0, sizeof(Session)));
    if (!owner)
        return 0xBAD0000D;
    *owner = api;
    Result rc = init(applicationId, directory, device, apiVersion, nullptr);
    if (rc == ok)
    {
        device->AddRef();
        *result = owner;
    }
    else
    {
        HeapFree(GetProcessHeap(), 0, owner);
    }
    return rc;
}
API GK3NRCreate(Session *s, ID3D12GraphicsCommandList *list, unsigned id, void *parameters, void **handle)
{
    if (!s || !list || id != neuralFeature || !parameters || !handle)
        return invalid;
    return s->create(list, id, parameters, handle);
}
API GK3NREvaluate(Session *s, ID3D12GraphicsCommandList *list, void *handle, void *parameters)
{
    if (!s || !list || !handle || !parameters)
        return invalid;
    return s->evaluate(list, handle, parameters, nullptr);
}
API GK3NRRelease(Session *s, void *handle)
{
    return s && handle ? s->release(handle) : invalid;
}
API GK3NRShutdown(Session *s)
{
    if (!s)
        return invalid;
    auto result = s->stop(s->device);
    s->device->Release();
    HeapFree(GetProcessHeap(), 0, s);
    return result;
}
