#include "infini/overlay/background_treatment.hpp"
#include "infini/overlay/overlay_renderer.hpp"
#include "infini/overlay/text_layout.hpp"
#include "infini/overlay/overlay_window.hpp"
#include "infini/overlay/overlay_compositor.hpp"
#include "infini/diagnostics/performance_sampler.hpp"
#include "restore_tuning_data.hpp"

#include <cassert>
#include <cmath>
#include <cstddef>
#include <memory>
#include <span>
#include <vector>
#include <chrono>
#include <iostream>
#include <string_view>

int main(int argc, char** argv) {
    if (argc > 1 && std::string_view(argv[1]) == "--benchmark") {
        using namespace infini::overlay;
        constexpr std::size_t budget = 32U * 1024U * 1024U;
        std::vector<std::byte> pixels(960U * 1920U * 4U, std::byte{80});
        const auto frame = make_background_frame(pixels, 960U, 1920U, 3840U, budget);
        background_blur_cache cache;
        const auto start = std::chrono::steady_clock::now();
        std::shared_ptr<const background_frame> last;
        for (int update = 0; update < 20; ++update) {
            last = cache.get(frame, 12U, budget, {0, 0, 960, 1920}, {20, 30, 800, 1700});
            assert(last);
        }
        std::cout << "20 incremental overlay updates ms=" << std::chrono::duration<double, std::milli>(
            std::chrono::steady_clock::now() - start).count() << '\n';
        return 0;
    }
    using namespace infini::overlay;
    if (argc > 1 && std::string_view(argv[1]) == "--gpu-smoke") {
        // Exercise the real D3D/D2D initialization and present path without displaying a window.
        Microsoft::WRL::ComPtr<ID3D11Device> capture_device;
        assert(SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0U, D3D11_SDK_VERSION,
            &capture_device, nullptr, nullptr)));
        overlay_window hidden;
        assert(hidden.create({0, 0, 640, 480}) == overlay_window_error::none);
        overlay_compositor compositor;
        assert(compositor.initialize(hidden.handle(), capture_device.Get(), 640U, 480U) == compositor_error::none);
        desired_state empty{};
        assert(compositor.render(empty, 1.0F) == compositor_error::none);
        assert(compositor.resize(800U, 600U) == compositor_error::none);
        assert(compositor.render(empty, 1.0F) == compositor_error::none);
        assert(IsWindowVisible(hidden.handle()) == FALSE);
        std::cout << "Hidden overlay GPU initialization, rendering and resize passed\n";
        return 0;
    }
    Microsoft::WRL::ComPtr<IDWriteFactory> factory;
    assert(SUCCEEDED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(factory.GetAddressOf()))));
    assert(should_show_overlay({true, false, false, true}));
    assert(!should_show_overlay({false, false, false, true}));
    assert(!should_show_overlay({true, true, false, true}));
    assert(!should_show_overlay({true, false, true, true}));
    assert(!should_show_overlay({true, false, false, false}));
    const auto identity_value = [](const std::byte value) {
        identity result{};
        result.front() = value;
        return result;
    };
    region value{};
    value.id = identity_value(std::byte{1});
    value.bounds = {0.0F, 0.0F, 800.0F, 320.0F};
    value.style.maximum_lines = 3U;
    value.ordered_slots = {
        slot{identity_value(std::byte{2}), 1U, slot_state::waiting, 0U,
             {slot_line{u"", rect_f{0.0F, 80.0F, 800.0F, 80.0F}, 1U}}, u"B"},
        slot{identity_value(std::byte{1}), 0U, slot_state::success, 1U,
             {slot_line{u"A long translated subtitle", rect_f{0.0F, 0.0F, 800.0F, 40.0F}, 1U},
              slot_line{u"that must wrap without moving other slots",
                        rect_f{0.0F, 40.0F, 800.0F, 40.0F}, 1U}},
             u"A"},
        slot{identity_value(std::byte{3}), 2U, slot_state::failure, 0U,
             {slot_line{u"", rect_f{0.0F, 160.0F, 800.0F, 80.0F}, 1U}}, u"C"},
        slot{identity_value(std::byte{4}), 3U, slot_state::streaming, 1U,
             {slot_line{u"实时翻译结果", rect_f{0.0F, 240.0F, 800.0F, 80.0F}, 1U}}, u"D"},
    };
    const auto layout = layout_slot_lines(value, value.ordered_slots[1], factory.Get(), 3.0F);
    assert(layout.size() == 2U);
    // Each translated line lands on the captured line it replaces, at its height.
    assert(std::abs(layout[0].bounds.height - 40.0F) < 0.01F);
    assert(layout[1].bounds.y == 40.0F);
    assert(layout[0].ink_bounds.height <= 40.01F);
    slot sparse_menu = value.ordered_slots[1];
    sparse_menu.lines = {slot_line{u"菜单", rect_f{40.0F, 90.0F, 700.0F, 2000.0F}, 1U}};
    const auto sparse_layout = layout_slot_lines(value, sparse_menu, factory.Get(), 1.75F);
    assert(sparse_layout.front().font_size <= value.style.preferred_font_size * 1.75F);
    assert(sparse_layout.front().bounds.x == 40.0F);
    assert(sparse_layout.front().bounds.y == 90.0F);

    // Fit every glyph of CJK, wide Latin and mixed scripts into tight physical OCR boxes.
    // DPI must not force a 14px label to use a 36px minimum font or replace it with ellipses.
    for (const auto* translated : {u"无障碍与键盘鼠标映射", u"WWW MMM wide glyphs", u"声音 Audio 设置"}) {
        slot tight = sparse_menu;
        tight.lines = {slot_line{translated, {40.0F, 90.0F, 86.0F, 14.0F}, 1U}};
        for (const float dpi : {1.0F, 1.75F, 3.0F}) {
            const auto fitted = layout_slot_lines(value, tight, factory.Get(), dpi);
            assert(fitted.size() == 1U);
            const auto& line = fitted.front();
            assert(line.ink_bounds.width <= 86.01F && line.ink_bounds.height <= 14.01F);
            assert(line.ink_bounds.y >= 90.0F && line.ink_bounds.y + line.ink_bounds.height <= 104.01F);
            assert(line.font_size < value.style.minimum_font_size * dpi);
            assert(line.outline_width == 0.0F);
            DWRITE_TRIMMING trimming{};
            Microsoft::WRL::ComPtr<IDWriteInlineObject> sign;
            assert(SUCCEEDED(line.text->GetTrimming(&trimming, &sign)));
            assert(trimming.granularity == DWRITE_TRIMMING_GRANULARITY_NONE && !sign);
            DWRITE_LINE_METRICS metrics{};
            UINT32 count{};
            assert(SUCCEEDED(line.text->GetLineMetrics(&metrics, 1U, &count)));
            assert(count == 1U && !metrics.isTrimmed && metrics.length == tight.lines[0].text.size());
        }
    }

    // Two distant menu labels blur their own backgrounds and leave the space between untouched.
    region menu = value;
    menu.bounds = {0.0F, 0.0F, 800.0F, 2000.0F};
    const slot_line first_label{u"设置", {40.0F, 100.0F, 200.0F, 40.0F}, 1U};
    const slot_line second_label{u"声音", {40.0F, 700.0F, 200.0F, 40.0F}, 1U};
    const auto first_mask = text_background_bounds(menu, first_label,
        {first_label.bounds, 24.0F, 1U, {}, {}, {}}, {40.0F, 104.0F, 48.0F, 30.0F}, 1.75F);
    const auto second_mask = text_background_bounds(menu, second_label,
        {second_label.bounds, 24.0F, 1U, {}, {}, {}}, {40.0F, 704.0F, 48.0F, 30.0F}, 1.75F);
    assert(first_mask.x == 33.0F && first_mask.y == 93.0F);
    assert(first_mask.width == 214.0F && first_mask.height == 54.0F);
    assert(first_mask.y + first_mask.height < 400.0F && second_mask.y > 400.0F);
    const slot_line paragraph{u"合并后的译文", menu.bounds, 12U};
    const auto paragraph_mask = text_background_bounds(menu, paragraph,
        {menu.bounds, 24.0F, 2U, {}, {}, {}}, {8.0F, 0.0F, 300.0F, 60.0F}, 1.0F);
    assert(paragraph_mask.height == 64.0F && paragraph_mask.width == 308.0F);
    assert(paragraph_mask.height < menu.bounds.height / 10.0F);

    // A rectangle covering several captured lines has to share its height between them, so it draws
    // smaller than a rectangle of the same height standing for a single line.
    slot spanning = value.ordered_slots[1];
    value.style.preferred_font_size = 100.0F;
    spanning.lines = {slot_line{u"两行合并", rect_f{0.0F, 0.0F, 800.0F, 80.0F}, 2U}};
    slot single = spanning;
    single.lines.front().source_line_count = 1U;
    assert(layout_slot_lines(value, spanning, factory.Get(), 1.0F).front().font_size <
           layout_slot_lines(value, single, factory.Get(), 1.0F).front().font_size);
    value.style.preferred_font_size = 24.0F;

    value.style.background = background_mode::offset;
    value.destination_bounds = rect_f{1000.0F, 100.0F, 600.0F, 300.0F};
    const auto offset_layout = layout_slot_lines(value, value.ordered_slots[1], factory.Get(), 1.0F);
    assert(offset_layout.front().bounds.x == 1000.0F);
    assert(offset_layout.front().bounds.y == 100.0F);
    assert(offset_layout.front().bounds.width == 600.0F);

    value.style.background = background_mode::floating_panel;
    desired_state hover_state{
        identity_value(std::byte{1}), identity_value(std::byte{2}), 1U, {value}};
    const auto hidden_panel = visible_state_for_cursor(
        hover_state, point_f{900.0F, 100.0F});
    const auto visible_panel = visible_state_for_cursor(
        hover_state, point_f{100.0F, 100.0F});
    const auto unavailable_cursor = visible_state_for_cursor(hover_state, std::nullopt);
    assert(hidden_panel.regions.empty());
    assert(visible_panel.regions.size() == 1U);
    assert(unavailable_cursor.regions.empty());
    desired_state waiting = hover_state;
    for (auto& item : waiting.regions.front().ordered_slots) {
        item.state = slot_state::waiting;
        for (auto& line : item.lines) line.text = u" \r\n";
    }
    waiting.regions.front().style.background = background_mode::opaque;
    assert(visible_state_for_cursor(waiting, std::nullopt).regions.empty());
    waiting.regions.front().ordered_slots.front().state = slot_state::failure;
    assert(visible_state_for_cursor(waiting, std::nullopt).regions.empty());
    region_style opaque_style = value.style;
    opaque_style.background = background_mode::opaque;
    opaque_style.background_color.alpha = 0.3F;
    assert(resolve_background(opaque_style, {}, false).background.alpha == 1.0F);

    value.style.background = background_mode::automatic_contrast;
    value.destination_bounds.reset();
    const auto light = resolve_background(value.style, {0.9F, 0.9F, 0.9F, 1.0F}, false);
    const auto dark = resolve_background(value.style, {0.05F, 0.05F, 0.05F, 1.0F}, false);
    assert(light.text.red == 0.0F);
    assert(dark.text.red == 1.0F);
    assert(light.background.alpha == 1.0F);
    assert(dark.background.alpha == 1.0F);

    const std::vector<std::byte> pixels{
        std::byte{255}, std::byte{255}, std::byte{255}, std::byte{255},
        std::byte{0}, std::byte{0}, std::byte{0}, std::byte{255},
    };
    const auto background = make_background_frame(pixels, 2U, 1U, 8U, 64U);
    assert(background);
    assert(std::abs(background->average.red - 0.5F) < 0.01F);
    assert(std::abs(background->average.green - 0.5F) < 0.01F);
    assert(std::abs(background->average.blue - 0.5F) < 0.01F);
    assert(!make_background_frame(pixels, 2U, 1U, 7U, 64U));
    const auto cropped = crop_background_frame(
        *background, {0.0F, 0.0F, 1.0F, 1.0F}, {0.0F, 0.0F, 2.0F, 1.0F}, 64U);
    assert(cropped && cropped->width == 1U && cropped->height == 1U);
    assert(cropped->average.red > 0.99F);
    const auto blurred = blur_background_frame(*background, 1U, 64U);
    assert(blurred && blurred->pixels != background->pixels);
    // Sample actual glyph pixels before blur, with a scaled, offset capture coordinate system.
    for (const color_rgba ink : {color_rgba{1, 1, 1, 1}, color_rgba{1, 0, 0, 1},
            color_rgba{1, 0, 1, 1}, color_rgba{.6F, .8F, 1, 1}, color_rgba{0, 0, 0, 1}}) {
        std::vector<std::byte> source(64U * 32U * 4U);
        const bool light_background = ink.red == 0 && ink.green == 0 && ink.blue == 0;
        for (std::size_t pixel = 0; pixel < source.size(); pixel += 4U) {
            source[pixel] = source[pixel + 1U] = source[pixel + 2U] =
                light_background ? std::byte{255} : std::byte{0};
            source[pixel + 3U] = std::byte{255};
        }
        const auto blank = make_background_frame(source, 64U, 32U, 256U, source.size());
        assert(!sample_text_color(*blank, {100, 50, 128, 64}, {120, 70, 80, 24}, shipped_restore_tuning()));
        for (std::size_t y = 10; y < 22; ++y)
            for (std::size_t x = 12; x < 48; ++x)
                if (x % 6U < 3U) {
                    const auto pixel = y * 256U + x * 4U;
                    source[pixel] = static_cast<std::byte>(std::lround(ink.blue * 255));
                    source[pixel + 1U] = static_cast<std::byte>(std::lround(ink.green * 255));
                    source[pixel + 2U] = static_cast<std::byte>(std::lround(ink.red * 255));
                }
        const auto captured = make_background_frame(source, 64U, 32U, 256U, source.size());
        const auto sampled = sample_text_color(*captured, {100, 50, 128, 64}, {120, 70, 80, 24}, shipped_restore_tuning());
        assert(sampled && std::abs(sampled->red - ink.red) < .01F &&
            std::abs(sampled->green - ink.green) < .01F && std::abs(sampled->blue - ink.blue) < .01F);
        const auto text_crop = crop_background_frame(*captured, {120, 70, 80, 24},
            {100, 50, 128, 64}, source.size());
        assert(text_crop && text_crop->width == 40U && text_crop->height == 12U);
    }
    {
        // White glyphs with a thinner black shadow over busy stripes, mostly light yellow: the
        // glyph fill leads, and the shadow is the candidate of the other polarity.
        std::vector<std::byte> source(64U * 32U * 4U);
        const auto paint = [&](const std::size_t x, const std::size_t y, const int red, const int green, const int blue) {
            const auto pixel = y * 256U + x * 4U;
            source[pixel] = static_cast<std::byte>(blue);
            source[pixel + 1U] = static_cast<std::byte>(green);
            source[pixel + 2U] = static_cast<std::byte>(red);
            source[pixel + 3U] = std::byte{255};
        };
        for (std::size_t y = 0; y < 32U; ++y)
            for (std::size_t x = 0; x < 64U; ++x) {
                if ((x / 2U) % 4U < 2U) paint(x, y, 240, 230, 120);
                else if ((x / 2U) % 4U == 2U) paint(x, y, 150, 40, 160);
                else paint(x, y, 60, 160, 200);
            }
        for (std::size_t y = 10; y < 22; ++y)
            for (std::size_t x = 12; x < 48; ++x) {
                if (x % 6U < 3U) paint(x, y, 255, 255, 255);
                else if (x % 6U == 3U) paint(x, y, 0, 0, 0);
            }
        const auto busy = make_background_frame(source, 64U, 32U, 256U, source.size());
        const auto candidates = text_color_candidates(*busy, {100, 50, 128, 64}, {120, 70, 80, 24}, shipped_restore_tuning());
        assert(candidates.size() == 2U);
        assert(candidates[0].red > .99F && candidates[0].green > .99F && candidates[0].blue > .99F);
        assert(candidates[1].red < .01F && candidates[1].green < .01F && candidates[1].blue < .01F);
    }

    // Large labels can retain a fine outline; a high-DPI preference cannot turn it into bold text.
    for (const float dpi : {1.0F, 1.75F, 3.0F}) {
        const auto outlined = layout_slot_lines(value, value.ordered_slots[1], factory.Get(), dpi);
        for (const auto& line : outlined) {
            assert(line.outline_width <= .75F);
            assert(line.outline_width <= line.font_size / 40.0F);
        }
    }
    background_blur_cache blur_cache;
    const auto first_blur = blur_cache.get(background, 1U, 64U, {0, 0, 2, 1}, {0, 0, 2, 1});
    const auto reused_blur = blur_cache.get(background, 1U, 64U, {0, 0, 2, 1}, {0, 0, 2, 1});
    assert(first_blur && first_blur == reused_blur);
    blur_cache.clear();
    assert(blur_cache.get(background, 1U, 64U, {0, 0, 2, 1}, {0, 0, 2, 1}) != first_blur);
    // Cropping belongs inside the cache: repeated streamed items reuse the same prepared pixels.
    const auto left_crop = blur_cache.get(background, 1U, 64U, {10, 20, 4, 2}, {10, 20, 2, 2});
    assert(left_crop && left_crop->width == 1U);
    assert(blur_cache.get(background, 1U, 64U, {10, 20, 4, 2}, {10, 20, 2, 2}) == left_crop);
    const auto right_crop = blur_cache.get(background, 1U, 64U, {10, 20, 4, 2}, {12, 20, 2, 2});
    assert(right_crop && right_crop != left_crop && right_crop->average.red < .01F);
    const auto newer_frame = make_background_frame(pixels, 2U, 1U, 8U, 64U);
    assert(blur_cache.get(newer_frame, 1U, 64U, {10, 20, 4, 2}, {10, 20, 2, 2}) != left_crop);
    background_blur_cache bounded_cache;
    auto transient = bounded_cache.get(background, 1U, 8U, {0, 0, 2, 1}, {0, 0, 2, 1});
    assert(transient);
    std::weak_ptr<const background_frame> evicted = transient;
    transient.reset();
    assert(!evicted.expired()); // Cache retains the result after the caller finishes drawing.
    assert(bounded_cache.get(background, 1U, 8U, {0, 0, 2, 1}, {1, 0, 1, 1}));
    assert(evicted.expired()); // Total retained prepared pixels respect the byte budget.
    assert(!bounded_cache.get(background, 0U, 4U, {0, 0, 2, 1}, {0, 0, 2, 1}));

    background_frame_cache cache{64U};
    assert(cache.update(identity_value(std::byte{9}), background, false));
    assert(cache.snapshot(identity_value(std::byte{9}), false) == background);
    assert(!cache.snapshot(identity_value(std::byte{9}), true));
    assert(cache.update(identity_value(std::byte{9}), background, true));
    assert(cache.snapshot(identity_value(std::byte{9}), true) == background);
    assert(cache.retained_bytes() == pixels.size());
    cache.clear();
    assert(cache.retained_bytes() == 0U);
    assert(!cache.snapshot(identity_value(std::byte{9}), false));

    renderer_state renderer;
    desired_state state{
        identity_value(std::byte{1}), identity_value(std::byte{2}), 1U, {value}};
    assert(renderer.apply(state, false) == apply_error::capture_exclusion_required);
    assert(renderer.apply(state, true) == apply_error::background_unavailable);
    state.regions.front().background_pixels = background;
    assert(renderer.apply(state, true) == apply_error::none);
    assert(renderer.applied_revision() == 1U);
    assert(renderer.apply(state, true) == apply_error::stale_revision);
    state.revision = 2U;
    assert(renderer.apply(state, true) == apply_error::none);

    desired_state refined = state;
    refined.revision = 3U;
    refined.regions.front().style.minimum_dwell_milliseconds = 650U;
    refined.regions.front().style.crossfade_milliseconds = 140U;
    refined.regions.front().ordered_slots.front().stage_index = 2U;
    refined.regions.front().ordered_slots.front().lines.front().text = u"Refined translation";
    const auto transition = plan_refinement_transition(state, refined);
    assert(transition.has_value());
    assert(transition->minimum_dwell_milliseconds == 650U);
    assert(transition->crossfade_milliseconds == 140U);
    refined.regions.front().style.reduced_motion = true;
    assert(plan_refinement_transition(state, refined)->crossfade_milliseconds == 0U);
    refined.regions.front().ordered_slots.front().stage_index =
        state.regions.front().ordered_slots.front().stage_index;
    assert(!plan_refinement_transition(state, refined).has_value());

    infini::diagnostics::performance_sampler sampler{3U};
    sampler.push({10.0, 100U, std::nullopt, 20.0, 100.0, 60.0, 1U});
    sampler.push({30.0, 200U, 4.0, 40.0, 200.0, 30.0, 2U});
    const auto summary = sampler.summarize();
    assert(summary.sample_count == 2U);
    assert(summary.committed_bytes_peak == 200U);
    assert(summary.gpu_time_p95.has_value());
    assert(summary.queue_replacements_total == 3U);
    return 0;
}
