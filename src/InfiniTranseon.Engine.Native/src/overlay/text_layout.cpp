#include "infini/overlay/text_layout.hpp"

#include <algorithm>
#include <cmath>

namespace infini::overlay {
std::vector<line_layout> layout_slot_lines(
    const region& value,
    const slot& item,
    IDWriteFactory* factory,
    const float pixels_per_dip) {
    const rect_f display = display_bounds(value);
    if (!factory || item.lines.empty() || pixels_per_dip <= 0.0F ||
        value.bounds.width <= 0.0F || value.bounds.height <= 0.0F ||
        display.width <= 0.0F || display.height <= 0.0F) return {};

    // Line rectangles arrive in the coordinates of the text they replace. A region drawn away from
    // that text - an offset panel, or one clamped by maximum_height - moves the whole slot with it,
    // so every rectangle goes through the same mapping the region itself went through.
    const float scale_x = display.width / value.bounds.width;
    const float scale_y = display.height / value.bounds.height;
    const float padding = value.style.padding * pixels_per_dip;

    std::vector<line_layout> result;
    result.reserve(item.lines.size());
    for (const slot_line& line : item.lines) {
        const rect_f bounds{
            display.x + (line.bounds.x - value.bounds.x) * scale_x,
            display.y + (line.bounds.y - value.bounds.y) * scale_y,
            line.bounds.width * scale_x,
            line.bounds.height * scale_y};
        const bool single = line.source_line_count == 1U;
        const float available_width = (std::max)(1.0F,
            bounds.width - (line.source_line_count == 1U ? 0.0F : 2.0F * padding));
        const float available_height = (std::max)(1.0F, bounds.height);
        // Restored text takes the place of the captured glyphs, so it starts at the captured line
        // height (an OCR line box holds about 0.85 em of ink) and shrinks only to fit.
        const float preferred = value.style.background == background_mode::restore
            ? bounds.height / static_cast<float>((std::max)(1U, line.source_line_count)) / 0.85F
            : value.style.preferred_font_size * pixels_per_dip;
        line_layout placed{};
        placed.bounds = bounds;
        placed.font_size = preferred;
        Microsoft::WRL::ComPtr<IDWriteTextFormat> format;
        if (FAILED(factory->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL,
                DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, preferred, L"", &format))) return {};
        if (FAILED(format->SetWordWrapping(single ? DWRITE_WORD_WRAPPING_NO_WRAP : DWRITE_WORD_WRAPPING_WRAP))) return {};
        const std::wstring text(line.text.begin(), line.text.end());
        if (FAILED(factory->CreateTextLayout(text.c_str(), static_cast<UINT32>(text.size()),
                format.Get(), available_width, available_height, &placed.text))) return {};
        DWRITE_TEXT_METRICS metrics{};
        DWRITE_OVERHANG_METRICS overhang{};
        const auto measure = [&](const float size) {
            placed.font_size = size;
            return SUCCEEDED(placed.text->SetFontSize(size, {0U, static_cast<UINT32>(text.size())})) &&
                SUCCEEDED(placed.text->GetMetrics(&metrics)) &&
                SUCCEEDED(placed.text->GetOverhangMetrics(&overhang));
        };
        if (!measure(preferred)) return {};
        // Fit visible glyphs, not the font's ascender/descender padding. A physical OCR box must
        // not be inflated by a DIP minimum; small game labels still need to fit at high DPI.
        const auto fits = [&] {
            const float ink_width = available_width + overhang.left + overhang.right;
            const float ink_height = available_height + overhang.top + overhang.bottom;
            return ink_width <= available_width + .01F && ink_height <= available_height + .01F &&
                (single || (metrics.height <= available_height + .01F && metrics.lineCount <= value.style.maximum_lines));
        };
        if ((single || value.style.automatic_shrink) && !fits()) {
            float low = .1F, high = preferred;
            for (int step = 0; step < 12; ++step) {
                const float candidate = (low + high) * .5F;
                if (!measure(candidate)) return {};
                if (fits()) low = candidate; else high = candidate;
            }
            if (!measure(low)) return {};
        }
        const float ink_width = (std::max)(0.0F, available_width + overhang.left + overhang.right);
        const float ink_height = (std::max)(0.0F, available_height + overhang.top + overhang.bottom);
        const float inset = single ? 0.0F : (bounds.width - available_width) * .5F;
        const float horizontal = value.style.alignment == text_alignment::center ? .5F
            : value.style.alignment == text_alignment::right ? 1.0F : 0.0F;
        placed.ink_bounds = {bounds.x + inset + (available_width - ink_width) * horizontal,
            bounds.y + (single ? (available_height - ink_height) * .5F : 0.0F), ink_width, ink_height};
        placed.origin = {placed.ink_bounds.x + overhang.left, placed.ink_bounds.y + overhang.top};
        placed.line_count = metrics.lineCount;
        // Shrinking a CJK label must also shrink its decoration. Below 16 physical pixels,
        // even a one-pixel outline fills the counters and joins neighboring strokes.
        placed.outline_width = ink_height < 16.0F ? 0.0F
            : (std::min)({value.style.outline_width * pixels_per_dip, .75F, placed.font_size / 40.0F});
        result.push_back(std::move(placed));
    }
    return result;
}

rect_f text_background_bounds(
    const region& value, const slot_line& source, const line_layout& placed,
    rect_f measured_text, const float pixels_per_dip) noexcept {
    const rect_f display = display_bounds(value);
    const float padding = (std::max)(2.0F, value.style.padding * pixels_per_dip * 0.5F);
    if (source.source_line_count == 1U) {
        const float right = (std::max)(measured_text.x + measured_text.width,
            placed.bounds.x + placed.bounds.width);
        const float bottom = (std::max)(measured_text.y + measured_text.height,
            placed.bounds.y + placed.bounds.height);
        measured_text.x = (std::min)(measured_text.x, placed.bounds.x);
        measured_text.y = (std::min)(measured_text.y, placed.bounds.y);
        measured_text.width = right - measured_text.x;
        measured_text.height = bottom - measured_text.y;
    }
    const float left = (std::max)(display.x, measured_text.x - padding);
    const float top = (std::max)(display.y, measured_text.y - padding);
    const float right = (std::min)(display.x + display.width,
        measured_text.x + measured_text.width + padding);
    const float bottom = (std::min)(display.y + display.height,
        measured_text.y + measured_text.height + padding);
    return {left, top, (std::max)(0.0F, right - left), (std::max)(0.0F, bottom - top)};
}

} // namespace infini::overlay
