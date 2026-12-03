#include "overlay_dump.h"

#include <infini/ocr/cloud_crop_encoder.hpp>
#include <infini/overlay/overlay_compositor.hpp>

#include <windows.h>

#include <algorithm>
#include <charconv>
#include <cmath>
#include <cstdio>
#include <fstream>
#include <optional>
#include <string_view>
#include <system_error>
#include <utility>

namespace infini::runtime
{
namespace
{
constexpr std::string_view file_prefix = "overlay-";

[[nodiscard]] std::string utf8(const std::u16string& text)
{
    if (text.empty()) return {};
    const auto* wide = reinterpret_cast<const wchar_t*>(text.data());
    const int length = static_cast<int>(text.size());
    const int size = WideCharToMultiByte(CP_UTF8, 0, wide, length, nullptr, 0, nullptr, nullptr);
    if (size <= 0) return {};
    std::string result(static_cast<std::size_t>(size), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide, length, result.data(), size, nullptr, nullptr);
    return result;
}

void append_string(std::string& out, const std::string_view value)
{
    out.push_back('"');
    for (const char character : value)
    {
        switch (character)
        {
        case '"': out += "\\\""; break;
        case '\\': out += "\\\\"; break;
        case '\n': out += "\\n"; break;
        case '\r': out += "\\r"; break;
        case '\t': out += "\\t"; break;
        default:
            if (static_cast<unsigned char>(character) < 0x20U)
            {
                char escaped[8]{};
                std::snprintf(escaped, sizeof escaped, "\\u%04x",
                    static_cast<unsigned>(static_cast<unsigned char>(character)));
                out += escaped;
            }
            else out.push_back(character);
        }
    }
    out.push_back('"');
}

void append_number(std::string& out, const double value)
{
    if (!std::isfinite(value))
    {
        out += "null";
        return;
    }
    char digits[32]{};
    const auto written = std::to_chars(digits, digits + sizeof digits, value);
    out.append(digits, written.ptr);
}

void append_rect(std::string& out, const overlay::rect_f& value)
{
    out += "{\"x\":";
    append_number(out, value.x);
    out += ",\"y\":";
    append_number(out, value.y);
    out += ",\"width\":";
    append_number(out, value.width);
    out += ",\"height\":";
    append_number(out, value.height);
    out.push_back('}');
}

[[nodiscard]] std::string hex(const overlay::identity& value)
{
    constexpr char digits[] = "0123456789abcdef";
    std::string result;
    result.reserve(value.size() * 2U);
    for (const std::byte part : value)
    {
        const auto bits = std::to_integer<unsigned>(part);
        result.push_back(digits[bits >> 4U]);
        result.push_back(digits[bits & 0x0FU]);
    }
    return result;
}

[[nodiscard]] const char* mode_name(const overlay::background_mode mode) noexcept
{
    switch (mode)
    {
    case overlay::background_mode::replacement: return "replacement";
    case overlay::background_mode::translucent: return "translucent";
    case overlay::background_mode::offset: return "offset";
    case overlay::background_mode::floating_panel: return "floatingPanel";
    case overlay::background_mode::opaque: return "opaque";
    case overlay::background_mode::temporal_cache: return "temporalCache";
    case overlay::background_mode::automatic_contrast: return "automaticContrast";
    case overlay::background_mode::no_cover: return "noCover";
    case overlay::background_mode::restore: return "restore";
    }
    return "unknown";
}

[[nodiscard]] const char* source_name(const overlay::restore_source source) noexcept
{
    switch (source)
    {
    case overlay::restore_source::untouched: return "untouched";
    case overlay::restore_source::inpainted: return "inpainted";
    case overlay::restore_source::clean_frame: return "cleanFrame";
    case overlay::restore_source::translucent: return "translucent";
    }
    return "unknown";
}

[[nodiscard]] bool blank(const std::u16string& text) noexcept
{
    return text.find_first_not_of(u" \t\r\n") == std::u16string::npos;
}

// Restore reports one box per distinct line rectangle, in the order the region's lines list them.
[[nodiscard]] const overlay::restored_box* report_for(
    const overlay::region& region,
    const overlay::slot_line& line,
    const std::vector<overlay::restored_box>& reports)
{
    std::vector<overlay::rect_f> unique;
    for (const overlay::slot& item : region.ordered_slots)
        for (const overlay::slot_line& candidate : item.lines)
            if (!blank(candidate.text) && candidate.bounds.width > 0.0F &&
                candidate.bounds.height > 0.0F &&
                std::ranges::find(unique, candidate.bounds) == unique.end())
                unique.push_back(candidate.bounds);
    const auto found = std::ranges::find(unique, line.bounds);
    if (found == unique.end()) return nullptr;
    const auto index = static_cast<std::size_t>(found - unique.begin());
    return index < reports.size() ? &reports[index] : nullptr;
}

[[nodiscard]] std::optional<std::uint64_t> sequence_of(const std::filesystem::path& file)
{
    const std::string name = file.filename().string();
    if (!name.starts_with(file_prefix)) return std::nullopt;
    std::uint64_t value{};
    const char* const first = name.data() + file_prefix.size();
    const char* const last = name.data() + name.size();
    const auto parsed = std::from_chars(first, last, value);
    if (parsed.ec != std::errc{} || parsed.ptr == first) return std::nullopt;
    return value;
}

[[nodiscard]] bool write_bytes(const std::filesystem::path& path, const void* data, const std::size_t size)
{
    std::ofstream file(path, std::ios::binary | std::ios::trunc);
    file.write(static_cast<const char*>(data), static_cast<std::streamsize>(size));
    return static_cast<bool>(file);
}
} // namespace

OverlayDump* OverlayDump::active() noexcept
{
#ifdef NDEBUG
    return nullptr;
#else
    static OverlayDump* const instance = []() -> OverlayDump*
    {
        try
        {
            constexpr DWORD capacity = 4096U;
            std::wstring value(capacity, L'\0');
            const DWORD length = GetEnvironmentVariableW(
                L"INFINITRANSEON_OVERLAY_DUMP_DIR", value.data(), capacity);
            if (length == 0U || length >= capacity) return nullptr;
            value.resize(length);
            std::filesystem::path directory(value);
            std::filesystem::create_directories(directory);
            static OverlayDump dump{std::move(directory)};
            const std::wstring message = L"InfiniTranseon overlay: dumping composed overlay frames to " +
                dump.directory_.wstring() + L" (keeps the last 32)\n";
            OutputDebugStringW(message.c_str());
            return &dump;
        }
        catch (...)
        {
            OutputDebugStringA("InfiniTranseon overlay: INFINITRANSEON_OVERLAY_DUMP_DIR is set but unusable; not dumping\n");
            return nullptr;
        }
    }();
    return instance;
#endif
}

OverlayDump::OverlayDump(std::filesystem::path directory)
    : directory_(std::move(directory))
{
    // Continue numbering after an earlier run so pruning by sequence keeps the newest files.
    std::error_code error;
    for (const auto& entry : std::filesystem::directory_iterator(directory_, error))
        if (const auto sequence = sequence_of(entry.path()))
            next_sequence_ = (std::max)(next_sequence_, *sequence + 1U);
}

void OverlayDump::write(
    const overlay::desired_state& state,
    const float dpi_scale,
    const overlay::background_frame& frame,
    const restore_reports& reports,
    const source_lines& sources) noexcept
{
    try
    {
        std::scoped_lock lock(gate_);
        const auto composed = overlay::compose_over_frame(state, dpi_scale, frame);
        if (!composed)
        {
            OutputDebugStringA("InfiniTranseon overlay: dump skipped, composing the frame failed\n");
            return;
        }
        const ocr::bgra_image image{composed->width, composed->height, composed->stride, composed->pixels};
        const ocr::cloud_crop_encode_result encoded = ocr::encode_png(image, 256U * 1024U * 1024U);
        const ocr::cloud_crop_encode_result original = ocr::encode_png(
            ocr::bgra_image{frame.width, frame.height, frame.stride, frame.pixels}, 256U * 1024U * 1024U);
        if (encoded.status != ocr::cloud_crop_encode_status::succeeded ||
            original.status != ocr::cloud_crop_encode_status::succeeded)
        {
            OutputDebugStringA("InfiniTranseon overlay: dump skipped, PNG encoding failed\n");
            return;
        }

        char sequence_text[24]{};
        std::snprintf(sequence_text, sizeof sequence_text, "%08llu",
            static_cast<unsigned long long>(next_sequence_));
        const std::string stem = std::string(file_prefix) + sequence_text + "-" + hex(state.target_instance);

        std::string json = "{\"sequence\":";
        json += std::to_string(next_sequence_);
        json += ",\"revision\":";
        json += std::to_string(state.revision);
        json += ",\"targetInstance\":";
        append_string(json, hex(state.target_instance));
        json += ",\"dpiScale\":";
        append_number(json, dpi_scale);
        json += ",\"frame\":{\"width\":" + std::to_string(frame.width) +
            ",\"height\":" + std::to_string(frame.height) + "},\"regions\":[";
        bool first_region = true;
        for (const overlay::region& region : state.regions)
        {
            if (!first_region) json.push_back(',');
            first_region = false;
            json += "{\"id\":";
            append_string(json, hex(region.id));
            json += ",\"bounds\":";
            append_rect(json, region.bounds);
            json += ",\"backgroundExtent\":";
            if (region.background_extent) append_rect(json, *region.background_extent);
            else json += "null";
            json += ",\"backgroundPixels\":";
            if (region.background_pixels)
                json += "{\"width\":" + std::to_string(region.background_pixels->width) +
                    ",\"height\":" + std::to_string(region.background_pixels->height) + "}";
            else json += "null";
            json += ",\"background\":";
            append_string(json, mode_name(region.style.background));
            json += ",\"sourceLines\":[";
            if (const auto found = sources.find(region.id); found != sources.end())
                for (std::size_t index{}; index < found->second.size(); ++index)
                {
                    if (index > 0U) json.push_back(',');
                    append_string(json, utf8(found->second[index]));
                }
            json += "],\"lines\":[";
            const auto region_reports = reports.find(region.id);
            bool first_line = true;
            for (const overlay::slot& item : region.ordered_slots)
                for (const overlay::slot_line& line : item.lines)
                {
                    if (!first_line) json.push_back(',');
                    first_line = false;
                    json += "{\"slot\":";
                    append_string(json, hex(item.id));
                    json += ",\"text\":";
                    append_string(json, utf8(line.text));
                    json += ",\"bounds\":";
                    append_rect(json, line.bounds);
                    json += ",\"sourceLineCount\":" + std::to_string(line.source_line_count);
                    json += ",\"color\":";
                    if (line.source_color)
                    {
                        json += "[";
                        append_number(json, line.source_color->red);
                        json.push_back(',');
                        append_number(json, line.source_color->green);
                        json.push_back(',');
                        append_number(json, line.source_color->blue);
                        json += "]";
                    }
                    else json += "null";
                    const overlay::restored_box* report = region_reports == reports.end()
                        ? nullptr : report_for(region, line, region_reports->second);
                    json += ",\"backgroundSource\":";
                    if (report) append_string(json, source_name(report->source));
                    else json += "null";
                    json += ",\"confidence\":";
                    if (report) append_number(json, report->confidence);
                    else json += "null";
                    json += ",\"fallbackReason\":";
                    if (report && report->fallback_reason) append_string(json, report->fallback_reason);
                    else json += "null";
                    const overlay::glyph_metrics& glyphs = line.source_glyphs;
                    json += ",\"glyphs\":{\"em\":";
                    append_number(json, glyphs.em);
                    json += ",\"stroke\":";
                    append_number(json, glyphs.stroke);
                    json += ",\"modulation\":";
                    append_number(json, glyphs.modulation);
                    json += glyphs.serif ? ",\"serif\":true" : ",\"serif\":false";
                    json += glyphs.bold ? ",\"bold\":true}" : ",\"bold\":false}";
                    json.push_back('}');
                }
            json += "]}";
        }
        json += "]}\n";

        if (!write_bytes(directory_ / (stem + ".png"), encoded.bytes.data(), encoded.bytes.size()) ||
            !write_bytes(directory_ / (stem + "-frame.png"), original.bytes.data(), original.bytes.size()) ||
            !write_bytes(directory_ / (stem + ".json"), json.data(), json.size()))
            OutputDebugStringA("InfiniTranseon overlay: writing an overlay dump failed\n");
        ++next_sequence_;
        prune();
    }
    catch (...)
    {
        OutputDebugStringA("InfiniTranseon overlay: dump skipped after an exception\n");
    }
}

void OverlayDump::prune() noexcept
{
    try
    {
        std::vector<std::pair<std::uint64_t, std::filesystem::path>> files;
        std::error_code error;
        for (const auto& entry : std::filesystem::directory_iterator(directory_, error))
            if (const auto sequence = sequence_of(entry.path()))
                files.emplace_back(*sequence, entry.path());
        std::vector<std::uint64_t> sequences;
        for (const auto& file : files) sequences.push_back(file.first);
        std::ranges::sort(sequences);
        const auto unique = std::ranges::unique(sequences);
        sequences.erase(unique.begin(), unique.end());
        if (sequences.size() <= retained_dumps) return;
        const std::uint64_t oldest_kept = sequences[sequences.size() - retained_dumps];
        for (const auto& [sequence, path] : files)
            if (sequence < oldest_kept) std::filesystem::remove(path, error);
    }
    catch (...)
    {
        OutputDebugStringA("InfiniTranseon overlay: pruning old overlay dumps failed\n");
    }
}
} // namespace infini::runtime
