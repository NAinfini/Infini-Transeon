// Core algorithm test for restoring the background under captured text: synthetic clean
// backgrounds get rasterised glyph strokes, the restore removes them, and the result is compared
// with the clean background where the strokes were. `--evidence <dir>` writes before/after PNGs
// of three scenes and measures per-box restore time instead.

#include "infini/ocr/cloud_crop_encoder.hpp"
#include "infini/overlay/background_restore.hpp"
#include "infini/overlay/background_treatment.hpp"
#include "infini/overlay/text_layout.hpp"

#include <d2d1.h>
#include <dwrite.h>
#include <wincodec.h>
#include <windows.h>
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
};

// Draws the strokes; returns where any text, outline or shadow ink landed.
std::vector<std::uint8_t> draw_text(image& target, const std::vector<rect>& strokes, const styled_text& style) {
    std::vector<std::uint8_t> ink(target.pixels.size());
    const auto mark = [&](const std::vector<float>& amount) {
        for (std::size_t index{}; index < amount.size(); ++index) if (amount[index] > 0.0F) ink[index] = 1U;
    };
    if (style.shadow) {
        const auto amount = coverage(target, strokes, 0.0F, style.shadow_offset);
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
        {0, 0, static_cast<float>(live.width), static_cast<float>(live.height)}, bounds)};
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
        *live_frame, with_clean ? clean_frame.get() : nullptr, {&box, 1U}, 64U * 1024U * 1024U);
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

    // A confirmed text-free frame that still matches the surroundings is used as is.
    const scenario_result exact = run(soft_texture, yellow_outlined, true);
    print("soft noise texture with clean frame", exact);
    assert(exact.report.source == restore_source::clean_frame);
    assert(exact.psnr >= 50.0);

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

template <typename T>
using com_ptr = Microsoft::WRL::ComPtr<T>;

void write_png(const image& source, const std::filesystem::path& path) {
    const auto frame = to_frame(source);
    infini::ocr::bgra_image bgra{frame->width, frame->height, frame->stride, frame->pixels};
    const auto encoded = infini::ocr::encode_png(bgra, 64U * 1024U * 1024U);
    assert(encoded.status == infini::ocr::cloud_crop_encode_status::succeeded);
    std::ofstream file(path, std::ios::binary);
    file.write(reinterpret_cast<const char*>(encoded.bytes.data()), static_cast<std::streamsize>(encoded.bytes.size()));
}

// Draws translated lines over the restored image the way the overlay compositor does for restore:
// fitted layout from layout_slot_lines, sampled colour, copied outline or shadow.
[[nodiscard]] image draw_translation(const image& background, region& value) {
    com_ptr<IWICImagingFactory> wic;
    assert(SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic))));
    com_ptr<IWICBitmap> bitmap;
    assert(SUCCEEDED(wic->CreateBitmap(static_cast<UINT>(background.width), static_cast<UINT>(background.height),
        GUID_WICPixelFormat32bppPBGRA, WICBitmapCacheOnLoad, &bitmap)));
    com_ptr<ID2D1Factory> d2d;
    assert(SUCCEEDED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, d2d.GetAddressOf())));
    com_ptr<IDWriteFactory> write;
    assert(SUCCEEDED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory),
        reinterpret_cast<IUnknown**>(write.GetAddressOf()))));
    com_ptr<ID2D1RenderTarget> target;
    assert(SUCCEEDED(d2d->CreateWicBitmapRenderTarget(bitmap.Get(), D2D1::RenderTargetProperties(
        D2D1_RENDER_TARGET_TYPE_SOFTWARE, D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED),
        96.0F, 96.0F), &target)));
    const auto frame = to_frame(background);
    com_ptr<ID2D1Bitmap> source;
    assert(SUCCEEDED(target->CreateBitmap(D2D1::SizeU(frame->width, frame->height), frame->pixels.data(),
        frame->stride, D2D1::BitmapProperties(D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED)),
        &source)));
    target->BeginDraw();
    target->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    target->DrawBitmap(source.Get());
    com_ptr<ID2D1SolidColorBrush> brush;
    assert(SUCCEEDED(target->CreateSolidColorBrush(D2D1::ColorF(1, 1, 1, 1), &brush)));
    for (const slot& item : value.ordered_slots) {
        const auto layout = layout_slot_lines(value, item, write.Get(), 1.0F);
        assert(layout.size() == item.lines.size());
        for (std::size_t index{}; index < layout.size(); ++index) {
            const slot_line& line = item.lines[index];
            const line_layout& placed = layout[index];
            const auto color = [](const color_rgba c) { return D2D1::ColorF(c.red, c.green, c.blue, c.alpha); };
            const text_decoration& decoration = line.source_decoration;
            if (decoration.shadow) {
                brush->SetColor(color(*decoration.shadow));
                target->DrawTextLayout(D2D1::Point2F(placed.origin.x + decoration.shadow_offset.x,
                    placed.origin.y + decoration.shadow_offset.y), placed.text.Get(), brush.Get());
            }
            const float outline = decoration.outline && placed.ink_bounds.height >= 16.0F
                ? std::clamp(decoration.outline_width, 0.75F, placed.font_size / 12.0F) : 0.0F;
            if (outline > 0.0F) {
                brush->SetColor(color(*decoration.outline));
                for (const auto offset : {D2D1::Point2F(-outline, 0), D2D1::Point2F(outline, 0),
                         D2D1::Point2F(0, -outline), D2D1::Point2F(0, outline)})
                    target->DrawTextLayout(D2D1::Point2F(placed.origin.x + offset.x, placed.origin.y + offset.y),
                        placed.text.Get(), brush.Get());
            }
            brush->SetColor(color(line.source_color.value_or(color_rgba{1, 1, 1, 1})));
            target->DrawTextLayout(D2D1::Point2F(placed.origin.x, placed.origin.y), placed.text.Get(), brush.Get());
        }
    }
    assert(SUCCEEDED(target->EndDraw()));
    image result{background.width, background.height, std::vector<rgb8>(background.pixels.size())};
    WICRect all{0, 0, background.width, background.height};
    com_ptr<IWICBitmapLock> lock;
    assert(SUCCEEDED(bitmap->Lock(&all, WICBitmapLockRead, &lock)));
    UINT stride{}, size{};
    BYTE* data{};
    assert(SUCCEEDED(lock->GetStride(&stride)) && SUCCEEDED(lock->GetDataPointer(&size, &data)));
    for (int y{}; y < background.height; ++y)
        for (int x{}; x < background.width; ++x) {
            const BYTE* p = data + static_cast<std::size_t>(y) * stride + static_cast<std::size_t>(x) * 4U;
            result.at(x, y) = {static_cast<float>(p[2]), static_cast<float>(p[1]), static_cast<float>(p[0])};
        }
    return result;
}

struct scene_line final {
    rect_f bounds;
    std::u16string translation;
};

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
    region value{};
    value.id[0] = std::byte{1};
    value.style.background = background_mode::restore;
    value.bounds = {lines.front().bounds.x, lines.front().bounds.y, 0, 0};
    float right{}, bottom{};
    slot item{};
    item.id[0] = std::byte{2};
    for (const scene_line& line : lines) {
        slot_line piece{line.translation, line.bounds, 1U, sample_text_color(*live_frame, extent, line.bounds), {}};
        item.lines.push_back(piece);
        value.bounds.x = (std::min)(value.bounds.x, line.bounds.x);
        value.bounds.y = (std::min)(value.bounds.y, line.bounds.y);
        right = (std::max)(right, line.bounds.x + line.bounds.width);
        bottom = (std::max)(bottom, line.bounds.y + line.bounds.height);
    }
    value.bounds.width = right - value.bounds.x;
    value.bounds.height = bottom - value.bounds.y;
    value.ordered_slots.push_back(item);
    const auto reports = restore_region_background(value, *live_frame, extent, nullptr, {}, 64U * 1024U * 1024U);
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
    write_png(draw_translation(restored, value), directory / (name_prefix + "_after.png"));
    for (const restored_box& report : reports) {
        std::cout << name_prefix << ": source=" << name(report.source) << " confidence=" << report.confidence
                  << " texture=" << report.texture << " masked=" << report.masked_fraction
                  << " outline=" << (report.decoration.outline ? "yes" : "no")
                  << " shadow=" << (report.decoration.shadow ? "yes" : "no");
        if (report.fallback_reason) std::cout << " reason=\"" << report.fallback_reason << '"';
        std::cout << '\n';
    }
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
        const auto result = restore_text_background(*frame, nullptr, {&box, 1U}, 256U * 1024U * 1024U);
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
    timing(600, 60);
    timing(1200, 200);
    CoUninitialize();
    return 0;
}

} // namespace

int main(const int argc, char** argv) {
    if (argc > 2 && std::string_view(argv[1]) == "--evidence") return evidence(argv[2]);
    return core_algorithm();
}
