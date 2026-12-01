#include "infini/overlay/text_layout.hpp"

#include <windows.h>

#include <algorithm>
#include <array>
#include <cmath>

namespace infini::overlay {
namespace {

// The face for text measured as serif: a CJK serif (Song/Ming) face among the installed system
// fonts, first found wins; Segoe UI (with the system's sans fallback) when none is installed.
[[nodiscard]] const wchar_t* serif_family(IDWriteFactory* const factory) {
    static const wchar_t* const chosen = [factory]() -> const wchar_t* {
        static constexpr std::array candidates{L"Noto Serif CJK SC", L"Source Han Serif SC", L"Noto Serif SC",
            L"SimSun", L"Yu Mincho", L"MS Mincho"};
        Microsoft::WRL::ComPtr<IDWriteFontCollection> fonts;
        if (SUCCEEDED(factory->GetSystemFontCollection(&fonts, FALSE)))
            for (const wchar_t* name : candidates) {
                UINT32 index{};
                BOOL exists{};
                if (SUCCEEDED(fonts->FindFamilyName(name, &index, &exists)) && exists) return name;
            }
        OutputDebugStringA("InfiniTranseon overlay: no CJK serif font installed; serif text is drawn in Segoe UI\n");
        return nullptr;
    }();
    return chosen != nullptr ? chosen : L"Segoe UI";
}

} // namespace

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
        float available_width = (std::max)(1.0F,
            bounds.width - (line.source_line_count == 1U ? 0.0F : 2.0F * padding));
        const float available_height = (std::max)(1.0F, bounds.height);
        // Restored text takes the place of the captured glyphs: at the font size, weight and face
        // measured from them, or else at the captured line height (an OCR line box holds about
        // 0.85 em of ink). It shrinks only to fit; a measured single line only to fit its width,
        // since the box height varies with descenders while the measured size does not.
        const glyph_metrics& glyphs = line.source_glyphs;
        const bool measured = value.style.background == background_mode::restore && glyphs.em > 0.0F;
        // A measured single line keeps its size when the translation is wider than the captured
        // text (a short name on a plate): it may grow about the box centre within the region.
        if (measured && single) {
            const float centre = bounds.x + bounds.width * .5F;
            available_width = (std::max)(available_width,
                2.0F * (std::min)(centre - display.x, display.x + display.width - centre));
        }
        const float preferred = measured ? glyphs.em * scale_y
            : value.style.background == background_mode::restore
            ? bounds.height / static_cast<float>((std::max)(1U, line.source_line_count)) / 0.85F
            : value.style.preferred_font_size * pixels_per_dip;
        line_layout placed{};
        placed.bounds = bounds;
        placed.font_size = preferred;
        Microsoft::WRL::ComPtr<IDWriteTextFormat> format;
        if (FAILED(factory->CreateTextFormat(measured && glyphs.serif ? serif_family(factory) : L"Segoe UI", nullptr,
                measured && glyphs.bold ? DWRITE_FONT_WEIGHT_BOLD : DWRITE_FONT_WEIGHT_NORMAL,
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
            return ink_width <= available_width + .01F &&
                ((single && measured) || ink_height <= available_height + .01F) &&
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
        result.push_back(std::move(placed));
    }
    // Lines of one measured block (they carry the same em) keep one size: the smallest any of
    // them had to shrink to. Then each line is placed.
    for (std::size_t index{}; index < result.size(); ++index) {
        const slot_line& line = item.lines[index];
        line_layout& placed = result[index];
        const bool single = line.source_line_count == 1U;
        const bool measured = value.style.background == background_mode::restore && line.source_glyphs.em > 0.0F;
        float size = placed.font_size;
        if (measured)
            for (std::size_t other{}; other < result.size(); ++other)
                if (item.lines[other].source_glyphs.em == line.source_glyphs.em)
                    size = (std::min)(size, result[other].font_size);
        DWRITE_TEXT_METRICS metrics{};
        DWRITE_OVERHANG_METRICS overhang{};
        if ((size < placed.font_size &&
                FAILED(placed.text->SetFontSize(size, {0U, static_cast<UINT32>(line.text.size())}))) ||
            FAILED(placed.text->GetMetrics(&metrics)) || FAILED(placed.text->GetOverhangMetrics(&overhang)))
            return {};
        placed.font_size = size;
        const rect_f& bounds = placed.bounds;
        const float available_width = placed.text->GetMaxWidth();
        const float available_height = placed.text->GetMaxHeight();
        const float ink_width = (std::max)(0.0F, available_width + overhang.left + overhang.right);
        const float ink_height = (std::max)(0.0F, available_height + overhang.top + overhang.bottom);
        const float inset = single ? 0.0F : (bounds.width - available_width) * .5F;
        const float horizontal = value.style.alignment == text_alignment::center ? .5F
            : value.style.alignment == text_alignment::right ? 1.0F : 0.0F;
        // A measured single line centres its ink on the captured cap band, which descenders do not move.
        const float top = single && measured
            ? display.y + (line.source_glyphs.middle - value.bounds.y) * scale_y - ink_height * .5F
            : bounds.y + (single ? (available_height - ink_height) * .5F : 0.0F);
        const float left = !(single && measured)
            ? bounds.x + inset + (available_width - ink_width) * horizontal
            : bounds.x + (bounds.width - ink_width) * (ink_width <= bounds.width ? horizontal : .5F);
        placed.ink_bounds = {left, top, ink_width, ink_height};
        placed.origin = {placed.ink_bounds.x + overhang.left, placed.ink_bounds.y + overhang.top};
        placed.line_count = metrics.lineCount;
        // Shrinking a CJK label must also shrink its decoration. Below 16 physical pixels,
        // even a one-pixel outline fills the counters and joins neighboring strokes.
        placed.outline_width = ink_height < 16.0F ? 0.0F
            : (std::min)({value.style.outline_width * pixels_per_dip, .75F, placed.font_size / 40.0F});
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
