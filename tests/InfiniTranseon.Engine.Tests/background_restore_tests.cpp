// Core algorithm test for restoring the background under captured text: synthetic clean
// backgrounds get rasterised glyph strokes, the restore removes them, and the result is compared
// with the clean background where the strokes were. `--evidence <dir>` writes before/after PNGs
// of three scenes and measures per-box restore time instead.

#include "infini/ocr/cloud_crop_encoder.hpp"
#include "infini/overlay/background_restore.hpp"
#include "infini/overlay/background_treatment.hpp"
#include "infini/overlay/overlay_compositor.hpp"
#include "infini/overlay/text_layout.hpp"
#include "restore_tuning_data.hpp"

#include <windows.h>

#include <d2d1.h>
#include <dwrite.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <algorithm>
#include <cassert>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iostream>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

using namespace infini::overlay;

namespace {

const restore_tuning tuning = shipped_restore_tuning();

struct rgb8 final {
    float r{};
    float g{};
    float b{};
};

struct image final {
    int width{};
    int height{};
    std::vector<rgb8> pixels;
    rgb8& at(const int x, const int y) { return pixels[static_cast<std::size_t>(y) * width + x]; }
    [[nodiscard]] rgb8 at(const int x, const int y) const { return pixels[static_cast<std::size_t>(y) * width + x]; }
};

using background_fn = std::function<rgb8(int, int)>;

[[nodiscard]] image make_background(const int width, const int height, const background_fn& color) {
    image result{width, height, std::vector<rgb8>(static_cast<std::size_t>(width) * height)};
    for (int y{}; y < height; ++y)
        for (int x{}; x < width; ++x) result.at(x, y) = color(x, y);
    return result;
}

[[nodiscard]] float hash01(const int x, const int y, const int seed) {
    std::uint32_t h = static_cast<std::uint32_t>(x) * 374761393U + static_cast<std::uint32_t>(y) * 668265263U +
        static_cast<std::uint32_t>(seed) * 2246822519U;
    h = (h ^ (h >> 13U)) * 1274126177U;
    return static_cast<float>((h ^ (h >> 16U)) & 0xFFFFU) / 65535.0F;
}

// Bilinear value noise with the given cell size: soft, low-frequency texture.
[[nodiscard]] float value_noise(const float x, const float y, const float cell, const int seed) {
    const float u = x / cell, v = y / cell;
    const int x0 = static_cast<int>(std::floor(u)), y0 = static_cast<int>(std::floor(v));
    const float fx = u - static_cast<float>(x0), fy = v - static_cast<float>(y0);
    const float sx = fx * fx * (3.0F - 2.0F * fx), sy = fy * fy * (3.0F - 2.0F * fy);
    const float a = hash01(x0, y0, seed), b = hash01(x0 + 1, y0, seed);
    const float c = hash01(x0, y0 + 1, seed), d = hash01(x0 + 1, y0 + 1, seed);
    return (a * (1 - sx) + b * sx) * (1 - sy) + (c * (1 - sx) + d * sx) * sy;
}

struct rect final {
    float x0{};
    float y0{};
    float x1{};
    float y1{};
};

// Blocky glyphs (stems, bars, boxes) laid out like a line of text inside a box of the given height.
[[nodiscard]] std::vector<rect> glyph_line(const float left, const float top, const float line_height,
    const int glyphs, const int seed) {
    std::vector<rect> strokes;
    const float ink_top = top + line_height * 0.12F, ink_bottom = top + line_height * 0.88F;
    const float stroke = (std::max)(1.6F, line_height * 0.11F);
    const float cell = line_height * 0.62F, gap = line_height * 0.16F;
    float x = left;
    for (int index{}; index < glyphs; ++index) {
        const float mid = (ink_top + ink_bottom) * 0.5F;
        switch (static_cast<int>(hash01(index, seed, 7) * 6.0F)) {
        case 0: // H
            strokes.push_back({x, ink_top, x + stroke, ink_bottom});
            strokes.push_back({x + cell - stroke, ink_top, x + cell, ink_bottom});
            strokes.push_back({x, mid - stroke * 0.5F, x + cell, mid + stroke * 0.5F});
            break;
        case 1: // E
            strokes.push_back({x, ink_top, x + stroke, ink_bottom});
            strokes.push_back({x, ink_top, x + cell, ink_top + stroke});
            strokes.push_back({x, mid - stroke * 0.5F, x + cell * 0.8F, mid + stroke * 0.5F});
            strokes.push_back({x, ink_bottom - stroke, x + cell, ink_bottom});
            break;
        case 2: // box
            strokes.push_back({x, ink_top, x + stroke, ink_bottom});
            strokes.push_back({x + cell - stroke, ink_top, x + cell, ink_bottom});
            strokes.push_back({x, ink_top, x + cell, ink_top + stroke});
            strokes.push_back({x, ink_bottom - stroke, x + cell, ink_bottom});
            break;
        case 3: // T
            strokes.push_back({x, ink_top, x + cell, ink_top + stroke});
            strokes.push_back({x + (cell - stroke) * 0.5F, ink_top, x + (cell + stroke) * 0.5F, ink_bottom});
            break;
        case 4: // cross
            strokes.push_back({x + (cell - stroke) * 0.5F, ink_top, x + (cell + stroke) * 0.5F, ink_bottom});
            strokes.push_back({x, mid - stroke * 0.5F, x + cell, mid + stroke * 0.5F});
            break;
        default: // L
            strokes.push_back({x, ink_top, x + stroke, ink_bottom});
            strokes.push_back({x, ink_bottom - stroke, x + cell * 0.85F, ink_bottom});
            break;
        }
        x += cell + gap;
    }
    return strokes;
}

// Anti-aliased coverage of a union of axis-aligned rectangles, grown or shifted as asked.
[[nodiscard]] std::vector<float> coverage(const image& target, const std::vector<rect>& strokes,
    const float grow, const float shift) {
    std::vector<float> result(target.pixels.size());
    for (const rect& raw : strokes) {
        const rect r{raw.x0 - grow + shift, raw.y0 - grow + shift, raw.x1 + grow + shift, raw.y1 + grow + shift};
        for (int y = (std::max)(0, static_cast<int>(r.y0)); y < (std::min)(target.height, static_cast<int>(r.y1) + 1); ++y)
            for (int x = (std::max)(0, static_cast<int>(r.x0)); x < (std::min)(target.width, static_cast<int>(r.x1) + 1); ++x) {
                const float cx = std::clamp((std::min)(r.x1, x + 1.0F) - (std::max)(r.x0, static_cast<float>(x)), 0.0F, 1.0F);
                const float cy = std::clamp((std::min)(r.y1, y + 1.0F) - (std::max)(r.y0, static_cast<float>(y)), 0.0F, 1.0F);
                float& value = result[static_cast<std::size_t>(y) * target.width + x];
                value = (std::max)(value, cx * cy);
            }
    }
    return result;
}

void paint(image& target, const std::vector<float>& amount, const rgb8 color) {
    for (std::size_t index{}; index < amount.size(); ++index) {
        const float a = amount[index];
        rgb8& p = target.pixels[index];
        p = {p.r * (1 - a) + color.r * a, p.g * (1 - a) + color.g * a, p.b * (1 - a) + color.b * a};
    }
}

struct styled_text final {
    rgb8 text{};
    std::optional<rgb8> outline;
    float outline_width{2.0F};
    std::optional<rgb8> shadow;
    float shadow_offset{3.0F};
    float shadow_softness{}; // pixels the shadow's edge fades over on each side
};

// Draws the strokes; returns where any text, outline or shadow ink landed.
std::vector<std::uint8_t> draw_text(image& target, const std::vector<rect>& strokes, const styled_text& style) {
    std::vector<std::uint8_t> ink(target.pixels.size());
    const auto mark = [&](const std::vector<float>& amount) {
        for (std::size_t index{}; index < amount.size(); ++index) if (amount[index] > 0.0F) ink[index] = 1U;
    };
    if (style.shadow) {
        // A soft shadow: the mean of the shape grown and shrunk across its softness.
        std::vector<float> amount(target.pixels.size());
        const int steps = static_cast<int>(std::ceil(style.shadow_softness));
        for (int step = -steps; step <= steps; ++step) {
            const auto layer = coverage(target, strokes, static_cast<float>(step), style.shadow_offset);
            for (std::size_t index{}; index < amount.size(); ++index)
                amount[index] += layer[index] / static_cast<float>(2 * steps + 1);
        }
        paint(target, amount, *style.shadow);
        mark(amount);
    }
    if (style.outline) {
        const auto amount = coverage(target, strokes, style.outline_width, 0.0F);
        paint(target, amount, *style.outline);
        mark(amount);
    }
    const auto amount = coverage(target, strokes, 0.0F, 0.0F);
    paint(target, amount, style.text);
    mark(amount);
    return ink;
}

[[nodiscard]] std::shared_ptr<const background_frame> to_frame(const image& source) {
    const auto stride = static_cast<std::uint32_t>(source.width) * 4U;
    std::vector<std::byte> bytes(static_cast<std::size_t>(stride) * source.height);
    for (std::size_t index{}; index < source.pixels.size(); ++index) {
        const auto clamp = [](const float v) {
            return static_cast<std::byte>(static_cast<std::uint8_t>(std::lround(std::clamp(v, 0.0F, 255.0F))));
        };
        bytes[index * 4U] = clamp(source.pixels[index].b);
        bytes[index * 4U + 1U] = clamp(source.pixels[index].g);
        bytes[index * 4U + 2U] = clamp(source.pixels[index].r);
        bytes[index * 4U + 3U] = std::byte{255};
    }
    return make_background_frame(bytes, static_cast<std::uint32_t>(source.width),
        static_cast<std::uint32_t>(source.height), stride, bytes.size());
}

// What the player sees: the premultiplied patch over the live frame.
[[nodiscard]] image composite(const background_frame& live, const background_frame& patch) {
    image result{static_cast<int>(live.width), static_cast<int>(live.height),
        std::vector<rgb8>(static_cast<std::size_t>(live.width) * live.height)};
    for (std::uint32_t y{}; y < live.height; ++y)
        for (std::uint32_t x{}; x < live.width; ++x) {
            const std::size_t l = static_cast<std::size_t>(y) * live.stride + x * 4U;
            const std::size_t p = static_cast<std::size_t>(y) * patch.stride + x * 4U;
            const auto v = [](const std::vector<std::byte>& bytes, const std::size_t i) {
                return static_cast<float>(std::to_integer<std::uint8_t>(bytes[i]));
            };
            const float a = v(patch.pixels, p + 3U) / 255.0F;
            result.pixels[static_cast<std::size_t>(y) * live.width + x] = {
                v(patch.pixels, p + 2U) + v(live.pixels, l + 2U) * (1 - a),
                v(patch.pixels, p + 1U) + v(live.pixels, l + 1U) * (1 - a),
                v(patch.pixels, p) + v(live.pixels, l) * (1 - a)};
        }
    return result;
}

[[nodiscard]] double psnr(const image& restored, const image& clean, const std::vector<std::uint8_t>& ink) {
    double squared{};
    std::size_t count{};
    for (int y{}; y < clean.height; ++y)
        for (int x{}; x < clean.width; ++x) {
            bool close_to_ink = false;
            for (int dy = -1; dy <= 1 && !close_to_ink; ++dy)
                for (int dx = -1; dx <= 1 && !close_to_ink; ++dx) {
                    const int nx = x + dx, ny = y + dy;
                    close_to_ink = nx >= 0 && ny >= 0 && nx < clean.width && ny < clean.height &&
                        ink[static_cast<std::size_t>(ny) * clean.width + nx] != 0U;
                }
            if (!close_to_ink) continue;
            const rgb8 a = restored.at(x, y), b = clean.at(x, y);
            squared += ((a.r - b.r) * (a.r - b.r) + (a.g - b.g) * (a.g - b.g) + (a.b - b.b) * (a.b - b.b)) / 3.0;
            ++count;
        }
    const double mse = squared / static_cast<double>(count);
    return mse <= 1e-9 ? 99.0 : 10.0 * std::log10(255.0 * 255.0 / mse);
}

struct scenario_result final {
    restored_box report;
    double psnr{};
};

[[nodiscard]] restore_box box_for(const background_frame& live, const rect_f bounds, const float line_height) {
    return {bounds, line_height, sample_text_color(live,
        {0, 0, static_cast<float>(live.width), static_cast<float>(live.height)}, bounds, tuning)};
}

[[nodiscard]] scenario_result run(const background_fn& background, const styled_text& style, const bool with_clean) {
    const int width = 640, height = 120;
    const float line_height = 48.0F;
    const rect_f bounds{40.0F, 36.0F, 540.0F, line_height};
    const image clean = make_background(width, height, background);
    image live = clean;
    const auto ink = draw_text(live, glyph_line(bounds.x, bounds.y, line_height, 12, 3), style);
    const auto live_frame = to_frame(live);
    const auto clean_frame = to_frame(clean);
    const restore_box box = box_for(*live_frame, bounds, line_height);
    const restore_result result = restore_text_background(
        *live_frame, with_clean ? clean_frame.get() : nullptr, {&box, 1U}, tuning, 64U * 1024U * 1024U);
    assert(result.patch && result.boxes.size() == 1U);
    return {result.boxes.front(), psnr(composite(*live_frame, *result.patch), clean, ink)};
}

[[nodiscard]] const char* name(const restore_source source) {
    switch (source) {
    case restore_source::untouched: return "untouched";
    case restore_source::inpainted: return "inpainted";
    case restore_source::clean_frame: return "clean_frame";
    default: return "translucent";
    }
}

void print(const std::string_view label, const scenario_result& value) {
    std::cout << "restore " << label << ": psnr_db=" << value.psnr << " source=" << name(value.report.source)
              << " confidence=" << value.report.confidence << " masked=" << value.report.masked_fraction
              << " texture=" << value.report.texture
              << " outline=" << (value.report.decoration.outline ? "yes" : "no")
              << " shadow=" << (value.report.decoration.shadow ? "yes" : "no") << std::endl;
}

const background_fn flat_dialog = [](int, int) { return rgb8{28, 36, 72}; };
const background_fn light_gradient = [](int x, int y) {
    return rgb8{205.0F + 40.0F * x / 640.0F, 200.0F + 30.0F * x / 640.0F + 10.0F * y / 120.0F, 185.0F + 20.0F * y / 120.0F};
};
const background_fn soft_texture = [](int x, int y) {
    const float n = value_noise(static_cast<float>(x), static_cast<float>(y), 24.0F, 1) - 0.5F;
    const float m = value_noise(static_cast<float>(x), static_cast<float>(y), 9.0F, 2) - 0.5F;
    return rgb8{110.0F + 40.0F * n + 8.0F * m, 90.0F + 34.0F * n + 8.0F * m, 70.0F + 26.0F * n + 8.0F * m};
};
const background_fn busy_scene = [](int x, int y) {
    const float stripes = std::sin(x * 0.9F) * std::cos(y * 1.3F);
    const float noise = hash01(x, y, 5) - 0.5F;
    return rgb8{128.0F + 70.0F * stripes + 90.0F * noise, 120.0F - 60.0F * stripes + 90.0F * noise,
        100.0F + 50.0F * stripes + 90.0F * hash01(x, y, 9) - 45.0F};
};

// Overlapping flat shapes in many colours with hard edges and film grain, as busy scenery behind
// a subtitle is: diagonal bands of two slopes picking from a palette.
const background_fn busy_geometry = [](int x, int y) {
    static constexpr rgb8 palette[] = {{200, 190, 90}, {90, 60, 150}, {170, 120, 160}, {60, 110, 170},
        {190, 140, 110}, {120, 170, 90}, {150, 70, 90}};
    const int band = static_cast<int>(std::floor((x * 0.45F + y) / 41.0F)) +
        3 * static_cast<int>(std::floor((y - x * 0.3F) / 57.0F));
    const rgb8 base = palette[((band % 7) + 7) % 7];
    const float grain = 40.0F * (hash01(x, y, 12) - 0.5F);
    return rgb8{base.r + grain, base.g + grain, base.b + grain};
};

int core_algorithm() {
    const styled_text white_outlined{{245, 245, 245}, rgb8{0, 0, 0}, 2.0F, std::nullopt, 0.0F};
    const styled_text white{{245, 245, 245}, std::nullopt, 0.0F, std::nullopt, 0.0F};
    const styled_text dark{{30, 25, 20}, std::nullopt, 0.0F, std::nullopt, 0.0F};
    const styled_text dark_outlined{{30, 25, 20}, rgb8{255, 255, 255}, 2.0F, std::nullopt, 0.0F};
    const styled_text yellow_outlined{{250, 230, 120}, rgb8{20, 10, 0}, 2.0F, std::nullopt, 0.0F};
    const styled_text yellow{{250, 230, 120}, std::nullopt, 0.0F, std::nullopt, 0.0F};

    struct expectation final {
        const char* label;
        const background_fn* background;
        const styled_text* style;
        double minimum_psnr;
    };
    const expectation cases[] = {
        {"flat dark dialog, white text", &flat_dialog, &white, 40.0},
        {"flat dark dialog, white outlined text", &flat_dialog, &white_outlined, 40.0},
        {"light gradient, dark text", &light_gradient, &dark, 45.0},
        {"light gradient, dark outlined text", &light_gradient, &dark_outlined, 45.0},
        {"soft noise texture, yellow text", &soft_texture, &yellow, 30.0},
        {"soft noise texture, yellow outlined text", &soft_texture, &yellow_outlined, 30.0},
    };
    for (const expectation& item : cases) {
        const scenario_result value = run(*item.background, *item.style, false);
        print(item.label, value);
        assert(value.report.source == restore_source::inpainted);
        assert(value.psnr >= item.minimum_psnr);
        // An outline is copied onto the translation; plain text must not grow one.
        assert(value.report.decoration.outline.has_value() == item.style->outline.has_value());
        assert(!value.report.decoration.shadow.has_value());
    }

    // A drop shadow is copied as a shadow with its direction, not as an outline.
    const styled_text white_shadowed{{245, 245, 245}, std::nullopt, 0.0F, rgb8{0, 0, 0}, 3.0F};
    const scenario_result shadowed = run(flat_dialog, white_shadowed, false);
    print("flat dark dialog, white shadowed text", shadowed);
    assert(shadowed.report.source == restore_source::inpainted && shadowed.psnr >= 40.0);
    assert(shadowed.report.decoration.shadow.has_value() && !shadowed.report.decoration.outline.has_value());
    assert(shadowed.report.decoration.shadow_offset.x > 0.0F && shadowed.report.decoration.shadow_offset.y > 0.0F);

    // A subtitle straight over busy scenery: white text with a soft drop shadow over hard-edged
    // shapes in many colours with grain. Glyphs and shadow are removed and the scenery restored,
    // the shadow is copied as a shadow, and the scenery is not taken for text. The grain alone
    // keeps the PSNR near the glyphs below about 24 dB; a shadow left in place drops it to about 10.
    const styled_text subtitle{{250, 250, 250}, std::nullopt, 0.0F, rgb8{0, 0, 0}, 4.0F, 2.0F};
    const scenario_result busy_subtitle = run(busy_geometry, subtitle, false);
    print("busy geometric scenery, white text with a soft shadow", busy_subtitle);
    assert(busy_subtitle.report.source == restore_source::inpainted && busy_subtitle.psnr >= 15.0);
    assert(busy_subtitle.report.decoration.shadow.has_value() && !busy_subtitle.report.decoration.outline.has_value());
    assert(busy_subtitle.report.decoration.shadow_offset.x > 0.0F && busy_subtitle.report.decoration.shadow_offset.y > 0.0F);

    // A confirmed text-free frame that still matches the surroundings is used as is.
    const scenario_result exact = run(soft_texture, yellow_outlined, true);
    print("soft noise texture with clean frame", exact);
    assert(exact.report.source == restore_source::clean_frame);
    assert(exact.psnr >= 50.0);

    // A caption right under a picture, its last word a link: the picture's edge in the
    // surroundings is not the caption's background, so the link goes with the rest of the text and
    // the picture is left as it is.
    {
        const int width = 640, height = 90;
        const rect_f bounds{40.0F, 34.0F, 540.0F, 24.0F};
        const image clean = make_background(width, height, [](const int x, const int y) {
            return y < 29 ? busy_scene(x, y) : rgb8{248, 249, 250};
        });
        image live = clean;
        const auto words = glyph_line(bounds.x, bounds.y, bounds.height, 20, 21);
        const auto link = glyph_line(bounds.x + 20 * bounds.height * 0.78F, bounds.y, bounds.height, 8, 22);
        auto ink = draw_text(live, words, {{32, 33, 34}});
        const auto link_ink = draw_text(live, link, {{51, 102, 204}});
        for (std::size_t index{}; index < ink.size(); ++index) ink[index] |= link_ink[index];
        const auto live_frame = to_frame(live);
        const restore_box box = box_for(*live_frame, bounds, bounds.height);
        const restore_result result = restore_text_background(*live_frame, nullptr, {&box, 1U}, tuning, 64U * 1024U * 1024U);
        assert(result.patch && result.boxes.size() == 1U);
        const image restored = composite(*live_frame, *result.patch);
        const scenario_result caption{result.boxes.front(), psnr(restored, clean, ink)};
        print("caption under a picture, a link in it", caption);
        assert(caption.report.source == restore_source::inpainted && caption.psnr >= 35.0);
        std::vector<std::uint8_t> picture(ink.size());
        std::fill(picture.begin(), picture.begin() + static_cast<std::ptrdiff_t>(29 * width), std::uint8_t{1});
        assert(psnr(restored, clean, picture) >= 50.0);
    }

    // Small sub-pixel text (coloured fringes outnumber the solid core): the text colour is the
    // glyphs' dark grey, not a fringe's orange or blue.
    {
        const int width = 400, height = 40;
        image live = make_background(width, height, [](int, int) { return rgb8{255, 255, 255}; });
        const auto strokes = glyph_line(10.0F, 12.0F, 14.0F, 18, 31);
        const auto shifted = [&](const float by) {
            std::vector<rect> moved = strokes;
            for (rect& r : moved) { r.x0 += by; r.x1 += by; }
            return coverage(live, moved, 0.0F, 0.0F);
        };
        const auto red = shifted(0.4F), green = shifted(0.0F), blue = shifted(-0.4F);
        for (std::size_t index{}; index < live.pixels.size(); ++index)
            live.pixels[index] = {255.0F - 223.0F * red[index], 255.0F - 222.0F * green[index], 255.0F - 221.0F * blue[index]};
        const auto frame = to_frame(live);
        const auto color = sample_text_color(*frame, {0, 0, static_cast<float>(width), static_cast<float>(height)},
            {10.0F, 12.0F, 380.0F, 14.0F}, tuning);
        assert(color.has_value());
        std::cout << "sub-pixel text colour: " << color->red << ',' << color->green << ',' << color->blue << std::endl;
        assert(color->red < 0.3F && color->green < 0.3F && color->blue < 0.3F &&
            std::abs(color->red - color->blue) < 0.1F);
    }

    // Detection: a busy scene cannot be restored convincingly, so it must fall back.
    const scenario_result busy = run(busy_scene, white_outlined, false);
    print("busy scene, white outlined text", busy);
    assert(busy.report.source == restore_source::translucent);
    assert(busy.report.confidence < 0.5F);
    assert(busy.report.fallback_reason != nullptr);
    std::cout << "Background restore core algorithm checks passed\n";
    return 0;
}

// ---- Evidence: PNGs and timings ----

void write_png(const background_frame& frame, const std::filesystem::path& path) {
    infini::ocr::bgra_image bgra{frame.width, frame.height, frame.stride, frame.pixels};
    const auto encoded = infini::ocr::encode_png(bgra, 64U * 1024U * 1024U);
    assert(encoded.status == infini::ocr::cloud_crop_encode_status::succeeded);
    std::ofstream file(path, std::ios::binary);
    file.write(reinterpret_cast<const char*>(encoded.bytes.data()), static_cast<std::streamsize>(encoded.bytes.size()));
}

void write_png(const image& source, const std::filesystem::path& path) { write_png(*to_frame(source), path); }

struct scene_line final {
    rect_f bounds;
    std::u16string translation;
};

[[nodiscard]] region region_for(const std::vector<scene_line>& lines, const background_frame& live) {
    const rect_f extent{0, 0, static_cast<float>(live.width), static_cast<float>(live.height)};
    region value{};
    value.id[0] = std::byte{1};
    value.style.background = background_mode::restore;
    value.bounds = {lines.front().bounds.x, lines.front().bounds.y, 0, 0};
    float right{}, bottom{};
    slot item{};
    item.id[0] = std::byte{2};
    for (const scene_line& line : lines) {
        item.lines.push_back({line.translation, line.bounds, 1U, sample_text_color(live, extent, line.bounds, tuning), {}, {}});
        value.bounds.x = (std::min)(value.bounds.x, line.bounds.x);
        value.bounds.y = (std::min)(value.bounds.y, line.bounds.y);
        right = (std::max)(right, line.bounds.x + line.bounds.width);
        bottom = (std::max)(bottom, line.bounds.y + line.bounds.height);
    }
    value.bounds.width = right - value.bounds.x;
    value.bounds.height = bottom - value.bounds.y;
    value.ordered_slots.push_back(item);
    return value;
}

void evidence_scene(const std::filesystem::path& directory, const std::string& name_prefix, const image& clean,
    const std::vector<scene_line>& lines, const styled_text& style) {
    image live = clean;
    for (std::size_t index{}; index < lines.size(); ++index) {
        const rect_f& b = lines[index].bounds;
        const int glyphs = static_cast<int>(b.width / (b.height * 0.78F));
        static_cast<void>(draw_text(live, glyph_line(b.x, b.y, b.height, glyphs, static_cast<int>(index) + 11), style));
    }
    const auto live_frame = to_frame(live);
    const rect_f extent{0, 0, static_cast<float>(live.width), static_cast<float>(live.height)};
    region value = region_for(lines, *live_frame);
    const auto reports = restore_region_background(value, *live_frame, extent, nullptr, {}, tuning, 64U * 1024U * 1024U);
    assert(value.background_pixels && value.background_extent && reports.size() == lines.size());
    // Place the patch (cropped around the region) back into the full frame for viewing.
    image restored = live;
    const background_frame& patch = *value.background_pixels;
    const int ox = static_cast<int>(std::lround(value.background_extent->x));
    const int oy = static_cast<int>(std::lround(value.background_extent->y));
    for (std::uint32_t y{}; y < patch.height; ++y)
        for (std::uint32_t x{}; x < patch.width; ++x) {
            const std::size_t p = static_cast<std::size_t>(y) * patch.stride + x * 4U;
            const auto v = [&](const std::size_t i) { return static_cast<float>(std::to_integer<std::uint8_t>(patch.pixels[p + i])); };
            const float a = v(3U) / 255.0F;
            rgb8& d = restored.at(ox + static_cast<int>(x), oy + static_cast<int>(y));
            d = {v(2U) + d.r * (1 - a), v(1U) + d.g * (1 - a), v(0U) + d.b * (1 - a)};
        }
    write_png(live, directory / (name_prefix + "_before.png"));
    write_png(restored, directory / (name_prefix + "_restored.png"));
    // The translation drawn by the overlay compositor's own drawing code, as the player sees it.
    desired_state state{};
    state.regions.push_back(value);
    const auto after = compose_over_frame(state, 1.0F, *live_frame);
    assert(after);
    write_png(*after, directory / (name_prefix + "_after.png"));
    for (const restored_box& report : reports) {
        std::cout << name_prefix << ": source=" << name(report.source) << " confidence=" << report.confidence
                  << " texture=" << report.texture << " masked=" << report.masked_fraction
                  << " outline=" << (report.decoration.outline ? "yes" : "no")
                  << " shadow=" << (report.decoration.shadow ? "yes" : "no");
        if (report.fallback_reason) std::cout << " reason=\"" << report.fallback_reason << '"';
        std::cout << '\n';
    }
}

// ---- Type measurement and grain on real text ----

// Draws text with DirectWrite at the layout origin (x, y); returns the ink bounds, as OCR reports.
rect_f draw_font_text(image& target, const std::wstring& text, const wchar_t* family, const DWRITE_FONT_WEIGHT weight,
    const float size, const float x, const float y, const rgb8 color) {
    using Microsoft::WRL::ComPtr;
    ComPtr<IWICImagingFactory> wic;
    ComPtr<IWICBitmap> bitmap;
    ComPtr<ID2D1Factory> factory;
    ComPtr<IDWriteFactory> write;
    ComPtr<ID2D1RenderTarget> render;
    ComPtr<IDWriteTextFormat> format;
    ComPtr<ID2D1SolidColorBrush> brush;
    const auto width = static_cast<UINT>(target.width), height = static_cast<UINT>(target.height);
    const bool created = SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic))) &&
        SUCCEEDED(wic->CreateBitmap(width, height, GUID_WICPixelFormat32bppPBGRA, WICBitmapCacheOnLoad, &bitmap)) &&
        SUCCEEDED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.GetAddressOf())) &&
        SUCCEEDED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
            reinterpret_cast<IUnknown**>(write.GetAddressOf()))) &&
        SUCCEEDED(factory->CreateWicBitmapRenderTarget(bitmap.Get(), D2D1::RenderTargetProperties(
            D2D1_RENDER_TARGET_TYPE_SOFTWARE, D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
            96.0F, 96.0F), &render)) &&
        SUCCEEDED(write->CreateTextFormat(family, nullptr, weight, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
            size, L"en-us", &format)) &&
        SUCCEEDED(render->CreateSolidColorBrush(D2D1::ColorF(1.0F, 1.0F, 1.0F, 1.0F), &brush));
    assert(created);
    render->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    render->BeginDraw();
    render->Clear(D2D1::ColorF(0.0F, 0.0F, 0.0F, 0.0F));
    render->DrawText(text.c_str(), static_cast<UINT32>(text.size()), format.Get(),
        D2D1::RectF(x, y, static_cast<float>(width), static_cast<float>(height)), brush.Get());
    assert(SUCCEEDED(render->EndDraw()));
    std::vector<BYTE> bytes(static_cast<std::size_t>(width) * height * 4U);
    assert(SUCCEEDED(bitmap->CopyPixels(nullptr, width * 4U, static_cast<UINT>(bytes.size()), bytes.data())));
    std::vector<float> amount(target.pixels.size());
    float left = static_cast<float>(width), top = static_cast<float>(height), right{}, bottom{};
    for (std::size_t index{}; index < amount.size(); ++index) {
        amount[index] = static_cast<float>(bytes[index * 4U + 3U]) / 255.0F;
        if (amount[index] < 0.1F) continue;
        const auto px = static_cast<float>(index % width), py = static_cast<float>(index / width);
        left = (std::min)(left, px);
        top = (std::min)(top, py);
        right = (std::max)(right, px + 1.0F);
        bottom = (std::max)(bottom, py + 1.0F);
    }
    paint(target, amount, color);
    return {left - 2.0F, top - 2.0F, right - left + 4.0F, bottom - top + 4.0F};
}

// Fine high-frequency energy: mean absolute difference from the 3x3 mean, over the given pixels.
[[nodiscard]] double grain(const image& source, const std::vector<std::uint8_t>& where) {
    double total{};
    std::size_t count{};
    for (int y = 1; y + 1 < source.height; ++y)
        for (int x = 1; x + 1 < source.width; ++x) {
            if (where[static_cast<std::size_t>(y) * source.width + x] == 0U) continue;
            rgb8 mean{};
            for (int dy = -1; dy <= 1; ++dy)
                for (int dx = -1; dx <= 1; ++dx) {
                    const rgb8 p = source.at(x + dx, y + dy);
                    mean = {mean.r + p.r / 9.0F, mean.g + p.g / 9.0F, mean.b + p.b / 9.0F};
                }
            const rgb8 p = source.at(x, y);
            total += (std::abs(p.r - mean.r) + std::abs(p.g - mean.g) + std::abs(p.b - mean.b)) / 3.0;
            ++count;
        }
    return count == 0U ? 0.0 : total / static_cast<double>(count);
}

// A parchment dialog in a serif face - a bold name plate over two body lines, one with descenders
// and one without - plus a sans line elsewhere and a label boxed with the solid marker before it. The
// measured type must give both body lines one size close to the drawn one, mark the plate bold and
// the body regular, tell serif from sans, take neither weight nor face from the marker, and the
// restored patch must carry the parchment's grain rather than a smooth smudge.
int typeface_and_grain(const std::filesystem::path* const evidence_directory) {
    assert(SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)));
    const int width = 1100, height = 420;
    const image clean = make_background(width, height, [](int x, int y) {
        const float soft = value_noise(static_cast<float>(x), static_cast<float>(y), 40.0F, 6) - 0.5F;
        const float fine = hash01(x, y, 8) - 0.5F;
        return rgb8{226.0F + 18.0F * soft + 16.0F * fine, 208.0F + 16.0F * soft + 16.0F * fine,
            160.0F + 12.0F * soft + 14.0F * fine};
    });
    image live = clean;
    const rgb8 brown{59, 38, 16};
    const float body = 44.0F, plate = 34.0F, sans = 40.0F;
    std::vector<scene_line> lines{
        {draw_font_text(live, L"Elric", L"Georgia", DWRITE_FONT_WEIGHT_BOLD, plate, 80.0F, 20.0F, brown), u"\u827e\u5c14\u91cc\u514b"},
        {draw_font_text(live, L"The old bridge has collapsed again.", L"Georgia", DWRITE_FONT_WEIGHT_NORMAL, body, 60.0F, 100.0F, brown),
            u"\u90a3\u5ea7\u65e7\u6865\u53c8\u584c\u4e86\u3002"},
        {draw_font_text(live, L"We will have to take the forest road.", L"Georgia", DWRITE_FONT_WEIGHT_NORMAL, body, 60.0F, 170.0F, brown),
            u"\u6211\u4eec\u53ea\u80fd\u8d70\u68ee\u6797\u5c0f\u8def\u4e86\u3002"},
        {draw_font_text(live, L"Press any key to continue", L"Segoe UI", DWRITE_FONT_WEIGHT_NORMAL, sans, 60.0F, 320.0F, brown),
            u"\u6309\u4efb\u610f\u952e\u7ee7\u7eed"},
    };
    const rect_f label = draw_font_text(live, L"I", L"Segoe UI", DWRITE_FONT_WEIGHT_NORMAL, sans, 860.0F, 300.0F, brown);
    const rect_f marker{label.x - 130.0F, label.y, 120.0F, label.height};
    for (int y = static_cast<int>(marker.y); y < static_cast<int>(marker.y + marker.height); ++y)
        for (int x = static_cast<int>(marker.x); x < static_cast<int>(marker.x + marker.width); ++x) live.at(x, y) = brown;
    lines.push_back({{marker.x, label.y, label.x + label.width - marker.x, label.height}, u"\u7b2c\u4e00\u7ae0"});
    const auto live_frame = to_frame(live);
    region value = region_for(lines, *live_frame);
    const rect_f extent{0, 0, static_cast<float>(width), static_cast<float>(height)};
    const auto reports = restore_region_background(value, *live_frame, extent, nullptr, {}, tuning, 64U * 1024U * 1024U);
    assert(reports.size() == lines.size() && value.background_pixels);
    const auto& placed = value.ordered_slots.front().lines;
    for (std::size_t index{}; index < placed.size(); ++index) {
        const glyph_metrics& g = placed[index].source_glyphs;
        std::cout << "type line " << index << ": source=" << name(reports[index].source) << " em=" << g.em
                  << " stroke=" << g.stroke << " modulation=" << g.modulation << " serif=" << g.serif
                  << " bold=" << g.bold << std::endl;
    }
    const glyph_metrics &name_plate = placed[0].source_glyphs, &first = placed[1].source_glyphs,
        &second = placed[2].source_glyphs, &plain = placed[3].source_glyphs;
    // One block, one size, although the first line's box is taller by its descenders.
    assert(first.em == second.em && std::abs(first.em - body) <= 0.12F * body);
    assert(std::abs(name_plate.em - plate) <= 0.15F * plate && name_plate.em < first.em);
    assert(name_plate.bold && !first.bold && !plain.bold);
    assert(name_plate.serif && first.serif && !plain.serif);
    assert(!placed[4].source_glyphs.bold && !placed[4].source_glyphs.serif);

    // Grain: the restored glyph pixels keep most of the parchment's fine texture.
    image restored = live;
    const background_frame& patch = *value.background_pixels;
    const int ox = static_cast<int>(std::lround(value.background_extent->x));
    const int oy = static_cast<int>(std::lround(value.background_extent->y));
    std::vector<std::uint8_t> covered(restored.pixels.size());
    for (std::uint32_t y{}; y < patch.height; ++y)
        for (std::uint32_t x{}; x < patch.width; ++x) {
            const std::size_t p = static_cast<std::size_t>(y) * patch.stride + x * 4U;
            const auto v = [&](const std::size_t i) { return static_cast<float>(std::to_integer<std::uint8_t>(patch.pixels[p + i])); };
            const float a = v(3U) / 255.0F;
            const int tx = ox + static_cast<int>(x), ty = oy + static_cast<int>(y);
            if (a >= 1.0F) covered[static_cast<std::size_t>(ty) * width + tx] = 1U;
            rgb8& d = restored.at(tx, ty);
            d = {v(2U) + d.r * (1 - a), v(1U) + d.g * (1 - a), v(0U) + d.b * (1 - a)};
        }
    const double kept = grain(restored, covered) / grain(clean, covered);
    std::cout << "grain kept under restored glyphs: " << kept << std::endl;
    assert(kept >= 0.6 && kept <= 1.5);

    if (evidence_directory != nullptr) {
        write_png(live, *evidence_directory / "parchment_serif_before.png");
        write_png(restored, *evidence_directory / "parchment_serif_restored.png");
        desired_state state{};
        state.regions.push_back(value);
        const auto after = compose_over_frame(state, 1.0F, *live_frame);
        assert(after);
        write_png(*after, *evidence_directory / "parchment_serif_after.png");
    }
    CoUninitialize();
    std::cout << "Type measurement and grain checks passed\n";
    return 0;
}

void timing(const int box_width, const int box_height) {
    const int width = box_width + box_height, height = box_height * 2;
    const rect_f bounds{static_cast<float>(box_height) * 0.5F, static_cast<float>(box_height) * 0.5F,
        static_cast<float>(box_width), static_cast<float>(box_height)};
    image live = make_background(width, height, soft_texture);
    static_cast<void>(draw_text(live, glyph_line(bounds.x, bounds.y, bounds.height,
        static_cast<int>(bounds.width / (bounds.height * 0.78F)), 4),
        {{250, 230, 120}, rgb8{20, 10, 0}, 2.0F, std::nullopt, 0.0F}));
    const auto frame = to_frame(live);
    const restore_box box = box_for(*frame, bounds, bounds.height);
    std::vector<double> samples;
    for (int run{}; run < 21; ++run) {
        const auto start = std::chrono::steady_clock::now();
        const auto result = restore_text_background(*frame, nullptr, {&box, 1U}, tuning, 256U * 1024U * 1024U);
        samples.push_back(std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count());
        assert(result.patch);
    }
    std::ranges::sort(samples);
    std::cout << "restore time box=" << box_width << "x" << box_height << " frame=" << width << "x" << height
              << " median_ms=" << samples[samples.size() / 2] << " min_ms=" << samples.front()
              << " max_ms=" << samples.back() << '\n';
}

int evidence(const std::filesystem::path& directory) {
    assert(SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)));
    std::filesystem::create_directories(directory);
    // 1. Dark dialog box with a border over a sky, white outlined text.
    {
        const int w = 1280, h = 300;
        const image clean = make_background(w, h, [](int x, int y) {
            const bool box = x >= 60 && x < 1220 && y >= 40 && y < 280;
            const bool border = box && (x < 64 || x >= 1216 || y < 44 || y >= 276);
            if (border) return rgb8{190, 170, 120};
            if (box) return rgb8{20.0F + 10.0F * y / 300.0F, 26.0F + 8.0F * y / 300.0F, 58.0F + 20.0F * y / 300.0F};
            return rgb8{110.0F + 60.0F * y / 300.0F, 150.0F + 40.0F * y / 300.0F, 210.0F};
        });
        evidence_scene(directory, "dialog_white_outlined", clean,
            {{{110, 80, 900, 52}, u"The ancient gate will open at dawn."},
             {{110, 150, 760, 52}, u"Bring the silver key with you."}},
            {{245, 245, 245}, rgb8{0, 0, 0}, 2.5F, std::nullopt, 0.0F});
    }
    // 2. Light gradient panel with dark text.
    {
        const int w = 1280, h = 220;
        const image clean = make_background(w, h, [](int x, int y) {
            return rgb8{235.0F - 40.0F * x / 1280.0F, 228.0F - 30.0F * x / 1280.0F + 6.0F * y / 220.0F,
                210.0F - 10.0F * y / 220.0F};
        });
        evidence_scene(directory, "gradient_dark_text", clean,
            {{{80, 50, 980, 46}, u"Quest updated: find the merchant in the old harbor."},
             {{80, 120, 640, 46}, u"Reward: 300 gold"}},
            {{35, 30, 28}, std::nullopt, 0.0F, std::nullopt, 0.0F});
    }
    // 3. Text straight over a busy scene, white with a drop shadow.
    {
        const int w = 1280, h = 260;
        const image clean = make_background(w, h, [](int x, int y) {
            const float leaves = value_noise(static_cast<float>(x), static_cast<float>(y), 6.0F, 3);
            const float trunk = std::sin(x * 0.05F) > 0.85F ? 1.0F : 0.0F;
            const float sky = value_noise(static_cast<float>(x), static_cast<float>(y), 80.0F, 4);
            return rgb8{40.0F + 120.0F * leaves * sky + 60.0F * trunk, 70.0F + 140.0F * leaves + 20.0F * trunk,
                30.0F + 60.0F * leaves + 40.0F * (1.0F - sky)};
        });
        evidence_scene(directory, "busy_scene_shadowed", clean,
            {{{120, 90, 1000, 56}, u"Watch out! Something is moving in the forest."}},
            {{250, 250, 250}, std::nullopt, 0.0F, rgb8{0, 0, 0}, 3.0F});
    }
    // 4. A two-line subtitle over hard-edged busy scenery with grain, white with a soft drop shadow.
    evidence_scene(directory, "busy_geometry_subtitle", make_background(1280, 260, busy_geometry),
        {{{140, 60, 1000, 60}, u"The engines fell silent as the ship drifted"},
         {{300, 150, 680, 60}, u"toward the edge of the nebula."}},
        {{250, 250, 250}, std::nullopt, 0.0F, rgb8{0, 0, 0}, 5.0F, 2.0F});
    const std::filesystem::path parchment = directory;
    static_cast<void>(typeface_and_grain(&parchment));
    timing(600, 60);
    timing(1200, 200);
    CoUninitialize();
    return 0;
}

} // namespace

int main(const int argc, char** argv) {
    if (argc > 2 && std::string_view(argv[1]) == "--evidence") return evidence(argv[2]);
    const int failed = core_algorithm();
    return failed != 0 ? failed : typeface_and_grain(nullptr);
}
