#include "infini/overlay/background_restore.hpp"

#include "infini/overlay/background_treatment.hpp"

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <execution>
#include <limits>
#include <utility>

namespace infini::overlay {
namespace {

struct rgb final {
    float r{};
    float g{};
    float b{};
};

[[nodiscard]] float distance(const rgb a, const rgb b) noexcept {
    const float dr = a.r - b.r, dg = a.g - b.g, db = a.b - b.b;
    return std::sqrt(dr * dr + dg * dg + db * db);
}

struct box_i final {
    int left{};
    int top{};
    int right{};
    int bottom{};
    [[nodiscard]] int width() const noexcept { return right - left; }
    [[nodiscard]] int height() const noexcept { return bottom - top; }
    [[nodiscard]] bool contains(const int x, const int y) const noexcept {
        return x >= left && x < right && y >= top && y < bottom;
    }
};

[[nodiscard]] float hash01(const int x, const int y, const int seed) noexcept {
    std::uint32_t h = static_cast<std::uint32_t>(x) * 374761393U + static_cast<std::uint32_t>(y) * 668265263U +
        static_cast<std::uint32_t>(seed) * 2246822519U;
    h = (h ^ (h >> 13U)) * 1274126177U;
    return static_cast<float>((h ^ (h >> 16U)) & 0xFFFFU) / 65535.0F;
}

[[nodiscard]] box_i expand(const box_i value, const int by, const int width, const int height) noexcept {
    return {(std::max)(0, value.left - by), (std::max)(0, value.top - by),
        (std::min)(width, value.right + by), (std::min)(height, value.bottom + by)};
}

// Pull-push pyramid inpainting (Gortler et al.): known pixels are pulled into coarser levels with a
// separable [1 3 3 1]/8 kernel, then every unknown pixel is pushed back from the bilinearly
// upsampled coarser level. Known pixels come back unchanged. Scratch memory is kept between calls.
class push_pull final {
public:
    [[nodiscard]] bool fill(std::vector<rgb>& pixels, const std::vector<std::uint8_t>& unknown,
        const int width, const int height) {
        dimensions_.clear();
        offsets_.clear();
        std::size_t total{};
        for (int w = width, h = height;;) {
            dimensions_.push_back({w, h});
            offsets_.push_back(total);
            total += static_cast<std::size_t>(w) * static_cast<std::size_t>(h) * 4U;
            if (w == 1 && h == 1) break;
            w = (w + 1) / 2;
            h = (h + 1) / 2;
        }
        data_.resize(total);
        float* level0 = data_.data();
        for (std::size_t index{}; index < pixels.size(); ++index) {
            const float weight = unknown[index] != 0U ? 0.0F : 1.0F;
            level0[index * 4U] = pixels[index].r * weight;
            level0[index * 4U + 1U] = pixels[index].g * weight;
            level0[index * 4U + 2U] = pixels[index].b * weight;
            level0[index * 4U + 3U] = weight;
        }
        static constexpr std::array<float, 4> kernel{0.125F, 0.375F, 0.375F, 0.125F};
        for (std::size_t level = 1; level < dimensions_.size(); ++level) {
            const auto [fw, fh] = dimensions_[level - 1U];
            const auto [cw, ch] = dimensions_[level];
            const float* fine = data_.data() + offsets_[level - 1U];
            float* coarse = data_.data() + offsets_[level];
            for (int y{}; y < ch; ++y) {
                for (int x{}; x < cw; ++x) {
                    std::array<float, 4> sum{};
                    float kernel_sum{};
                    for (int j{}; j < 4; ++j) {
                        const int fy = 2 * y - 1 + j;
                        if (fy < 0 || fy >= fh) continue;
                        for (int i{}; i < 4; ++i) {
                            const int fx = 2 * x - 1 + i;
                            if (fx < 0 || fx >= fw) continue;
                            const float k = kernel[static_cast<std::size_t>(i)] *
                                kernel[static_cast<std::size_t>(j)];
                            const float* source = fine + (static_cast<std::size_t>(fy) * fw + fx) * 4U;
                            for (std::size_t c{}; c < 4U; ++c) sum[c] += source[c] * k;
                            kernel_sum += k;
                        }
                    }
                    float* target = coarse + (static_cast<std::size_t>(y) * cw + x) * 4U;
                    const float scale = kernel_sum > 0.0F ? 1.0F / kernel_sum : 0.0F;
                    for (std::size_t c{}; c < 4U; ++c) target[c] = sum[c] * scale;
                }
            }
        }
        float* top = data_.data() + offsets_.back();
        if (top[3] <= 0.0F) return false;
        for (std::size_t c{}; c < 3U; ++c) top[c] /= top[3];
        top[3] = 1.0F;
        for (std::size_t level = dimensions_.size() - 1U; level-- > 0U;) {
            const auto [fw, fh] = dimensions_[level];
            const auto [cw, ch] = dimensions_[level + 1U];
            float* fine = data_.data() + offsets_[level];
            const float* coarse = data_.data() + offsets_[level + 1U];
            for (int y{}; y < fh; ++y) {
                const float v = (static_cast<float>(y) + 0.5F) * 0.5F - 0.5F;
                const int y0 = static_cast<int>(std::floor(v));
                const float fy = v - static_cast<float>(y0);
                const int ya = std::clamp(y0, 0, ch - 1), yb = std::clamp(y0 + 1, 0, ch - 1);
                for (int x{}; x < fw; ++x) {
                    float* target = fine + (static_cast<std::size_t>(y) * fw + x) * 4U;
                    const float weight = (std::min)(1.0F, target[3]);
                    if (weight >= 1.0F) {
                        for (std::size_t c{}; c < 3U; ++c) target[c] /= target[3];
                        target[3] = 1.0F;
                        continue;
                    }
                    const float u = (static_cast<float>(x) + 0.5F) * 0.5F - 0.5F;
                    const int x0 = static_cast<int>(std::floor(u));
                    const float fx = u - static_cast<float>(x0);
                    const int xa = std::clamp(x0, 0, cw - 1), xb = std::clamp(x0 + 1, 0, cw - 1);
                    const auto at = [&](const int cx, const int cy, const std::size_t c) {
                        return coarse[(static_cast<std::size_t>(cy) * cw + cx) * 4U + c];
                    };
                    for (std::size_t c{}; c < 3U; ++c) {
                        const float upsampled =
                            (at(xa, ya, c) * (1.0F - fx) + at(xb, ya, c) * fx) * (1.0F - fy) +
                            (at(xa, yb, c) * (1.0F - fx) + at(xb, yb, c) * fx) * fy;
                        // target holds weight-premultiplied colour of the known contribution.
                        target[c] = target[c] + (1.0F - weight) * upsampled;
                    }
                    target[3] = 1.0F;
                }
            }
        }
        for (std::size_t index{}; index < pixels.size(); ++index)
            if (unknown[index] != 0U)
                pixels[index] = {level0[index * 4U], level0[index * 4U + 1U], level0[index * 4U + 2U]};
        return true;
    }

private:
    struct size final {
        int w{};
        int h{};
    };
    std::vector<size> dimensions_;
    std::vector<std::size_t> offsets_;
    std::vector<float> data_;
};

[[nodiscard]] rgb read(const std::vector<std::byte>& pixels, const std::uint32_t stride,
    const int x, const int y) noexcept {
    const std::size_t offset = static_cast<std::size_t>(y) * stride + static_cast<std::size_t>(x) * 4U;
    return {static_cast<float>(std::to_integer<std::uint8_t>(pixels[offset + 2U])),
        static_cast<float>(std::to_integer<std::uint8_t>(pixels[offset + 1U])),
        static_cast<float>(std::to_integer<std::uint8_t>(pixels[offset]))};
}

[[nodiscard]] std::byte to_byte(const float value) noexcept {
    return static_cast<std::byte>(static_cast<std::uint8_t>(std::lround(std::clamp(value, 0.0F, 255.0F))));
}

// Light blur of a patch through the shared box blur; returns the blurred colours in patch order.
[[nodiscard]] std::vector<rgb> blurred(const std::vector<rgb>& patch, const int width, const int height,
    const std::uint32_t radius, const std::size_t maximum_bytes) {
    const auto stride = static_cast<std::uint32_t>(width) * 4U;
    std::vector<std::byte> bytes(static_cast<std::size_t>(stride) * static_cast<std::size_t>(height));
    for (std::size_t index{}; index < patch.size(); ++index) {
        bytes[index * 4U] = to_byte(patch[index].b);
        bytes[index * 4U + 1U] = to_byte(patch[index].g);
        bytes[index * 4U + 2U] = to_byte(patch[index].r);
        bytes[index * 4U + 3U] = std::byte{255};
    }
    const auto frame = make_background_frame(bytes, static_cast<std::uint32_t>(width),
        static_cast<std::uint32_t>(height), stride, maximum_bytes);
    const auto smooth = frame ? blur_background_frame(*frame, radius, maximum_bytes) : nullptr;
    if (!smooth) return patch;
    std::vector<rgb> result(patch.size());
    for (int y{}; y < height; ++y)
        for (int x{}; x < width; ++x)
            result[static_cast<std::size_t>(y) * width + x] = read(smooth->pixels, smooth->stride, x, y);
    return result;
}

// Median coverage-weighted length of the ink runs along rows (the width of vertical stems) or
// columns (the thickness of horizontal strokes) inside span. ink is indexed in area coordinates.
[[nodiscard]] float median_run(const std::span<const float> ink, const box_i area, const box_i span, const bool rows) {
    std::vector<float> runs;
    const int outer = rows ? span.height() : span.width(), inner = rows ? span.width() : span.height();
    for (int a{}; a < outer; ++a) {
        float sum{}, peak{};
        for (int b{}; b <= inner; ++b) {
            float value{};
            if (b < inner) {
                const int x = rows ? span.left + b : span.left + a, y = rows ? span.top + a : span.top + b;
                value = ink[static_cast<std::size_t>(y - area.top) * area.width() + static_cast<std::size_t>(x - area.left)];
            }
            if (value > 0.02F) {
                sum += value;
                peak = (std::max)(peak, value);
                continue;
            }
            if (peak >= 0.5F) runs.push_back(sum);
            sum = peak = 0.0F;
        }
    }
    if (runs.empty()) return 0.0F;
    const auto middle = runs.begin() + static_cast<std::ptrdiff_t>(runs.size() / 2U);
    std::nth_element(runs.begin(), middle, runs.end());
    return *middle;
}

// Type of the captured text from its glyph coverage, in frame pixels. Per line band: the ink top,
// the baseline (lowest row as dense as the x-height band) and the x-height band give the em - Latin
// ascenders reach about 0.73 em above the baseline, ideographs fill about 0.88 em with no separate
// x-height. Descenders are ignored, so lines with and without them measure alike. Stem width over
// em is the weight; stems much thicker than horizontal strokes are a serif (or Song/Ming) face.
[[nodiscard]] glyph_metrics measure_glyphs(const std::vector<float>& ink, const box_i area, const box_i zone,
    const box_i text, const std::uint32_t line_count, const restore_tuning& tuning) {
    const int lines = static_cast<int>((std::max)(1U, line_count));
    std::vector<float> ems;
    float middle{};
    std::vector<float> weights;
    for (int band{}; band < lines; ++band) {
        const int top = band == 0 ? zone.top : text.top + text.height() * band / lines;
        const int bottom = band + 1 == lines ? zone.bottom : text.top + text.height() * (band + 1) / lines;
        weights.assign(static_cast<std::size_t>((std::max)(0, bottom - top)), 0.0F);
        for (int y = top; y < bottom; ++y)
            for (int x = zone.left; x < zone.right; ++x)
                weights[static_cast<std::size_t>(y - top)] +=
                    ink[static_cast<std::size_t>(y - area.top) * area.width() + static_cast<std::size_t>(x - area.left)];
        const float peak = weights.empty() ? 0.0F : *std::ranges::max_element(weights);
        if (peak < 2.0F) continue;
        const auto first = [&](const float share) {
            return static_cast<int>(std::ranges::find_if(weights, [&](const float w) { return w >= share * peak; }) -
                weights.begin());
        };
        const int ink_top = first(0.1F), dense_top = first(0.35F);
        int baseline = static_cast<int>(weights.size());
        while (baseline > dense_top && weights[static_cast<std::size_t>(baseline - 1)] < 0.35F * peak) --baseline;
        const float ascent = static_cast<float>(baseline - ink_top);
        if (ascent < 3.0F) continue;
        const float x_height = static_cast<float>(baseline - dense_top);
        ems.push_back(x_height > 0.82F * ascent ? ascent / 0.88F : ascent / 0.73F);
        if (ems.size() == 1U) middle = static_cast<float>(top) + static_cast<float>(ink_top + baseline) * 0.5F;
    }
    if (ems.empty()) return {};
    std::ranges::sort(ems);
    glyph_metrics result;
    result.em = ems[ems.size() / 2U];
    result.middle = middle;
    const float stem = median_run(ink, area, zone, true), bar = median_run(ink, area, zone, false);
    // A stem over half the em leaves no counter in any letter: the ink measured is not glyph
    // stems (a filled shape, an icon or a highlight in the box) and tells neither weight nor face.
    if (stem > 0.5F * result.em) return result;
    result.stroke = stem / result.em;
    result.modulation = bar > 0.0F ? stem / bar : 0.0F;
    result.serif = result.modulation >= tuning.serif_modulation;
    result.bold = result.stroke >= tuning.bold_stroke;
    return result;
}

struct tuning_field final {
    std::string_view id;
    float restore_tuning::*member;
};

constexpr std::array tuning_fields{
    tuning_field{"plainSurroundingsTexture", &restore_tuning::plain_surroundings_texture},
    tuning_field{"quietSurroundingsShare", &restore_tuning::quiet_surroundings_share},
    tuning_field{"glyphContrastFloor", &restore_tuning::glyph_contrast_floor},
    tuning_field{"glyphContrastBase", &restore_tuning::glyph_contrast_base},
    tuning_field{"glyphContrastPerTexture", &restore_tuning::glyph_contrast_per_texture},
    tuning_field{"textColourCloseness", &restore_tuning::text_colour_closeness},
    tuning_field{"textColourRivalShare", &restore_tuning::text_colour_rival_share},
    tuning_field{"reachPerLineHeight", &restore_tuning::reach_per_line_height},
    tuning_field{"reachMinimum", &restore_tuning::reach_minimum},
    tuning_field{"reachMaximum", &restore_tuning::reach_maximum},
    tuning_field{"dilationLineHeight", &restore_tuning::dilation_line_height},
    tuning_field{"dilationMinimum", &restore_tuning::dilation_minimum},
    tuning_field{"dilationMaximum", &restore_tuning::dilation_maximum},
    tuning_field{"decorationMinimumScore", &restore_tuning::decoration_minimum_score},
    tuning_field{"decorationStrongShare", &restore_tuning::decoration_strong_share},
    tuning_field{"decorationDepartedShare", &restore_tuning::decoration_departed_share},
    tuning_field{"outlineWidthMinimum", &restore_tuning::outline_width_minimum},
    tuning_field{"outlineWidthMaximum", &restore_tuning::outline_width_maximum},
    tuning_field{"cleanFrameDifference", &restore_tuning::clean_frame_difference},
    tuning_field{"textureLimit", &restore_tuning::texture_limit},
    tuning_field{"textureSpan", &restore_tuning::texture_span},
    tuning_field{"maskedLimit", &restore_tuning::masked_limit},
    tuning_field{"maskedSpan", &restore_tuning::masked_span},
    tuning_field{"minimumConfidence", &restore_tuning::minimum_confidence},
    tuning_field{"translucentBlurLineHeight", &restore_tuning::translucent_blur_line_height},
    tuning_field{"translucentBlurMinimum", &restore_tuning::translucent_blur_minimum},
    tuning_field{"translucentAlpha", &restore_tuning::translucent_alpha},
    tuning_field{"grainBlurLineHeight", &restore_tuning::grain_blur_line_height},
    tuning_field{"grainBlurMinimum", &restore_tuning::grain_blur_minimum},
    tuning_field{"grainBlurMaximum", &restore_tuning::grain_blur_maximum},
    tuning_field{"grainEdgeLimit", &restore_tuning::grain_edge_limit},
    tuning_field{"grainTileLineHeight", &restore_tuning::grain_tile_line_height},
    tuning_field{"grainTileMinimum", &restore_tuning::grain_tile_minimum},
    tuning_field{"grainTileMaximum", &restore_tuning::grain_tile_maximum},
    tuning_field{"grainReach", &restore_tuning::grain_reach},
    tuning_field{"grainAttempts", &restore_tuning::grain_attempts},
    tuning_field{"serifModulation", &restore_tuning::serif_modulation},
    tuning_field{"boldStroke", &restore_tuning::bold_stroke},
    tuning_field{"emRatioTolerance", &restore_tuning::em_ratio_tolerance},
    tuning_field{"blockEmSimilarity", &restore_tuning::block_em_similarity},
    tuning_field{"regionPadLineHeights", &restore_tuning::region_pad_line_heights},
    tuning_field{"regionPadPixels", &restore_tuning::region_pad_pixels},
};

} // namespace

std::optional<restore_tuning> make_restore_tuning(const std::span<const restore_tuning_value> values) noexcept {
    restore_tuning result{};
    std::array<bool, tuning_fields.size()> seen{};
    for (const restore_tuning_value& item : values) {
        const auto field = std::ranges::find(tuning_fields, item.id, &tuning_field::id);
        if (field == tuning_fields.end()) return std::nullopt;
        const auto index = static_cast<std::size_t>(field - tuning_fields.begin());
        if (std::exchange(seen[index], true)) return std::nullopt;
        result.*(field->member) = item.value;
    }
    if (values.size() != tuning_fields.size()) return std::nullopt;
    return result;
}

float stem_width(const std::span<const float> ink, const int width, const int height) noexcept {
    try {
        if (width <= 0 || height <= 0 || ink.size() != static_cast<std::size_t>(width) * static_cast<std::size_t>(height))
            return 0.0F;
        const box_i area{0, 0, width, height};
        return median_run(ink, area, area, true);
    } catch (...) {
        return 0.0F;
    }
}

restore_result restore_text_background(
    const background_frame& live,
    const background_frame* const clean,
    const std::span<const restore_box> boxes,
    const restore_tuning& tuning,
    const std::size_t maximum_bytes) noexcept {
    try {
        const std::size_t frame_bytes = static_cast<std::size_t>(live.stride) * live.height;
        if (live.width == 0U || live.height == 0U || live.stride < live.width * 4U ||
            live.pixels.size() != frame_bytes || frame_bytes > maximum_bytes) return {};
        const bool clean_usable = clean != nullptr && clean->width == live.width &&
            clean->height == live.height && clean->stride >= clean->width * 4U &&
            clean->pixels.size() == static_cast<std::size_t>(clean->stride) * clean->height;
        const int width = static_cast<int>(live.width), height = static_cast<int>(live.height);
        const std::uint32_t stride = live.width * 4U;
        std::vector<std::byte> patch(static_cast<std::size_t>(stride) * live.height);
        // Live pixels with every box restored so far, so a neighbouring line's glyphs do not
        // pollute the surroundings measured for the next one.
        std::vector<rgb> current(static_cast<std::size_t>(width) * height);
        for (int y{}; y < height; ++y)
            for (int x{}; x < width; ++x)
                current[static_cast<std::size_t>(y) * width + x] = read(live.pixels, live.stride, x, y);

        // Where each box restores: the text box, the zone that may be masked and the patch
        // around it, or why it cannot be restored.
        struct placement final {
            const char* invalid{};
            float line_height{};
            int reach{};
            box_i text, zone, area;
        };
        const auto place = [&](const restore_box& box) {
            placement at{};
            const rect_f bounds = box.bounds;
            if (!std::isfinite(bounds.x) || !std::isfinite(bounds.y) || !std::isfinite(bounds.width) ||
                !std::isfinite(bounds.height) || bounds.width <= 0.0F || bounds.height <= 0.0F) {
                at.invalid = "invalid box";
                return at;
            }
            at.line_height = box.line_height > 0.0F && std::isfinite(box.line_height)
                ? box.line_height : bounds.height;
            at.text = {
                std::clamp(static_cast<int>(std::floor(bounds.x)), 0, width),
                std::clamp(static_cast<int>(std::floor(bounds.y)), 0, height),
                std::clamp(static_cast<int>(std::ceil(bounds.x + bounds.width)), 0, width),
                std::clamp(static_cast<int>(std::ceil(bounds.y + bounds.height)), 0, height)};
            if (at.text.width() <= 0 || at.text.height() <= 0) {
                at.invalid = "box outside the captured frame";
                return at;
            }
            // OCR boxes are tight around the glyph fill; an outline or a soft drop shadow reaches
            // this far past it, so the zone that may be masked includes it and the ring beyond
            // stays real surroundings.
            at.reach = std::clamp(static_cast<int>(std::lround(at.line_height * tuning.reach_per_line_height)),
                static_cast<int>(tuning.reach_minimum), static_cast<int>(tuning.reach_maximum));
            at.zone = expand(at.text, at.reach, width, height);
            at.area = expand(at.text, 2 * at.reach, width, height);
            return at;
        };

        const auto restore_one = [&](const restore_box& box, const placement& at, push_pull& inpaint) {
            restored_box report{};
            if (at.invalid != nullptr) {
                report.fallback_reason = at.invalid;
                return report;
            }
            const rect_f bounds = box.bounds;
            const float line_height = at.line_height;
            const box_i text = at.text, zone = at.zone, area = at.area;
            const int reach = at.reach, margin = reach;
            const int pw = area.width(), ph = area.height();
            const std::size_t count = static_cast<std::size_t>(pw) * static_cast<std::size_t>(ph);
            const auto local = [&](const int x, const int y) {
                return static_cast<std::size_t>(y - area.top) * pw + static_cast<std::size_t>(x - area.left);
            };
            std::vector<rgb> source(count);
            std::vector<std::uint8_t> in_zone(count);
            for (int y = area.top; y < area.bottom; ++y)
                for (int x = area.left; x < area.right; ++x) {
                    source[local(x, y)] = current[static_cast<std::size_t>(y) * width + x];
                    in_zone[local(x, y)] = zone.contains(x, y) ? 1U : 0U;
                }

            // Surroundings: the ring between the zone and the patch. A ring pixel is busy when it
            // differs from a ring neighbour by more than plain surroundings do. When most of the
            // ring is plain, the busy rest (a picture beside a caption, a frame line, a neighbouring
            // line's glyphs) is ignored: it is not the background under this line.
            std::vector<std::uint8_t> busy(count);
            {
                std::size_t ring_count{}, busy_count{};
                for (int y = area.top; y < area.bottom; ++y)
                    for (int x = area.left; x < area.right; ++x) {
                        if (in_zone[local(x, y)] != 0U) continue;
                        ++ring_count;
                        const rgb value = source[local(x, y)];
                        for (const auto [dx, dy] : {std::pair{1, 0}, std::pair{-1, 0}, std::pair{0, 1}, std::pair{0, -1}}) {
                            const int nx = x + dx, ny = y + dy;
                            if (!area.contains(nx, ny) || in_zone[local(nx, ny)] != 0U) continue;
                            const rgb other = source[local(nx, ny)];
                            if ((std::abs(value.r - other.r) + std::abs(value.g - other.g) + std::abs(value.b - other.b)) / 3.0F >
                                tuning.plain_surroundings_texture) {
                                busy[local(x, y)] = 1U;
                                ++busy_count;
                                break;
                            }
                        }
                    }
                if (static_cast<float>(ring_count - busy_count) < tuning.quiet_surroundings_share * static_cast<float>(ring_count))
                    std::ranges::fill(busy, std::uint8_t{});
            }
            // Pixels the restoration may not draw from: the given ones plus the ignored busy ring.
            std::vector<std::uint8_t> hidden(count);
            const auto hide = [&](const std::vector<std::uint8_t>& unknown) -> const std::vector<std::uint8_t>& {
                for (std::size_t index{}; index < count; ++index) hidden[index] = unknown[index] | busy[index];
                return hidden;
            };
            // Texture is the mean neighbour difference over the ring, which ignores smooth
            // gradients and catches busy scenes.
            double texture_sum{}, ring_red{}, ring_green{}, ring_blue{};
            std::size_t texture_pairs{}, ring_pixels{};
            for (int y = area.top; y < area.bottom; ++y)
                for (int x = area.left; x < area.right; ++x) {
                    if (in_zone[local(x, y)] != 0U || busy[local(x, y)] != 0U) continue;
                    const rgb value = source[local(x, y)];
                    ring_red += value.r;
                    ring_green += value.g;
                    ring_blue += value.b;
                    ++ring_pixels;
                    for (const auto [dx, dy] : {std::pair{1, 0}, std::pair{0, 1}}) {
                        const int nx = x + dx, ny = y + dy;
                        if (nx >= area.right || ny >= area.bottom || in_zone[local(nx, ny)] != 0U ||
                            busy[local(nx, ny)] != 0U) continue;
                        const rgb other = source[local(nx, ny)];
                        texture_sum += (std::abs(value.r - other.r) + std::abs(value.g - other.g) +
                            std::abs(value.b - other.b)) / 3.0;
                        ++texture_pairs;
                    }
                }
            if (ring_pixels == 0U) {
                report.source = restore_source::translucent;
                report.fallback_reason = "no captured surroundings around the box";
            } else {
                report.background = {static_cast<float>(ring_red / ring_pixels / 255.0),
                    static_cast<float>(ring_green / ring_pixels / 255.0),
                    static_cast<float>(ring_blue / ring_pixels / 255.0), 1.0F};
            }
            const float texture = texture_pairs == 0U ? 0.0F : static_cast<float>(texture_sum / texture_pairs);
            report.texture = texture;
            const float core_threshold = (std::max)(tuning.glyph_contrast_floor,
                tuning.glyph_contrast_base + tuning.glyph_contrast_per_texture * texture);
            const std::optional<rgb> glyph = box.text_color.has_value()
                ? std::optional<rgb>{rgb{box.text_color->red * 255.0F, box.text_color->green * 255.0F,
                    box.text_color->blue * 255.0F}} : std::nullopt;
            // Certain glyph pixels stand far from the background estimate and, when the text colour
            // is known, close to it: over a busy scene a bright or dark patch of scenery contrasts
            // with the estimate as much as the glyphs do, but it is not the text colour.
            const auto certain = [&](const std::size_t index, const std::vector<rgb>& base) {
                if (in_zone[index] == 0U) return false;
                return distance(source[index], base[index]) > core_threshold &&
                    (!glyph || distance(source[index], *glyph) <= tuning.text_colour_closeness * distance(*glyph, base[index]));
            };

            // Pass 1: the zone interpolated from its ring alone estimates the local background,
            // gradients included.
            std::vector<rgb> estimate = source;
            std::vector<std::uint8_t> mask(count);
            if (ring_pixels != 0U && !inpaint.fill(estimate, hide(in_zone), pw, ph)) estimate = source;
            const std::vector<rgb> surroundings = estimate;
            for (std::size_t index{}; index < count; ++index) mask[index] = certain(index, estimate) ? 1U : 0U;
            // Pass 2: re-estimate with only the certain glyph pixels removed, which brings the
            // estimate close to the glyphs, and take the glyph pixels it reveals.
            estimate = source;
            if (std::ranges::any_of(hide(mask), [](const std::uint8_t value) { return value != 0U; }) &&
                !inpaint.fill(estimate, hidden, pw, ph)) estimate = source;
            for (std::size_t index{}; index < count; ++index)
                if (certain(index, estimate)) mask[index] = 1U;
            const std::vector<std::uint8_t> core = mask;

            // Decoration: an outline or drop shadow is the glyph shape moved by some offsets and
            // drawn away from the text colour. For every offset, the glyph pixels moved by it land
            // on pixels whose mean departure from the surroundings, away from the text colour, is
            // large where the decoration is and near zero over scenery, however busy. Offsets
            // that score in one direction only are a shadow; all around, an outline.
            if (glyph) {
                std::vector<float> away(count);
                for (std::size_t index{}; index < count; ++index) {
                    const rgb value = source[index], base = surroundings[index];
                    const rgb span{glyph->r - base.r, glyph->g - base.g, glyph->b - base.b};
                    const float length = std::sqrt(span.r * span.r + span.g * span.g + span.b * span.b);
                    away[index] = length < 1.0F ? 0.0F : -((value.r - base.r) * span.r +
                        (value.g - base.g) * span.g + (value.b - base.b) * span.b) / length;
                }
                const int side = 2 * reach + 1;
                std::vector<double> sums(static_cast<std::size_t>(side) * side);
                std::vector<std::size_t> hits(sums.size());
                // Half the glyph pixels, in a checkerboard so no row or column parity is favoured,
                // are plenty for a mean and keep this cheap.
                for (int y = zone.top; y < zone.bottom; ++y)
                    for (int x = zone.left + ((y - zone.top) & 1); x < zone.right; x += 2) {
                        if (core[local(x, y)] == 0U) continue;
                        for (int sy = -reach; sy <= reach; ++sy)
                            for (int sx = -reach; sx <= reach; ++sx) {
                                const int tx = x + sx, ty = y + sy;
                                if (!zone.contains(tx, ty) || core[local(tx, ty)] != 0U) continue;
                                const std::size_t slot = static_cast<std::size_t>(sy + reach) * side + (sx + reach);
                                sums[slot] += away[local(tx, ty)];
                                ++hits[slot];
                            }
                    }
                const auto score = [&](const int sx, const int sy) {
                    const std::size_t slot = static_cast<std::size_t>(sy + reach) * side + (sx + reach);
                    return hits[slot] == 0U ? 0.0F : static_cast<float>(sums[slot] / static_cast<double>(hits[slot]));
                };
                // Scores are measured above the typical offset's when that is positive: a dark
                // decoration darkens the zone as a whole, which the surroundings' interpolation misses.
                std::vector<float> scores;
                for (int sy = -reach; sy <= reach; ++sy)
                    for (int sx = -reach; sx <= reach; ++sx) scores.push_back(score(sx, sy));
                const auto middle = scores.begin() + static_cast<std::ptrdiff_t>(scores.size() / 2U);
                std::nth_element(scores.begin(), middle, scores.end());
                const float typical = (std::max)(0.0F, *middle);
                float peak = typical;
                int best_x{}, best_y{};
                for (int sy = -reach; sy <= reach; ++sy)
                    for (int sx = -reach; sx <= reach; ++sx)
                        if (score(sx, sy) > peak) { peak = score(sx, sy); best_x = sx; best_y = sy; }
                if (peak - typical >= (std::max)(tuning.decoration_minimum_score, texture)) {
                    // The decoration's footprint: glyph pixels moved by every offset scoring at
                    // least half the peak, where the pixel itself departed away from the text colour.
                    const float strong = typical + tuning.decoration_strong_share * (peak - typical);
                    const float departed = typical + tuning.decoration_departed_share * (peak - typical);
                    double red{}, green{}, blue{};
                    std::size_t toned{};
                    int width_reached{};
                    std::vector<std::pair<int, int>> glyph_pixels;
                    for (int y = zone.top; y < zone.bottom; ++y)
                        for (int x = zone.left; x < zone.right; ++x)
                            if (core[local(x, y)] != 0U) glyph_pixels.emplace_back(x, y);
                    for (int sy = -reach; sy <= reach; ++sy)
                        for (int sx = -reach; sx <= reach; ++sx) {
                            if (score(sx, sy) < strong) continue;
                            width_reached = (std::max)({width_reached, std::abs(sx), std::abs(sy)});
                            for (const auto [x, y] : glyph_pixels) {
                                const int tx = x + sx, ty = y + sy;
                                if (!zone.contains(tx, ty)) continue;
                                const std::size_t target = local(tx, ty);
                                if (sx == best_x && sy == best_y && core[target] == 0U) {
                                    red += source[target].r;
                                    green += source[target].g;
                                    blue += source[target].b;
                                    ++toned;
                                }
                                if (away[target] >= departed) mask[target] = 1U;
                            }
                        }
                    const color_rgba tone{static_cast<float>(red / toned / 255.0),
                        static_cast<float>(green / toned / 255.0), static_cast<float>(blue / toned / 255.0), 1.0F};
                    if (score(-best_x, -best_y) < strong) {
                        report.decoration.shadow = tone;
                        report.decoration.shadow_offset = {static_cast<float>(best_x), static_cast<float>(best_y)};
                    } else {
                        report.decoration.outline = tone;
                        report.decoration.outline_width = std::clamp(static_cast<float>(width_reached),
                            tuning.outline_width_minimum, tuning.outline_width_maximum);
                    }
                }
            }

            // Glyph coverage for measuring the type: fractional across anti-aliasing, zero on an
            // outline or shadow (pixels that moved away from the text colour).
            {
                std::vector<float> ink(count);
                for (std::size_t index{}; index < count; ++index) {
                    if (mask[index] == 0U) continue;
                    if (!glyph) { ink[index] = 1.0F; continue; }
                    const rgb value = source[index], base = estimate[index];
                    const rgb span{glyph->r - base.r, glyph->g - base.g, glyph->b - base.b};
                    const float length = span.r * span.r + span.g * span.g + span.b * span.b;
                    ink[index] = length < 1.0F ? 1.0F : std::clamp(((value.r - base.r) * span.r +
                        (value.g - base.g) * span.g + (value.b - base.b) * span.b) / length, 0.0F, 1.0F);
                }
                report.glyphs = measure_glyphs(ink, area, zone, text,
                    static_cast<std::uint32_t>((std::max)(1L, std::lround(bounds.height / line_height))), tuning);
            }

            // On plain surroundings whatever stands out in the zone is text: a link or a marked word
            // drawn in another colour than the line's sampled one is removed with the rest, instead
            // of staying on screen beside the translation. Over a busy scene only the text colour
            // counts, since scenery contrasts as much as the glyphs do.
            if (glyph && texture < tuning.plain_surroundings_texture)
                for (std::size_t index{}; index < count; ++index)
                    if (in_zone[index] != 0U && distance(source[index], surroundings[index]) > core_threshold)
                        mask[index] = 1U;

            const int dilation = std::clamp(static_cast<int>(std::lround(line_height / tuning.dilation_line_height)),
                static_cast<int>(tuning.dilation_minimum), static_cast<int>(tuning.dilation_maximum));
            std::vector<std::uint8_t> next;
            for (int step{}; step < dilation; ++step) {
                next = mask;
                for (int y = zone.top; y < zone.bottom; ++y)
                    for (int x = zone.left; x < zone.right; ++x) {
                        if (mask[local(x, y)] != 0U) continue;
                        for (int ny = (std::max)(zone.top, y - 1); ny <= (std::min)(zone.bottom - 1, y + 1); ++ny)
                            for (int nx = (std::max)(zone.left, x - 1); nx <= (std::min)(zone.right - 1, x + 1); ++nx)
                                if (mask[local(nx, ny)] != 0U) next[local(x, y)] = 1U;
                    }
                mask.swap(next);
            }
            // Share of the patch to restore: the zone may be mostly glyphs and their decoration
            // (OCR boxes are tight), the ring around it is what the restoration is drawn from.
            std::size_t masked{};
            for (const std::uint8_t value : mask) masked += value;
            report.masked_fraction = static_cast<float>(masked) / static_cast<float>(count);
            if (masked == 0U && report.source != restore_source::translucent) {
                report.source = restore_source::untouched;
                report.confidence = 1.0F;
                return report;
            }

            // A confirmed text-free frame of the same place is exact, as long as the scene around
            // the box still matches it.
            if (clean_usable && report.source != restore_source::translucent) {
                double difference{};
                std::size_t compared{};
                for (int y = area.top; y < area.bottom; ++y)
                    for (int x = area.left; x < area.right; ++x) {
                        if (in_zone[local(x, y)] != 0U) continue;
                        const rgb a = read(live.pixels, live.stride, x, y);
                        const rgb b = read(clean->pixels, clean->stride, x, y);
                        difference += (std::abs(a.r - b.r) + std::abs(a.g - b.g) + std::abs(a.b - b.b)) / 3.0;
                        ++compared;
                    }
                if (compared != 0U && difference / compared < tuning.clean_frame_difference) {
                    report.source = restore_source::clean_frame;
                    report.confidence = 1.0F;
                    for (int y = area.top; y < area.bottom; ++y)
                        for (int x = area.left; x < area.right; ++x)
                            if (mask[local(x, y)] != 0U) source[local(x, y)] = read(clean->pixels, clean->stride, x, y);
                }
            }

            if (report.source != restore_source::clean_frame) {
                if (!inpaint.fill(source, hide(mask), pw, ph)) {
                    report.source = restore_source::translucent;
                    report.fallback_reason = "no unmasked pixel to restore from";
                }
                const float texture_confidence =
                    std::clamp((tuning.texture_limit - texture) / tuning.texture_span, 0.0F, 1.0F);
                const float mask_confidence =
                    std::clamp((tuning.masked_limit - report.masked_fraction) / tuning.masked_span, 0.0F, 1.0F);
                report.confidence = report.source == restore_source::translucent ? 0.0F
                    : (std::min)(texture_confidence, mask_confidence);
                if (report.source != restore_source::translucent && report.confidence < tuning.minimum_confidence) {
                    report.source = restore_source::translucent;
                    report.fallback_reason = texture_confidence < mask_confidence
                        ? "surroundings too textured to restore"
                        : "text covers most of the box";
                }
                if (report.source != restore_source::translucent) report.source = restore_source::inpainted;
            }

            // A box whose restoration is not trusted has no trusted glyph mask to measure either.
            if (report.source == restore_source::translucent) report.glyphs = {};

            // The ignored busy ring is drawn as captured; it was only kept out of the fill.
            const auto uncover_busy = [&] {
                for (int y = area.top; y < area.bottom; ++y)
                    for (int x = area.left; x < area.right; ++x)
                        if (busy[local(x, y)] != 0U) source[local(x, y)] = current[static_cast<std::size_t>(y) * width + x];
            };
            std::vector<float> alpha(count);
            if (report.source == restore_source::translucent) {
                // Translucent blurred backing over the whole box, fading out across the ring.
                uncover_busy();
                source = blurred(source, pw, ph,
                    static_cast<std::uint32_t>((std::max)(static_cast<long>(tuning.translucent_blur_minimum),
                        std::lround(line_height / tuning.translucent_blur_line_height))), maximum_bytes);
                for (int y = area.top; y < area.bottom; ++y)
                    for (int x = area.left; x < area.right; ++x) {
                        const int outside = (std::max)({zone.left - x, x - (zone.right - 1),
                            zone.top - y, y - (zone.bottom - 1), 0});
                        alpha[local(x, y)] = tuning.translucent_alpha * (1.0F - static_cast<float>(outside) /
                            static_cast<float>(margin + 1));
                    }
            } else {
                if (report.source == restore_source::inpainted) {
                    // Inpainting is smooth and the game's surface rarely is. Its texture - the
                    // residual of the unmasked patch over a blur at the scale of the scenery's grain -
                    // is copied back tile by tile from unmasked pixels nearby, the ring included.
                    // A residual stronger than the grain's typical one is an edge, not grain, and is
                    // not copied.
                    const std::vector<rgb> smooth = blurred(source, pw, ph,
                        static_cast<std::uint32_t>(std::clamp(std::lround(line_height / tuning.grain_blur_line_height),
                            static_cast<long>(tuning.grain_blur_minimum), static_cast<long>(tuning.grain_blur_maximum))),
                        maximum_bytes);
                    double deviation{};
                    std::size_t samples{};
                    for (std::size_t index{}; index < count; ++index)
                        if (hidden[index] == 0U) {
                            deviation += (std::abs(source[index].r - smooth[index].r) +
                                std::abs(source[index].g - smooth[index].g) + std::abs(source[index].b - smooth[index].b)) / 3.0;
                            ++samples;
                        }
                    const float limit = samples == 0U ? 0.0F : tuning.grain_edge_limit * static_cast<float>(deviation / samples);
                    const int tile = std::clamp(static_cast<int>(std::lround(line_height / tuning.grain_tile_line_height)),
                        static_cast<int>(tuning.grain_tile_minimum), static_cast<int>(tuning.grain_tile_maximum));
                    const float grain_reach = (std::max)(static_cast<float>(tile), line_height * tuning.grain_reach);
                    const int attempts = static_cast<int>(tuning.grain_attempts);
                    for (int y = area.top; y < area.bottom; ++y)
                        for (int x = area.left; x < area.right; ++x) {
                            const std::size_t index = local(x, y);
                            if (mask[index] == 0U) continue;
                            rgb grain{};
                            const int tx = (x - area.left) / tile, ty = (y - area.top) / tile;
                            for (int attempt{}; attempt < attempts && limit > 0.0F; ++attempt) {
                                const int sx = x + static_cast<int>(std::lround((hash01(tx, ty, 2 * attempt) * 2.0F - 1.0F) * grain_reach));
                                const int sy = y + static_cast<int>(std::lround((hash01(tx, ty, 2 * attempt + 1) * 2.0F - 1.0F) * grain_reach));
                                if (!area.contains(sx, sy) || hidden[local(sx, sy)] != 0U) continue;
                                const std::size_t from = local(sx, sy);
                                const rgb residual{source[from].r - smooth[from].r, source[from].g - smooth[from].g,
                                    source[from].b - smooth[from].b};
                                if ((std::max)({std::abs(residual.r), std::abs(residual.g), std::abs(residual.b)}) > limit) continue;
                                grain = residual;
                                break;
                            }
                            source[index] = {smooth[index].r + grain.r, smooth[index].g + grain.g, smooth[index].b + grain.b};
                        }
                }
                uncover_busy();
                // Full coverage on the mask, then two feather steps into the live game.
                for (std::size_t index{}; index < count; ++index) alpha[index] = mask[index] != 0U ? 1.0F : 0.0F;
                for (const float level : {2.0F / 3.0F, 1.0F / 3.0F}) {
                    std::vector<float> grown = alpha;
                    for (int y = area.top; y < area.bottom; ++y)
                        for (int x = area.left; x < area.right; ++x) {
                            if (alpha[local(x, y)] > 0.0F) continue;
                            for (int ny = (std::max)(area.top, y - 1); ny <= (std::min)(area.bottom - 1, y + 1); ++ny)
                                for (int nx = (std::max)(area.left, x - 1); nx <= (std::min)(area.right - 1, x + 1); ++nx)
                                    if (alpha[local(nx, ny)] > level) grown[local(x, y)] = level;
                        }
                    alpha.swap(grown);
                }
                for (int y = area.top; y < area.bottom; ++y)
                    for (int x = area.left; x < area.right; ++x)
                        if (mask[local(x, y)] != 0U)
                            current[static_cast<std::size_t>(y) * width + x] = source[local(x, y)];
            }
            for (int y = area.top; y < area.bottom; ++y)
                for (int x = area.left; x < area.right; ++x) {
                    const float coverage = alpha[local(x, y)];
                    const std::size_t offset = static_cast<std::size_t>(y) * stride + static_cast<std::size_t>(x) * 4U;
                    if (coverage <= 0.0F ||
                        coverage * 255.0F <= static_cast<float>(std::to_integer<std::uint8_t>(patch[offset + 3U])))
                        continue;
                    const rgb value = source[local(x, y)];
                    patch[offset] = to_byte(value.b * coverage);
                    patch[offset + 1U] = to_byte(value.g * coverage);
                    patch[offset + 2U] = to_byte(value.r * coverage);
                    patch[offset + 3U] = to_byte(coverage * 255.0F);
                }
            return report;
        };

        // Each box is restored over the pixels the earlier ones restored, and its patch is laid
        // over theirs. Only boxes whose patches overlap depend on each other, so the boxes run in
        // waves, each box after every earlier box it overlaps and side by side with the rest of
        // its wave: the result is the same as one after another.
        std::vector<placement> places;
        places.reserve(boxes.size());
        for (const restore_box& box : boxes) places.push_back(place(box));
        std::vector<std::size_t> wave(boxes.size());
        std::size_t waves{};
        for (std::size_t index{}; index < places.size(); ++index) {
            const box_i a = places[index].area;
            for (std::size_t earlier{}; earlier < index; ++earlier) {
                const box_i b = places[earlier].area;
                if (places[index].invalid == nullptr && places[earlier].invalid == nullptr &&
                    a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom)
                    wave[index] = (std::max)(wave[index], wave[earlier] + 1U);
            }
            waves = (std::max)(waves, wave[index] + 1U);
        }
        restore_result result;
        result.boxes.resize(boxes.size());
        std::atomic<bool> failed{};
        std::vector<std::size_t> members;
        for (std::size_t current_wave{}; current_wave < waves; ++current_wave) {
            members.clear();
            for (std::size_t index{}; index < wave.size(); ++index)
                if (wave[index] == current_wave) members.push_back(index);
            std::for_each(std::execution::par, members.begin(), members.end(), [&](const std::size_t index) {
                try {
                    push_pull inpaint;
                    result.boxes[index] = restore_one(boxes[index], places[index], inpaint);
                } catch (...) {
                    failed.store(true);
                }
            });
        }
        if (failed.load()) return {};
        result.patch = make_background_frame(patch, live.width, live.height, stride, maximum_bytes);
        if (!result.patch) return {};
        return result;
    } catch (...) {
        return {};
    }
}

std::vector<restored_box> restore_region_background(
    region& value,
    const background_frame& live,
    const rect_f live_extent,
    const background_frame* const clean,
    const rect_f clean_extent,
    const restore_tuning& tuning,
    const std::size_t maximum_bytes) noexcept {
    try {
        if (live.width == 0U || live.height == 0U || live_extent.width <= 0.0F ||
            live_extent.height <= 0.0F || !std::isfinite(live_extent.x) || !std::isfinite(live_extent.y))
            return {};
        // Distinct captured lines; several translation channels share the same source lines.
        std::vector<slot_line*> lines;
        std::vector<rect_f> unique;
        float tallest{};
        for (slot& item : value.ordered_slots)
            for (slot_line& line : item.lines) {
                if (line.text.find_first_not_of(u" \t\r\n") == std::u16string::npos ||
                    line.bounds.width <= 0.0F || line.bounds.height <= 0.0F) continue;
                lines.push_back(&line);
                if (std::ranges::find(unique, line.bounds) == unique.end()) unique.push_back(line.bounds);
                tallest = (std::max)(tallest,
                    line.bounds.height / static_cast<float>((std::max)(1U, line.source_line_count)));
            }
        // Reach past the region so lines on its edge keep a ring of real surroundings.
        const float pad = tallest > 0.0F ? tallest * tuning.region_pad_line_heights + tuning.region_pad_pixels : 0.0F;
        const float scale_x = static_cast<float>(live.width) / live_extent.width;
        const float scale_y = static_cast<float>(live.height) / live_extent.height;
        const auto pixel_x = [&](const float x) {
            return std::clamp(std::floor((x - live_extent.x) * scale_x), 0.0F, static_cast<float>(live.width)); };
        const auto pixel_y = [&](const float y) {
            return std::clamp(std::floor((y - live_extent.y) * scale_y), 0.0F, static_cast<float>(live.height)); };
        const float left = pixel_x(value.bounds.x - pad), top = pixel_y(value.bounds.y - pad);
        const float right = std::clamp(std::ceil((value.bounds.x + value.bounds.width + pad - live_extent.x) * scale_x),
            0.0F, static_cast<float>(live.width));
        const float bottom = std::clamp(std::ceil((value.bounds.y + value.bounds.height + pad - live_extent.y) * scale_y),
            0.0F, static_cast<float>(live.height));
        if (right <= left || bottom <= top) return {};
        // The crop in target pixels whose edges fall exactly on frame pixels; the inset keeps
        // the shared crop from rounding outward by one.
        const rect_f crop{live_extent.x + left / scale_x, live_extent.y + top / scale_y,
            (right - left) / scale_x, (bottom - top) / scale_y};
        const float inset_x = 0.01F / scale_x, inset_y = 0.01F / scale_y;
        const rect_f inner{crop.x + inset_x, crop.y + inset_y, crop.width - 2.0F * inset_x, crop.height - 2.0F * inset_y};
        const auto live_crop = crop_background_frame(live, inner, live_extent, maximum_bytes);
        if (!live_crop) return {};
        std::shared_ptr<const background_frame> clean_crop;
        if (clean != nullptr && clean_extent.width > 0.0F && clean_extent.height > 0.0F) {
            clean_crop = crop_background_frame(*clean, inner, clean_extent, maximum_bytes);
            if (clean_crop && (clean_crop->width != live_crop->width || clean_crop->height != live_crop->height))
                clean_crop.reset();
        }
        std::vector<restore_box> boxes;
        boxes.reserve(unique.size());
        for (const rect_f& bounds : unique) {
            const auto owner = std::ranges::find_if(lines, [&](const slot_line* line) { return line->bounds == bounds; });
            boxes.push_back({{(bounds.x - crop.x) * scale_x, (bounds.y - crop.y) * scale_y,
                bounds.width * scale_x, bounds.height * scale_y},
                bounds.height * scale_y / static_cast<float>((std::max)(1U, (*owner)->source_line_count)),
                (*owner)->source_color});
        }
        restore_result restored = restore_text_background(*live_crop, clean_crop.get(), boxes, tuning, maximum_bytes);
        if (!restored.patch || restored.boxes.size() != unique.size()) return {};
        value.background_pixels = std::move(restored.patch);
        value.background_extent = crop;
        std::vector<glyph_metrics> glyphs;
        for (const restored_box& report : restored.boxes) {
            glyph_metrics item = report.glyphs;
            item.em /= scale_y;
            item.middle = crop.y + item.middle / scale_y;
            glyphs.push_back(item);
        }
        // A measured em is checked against its box: a line whose em over its line height strays
        // too far from the region's median ratio takes the median's em for its line height. The ratio
        // is the same for every line one OCR engine boxed, whatever the font size; one that strays has
        // caught something other than the glyphs (a button frame, an icon, a line in two colours).
        {
            std::vector<float> ratios;
            for (std::size_t index{}; index < unique.size(); ++index)
                if (glyphs[index].em > 0.0F) ratios.push_back(glyphs[index].em / boxes[index].line_height * scale_y);
            if (ratios.size() >= 3U) {
                std::ranges::sort(ratios);
                const float median = ratios[ratios.size() / 2U];
                for (std::size_t index{}; index < unique.size(); ++index) {
                    const float line_height = boxes[index].line_height / scale_y;
                    const float ratio = glyphs[index].em / line_height;
                    if (glyphs[index].em > 0.0F &&
                        (ratio > median * (1.0F + tuning.em_ratio_tolerance) || ratio * (1.0F + tuning.em_ratio_tolerance) < median))
                        glyphs[index].em = median * line_height;
                }
            }
        }
        // One captured block is drawn at one size and type: lines stacked within an em of each
        // other, overlapping horizontally and measuring within a fifth of each other share the
        // block's median size and its majority weight and face.
        std::vector<std::size_t> order(unique.size());
        for (std::size_t index{}; index < order.size(); ++index) order[index] = index;
        std::ranges::sort(order, {}, [&](const std::size_t index) { return unique[index].y; });
        std::vector<std::vector<std::size_t>> blocks;
        for (const std::size_t index : order) {
            if (glyphs[index].em <= 0.0F) continue;
            if (!blocks.empty()) {
                const std::size_t last = blocks.back().back();
                const rect_f &above = unique[last], &below = unique[index];
                const float larger = (std::max)(glyphs[index].em, glyphs[last].em);
                if (std::abs(glyphs[index].em - glyphs[last].em) <= tuning.block_em_similarity * larger &&
                    below.y - (above.y + above.height) < larger &&
                    below.x < above.x + above.width && above.x < below.x + below.width) {
                    blocks.back().push_back(index);
                    continue;
                }
            }
            blocks.push_back({index});
        }
        for (const auto& block : blocks) {
            std::vector<float> ems;
            std::size_t serif{}, bold{};
            for (const std::size_t index : block) {
                ems.push_back(glyphs[index].em);
                serif += glyphs[index].serif ? 1U : 0U;
                bold += glyphs[index].bold ? 1U : 0U;
            }
            std::ranges::sort(ems);
            for (const std::size_t index : block) {
                glyphs[index].em = ems[ems.size() / 2U];
                glyphs[index].serif = 2U * serif > block.size();
                glyphs[index].bold = 2U * bold > block.size();
            }
        }
        for (std::size_t index{}; index < unique.size(); ++index) {
            const restored_box& report = restored.boxes[index];
            text_decoration decoration = report.decoration;
            decoration.outline_width /= scale_x;
            decoration.shadow_offset = {decoration.shadow_offset.x / scale_x, decoration.shadow_offset.y / scale_y};
            for (slot_line* line : lines) {
                if (line->bounds != unique[index]) continue;
                line->source_decoration = decoration;
                line->source_glyphs = glyphs[index];
                if (!line->source_color.has_value()) line->source_color = contrast_text_color(report.background);
            }
        }
        return std::move(restored.boxes);
    } catch (...) {
        return {};
    }
}

std::vector<restored_box> background_restore_cache::apply(
    region& value,
    const std::shared_ptr<const background_frame>& live,
    const rect_f live_extent,
    const std::shared_ptr<const background_frame>& clean,
    const rect_f clean_extent,
    const restore_tuning& tuning,
    const std::size_t maximum_bytes) noexcept {
    try {
        if (!live) return {};
        std::vector<source_line> sources;
        for (const slot& item : value.ordered_slots)
            for (const slot_line& line : item.lines)
                if (line.text.find_first_not_of(u" \t\r\n") != std::u16string::npos)
                    sources.push_back({line.bounds, line.source_line_count, line.source_color});
        const std::array<float, 12> geometry{live_extent.x, live_extent.y, live_extent.width, live_extent.height,
            clean_extent.x, clean_extent.y, clean_extent.width, clean_extent.height,
            value.bounds.x, value.bounds.y, value.bounds.width, value.bounds.height};
        const auto restore_lines = [&](const std::vector<restored_line>& restored) {
            for (slot& item : value.ordered_slots)
                for (slot_line& line : item.lines)
                    for (const restored_line& known : restored)
                        if (known.bounds == line.bounds) {
                            line.source_color = known.color;
                            line.source_decoration = known.decoration;
                            line.source_glyphs = known.glyphs;
                        }
        };
        {
            std::scoped_lock lock(gate_);
            std::erase_if(entries_, [](const auto& item) { return item.second.live.expired(); });
            const auto found = entries_.find(value.id);
            if (found != entries_.end() && found->second.live.lock() == live &&
                found->second.clean.lock() == clean && found->second.geometry == geometry &&
                found->second.sources == sources) {
                value.background_pixels = found->second.patch;
                value.background_extent = found->second.extent;
                restore_lines(found->second.lines);
                return found->second.reports;
            }
        }
        std::vector<restored_box> reports = restore_region_background(
            value, *live, live_extent, clean.get(), clean_extent, tuning, maximum_bytes);
        if (!value.background_pixels) return reports;
        entry stored{live, clean, geometry, std::move(sources), value.background_pixels, value.background_extent, {}, reports};
        for (const slot& item : value.ordered_slots)
            for (const slot_line& line : item.lines)
                stored.lines.push_back({line.bounds, line.source_color, line.source_decoration, line.source_glyphs});
        std::scoped_lock lock(gate_);
        entries_.insert_or_assign(value.id, std::move(stored));
        return reports;
    } catch (...) {
        return {};
    }
}

void background_restore_cache::clear() noexcept {
    std::scoped_lock lock(gate_);
    entries_.clear();
}

} // namespace infini::overlay
