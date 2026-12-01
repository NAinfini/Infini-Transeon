#pragma once

#include "infini/overlay/overlay_types.hpp"

#include <cstddef>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <vector>

namespace infini::overlay {

// One captured text line to remove, in pixel coordinates of the frame being restored.
// line_height is the height of one text line inside bounds (bounds may span several lines).
struct restore_box final {
    rect_f bounds{};
    float line_height{};
    std::optional<color_rgba> text_color;
};

enum class restore_source : std::uint8_t {
    untouched,   // nothing in the box contrasted with its surroundings
    inpainted,   // glyph pixels filled from their unmasked neighbours
    clean_frame, // glyph pixels copied from a confirmed text-free frame of the same place
    translucent, // restoration not trusted: blurred translucent backing over the whole box
};

struct restored_box final {
    restore_source source{};
    float confidence{};
    float masked_fraction{};
    float texture{};
    color_rgba background{};
    text_decoration decoration{}; // frame pixels
    glyph_metrics glyphs{};       // frame pixels; em is zero when not measured or not trusted
    const char* fallback_reason{};
};

struct restore_result final {
    // Premultiplied BGRA with the live frame's size. Alpha is how much of each pixel the restored
    // background covers: zero away from the captured glyphs, feathered at their edges.
    std::shared_ptr<const background_frame> patch;
    std::vector<restored_box> boxes;
};

// Median width in pixels of the vertical stems in a row-major ink coverage image (0 to 1), measured
// as the captured glyphs' weight is; zero when there is no ink.
[[nodiscard]] float stem_width(std::span<const float> ink, int width, int height) noexcept;

// Core algorithm: glyph mask per box, push-pull inpainting (or the clean frame when it agrees with
// the live frame around the box), light blur inside the mask, feathered coverage, confidence.
[[nodiscard]] restore_result restore_text_background(
    const background_frame& live,
    const background_frame* clean,
    std::span<const restore_box> boxes,
    std::size_t maximum_bytes) noexcept;

// Region glue: crops the frames around the region, restores every distinct line of its slots, and
// stores the patch (background_pixels + background_extent) and each line's colour, decoration and
// glyph metrics in target pixels; lines of one captured block share their metrics. Returns one
// report per restored box; empty when nothing could be cropped.
[[nodiscard]] std::vector<restored_box> restore_region_background(
    region& value,
    const background_frame& live,
    rect_f live_extent,
    const background_frame* clean,
    rect_f clean_extent,
    std::size_t maximum_bytes) noexcept;

// Keeps each region's last restoration, so overlay updates that only change the translation reuse
// it. A new captured frame, clean frame, region rectangle or set of source lines restores again.
class background_restore_cache final {
public:
    [[nodiscard]] std::vector<restored_box> apply(
        region& value,
        const std::shared_ptr<const background_frame>& live,
        rect_f live_extent,
        const std::shared_ptr<const background_frame>& clean,
        rect_f clean_extent,
        std::size_t maximum_bytes) noexcept;
    void clear() noexcept;

private:
    struct source_line final {
        rect_f bounds{};
        std::uint32_t line_count{};
        std::optional<color_rgba> color;
        [[nodiscard]] friend bool operator==(const source_line&, const source_line&) = default;
    };
    struct restored_line final {
        rect_f bounds{};
        std::optional<color_rgba> color;
        text_decoration decoration{};
        glyph_metrics glyphs{};
    };
    struct entry final {
        std::weak_ptr<const background_frame> live;
        std::weak_ptr<const background_frame> clean;
        std::array<float, 12> geometry{};
        std::vector<source_line> sources;
        std::shared_ptr<const background_frame> patch;
        std::optional<rect_f> extent;
        std::vector<restored_line> lines;
        std::vector<restored_box> reports;
    };

    std::mutex gate_;
    std::map<identity, entry> entries_;
};

} // namespace infini::overlay
