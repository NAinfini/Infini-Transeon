#pragma once

#include "infini/overlay/overlay_types.hpp"
#include <dwrite.h>
#include <wrl/client.h>

namespace infini::overlay {

struct line_layout final {
    rect_f bounds{};
    float font_size{};
    std::uint32_t line_count{};
    rect_f ink_bounds{};
    point_f origin{};
    Microsoft::WRL::ComPtr<IDWriteTextLayout> text;
    float outline_width{};
    float embolden{}; // stroke width added to the glyphs in their own colour, pixels
};

// Returns one entry per slot line, in the slot's own order, empty when the region has no drawable
// geometry. The rectangles are in the coordinates the region is displayed at, not the ones its
// captured text occupies, so an offset or height-clamped region carries its lines along with it.
[[nodiscard]] std::vector<line_layout> layout_slot_lines(
    const region& value,
    const slot& item,
    IDWriteFactory* factory,
    float pixels_per_dip = 1.0F);

// A measured text rectangle plus its captured line, never the unused area of a multi-line band.
[[nodiscard]] rect_f text_background_bounds(
    const region& value, const slot_line& source, const line_layout& placed,
    rect_f measured_text, float pixels_per_dip = 1.0F) noexcept;

} // namespace infini::overlay
