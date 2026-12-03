#include "infini/overlay/background_treatment.hpp"

#ifdef _WIN32
#include <windows.h>
#endif

#include <algorithm>
#include <array>
#include <cmath>
#include <limits>
#include <set>
#include <stdexcept>
#include <utility>
#include <vector>

namespace infini::overlay {

background_frame::~background_frame() noexcept {
    if (pixels.empty()) return;
#ifdef _WIN32
    SecureZeroMemory(pixels.data(), pixels.size());
#else
    std::fill(pixels.begin(), pixels.end(), std::byte{});
#endif
}

color_rgba contrast_text_color(const color_rgba background) noexcept {
    const float luminance = 0.2126F * background.red +
        0.7152F * background.green + 0.0722F * background.blue;
    return luminance > 0.45F
        ? color_rgba{0.0F, 0.0F, 0.0F, 1.0F}
        : color_rgba{1.0F, 1.0F, 1.0F, 1.0F};
}

background_result resolve_background(
    const region_style& style,
    const color_rgba sampled_background,
    const bool temporal_cache_available) noexcept {
    if (style.background == background_mode::no_cover) {
        return {color_rgba{0.0F, 0.0F, 0.0F, 0.0F}, style.text_color, false, false};
    }
    if (style.background == background_mode::opaque) {
        color_rgba background = style.background_color;
        background.alpha = 1.0F;
        return {background, style.text_color, false, true};
    }
    if (style.background == background_mode::temporal_cache && temporal_cache_available) {
        return {sampled_background, style.text_color, true, true};
    }
    if (style.background == background_mode::automatic_contrast) {
        color_rgba background = sampled_background;
        // Replacement covers the source. Transparency belongs to the explicit translucent mode.
        background.alpha = 1.0F;
        return {background, contrast_text_color(sampled_background), false, true};
    }
    if (style.background == background_mode::restore) {
        // The restored pixels carry their own coverage in alpha; each line has its sampled colour.
        return {color_rgba{0.0F, 0.0F, 0.0F, 0.0F}, style.text_color, true, true};
    }
    return {style.background_color, style.text_color, false,
            style.background != background_mode::offset &&
                style.background != background_mode::floating_panel};
}

namespace {

[[nodiscard]] bool valid_dimensions(
    const std::uint32_t width,
    const std::uint32_t height,
    const std::uint32_t stride,
    const std::size_t byte_count,
    const std::size_t maximum_bytes) noexcept {
    if (width == 0U || height == 0U || width > 16'384U || height > 16'384U ||
        maximum_bytes == 0U || width > (std::numeric_limits<std::uint32_t>::max)() / 4U ||
        stride < width * 4U || height > maximum_bytes / stride) return false;
    const std::size_t required = static_cast<std::size_t>(stride) * height;
    return required == byte_count && required <= maximum_bytes;
}

[[nodiscard]] color_rgba average_color(
    const std::span<const std::byte> pixels,
    const std::uint32_t width,
    const std::uint32_t height,
    const std::uint32_t stride) noexcept {
    std::uint64_t blue{};
    std::uint64_t green{};
    std::uint64_t red{};
    std::uint64_t alpha{};
    for (std::uint32_t y{}; y < height; ++y) {
        const std::size_t row = static_cast<std::size_t>(y) * stride;
        for (std::uint32_t x{}; x < width; ++x) {
            const std::size_t offset = row + static_cast<std::size_t>(x) * 4U;
            blue += std::to_integer<std::uint8_t>(pixels[offset]);
            green += std::to_integer<std::uint8_t>(pixels[offset + 1U]);
            red += std::to_integer<std::uint8_t>(pixels[offset + 2U]);
            alpha += std::to_integer<std::uint8_t>(pixels[offset + 3U]);
        }
    }
    const float denominator = static_cast<float>(
        static_cast<std::uint64_t>(width) * height * 255U);
    return {
        static_cast<float>(red) / denominator,
        static_cast<float>(green) / denominator,
        static_cast<float>(blue) / denominator,
        static_cast<float>(alpha) / denominator,
    };
}

} // namespace

std::optional<color_rgba> sample_text_color(
    const background_frame& source, const rect_f extent, const rect_f bounds, const restore_tuning& tuning) noexcept {
    const std::vector<color_rgba> candidates = text_color_candidates(source, extent, bounds, tuning);
    if (candidates.empty()) return std::nullopt;
    return candidates.front();
}

std::vector<color_rgba> text_color_candidates(
    const background_frame& source, const rect_f extent, const rect_f bounds, const restore_tuning& tuning) noexcept {
    if (!valid_dimensions(source.width, source.height, source.stride, source.pixels.size(),
            source.pixels.size()) || !std::isfinite(extent.x) || !std::isfinite(extent.y) ||
        !std::isfinite(extent.width) || !std::isfinite(extent.height) ||
        extent.width <= 0 || extent.height <= 0 || !std::isfinite(bounds.x) || !std::isfinite(bounds.y) ||
        !std::isfinite(bounds.width) || !std::isfinite(bounds.height) || bounds.width <= 0 || bounds.height <= 0)
        return {};
    const auto map_x = [&](float x) { return static_cast<int>(std::clamp(
        (x - extent.x) / extent.width * source.width, 0.0F, static_cast<float>(source.width))); };
    const auto map_y = [&](float y) { return static_cast<int>(std::clamp(
        (y - extent.y) / extent.height * source.height, 0.0F, static_cast<float>(source.height))); };
    const int left = map_x(bounds.x), right = map_x(bounds.x + bounds.width);
    const int top = map_y(bounds.y), bottom = map_y(bounds.y + bounds.height);
    if (right <= left || bottom <= top) return {};
    struct bin { std::uint32_t count{}, red{}, green{}, blue{}; };
    std::array<bin, 4096> colors{};
    std::array<std::uint32_t, 4096> border{};
    const auto sample = [&](int x, int y, bool edge) {
        const auto offset = static_cast<std::size_t>(y) * source.stride + static_cast<std::size_t>(x) * 4U;
        if (std::to_integer<unsigned>(source.pixels[offset + 3U]) < 128U) return;
        const auto b = std::to_integer<unsigned>(source.pixels[offset]);
        const auto g = std::to_integer<unsigned>(source.pixels[offset + 1U]);
        const auto r = std::to_integer<unsigned>(source.pixels[offset + 2U]);
        const auto key = ((r >> 4U) << 8U) | ((g >> 4U) << 4U) | (b >> 4U);
        if (edge) ++border[key];
        else { auto& bin = colors[key]; ++bin.count; bin.red += r; bin.green += g; bin.blue += b; }
    };
    const int border_top = (std::max)(0, top - 2), border_bottom = (std::min)(static_cast<int>(source.height) - 1, bottom + 1);
    const int border_left = (std::max)(0, left - 2), border_right = (std::min)(static_cast<int>(source.width) - 1, right + 1);
    for (int x = left; x < right; ++x) { sample(x, border_top, true); sample(x, border_bottom, true); }
    for (int y = top; y < bottom; ++y) { sample(border_left, y, true); sample(border_right, y, true); }
    // Bound work for large OCR bands; colors are estimated, never used to change text or geometry.
    const int step = (std::max)(1, static_cast<int>(std::sqrt(static_cast<double>(right - left) * (bottom - top) / 16384.0)));
    for (int y = top; y < bottom; y += step)
        for (int x = left; x < right; x += step) sample(x, y, false);
    std::uint64_t inside_total{}, border_total{};
    for (unsigned key = 0; key < colors.size(); ++key) {
        inside_total += colors[key].count;
        border_total += border[key];
    }
    if (inside_total == 0U) return {};
    // Share inside the bounds beyond the share on their border: glyph colours are common inside
    // and rare on the border, while a busy background shows its colours on both.
    const auto excess = [&](const unsigned key) {
        return static_cast<float>(colors[key].count) / static_cast<float>(inside_total) -
            (border_total == 0U ? 0.0F : static_cast<float>(border[key]) / static_cast<float>(border_total));
    };
    // The background is the commonest border colour that is not more common inside: tight OCR
    // bounds can cut through the glyphs.
    unsigned background{};
    std::uint32_t background_count{};
    for (unsigned key = 0; key < border.size(); ++key)
        if (border[key] > background_count && excess(key) <= 0.0F) {
            background = key;
            background_count = border[key];
        }
    const auto color_of = [](const bin& value) {
        const float divisor = 255.0F * value.count;
        return color_rgba{value.red / divisor, value.green / divisor, value.blue / divisor, 1.0F};
    };
    const auto luminance = [](const color_rgba value) {
        return 0.2126F * value.red + 0.7152F * value.green + 0.0722F * value.blue;
    };
    std::vector<color_rgba> result;
    try {
        // Ink of a colour C is every pixel between the background and C in each channel (thin
        // glyphs are mostly anti-aliased edges, and sub-pixel text adds coloured fringes), weighted
        // by how far toward C it lies. The text colour is the one that explains the most ink: a
        // fringe or edge colour explains only itself, the glyph colour explains its edges too.
        const std::array<float, 3> ground{static_cast<float>((background >> 8U) & 15U) * 16.0F + 8.0F,
            static_cast<float>((background >> 4U) & 15U) * 16.0F + 8.0F, static_cast<float>(background & 15U) * 16.0F + 8.0F};
        const auto channels = [](const color_rgba value) {
            return std::array<float, 3>{value.red * 255.0F, value.green * 255.0F, value.blue * 255.0F};
        };
        std::vector<unsigned> inked;
        for (unsigned key = 0; key < colors.size(); ++key)
            if (colors[key].count != 0U && excess(key) > 0.0F) inked.push_back(key);
        const auto ink = [&](const bin& candidate) {
            const auto target = channels(color_of(candidate));
            float span{}, total{};
            for (std::size_t c{}; c < 3U; ++c) span += (target[c] - ground[c]) * (target[c] - ground[c]);
            for (const unsigned key : inked) {
                const auto value = channels(color_of(colors[key]));
                float along{};
                bool between = true;
                for (std::size_t c{}; c < 3U && between; ++c) {
                    // A quantisation step of slack on the background's side, none past C.
                    const float low = target[c] < ground[c] ? target[c] : ground[c] - 16.0F;
                    const float high = target[c] < ground[c] ? ground[c] + 16.0F : target[c];
                    between = value[c] >= low && value[c] <= high;
                    along += (value[c] - ground[c]) * (target[c] - ground[c]);
                }
                if (between) total += excess(key) * std::clamp(along / span, 0.0F, 1.0F);
            }
            return total;
        };
        // Pass 0 picks the contrasting colour, the other polarity's in pass 1. A colour far less
        // common than the commonest candidate (a glyph's shadow or outline, scenery) is no rival;
        // among the rest the one that explains the most ink wins.
        for (int pass{}; pass < 2; ++pass) {
            std::vector<unsigned> candidates;
            float common{};
            for (unsigned key = 0; key < colors.size(); ++key) {
                const auto& candidate = colors[key];
                if (candidate.count < 3U || excess(key) <= 0.0F) continue;
                if (pass == 1 && std::abs(luminance(color_of(candidate)) - luminance(result.front())) < 0.3F) continue;
                const float dr = static_cast<float>((key >> 8U) & 15U) - static_cast<float>((background >> 8U) & 15U);
                const float dg = static_cast<float>((key >> 4U) & 15U) - static_cast<float>((background >> 4U) & 15U);
                const float db = static_cast<float>(key & 15U) - static_cast<float>(background & 15U);
                if (dr * dr + dg * dg + db * db < 16.0F) continue;
                candidates.push_back(key);
                common = (std::max)(common, excess(key));
            }
            const bin* best = nullptr;
            float best_score{};
            for (const unsigned key : candidates) {
                if (excess(key) < tuning.text_colour_rival_share * common) continue;
                const float score = ink(colors[key]);
                if (score > best_score) { best = &colors[key]; best_score = score; }
            }
            if (!best) break;
            result.push_back(color_of(*best));
        }
    } catch (...) {
        return {};
    }
    return result;
}

std::shared_ptr<const background_frame> make_background_frame(
    const std::span<const std::byte> bgra_pixels,
    const std::uint32_t width,
    const std::uint32_t height,
    const std::uint32_t stride,
    const std::size_t maximum_bytes) noexcept {
    try {
        if (!valid_dimensions(
                width, height, stride, bgra_pixels.size(), maximum_bytes)) return {};
        auto result = std::make_shared<background_frame>();
        result->width = width;
        result->height = height;
        result->stride = stride;
        result->pixels.assign(bgra_pixels.begin(), bgra_pixels.end());
        result->average = average_color(result->pixels, width, height, stride);
        return result;
    } catch (...) {
        return {};
    }
}

std::shared_ptr<const background_frame> crop_background_frame(
    const background_frame& source,
    const rect_f crop,
    const rect_f source_extent,
    const std::size_t maximum_bytes) noexcept {
    try {
        if (!valid_dimensions(source.width, source.height, source.stride,
                source.pixels.size(), maximum_bytes) ||
            !std::isfinite(crop.x) || !std::isfinite(crop.y) ||
            !std::isfinite(crop.width) || !std::isfinite(crop.height) ||
            !std::isfinite(source_extent.x) || !std::isfinite(source_extent.y) ||
            !std::isfinite(source_extent.width) || !std::isfinite(source_extent.height) ||
            crop.width <= 0.0F || crop.height <= 0.0F ||
            source_extent.width <= 0.0F || source_extent.height <= 0.0F) return {};
        const auto map_x = [&](const float value) {
            return (value - source_extent.x) / source_extent.width *
                static_cast<float>(source.width);
        };
        const auto map_y = [&](const float value) {
            return (value - source_extent.y) / source_extent.height *
                static_cast<float>(source.height);
        };
        const std::uint32_t left = static_cast<std::uint32_t>((std::clamp)(
            std::floor(map_x(crop.x)), 0.0F, static_cast<float>(source.width)));
        const std::uint32_t top = static_cast<std::uint32_t>((std::clamp)(
            std::floor(map_y(crop.y)), 0.0F, static_cast<float>(source.height)));
        const std::uint32_t right = static_cast<std::uint32_t>((std::clamp)(
            std::ceil(map_x(crop.x + crop.width)), 0.0F, static_cast<float>(source.width)));
        const std::uint32_t bottom = static_cast<std::uint32_t>((std::clamp)(
            std::ceil(map_y(crop.y + crop.height)), 0.0F, static_cast<float>(source.height)));
        if (right <= left || bottom <= top) return {};
        const std::uint32_t width = right - left;
        const std::uint32_t height = bottom - top;
        if (width > (std::numeric_limits<std::uint32_t>::max)() / 4U) return {};
        const std::uint32_t stride = width * 4U;
        if (height > maximum_bytes / stride) return {};
        std::vector<std::byte> pixels(static_cast<std::size_t>(stride) * height);
        for (std::uint32_t y{}; y < height; ++y) {
            const std::size_t source_offset = static_cast<std::size_t>(top + y) *
                source.stride + static_cast<std::size_t>(left) * 4U;
            const std::size_t destination_offset = static_cast<std::size_t>(y) * stride;
            std::ranges::copy_n(
                source.pixels.begin() + static_cast<std::ptrdiff_t>(source_offset),
                stride,
                pixels.begin() + static_cast<std::ptrdiff_t>(destination_offset));
        }
        return make_background_frame(pixels, width, height, stride, maximum_bytes);
    } catch (...) {
        return {};
    }
}

std::shared_ptr<const background_frame> blur_background_frame(
    const background_frame& source,
    const std::uint32_t radius,
    const std::size_t maximum_bytes) noexcept {
    try {
        if (!valid_dimensions(source.width, source.height, source.stride,
                source.pixels.size(), maximum_bytes)) return {};
        if (radius == 0U) return std::make_shared<const background_frame>(source);
        const std::uint32_t bounded_radius = (std::min)(radius, 64U);
        std::vector<std::byte> horizontal(source.pixels.size());
        std::vector<std::byte> output(source.pixels.size());
        for (std::uint32_t y{}; y < source.height; ++y) {
            for (std::uint32_t channel{}; channel < 4U; ++channel) {
                std::uint64_t sum{};
                const std::uint32_t initial_right = (std::min)(bounded_radius, source.width - 1U);
                for (std::uint32_t x{}; x <= initial_right; ++x)
                    sum += std::to_integer<std::uint8_t>(source.pixels[
                        static_cast<std::size_t>(y) * source.stride +
                        static_cast<std::size_t>(x) * 4U + channel]);
                for (std::uint32_t x{}; x < source.width; ++x) {
                    const std::uint32_t left = x > bounded_radius ? x - bounded_radius : 0U;
                    const std::uint32_t right = (std::min)(
                        source.width - 1U, x + bounded_radius);
                    horizontal[static_cast<std::size_t>(y) * source.stride +
                        static_cast<std::size_t>(x) * 4U + channel] =
                        static_cast<std::byte>(sum / (right - left + 1U));
                    if (x >= bounded_radius)
                        sum -= std::to_integer<std::uint8_t>(source.pixels[
                            static_cast<std::size_t>(y) * source.stride +
                            static_cast<std::size_t>(x - bounded_radius) * 4U + channel]);
                    if (x + bounded_radius + 1U < source.width)
                        sum += std::to_integer<std::uint8_t>(source.pixels[
                            static_cast<std::size_t>(y) * source.stride +
                            static_cast<std::size_t>(x + bounded_radius + 1U) * 4U + channel]);
                }
            }
        }
        for (std::uint32_t x{}; x < source.width; ++x) {
            for (std::uint32_t channel{}; channel < 4U; ++channel) {
                std::uint64_t sum{};
                const std::uint32_t initial_bottom = (std::min)(bounded_radius, source.height - 1U);
                for (std::uint32_t y{}; y <= initial_bottom; ++y)
                    sum += std::to_integer<std::uint8_t>(horizontal[
                        static_cast<std::size_t>(y) * source.stride +
                        static_cast<std::size_t>(x) * 4U + channel]);
                for (std::uint32_t y{}; y < source.height; ++y) {
                    const std::uint32_t top = y > bounded_radius ? y - bounded_radius : 0U;
                    const std::uint32_t bottom = (std::min)(
                        source.height - 1U, y + bounded_radius);
                    output[static_cast<std::size_t>(y) * source.stride +
                        static_cast<std::size_t>(x) * 4U + channel] =
                        static_cast<std::byte>(sum / (bottom - top + 1U));
                    if (y >= bounded_radius)
                        sum -= std::to_integer<std::uint8_t>(horizontal[
                            static_cast<std::size_t>(y - bounded_radius) * source.stride +
                            static_cast<std::size_t>(x) * 4U + channel]);
                    if (y + bounded_radius + 1U < source.height)
                        sum += std::to_integer<std::uint8_t>(horizontal[
                            static_cast<std::size_t>(y + bounded_radius + 1U) * source.stride +
                            static_cast<std::size_t>(x) * 4U + channel]);
                }
            }
        }
        return make_background_frame(
            output, source.width, source.height, source.stride, maximum_bytes);
    } catch (...) {
        return {};
    }
}

background_frame_cache::background_frame_cache(const std::size_t maximum_bytes)
    : maximum_bytes_(maximum_bytes) {
    if (maximum_bytes == 0U) throw std::invalid_argument("background cache must be bounded");
}

bool background_frame_cache::update(
    const identity& key,
    std::shared_ptr<const background_frame> frame,
    const bool confirmed_clean) noexcept {
    try {
        if (!frame || frame->pixels.empty() || frame->pixels.size() > maximum_bytes_) return false;
        entry& value = entries_[key];
        value.latest = std::move(frame);
        if (confirmed_clean) value.clean = value.latest;
        value.access = ++access_;
        trim(key);
        return value.latest != nullptr;
    } catch (...) {
        return false;
    }
}

std::shared_ptr<const background_frame> background_frame_cache::snapshot(
    const identity& key,
    const bool require_clean) noexcept {
    const auto found = entries_.find(key);
    if (found == entries_.end()) return {};
    found->second.access = ++access_;
    return require_clean ? found->second.clean : found->second.latest;
}

std::size_t background_frame_cache::retained_bytes() const noexcept {
    std::set<const background_frame*> unique;
    std::size_t total{};
    for (const auto& [_, value] : entries_) {
        for (const auto& frame : {value.latest, value.clean}) {
            if (frame && unique.insert(frame.get()).second) total += frame->pixels.size();
        }
    }
    return total;
}

void background_frame_cache::erase(const identity& key) noexcept {
    entries_.erase(key);
}

void background_frame_cache::clear() noexcept {
    entries_.clear();
    access_ = 0U;
}

void background_frame_cache::trim(const identity& protected_key) noexcept {
    while (retained_bytes() > maximum_bytes_) {
        auto oldest = entries_.end();
        for (auto iterator = entries_.begin(); iterator != entries_.end(); ++iterator) {
            if (iterator->first == protected_key) continue;
            if (oldest == entries_.end() || iterator->second.access < oldest->second.access)
                oldest = iterator;
        }
        if (oldest != entries_.end()) {
            entries_.erase(oldest);
            continue;
        }
        entry& protected_entry = entries_.at(protected_key);
        if (protected_entry.clean && protected_entry.clean != protected_entry.latest) {
            protected_entry.clean.reset();
            continue;
        }
        break;
    }
}

std::shared_ptr<const background_frame> background_blur_cache::get(
    const std::shared_ptr<const background_frame>& source,
    const std::uint32_t radius,
    const std::size_t maximum_bytes,
    const rect_f extent,
    const rect_f crop) noexcept {
    if (!source || maximum_bytes == 0U || extent.width <= 0 || extent.height <= 0 ||
        crop.width <= 0 || crop.height <= 0) return {};
    const std::array coordinates{extent.x, extent.y, extent.width, extent.height,
        crop.x, crop.y, crop.width, crop.height};
    if (!std::ranges::all_of(coordinates, [](float value) { return std::isfinite(value); })) return {};
    const auto key = std::tuple{source.get(), radius, coordinates};
    {
        std::scoped_lock lock(gate_);
        std::erase_if(entries_, [](const auto& item) { return item.second.source.expired(); });
        const auto found = entries_.find(key);
        if (found != entries_.end() && found->second.source.lock() == source) {
            if (found->second.blurred->pixels.size() > maximum_bytes) return {};
            found->second.access = ++access_;
            return found->second.blurred;
        }
    }
    const auto cropped = crop == extent ? source : crop_background_frame(*source, crop, extent, maximum_bytes);
    if (!cropped || cropped->pixels.size() > maximum_bytes) return {};
    const auto blurred = radius == 0U ? cropped : blur_background_frame(*cropped, radius, maximum_bytes);
    if (!blurred) return {};
    {
        std::scoped_lock lock(gate_);
        entries_.insert_or_assign(key, entry{source, blurred, ++access_});
        std::size_t retained{};
        for (const auto& [_, item] : entries_) retained += item.blurred->pixels.size();
        while (retained > maximum_bytes) {
            const auto oldest = std::min_element(entries_.begin(), entries_.end(),
                [](const auto& a, const auto& b) { return a.second.access < b.second.access; });
            retained -= oldest->second.blurred->pixels.size();
            entries_.erase(oldest);
        }
    }
    return blurred;
}

void background_blur_cache::clear() noexcept {
    std::scoped_lock lock(gate_);
    entries_.clear();
    access_ = 0U;
}

} // namespace infini::overlay
