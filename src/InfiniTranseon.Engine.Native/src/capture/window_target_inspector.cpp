#include "infini/capture/window_target_inspector.hpp"

#ifdef _WIN32

#include <dwmapi.h>
#include <shobjidl.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <vector>

namespace infini::capture {
namespace {

[[nodiscard]] std::optional<RECT> client_screen_pixels(const HWND window) noexcept {
    RECT client{};
    POINT origin{};
    if (GetClientRect(window, &client) == FALSE || ClientToScreen(window, &origin) == FALSE)
        return std::nullopt;
    return RECT{origin.x, origin.y, origin.x + client.right - client.left, origin.y + client.bottom - client.top};
}

} // namespace

std::optional<window_capture_area> window_capture_area_of(const HWND window) noexcept {
    window_capture_area area{};
    const std::optional<RECT> client = client_screen_pixels(window);
    if (!client ||
        FAILED(DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &area.frame, sizeof(area.frame))) ||
        IntersectRect(&area.client, &*client, &area.frame) == FALSE)
        return std::nullopt;
    // A window that draws its own title bar (Chromium and Edge app windows, WinUI) keeps it inside
    // the client area. The caption buttons DWM reports for it span that bar's height, relative to
    // the window rectangle; a native title bar's buttons lie above the client area already.
    RECT buttons{};
    RECT bounds{};
    if ((GetWindowLongPtrW(window, GWL_STYLE) & WS_CAPTION) == WS_CAPTION &&
        SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_CAPTION_BUTTON_BOUNDS, &buttons, sizeof(buttons))) &&
        buttons.bottom > buttons.top && GetWindowRect(window, &bounds) != FALSE)
        area.client.top = (std::max)(area.client.top, bounds.top + buttons.bottom);
    if (area.client.top >= area.client.bottom) return std::nullopt;
    return area;
}

window_inspection_result inspect_window_target(const HWND window) noexcept {
    if (window == nullptr || IsWindow(window) == FALSE)
        return {window_inspection_status::closed, std::nullopt};

    DWORD process_id{};
    if (GetWindowThreadProcessId(window, &process_id) == 0U || process_id == 0U)
        return {window_inspection_status::access_denied, std::nullopt};
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, process_id);
    if (process == nullptr) return {window_inspection_status::access_denied, std::nullopt};
    std::vector<wchar_t> executable(32'768U);
    DWORD executable_length = static_cast<DWORD>(executable.size());
    const BOOL path_result = QueryFullProcessImageNameW(
        process, 0U, executable.data(), &executable_length);
    CloseHandle(process);
    if (path_result == FALSE) return {window_inspection_status::access_denied, std::nullopt};

    std::array<wchar_t, 256U> class_name{};
    const int class_length = GetClassNameW(
        window, class_name.data(), static_cast<int>(class_name.size()));
    if (class_length <= 0) return {window_inspection_status::access_denied, std::nullopt};
    const std::optional<RECT> screen_client = client_screen_pixels(window);
    if (!screen_client) return {window_inspection_status::access_denied, std::nullopt};

    BOOL cloaked = FALSE;
    if (FAILED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))))
        cloaked = FALSE;
    Microsoft::WRL::ComPtr<IVirtualDesktopManager> desktops;
    HRESULT desktop_result = CoCreateInstance(
        CLSID_VirtualDesktopManager,
        nullptr,
        CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&desktops));
    BOOL current_desktop = FALSE;
    if (SUCCEEDED(desktop_result))
        desktop_result = desktops->IsWindowOnCurrentVirtualDesktop(window, &current_desktop);

    window_target_snapshot snapshot{
        window,
        process_id,
        std::wstring(executable.data(), executable_length),
        std::wstring(class_name.data(), static_cast<std::size_t>(class_length)),
        *screen_client,
        MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST),
        GetDpiForWindow(window),
        IsWindowVisible(window) != FALSE,
        IsIconic(window) != FALSE,
        cloaked != FALSE,
        SUCCEEDED(desktop_result) && current_desktop != FALSE,
        GetForegroundWindow() == window,
    };
    return {
        SUCCEEDED(desktop_result)
            ? window_inspection_status::available
            : window_inspection_status::virtual_desktop_unavailable,
        std::move(snapshot),
    };
}

} // namespace infini::capture

#endif
