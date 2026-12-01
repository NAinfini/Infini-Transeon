#include "infini/overlay/overlay_compositor.hpp"

#ifdef _WIN32

#include "infini/overlay/background_treatment.hpp"
#include "infini/overlay/text_layout.hpp"

#include <d2d1_1.h>
#include <dcomp.h>
#include <dwrite.h>
#include <dxgi1_2.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <map>
#include <span>
#include <string>

namespace infini::overlay {
namespace {

template <typename T>
using com_ptr = Microsoft::WRL::ComPtr<T>;

[[nodiscard]] D2D1_COLOR_F to_d2d(const color_rgba value) noexcept {
    return {value.red, value.green, value.blue, value.alpha};
}

// The drawing every overlay image goes through: the live swap chain and the test dump both call
// it, so a dump shows exactly what the player sees. Expects BeginDraw to have been called.
[[nodiscard]] compositor_error draw_regions(
    ID2D1DeviceContext* const context,
    ID2D1Factory1* const factory,
    IDWriteFactory* const write_factory,
    const desired_state& state,
    const float dpi_scale,
    const desired_state* const previous,
    const float refinement_progress,
    const std::uint32_t transition_milliseconds) noexcept {
    for (const region& region : state.regions) {
        const auto* previous_region = static_cast<const infini::overlay::region*>(nullptr);
        if (previous != nullptr) {
            const auto iterator = std::ranges::find_if(previous->regions,
                [&region](const infini::overlay::region& value) { return value.id == region.id; });
            if (iterator != previous->regions.end()) previous_region = &*iterator;
        }
        const color_rgba sampled_background = region.background_pixels
            ? region.background_pixels->average
            : region.style.background_color;
        background_result treatment = resolve_background(
            region.style,
            sampled_background,
            region.style.background == background_mode::temporal_cache &&
                region.background_pixels != nullptr);
        const rect_f display = display_bounds(region);
        const D2D1_RECT_F region_bounds = D2D1::RectF(
            display.x,
            display.y,
            display.x + display.width,
            display.y + display.height);
        // One union mask prevents overlapping line backgrounds from accumulating opacity. Measure
        // real glyph layout so a merged paragraph does not blur its entire allocated capture band.
        std::vector<com_ptr<ID2D1RectangleGeometry>> masks;
        std::map<const slot*, std::vector<line_layout>> layouts;
        const auto add_masks = [&](const slot& item) -> bool {
            auto& layout = layouts[&item];
            layout = layout_slot_lines(region, item, write_factory, dpi_scale);
            if (layout.size() != item.lines.size()) return false;
            for (std::size_t index{}; index < layout.size(); ++index) {
                const auto& line = item.lines[index];
                if (line.text.find_first_not_of(u" \t\r\n") == std::u16string::npos) continue;
                const auto& placed = layout[index];
                const rect_f bounds = text_background_bounds(region, line, placed,
                    placed.ink_bounds, dpi_scale);
                if (bounds.width <= 0.0F || bounds.height <= 0.0F) continue;
                com_ptr<ID2D1RectangleGeometry> mask;
                if (FAILED(factory->CreateRectangleGeometry(D2D1::RectF(
                        bounds.x, bounds.y, bounds.x + bounds.width, bounds.y + bounds.height),
                        &mask))) return false;
                masks.push_back(std::move(mask));
            }
            return true;
        };
        for (const slot& item : region.ordered_slots)
            if (!add_masks(item)) return compositor_error::drawing_failed;
        if (previous_region != nullptr && refinement_progress < 1.0F)
            for (const slot& item : previous_region->ordered_slots)
                if (!add_masks(item)) return compositor_error::drawing_failed;
        if (masks.empty()) continue;
        // A restored background carries its own feathered coverage in alpha and lies exactly
        // over the captured glyphs; a rectangular clip would cut the feathering into an edge.
        const bool restored = region.style.background == background_mode::restore;
        if (!restored) {
            std::vector<ID2D1Geometry*> mask_pointers;
            for (const auto& mask : masks) mask_pointers.push_back(mask.Get());
            com_ptr<ID2D1GeometryGroup> background_mask;
            if (FAILED(factory->CreateGeometryGroup(D2D1_FILL_MODE_WINDING,
                    mask_pointers.data(), static_cast<UINT32>(mask_pointers.size()), &background_mask)))
                return compositor_error::drawing_failed;
            context->PushLayer(D2D1::LayerParameters(region_bounds,
                background_mask.Get(), D2D1_ANTIALIAS_MODE_ALIASED), nullptr);
        }
        if (region.background_pixels) {
            const background_frame& pixels = *region.background_pixels;
            const D2D1_BITMAP_PROPERTIES properties = D2D1::BitmapProperties(
                D2D1::PixelFormat(
                    DXGI_FORMAT_B8G8R8A8_UNORM,
                    D2D1_ALPHA_MODE_PREMULTIPLIED));
            com_ptr<ID2D1Bitmap> background_bitmap;
            if (FAILED(context->CreateBitmap(
                    D2D1::SizeU(pixels.width, pixels.height),
                    pixels.pixels.data(),
                    pixels.stride,
                    properties,
                    &background_bitmap)))
                return compositor_error::drawing_failed;
            const float opacity = treatment.uses_cached_pixels
                ? 1.0F
                : (std::clamp)(treatment.background.alpha, 0.0F, 1.0F);
            const rect_f extent = region.background_extent.value_or(display);
            context->DrawBitmap(
                background_bitmap.Get(),
                D2D1::RectF(extent.x, extent.y, extent.x + extent.width, extent.y + extent.height),
                opacity,
                D2D1_BITMAP_INTERPOLATION_MODE_LINEAR);
        } else if (region.style.background != background_mode::no_cover) {
            com_ptr<ID2D1SolidColorBrush> background_brush;
            if (FAILED(context->CreateSolidColorBrush(
                    to_d2d(treatment.background), &background_brush)))
                return compositor_error::drawing_failed;
            context->FillRectangle(region_bounds, background_brush.Get());
        }
        if (!restored) context->PopLayer();
        for (const slot& current : region.ordered_slots) {
            const auto draw_slot = [&](const slot& value, const float opacity) -> bool {
                if (opacity <= 0.0F) return true;
                const auto& layout = layouts.at(&value);
                if (layout.size() != value.lines.size()) return true;
                com_ptr<ID2D1SolidColorBrush> text_brush;
                if (FAILED(context->CreateSolidColorBrush(
                        to_d2d(treatment.text), &text_brush))) return false;
                com_ptr<ID2D1SolidColorBrush> outline_brush;
                if (restored || region.style.outline_width > 0.0F) {
                    color_rgba outline_color = region.style.outline_color;
                    outline_color.alpha *= opacity;
                    if (FAILED(context->CreateSolidColorBrush(
                            to_d2d(outline_color), &outline_brush))) return false;
                }
                for (std::size_t index = 0; index < layout.size(); ++index) {
                    if (value.lines[index].text.empty()) continue;
                    const line_layout& placed = layout[index];
                    color_rgba text_color = value.lines[index].source_color.value_or(treatment.text);
                    text_color.alpha *= opacity;
                    text_brush->SetColor(to_d2d(text_color));
                    // Restored text copies the captured decoration: its outline colour and
                    // thickness, or its drop shadow, and nothing the original did not have.
                    float outline = placed.outline_width;
                    if (restored) {
                        const text_decoration& decoration = value.lines[index].source_decoration;
                        outline = decoration.outline.has_value() && placed.ink_bounds.height >= 16.0F
                            ? std::clamp(decoration.outline_width, 0.75F, placed.font_size / 12.0F) : 0.0F;
                        if (outline > 0.0F) {
                            color_rgba tone = *decoration.outline;
                            tone.alpha *= opacity;
                            outline_brush->SetColor(to_d2d(tone));
                        }
                        if (decoration.shadow.has_value()) {
                            color_rgba tone = *decoration.shadow;
                            tone.alpha *= opacity;
                            outline_brush->SetColor(to_d2d(tone));
                            context->DrawTextLayout(
                                D2D1::Point2F(placed.origin.x + decoration.shadow_offset.x,
                                    placed.origin.y + decoration.shadow_offset.y),
                                placed.text.Get(), outline_brush.Get(), D2D1_DRAW_TEXT_OPTIONS_NONE);
                        }
                    }
                    // The glyphs drawn at four offsets: an outline around them, or (in the text
                    // colour) the extra stroke of a weight the face does not have.
                    const auto draw_around = [&](const float by, ID2D1SolidColorBrush* const brush) {
                        for (const D2D1_POINT_2F offset : {
                                D2D1::Point2F(-by, 0.0F),
                                D2D1::Point2F(by, 0.0F),
                                D2D1::Point2F(0.0F, -by),
                                D2D1::Point2F(0.0F, by)}) {
                            context->DrawTextLayout(
                                D2D1::Point2F(placed.origin.x + offset.x, placed.origin.y + offset.y),
                                placed.text.Get(), brush, D2D1_DRAW_TEXT_OPTIONS_NONE);
                        }
                    };
                    const float embolden = placed.embolden * .5F;
                    if (outline_brush && outline > 0.0F) draw_around(outline + embolden, outline_brush.Get());
                    if (embolden > 0.0F) draw_around(embolden, text_brush.Get());
                    context->DrawTextLayout(
                        D2D1::Point2F(placed.origin.x, placed.origin.y), placed.text.Get(),
                        text_brush.Get(), D2D1_DRAW_TEXT_OPTIONS_NONE);
                }
                return true;
            };
            const slot* previous_slot = nullptr;
            if (previous_region != nullptr) {
                const auto iterator = std::ranges::find_if(
                    previous_region->ordered_slots,
                    [&current](const slot& value) { return value.id == current.id; });
                if (iterator != previous_region->ordered_slots.end() &&
                    current.stage_index > iterator->stage_index &&
                    current.lines != iterator->lines)
                    previous_slot = &*iterator;
            }
            const float region_progress = region.style.reduced_motion ||
                    region.style.crossfade_milliseconds == 0U
                ? 1.0F
                : transition_milliseconds == 0U
                    ? refinement_progress
                    : (std::min)(1.0F,
                        refinement_progress *
                            static_cast<float>(transition_milliseconds) /
                            static_cast<float>(region.style.crossfade_milliseconds));
            if (previous_slot != nullptr &&
                !draw_slot(*previous_slot, 1.0F - region_progress))
                return compositor_error::drawing_failed;
            if (!draw_slot(current, previous_slot == nullptr ? 1.0F : region_progress))
                return compositor_error::drawing_failed;
        }
    }
    return compositor_error::none;
}

} // namespace

struct overlay_compositor::implementation final {
    HWND window{};
    std::uint32_t width{};
    std::uint32_t height{};
    com_ptr<ID3D11Device> d3d_device;
    com_ptr<IDXGISwapChain1> swap_chain;
    com_ptr<IDCompositionDevice> composition_device;
    com_ptr<IDCompositionTarget> composition_target;
    com_ptr<IDCompositionVisual> composition_visual;
    com_ptr<ID2D1Factory1> d2d_factory;
    com_ptr<ID2D1Device> d2d_device;
    com_ptr<ID2D1DeviceContext> d2d_context;
    com_ptr<ID2D1Bitmap1> target_bitmap;
    com_ptr<IDWriteFactory> write_factory;

    [[nodiscard]] HRESULT create_target_bitmap() noexcept {
        target_bitmap.Reset();
        com_ptr<IDXGISurface> surface;
        HRESULT result = swap_chain->GetBuffer(0U, IID_PPV_ARGS(&surface));
        if (FAILED(result)) return result;
        const D2D1_BITMAP_PROPERTIES1 properties = D2D1::BitmapProperties1(
            D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
        result = d2d_context->CreateBitmapFromDxgiSurface(surface.Get(), &properties, &target_bitmap);
        if (SUCCEEDED(result)) d2d_context->SetTarget(target_bitmap.Get());
        return result;
    }
};

overlay_compositor::overlay_compositor() noexcept
    : owner_thread_(GetCurrentThreadId()), impl_(std::make_unique<implementation>()) {}

overlay_compositor::~overlay_compositor() { reset(); }

compositor_error overlay_compositor::initialize(
    const HWND overlay_window,
    ID3D11Device* const device,
    const std::uint32_t width,
    const std::uint32_t height) noexcept {
    if (!on_owner_thread()) return compositor_error::wrong_thread;
    if (overlay_window == nullptr || device == nullptr || width == 0U || height == 0U)
        return compositor_error::invalid_argument;
    reset();
    impl_->window = overlay_window;
    impl_->width = width;
    impl_->height = height;
    com_ptr<IDXGIDevice> dxgi_device;
    if (FAILED(device->QueryInterface(IID_PPV_ARGS(&dxgi_device))))
        return compositor_error::device_creation_failed;
    com_ptr<IDXGIAdapter> adapter;
    if (FAILED(dxgi_device->GetAdapter(&adapter))) return compositor_error::device_creation_failed;
    // Capture submits and maps textures on its own thread. Rendering must not use that
    // device's immediate context concurrently; overlay backgrounds arrive as CPU pixels.
    if (FAILED(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0U, D3D11_SDK_VERSION,
            &impl_->d3d_device, nullptr, nullptr)))
        return compositor_error::device_creation_failed;
    dxgi_device.Reset();
    if (FAILED(impl_->d3d_device.As(&dxgi_device))) return compositor_error::device_creation_failed;
    com_ptr<IDXGIFactory2> factory;
    if (FAILED(adapter->GetParent(IID_PPV_ARGS(&factory))))
        return compositor_error::device_creation_failed;

    DXGI_SWAP_CHAIN_DESC1 description{};
    description.Width = width;
    description.Height = height;
    description.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    description.SampleDesc.Count = 1U;
    description.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    description.BufferCount = 2U;
    description.Scaling = DXGI_SCALING_STRETCH;
    description.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
    description.AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED;
    if (FAILED(factory->CreateSwapChainForComposition(
            impl_->d3d_device.Get(), &description, nullptr, &impl_->swap_chain)))
        return compositor_error::composition_creation_failed;

    if (FAILED(DCompositionCreateDevice(dxgi_device.Get(), IID_PPV_ARGS(&impl_->composition_device))) ||
        FAILED(impl_->composition_device->CreateTargetForHwnd(
            overlay_window, TRUE, &impl_->composition_target)) ||
        FAILED(impl_->composition_device->CreateVisual(&impl_->composition_visual)) ||
        FAILED(impl_->composition_visual->SetContent(impl_->swap_chain.Get())) ||
        FAILED(impl_->composition_target->SetRoot(impl_->composition_visual.Get())))
        return compositor_error::composition_creation_failed;

    D2D1_FACTORY_OPTIONS factory_options{};
    if (FAILED(D2D1CreateFactory(
            D2D1_FACTORY_TYPE_MULTI_THREADED,
            __uuidof(ID2D1Factory1),
            &factory_options,
            reinterpret_cast<void**>(impl_->d2d_factory.GetAddressOf()))) ||
        FAILED(impl_->d2d_factory->CreateDevice(dxgi_device.Get(), &impl_->d2d_device)) ||
        FAILED(impl_->d2d_device->CreateDeviceContext(
            D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &impl_->d2d_context)) ||
        FAILED(DWriteCreateFactory(
            DWRITE_FACTORY_TYPE_SHARED,
            __uuidof(IDWriteFactory),
            reinterpret_cast<IUnknown**>(impl_->write_factory.GetAddressOf()))) ||
        FAILED(impl_->create_target_bitmap()))
        return compositor_error::device_creation_failed;
    return FAILED(impl_->composition_device->Commit())
        ? compositor_error::commit_failed
        : compositor_error::none;
}

compositor_error overlay_compositor::resize(
    const std::uint32_t width,
    const std::uint32_t height) noexcept {
    if (!on_owner_thread()) return compositor_error::wrong_thread;
    if (!impl_->swap_chain || width == 0U || height == 0U) return compositor_error::invalid_argument;
    if (width == impl_->width && height == impl_->height) return compositor_error::none;
    impl_->d2d_context->SetTarget(nullptr);
    impl_->target_bitmap.Reset();
    if (FAILED(impl_->swap_chain->ResizeBuffers(
            2U, width, height, DXGI_FORMAT_B8G8R8A8_UNORM, 0U)) ||
        FAILED(impl_->create_target_bitmap()))
        return compositor_error::device_creation_failed;
    impl_->width = width;
    impl_->height = height;
    return compositor_error::none;
}

compositor_error overlay_compositor::render(
    const desired_state& state,
    const float dpi_scale,
    const desired_state* const previous,
    const float refinement_progress,
    const std::uint32_t transition_milliseconds) noexcept {
    if (!on_owner_thread()) return compositor_error::wrong_thread;
    if (!impl_->d2d_context || dpi_scale <= 0.0F ||
        !std::isfinite(refinement_progress) || refinement_progress < 0.0F ||
        refinement_progress > 1.0F) return compositor_error::invalid_argument;
    // All capture and layout coordinates are physical pixels.
    impl_->d2d_context->SetDpi(96.0F, 96.0F);
    impl_->d2d_context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    impl_->d2d_context->BeginDraw();
    impl_->d2d_context->Clear(D2D1_COLOR_F{0.0F, 0.0F, 0.0F, 0.0F});
    const compositor_error drawn = draw_regions(impl_->d2d_context.Get(), impl_->d2d_factory.Get(),
        impl_->write_factory.Get(), state, dpi_scale, previous, refinement_progress,
        transition_milliseconds);
    if (drawn != compositor_error::none) return drawn;
    HRESULT result = impl_->d2d_context->EndDraw();
    if (FAILED(result)) return compositor_error::drawing_failed;
    result = impl_->swap_chain->Present(1U, 0U);
    if (FAILED(result)) return compositor_error::drawing_failed;
    return FAILED(impl_->composition_device->Commit())
        ? compositor_error::commit_failed
        : compositor_error::none;
}

void overlay_compositor::reset() noexcept {
    if (!impl_ || !on_owner_thread()) return;
    if (impl_->d2d_context) impl_->d2d_context->SetTarget(nullptr);
    impl_ = std::make_unique<implementation>();
}

bool overlay_compositor::on_owner_thread() const noexcept {
    return owner_thread_ == GetCurrentThreadId();
}

std::shared_ptr<const background_frame> compose_over_frame(
    const desired_state& state,
    const float dpi_scale,
    const background_frame& frame) noexcept {
    try {
        if (frame.width == 0U || frame.height == 0U || frame.stride < frame.width * 4U ||
            frame.pixels.size() < static_cast<std::size_t>(frame.stride) * frame.height ||
            !std::isfinite(dpi_scale) || dpi_scale <= 0.0F) return {};
        // Declared first so every COM object below is released before the apartment is left.
        const HRESULT apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        struct apartment_guard final {
            bool owned;
            ~apartment_guard() { if (owned) CoUninitialize(); }
        } const guard{SUCCEEDED(apartment)};
        com_ptr<IWICImagingFactory> wic;
        com_ptr<IWICBitmap> bitmap;
        com_ptr<ID2D1Factory1> factory;
        com_ptr<IDWriteFactory> write_factory;
        com_ptr<ID2D1RenderTarget> target;
        com_ptr<ID2D1DeviceContext> context;
        com_ptr<ID2D1Bitmap> game;
        const D2D1_FACTORY_OPTIONS options{};
        if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
                IID_PPV_ARGS(&wic))) ||
            FAILED(wic->CreateBitmap(frame.width, frame.height, GUID_WICPixelFormat32bppPBGRA,
                WICBitmapCacheOnLoad, &bitmap)) ||
            FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, __uuidof(ID2D1Factory1),
                &options, reinterpret_cast<void**>(factory.GetAddressOf()))) ||
            FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
                reinterpret_cast<IUnknown**>(write_factory.GetAddressOf()))) ||
            FAILED(factory->CreateWicBitmapRenderTarget(bitmap.Get(), D2D1::RenderTargetProperties(
                D2D1_RENDER_TARGET_TYPE_SOFTWARE,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
                96.0F, 96.0F), &target)) ||
            FAILED(target.As(&context)) ||
            FAILED(context->CreateBitmap(D2D1::SizeU(frame.width, frame.height), frame.pixels.data(),
                frame.stride, D2D1::BitmapProperties(D2D1::PixelFormat(
                    DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED)), &game)))
            return {};
        context->SetDpi(96.0F, 96.0F);
        context->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        context->BeginDraw();
        context->Clear(D2D1_COLOR_F{0.0F, 0.0F, 0.0F, 0.0F});
        // Drawing the overlay onto the frame equals the system compositing the overlay window over
        // the game: source-over is associative.
        context->DrawBitmap(game.Get());
        const compositor_error drawn = draw_regions(context.Get(), factory.Get(), write_factory.Get(),
            state, dpi_scale, nullptr, 1.0F, 0U);
        if (FAILED(context->EndDraw()) || drawn != compositor_error::none) return {};
        WICRect all{0, 0, static_cast<INT>(frame.width), static_cast<INT>(frame.height)};
        com_ptr<IWICBitmapLock> lock;
        UINT stride{};
        UINT size{};
        BYTE* data{};
        if (FAILED(bitmap->Lock(&all, WICBitmapLockRead, &lock)) ||
            FAILED(lock->GetStride(&stride)) || FAILED(lock->GetDataPointer(&size, &data)) ||
            static_cast<std::size_t>(stride) * frame.height > size)
            return {};
        return make_background_frame(
            std::span<const std::byte>(reinterpret_cast<const std::byte*>(data),
                static_cast<std::size_t>(stride) * frame.height),
            frame.width, frame.height, stride, static_cast<std::size_t>(stride) * frame.height);
    } catch (...) {
        return {};
    }
}

} // namespace infini::overlay

#endif
