#include "infini_model_runtime.h"
#include "runtime_common.hpp"

#include <cstdio>
#include <string>
#include <vector>

#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <Windows.h>
#include <winternl.h>
#include <d3dkmthk.h>
#include <dxgi1_2.h>

namespace {

using infini_model_runtime::write_error;

constexpr unsigned long long kMebibyte = 1024ULL * 1024ULL;

std::string utf8(const std::wstring& text) {
    if (text.empty()) {
        return {};
    }
    const int bytes = WideCharToMultiByte(
        CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    std::string result(static_cast<size_t>(bytes), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), result.data(), bytes,
        nullptr, nullptr);
    return result;
}

// The Vulkan driver manifest the adapter's display driver registers, read the way the Vulkan loader
// itself finds it (the adapter's registry key through D3DKMT), so the file name names exactly the
// driver the loader would load for this adapter. Empty when the adapter has no Vulkan driver.
std::wstring vulkan_driver_manifest(const LUID& luid) {
    D3DKMT_OPENADAPTERFROMLUID open{};
    open.AdapterLuid = luid;
    if (D3DKMTOpenAdapterFromLuid(&open) != 0) {
        return {};
    }
    std::wstring manifest;
    // Drivers write the value as a multi-string or as a plain string.
    for (const ULONG type : {static_cast<ULONG>(REG_MULTI_SZ), static_cast<ULONG>(REG_SZ)}) {
        D3DDDI_QUERYREGISTRY_INFO probe{};
        probe.QueryType = D3DDDI_QUERYREGISTRY_ADAPTERKEY;
        probe.QueryFlags.TranslatePath = 1;
        wcscpy_s(probe.ValueName, L"VulkanDriverName");
        probe.ValueType = type;
        D3DKMT_QUERYADAPTERINFO query{};
        query.hAdapter = open.hAdapter;
        query.Type = KMTQAITYPE_QUERYREGISTRY;
        query.pPrivateDriverData = &probe;
        query.PrivateDriverDataSize = sizeof(probe);
        if (D3DKMTQueryAdapterInfo(&query) != 0 || probe.Status != D3DDDI_QUERYREGISTRY_STATUS_BUFFER_OVERFLOW) {
            continue;
        }
        std::vector<unsigned char> buffer(sizeof(probe) + probe.OutputValueSize);
        auto* full = reinterpret_cast<D3DDDI_QUERYREGISTRY_INFO*>(buffer.data());
        *full = probe;
        full->Status = D3DDDI_QUERYREGISTRY_STATUS_SUCCESS;
        query.pPrivateDriverData = full;
        query.PrivateDriverDataSize = static_cast<UINT>(buffer.size());
        if (D3DKMTQueryAdapterInfo(&query) == 0 && full->Status == D3DDDI_QUERYREGISTRY_STATUS_SUCCESS) {
            manifest = full->OutputString;  // the first path of a multi-string
            break;
        }
    }
    D3DKMT_CLOSEADAPTER close{};
    close.hAdapter = open.hAdapter;
    D3DKMTCloseAdapter(&close);
    const size_t separator = manifest.find_last_of(L"\\/");
    return separator == std::wstring::npos ? manifest : manifest.substr(separator + 1);
}

}  // namespace

int32_t INFINI_MODEL_CALL infini_model_runtime_preferred_adapter(
    char* adapter_utf8,
    size_t adapter_capacity,
    char* vulkan_driver_utf8,
    size_t vulkan_driver_capacity,
    char* other_drivers_utf8,
    size_t other_drivers_capacity) {
    write_error(adapter_utf8, adapter_capacity, "");
    write_error(vulkan_driver_utf8, vulkan_driver_capacity, "");
    write_error(other_drivers_utf8, other_drivers_capacity, "");
    IDXGIFactory1* factory = nullptr;
    if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), reinterpret_cast<void**>(&factory)))) {
        return 0;
    }
    struct candidate {
        DXGI_ADAPTER_DESC1 description;
        std::wstring manifest;
    };
    std::vector<candidate> candidates;
    IDXGIAdapter1* item_adapter = nullptr;
    for (UINT index = 0; factory->EnumAdapters1(index, &item_adapter) != DXGI_ERROR_NOT_FOUND; ++index) {
        DXGI_ADAPTER_DESC1 description{};
        if (SUCCEEDED(item_adapter->GetDesc1(&description)) && (description.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0) {
            std::wstring manifest = vulkan_driver_manifest(description.AdapterLuid);
            if (!manifest.empty()) {
                candidates.push_back({description, manifest});
            }
        }
        item_adapter->Release();
    }
    factory->Release();
    // The adapter with the most dedicated video memory: a discrete GPU over an integrated one,
    // which reports only a small carve-out of system memory as dedicated.
    const candidate* best = nullptr;
    for (const candidate& item : candidates) {
        if (best == nullptr || item.description.DedicatedVideoMemory > best->description.DedicatedVideoMemory) {
            best = &item;
        }
    }
    if (best == nullptr) {
        return 0;
    }
    char adapter[512];
    std::snprintf(adapter, sizeof(adapter), "%s (vendor 0x%04X, %llu MiB dedicated, the most of %zu GPU%s)",
        utf8(best->description.Description).c_str(), best->description.VendorId,
        static_cast<unsigned long long>(best->description.DedicatedVideoMemory) / kMebibyte,
        candidates.size(), candidates.size() == 1 ? "" : "s");
    std::string others;
    for (const candidate& item : candidates) {
        if (_wcsicmp(item.manifest.c_str(), best->manifest.c_str()) != 0 &&
            others.find(utf8(item.manifest)) == std::string::npos) {
            others += (others.empty() ? "" : ",") + utf8(item.manifest);
        }
    }
    write_error(adapter_utf8, adapter_capacity, adapter);
    write_error(vulkan_driver_utf8, vulkan_driver_capacity, utf8(best->manifest).c_str());
    write_error(other_drivers_utf8, other_drivers_capacity, others.c_str());
    return 1;
}
