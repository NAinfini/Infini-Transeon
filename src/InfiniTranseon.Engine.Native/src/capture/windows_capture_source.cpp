#include "infini/capture/windows_capture_source.hpp"
#include "infini/capture/window_target_inspector.hpp"
#include "infini/imaging/device_runtime.hpp"

#ifdef _WIN32

#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <winrt/base.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>

namespace infini::capture {
namespace {

using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
using dxgi_interface_access =
    ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;

[[nodiscard]] GraphicsCaptureItem create_item(const capture_source_descriptor& descriptor) {
    const auto interop = winrt::get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem item{nullptr};
    winrt::check_hresult(descriptor.kind == capture_source_kind::window
        ? interop->CreateForWindow(
            descriptor.window,
            winrt::guid_of<GraphicsCaptureItem>(),
            winrt::put_abi(item))
        : interop->CreateForMonitor(
            descriptor.monitor,
            winrt::guid_of<GraphicsCaptureItem>(),
            winrt::put_abi(item)));
    return item;
}

[[nodiscard]] IDirect3DDevice create_direct3d_device(ID3D11Device* device) {
    Microsoft::WRL::ComPtr<IDXGIDevice> dxgi_device;
    winrt::check_hresult(device->QueryInterface(IID_PPV_ARGS(&dxgi_device)));
    winrt::com_ptr<::IInspectable> inspectable;
    winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi_device.Get(), inspectable.put()));
    return inspectable.as<IDirect3DDevice>();
}

[[nodiscard]] LUID adapter_luid(ID3D11Device* device) {
    Microsoft::WRL::ComPtr<IDXGIDevice> dxgi_device;
    winrt::check_hresult(device->QueryInterface(IID_PPV_ARGS(&dxgi_device)));
    Microsoft::WRL::ComPtr<IDXGIAdapter> adapter;
    winrt::check_hresult(dxgi_device->GetAdapter(&adapter));
    DXGI_ADAPTER_DESC description{};
    winrt::check_hresult(adapter->GetDesc(&description));
    return description.AdapterLuid;
}

// Shortest time between two frames Windows 11 24H2 may deliver. Frames are only parked or copied
// on demand, but their capture times tell the runtime how long the screen has stayed unchanged
// (the confirmation delay, 150 ms by default), so they must arrive well within that. Windows
// rounds the interval up to its own pacing: on the test machine 100 ms delivered a frame every
// 153 ms while the window repainted every 18 ms, 33 ms or no limit every 77 ms.
constexpr std::chrono::milliseconds arrival_interval{33};

// Windows stamps each frame with the performance counter time it was captured, in 100 ns units.
[[nodiscard]] std::int64_t qpc_of(const winrt::Windows::Foundation::TimeSpan time) noexcept {
    LARGE_INTEGER frequency{};
    QueryPerformanceFrequency(&frequency);
    constexpr std::int64_t units_per_second = 10'000'000;
    const auto units = time.count();
    return units / units_per_second * frequency.QuadPart +
        units % units_per_second * frequency.QuadPart / units_per_second;
}

} // namespace

struct windows_capture_source::implementation final : std::enable_shared_from_this<implementation> {
    capture_source_descriptor descriptor{};
    Microsoft::WRL::ComPtr<ID3D11Device> d3d_device;
    imaging::device_runtime* device_runtime{};
    std::uint64_t device_epoch{};
    IDirect3DDevice direct3d_device{nullptr};
    GraphicsCaptureItem item{nullptr};
    Direct3D11CaptureFramePool frame_pool{nullptr};
    GraphicsCaptureSession session{nullptr};
    winrt::event_token frame_arrived_token{};
    frame_callback on_frame;
    lifecycle_callback on_lifecycle;
    std::shared_ptr<frame_lease> latest_lease;
    // Windows only delivers a frame when the window repaints, so a static screen sends nothing
    // after its last change. The newest frame refused for lack of demand or copy admission is
    // therefore kept, and the last delivered frame is offered again while demanded; otherwise a
    // change that arrived between OCR passes, or the re-observation that confirms it, would wait
    // for an unrelated repaint.
    Direct3D11CaptureFrame parked{nullptr};
    std::shared_ptr<captured_frame> last_output;
    std::mutex gate;
    std::mutex watch_gate;
    std::condition_variable watch_changed;
    std::chrono::steady_clock::time_point wake_at = (std::chrono::steady_clock::time_point::max)();
    std::thread watcher;
    std::atomic<bool> is_running{};
    std::atomic<bool> recreating{};
    std::atomic<bool> client_area_missing_reported{};
    std::atomic<std::uint64_t> latest_requested_sequence{};
    std::atomic<std::uint64_t> sequence{};
    std::atomic<std::uint64_t> lease_sequence{};
    std::uint32_t last_dpi{96U};
    winrt::Windows::Graphics::SizeInt32 pool_size{};
    LUID luid{};
    capture_copy_admission copy_admission;
    demand_callback needs_frame;

    void notify_lifecycle(const capture_lifecycle lifecycle) noexcept {
        lifecycle_callback callback;
        {
            std::scoped_lock lock(gate);
            if (!is_running.load()) return;
            callback = on_lifecycle;
        }
        if (callback) callback(lifecycle);
    }

    // Minimising or closing a window stops its frames, so neither state can be inferred from the
    // frame path: the transition the caller needs to hear about is exactly the one that silences
    // the only signal. Window state therefore has its own observer, and the frame path reports
    // nothing about it. The same tick re-offers frames while no new one arrives, and wake() runs
    // it early at the time it asks for.
    void watch() noexcept {
        capture_lifecycle reported = capture_lifecycle::running;
        while (is_running.load()) {
            if (descriptor.kind == capture_source_kind::window) {
                const capture_lifecycle current = IsWindow(descriptor.window) == FALSE
                    ? capture_lifecycle::closed
                    : (IsIconic(descriptor.window) != FALSE
                        ? capture_lifecycle::minimized
                        : capture_lifecycle::running);
                if (current != reported) {
                    reported = current;
                    notify_lifecycle(current);
                }
                if (current == capture_lifecycle::closed) return;
            }
            if (reported == capture_lifecycle::running) offer_again();
            std::unique_lock lock(watch_gate);
            const auto tick = std::chrono::steady_clock::now() + capture_copy_admission::interval;
            while (is_running.load()) {
                const auto now = std::chrono::steady_clock::now();
                if (now >= tick) break;
                if (wake_at <= now) {
                    wake_at = (std::chrono::steady_clock::time_point::max)();
                    break;
                }
                watch_changed.wait_until(lock, (std::min)(tick, wake_at));
            }
        }
    }

    [[nodiscard]] bool demanded() {
        demand_callback demand;
        { std::scoped_lock lock(gate); demand = needs_frame; }
        return demand && demand();
    }

    void park(Direct3D11CaptureFrame frame) {
        Direct3D11CaptureFrame replaced{nullptr};
        {
            std::scoped_lock lock(gate);
            replaced = std::exchange(parked, std::move(frame));
        }
        if (replaced) replaced.Close();
    }

    void offer_again() noexcept {
        Direct3D11CaptureFrame frame{nullptr};
        std::shared_ptr<captured_frame> last;
        {
            std::scoped_lock lock(gate);
            frame = std::exchange(parked, nullptr);
            last = last_output;
        }
        if (frame) {
            offer(std::move(frame));
            return;
        }
        try {
            // A newer frame being copied supersedes the last output; offering that again would
            // show the consumer a screen that has already changed.
            if (last && last->identity.frame_sequence == latest_requested_sequence.load() &&
                demanded())
                emit_frame(std::move(last));
        } catch (...) {
            notify_lifecycle(capture_lifecycle::unsupported);
        }
    }

    void emit_frame(std::shared_ptr<captured_frame> frame) noexcept {
        frame_callback callback;
        {
            std::scoped_lock lock(gate);
            if (!is_running.load()) return;
            callback = on_frame;
        }
        if (callback) callback(std::move(frame));
    }

    void frame_arrived(Direct3D11CaptureFramePool const& sender) noexcept {
        try {
            if (!is_running.load()) return;
            Direct3D11CaptureFrame frame = sender.TryGetNextFrame();
            if (frame) offer(std::move(frame));
        } catch (const winrt::hresult_error& error) {
            notify_lifecycle(error.code() == DXGI_ERROR_DEVICE_REMOVED ||
                error.code() == DXGI_ERROR_DEVICE_RESET
                ? capture_lifecycle::device_lost
                : capture_lifecycle::unsupported);
        } catch (...) {
            notify_lifecycle(capture_lifecycle::unsupported);
        }
    }

    void offer(Direct3D11CaptureFrame frame) noexcept {
        bool copy_acquired = false;
        try {
            if (!is_running.load()) {
                frame.Close();
                return;
            }
            const auto size = frame.ContentSize();
            if (size.Width <= 0 || size.Height <= 0) {
                frame.Close();
                return;
            }
            if (recreating.load()) {
                frame.Close();
                return;
            }
            if (size.Width == pool_size.Width && size.Height == pool_size.Height) {
                if (!demanded()) {
                    park(std::move(frame));
                    return;
                }
                Direct3D11CaptureFrame superseded{nullptr};
                {
                    std::scoped_lock lock(gate);
                    copy_acquired = copy_admission.try_acquire(std::chrono::steady_clock::now());
                    if (copy_acquired) superseded = std::exchange(parked, nullptr);
                }
                if (superseded) superseded.Close();
                if (!copy_acquired) {
                    park(std::move(frame));
                    return;
                }
            }
            const std::uint64_t current_sequence = sequence.fetch_add(1U) + 1U;
            latest_requested_sequence.store(current_sequence);
            const frame_identity identity{
                descriptor.key,
                current_sequence,
                device_epoch,
                lease_sequence.fetch_add(1U) + 1U,
            };
            if (size.Width != pool_size.Width || size.Height != pool_size.Height) {
                recreating.store(true);
                Direct3D11CaptureFrame stale{nullptr};
                {
                    std::scoped_lock lock(gate);
                    stale = std::exchange(parked, nullptr);
                    last_output.reset();
                }
                if (stale) stale.Close();
                auto resize_lease = std::make_shared<frame_lease>(identity, [owned_frame = frame]() mutable {
                    owned_frame.Close();
                });
                auto resize_ticket = resize_lease->acquire_ticket();
                const auto requested_size = size;
                const auto weak_state = weak_from_this();
                const bool queued = device_runtime->enqueue(
                    std::move(resize_ticket),
                    [](ID3D11DeviceContext*) { return S_OK; },
                    [weak_state, resize_lease, requested_size](const imaging::device_submission_result result) {
                        resize_lease->release_root();
                        const auto state = weak_state.lock();
                        if (!state) return;
                        try {
                            if (result.status == imaging::device_submission_status::completed &&
                                state->is_running.load()) {
                                state->frame_pool.Recreate(
                                    state->direct3d_device,
                                    DirectXPixelFormat::B8G8R8A8UIntNormalized,
                                    3,
                                    requested_size);
                                state->pool_size = requested_size;
                                state->notify_lifecycle(capture_lifecycle::resized);
                            } else {
                                state->notify_lifecycle(result.status == imaging::device_submission_status::device_lost
                                    ? capture_lifecycle::device_lost
                                    : capture_lifecycle::unsupported);
                            }
                        } catch (...) {
                            state->notify_lifecycle(capture_lifecycle::unsupported);
                        }
                        state->recreating.store(false);
                    });
                resize_lease->release_root();
                if (!queued) {
                    recreating.store(false);
                    notify_lifecycle(capture_lifecycle::unsupported);
                }
                return;
            }
            // A window's frame carries its title bar and borders; only the client area is kept, so
            // OCR, change detection and the overlay (which covers the client area) share one origin.
            D3D11_BOX box{0U, 0U, 0U, static_cast<UINT>(size.Width), static_cast<UINT>(size.Height), 1U};
            if (descriptor.kind == capture_source_kind::window) {
                const auto area = window_capture_area_of(descriptor.window);
                if (area) {
                    const auto clamp = [](const LONG value, const LONG limit) {
                        return static_cast<UINT>(std::clamp<LONG>(value, 0, limit));
                    };
                    box.left = clamp(area->client.left - area->frame.left, size.Width);
                    box.top = clamp(area->client.top - area->frame.top, size.Height);
                    box.right = clamp(area->client.right - area->frame.left, size.Width);
                    box.bottom = clamp(area->client.bottom - area->frame.top, size.Height);
                }
                if (!area || box.right <= box.left || box.bottom <= box.top) {
                    if (!client_area_missing_reported.exchange(true))
                        OutputDebugStringA("InfiniTranseon capture: frame dropped, the window has no client area\n");
                    frame.Close();
                    if (copy_acquired) {
                        std::scoped_lock lock(gate);
                        copy_admission.complete();
                        copy_acquired = false;
                    }
                    return;
                }
            }
            const auto crop_width = box.right - box.left, crop_height = box.bottom - box.top;
            Microsoft::WRL::ComPtr<ID3D11Texture2D> source_texture;
            const auto access = frame.Surface().as<dxgi_interface_access>();
            winrt::check_hresult(access->GetInterface(IID_PPV_ARGS(&source_texture)));
            D3D11_TEXTURE2D_DESC texture_description{};
            source_texture->GetDesc(&texture_description);
            texture_description.Width = crop_width;
            texture_description.Height = crop_height;
            texture_description.MipLevels = 1;
            texture_description.ArraySize = 1;
            texture_description.Usage = D3D11_USAGE_DEFAULT;
            texture_description.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            texture_description.CPUAccessFlags = 0;
            texture_description.MiscFlags = 0;
            Microsoft::WRL::ComPtr<ID3D11Texture2D> texture;
            winrt::check_hresult(d3d_device->CreateTexture2D(
                &texture_description,
                nullptr,
                &texture));
            const std::uint32_t dpi = descriptor.kind == capture_source_kind::window
                ? GetDpiForWindow(descriptor.window)
                : 96U;
            const auto timestamp = qpc_of(frame.SystemRelativeTime());
            auto copy_lease = std::make_shared<frame_lease>(identity, [owned_frame = frame]() mutable {
                owned_frame.Close();
            });
            auto copy_ticket = copy_lease->acquire_ticket();
            const auto weak_state = weak_from_this();
            const bool queued = device_runtime->enqueue(
                std::move(copy_ticket),
                [source_texture, texture, box](ID3D11DeviceContext* context) {
                    context->CopySubresourceRegion(texture.Get(), 0U, 0U, 0U, 0U, source_texture.Get(), 0U, &box);
                    return S_OK;
                },
                [weak_state, copy_lease, identity, crop_width, crop_height, dpi, timestamp, texture]
                (const imaging::device_submission_result result) {
                    copy_lease->release_root();
                    const auto state = weak_state.lock();
                    if (!state) return;
                    {
                        std::scoped_lock lock(state->gate);
                        state->copy_admission.complete();
                    }
                    if (result.status != imaging::device_submission_status::completed) {
                        state->notify_lifecycle(result.status == imaging::device_submission_status::device_lost
                                ? capture_lifecycle::device_lost
                                : capture_lifecycle::unsupported);
                        return;
                    }
                    if (!state->is_running.load() ||
                        state->latest_requested_sequence.load() != identity.frame_sequence) {
                        return;
                    }
                    auto output_lease = std::make_shared<frame_lease>(identity, [] {});
                    auto output = std::make_shared<captured_frame>(captured_frame{
                        identity,
                        crop_width,
                        crop_height,
                        dpi,
                        timestamp,
                        state->luid,
                        texture,
                        output_lease,
                    });
                    std::shared_ptr<frame_lease> replaced;
                    {
                        std::scoped_lock lock(state->gate);
                        replaced = std::exchange(state->latest_lease, output_lease);
                        state->last_output = output;
                    }
                    if (replaced) replaced->release_root();
                    if (dpi != std::exchange(state->last_dpi, dpi))
                        state->notify_lifecycle(capture_lifecycle::dpi_changed);
                    state->emit_frame(std::move(output));
                });
            copy_lease->release_root();
            if (queued) copy_acquired = false; // Completion owns the admission until the GPU is done.
            else notify_lifecycle(capture_lifecycle::unsupported);
        } catch (const winrt::hresult_error& error) {
            notify_lifecycle(error.code() == DXGI_ERROR_DEVICE_REMOVED ||
                error.code() == DXGI_ERROR_DEVICE_RESET
                ? capture_lifecycle::device_lost
                : capture_lifecycle::unsupported);
        } catch (...) {
            notify_lifecycle(capture_lifecycle::unsupported);
        }
        if (copy_acquired) {
            std::scoped_lock lock(gate);
            copy_admission.complete();
        }
    }
};

windows_capture_source::windows_capture_source(
    capture_source_descriptor descriptor,
    ID3D11Device* device,
    imaging::device_runtime& device_runtime,
    const std::uint64_t device_epoch)
    : impl_(std::make_shared<implementation>()) {
    const bool invalid_window = descriptor.kind == capture_source_kind::window && descriptor.window == nullptr;
    const bool invalid_monitor = descriptor.kind == capture_source_kind::monitor && descriptor.monitor == nullptr;
    if (descriptor.key == 0U || device == nullptr || device_epoch == 0U || invalid_window || invalid_monitor)
        throw std::invalid_argument("invalid capture source");
    impl_->descriptor = descriptor;
    impl_->d3d_device = device;
    impl_->device_runtime = &device_runtime;
    impl_->device_epoch = device_epoch;
    impl_->luid = adapter_luid(device);
}

windows_capture_source::~windows_capture_source() { stop(); }

void windows_capture_source::start(frame_callback on_frame, lifecycle_callback on_lifecycle, demand_callback needs_frame) {
    if (!on_frame || impl_->is_running.exchange(true))
        throw std::logic_error("capture source is already running or has no callback");
    try {
        {
            std::scoped_lock lock(impl_->gate);
            impl_->on_frame = std::move(on_frame);
            impl_->on_lifecycle = std::move(on_lifecycle);
            impl_->needs_frame = std::move(needs_frame);
        }
        impl_->direct3d_device = create_direct3d_device(impl_->d3d_device.Get());
        impl_->item = create_item(impl_->descriptor);
        impl_->pool_size = impl_->item.Size();
        impl_->frame_pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
            impl_->direct3d_device,
            DirectXPixelFormat::B8G8R8A8UIntNormalized,
            3,
            impl_->pool_size);
        impl_->session = impl_->frame_pool.CreateCaptureSession(impl_->item);
        // Windows 11 24H2 can throttle capture at the OS, before frame delivery. Copies keep their
        // own bounded admission below on every supported Windows version.
        if (const auto paced = impl_->session.try_as<IGraphicsCaptureSession5>())
            paced.MinUpdateInterval(arrival_interval);
        impl_->session.IsCursorCaptureEnabled(false);
        bool border_required{};
        try {
            impl_->session.IsBorderRequired(false);
        } catch (const winrt::hresult_access_denied&) {
            border_required = true;
        }
        impl_->frame_arrived_token = impl_->frame_pool.FrameArrived(
            [weak_state = std::weak_ptr<implementation>{impl_}](const auto& sender, const auto&) {
                if (const auto state = weak_state.lock()) state->frame_arrived(sender);
            });
        impl_->session.StartCapture();
        impl_->notify_lifecycle(border_required
            ? capture_lifecycle::border_required
            : capture_lifecycle::running);
        impl_->watcher = std::thread([state = impl_] { state->watch(); });
    } catch (...) {
        stop();
        throw;
    }
}

void windows_capture_source::stop() noexcept {
    if (!impl_) return;
    impl_->is_running.store(false);
    impl_->watch_changed.notify_all();
    if (impl_->watcher.joinable()) {
        // A lifecycle callback runs on the observer, so a teardown started from that callback would
        // otherwise join the thread it is running on.
        if (impl_->watcher.get_id() == std::this_thread::get_id())
            impl_->watcher.detach();
        else
            impl_->watcher.join();
    }
    Direct3D11CaptureFrame parked{nullptr};
    {
        std::scoped_lock lock(impl_->gate);
        parked = std::exchange(impl_->parked, nullptr);
        impl_->last_output.reset();
    }
    try { if (parked) parked.Close(); } catch (...) { }
    if (!impl_->session && !impl_->frame_pool && !impl_->item) return;
    try {
        if (impl_->frame_pool && impl_->frame_arrived_token.value != 0)
            impl_->frame_pool.FrameArrived(impl_->frame_arrived_token);
        if (impl_->session) impl_->session.Close();
        if (impl_->frame_pool) impl_->frame_pool.Close();
    } catch (...) { }
    std::shared_ptr<frame_lease> lease;
    {
        std::scoped_lock lock(impl_->gate);
        lease = std::exchange(impl_->latest_lease, {});
        impl_->on_frame = {};
        impl_->on_lifecycle = {};
        impl_->needs_frame = {};
    }
    if (lease) lease->release_root();
    impl_->session = nullptr;
    impl_->frame_pool = nullptr;
    impl_->item = nullptr;
    impl_->direct3d_device = nullptr;
    impl_->frame_arrived_token = {};
}

void windows_capture_source::wake(const std::chrono::steady_clock::time_point at) noexcept {
    {
        std::scoped_lock lock(impl_->watch_gate);
        impl_->wake_at = (std::min)(impl_->wake_at, at);
    }
    impl_->watch_changed.notify_all();
}

capture_source_descriptor windows_capture_source::descriptor() const noexcept { return impl_->descriptor; }
bool windows_capture_source::running() const noexcept { return impl_->is_running.load(); }

} // namespace infini::capture

#endif
