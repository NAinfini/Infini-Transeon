#pragma once

#include <infini/overlay/background_restore.hpp>
#include <infini/overlay/overlay_types.hpp>

#include <cstdint>
#include <filesystem>
#include <map>
#include <mutex>
#include <string>
#include <vector>

namespace infini::runtime
{
// Test tooling: the overlay window is excluded from screen capture, so automated tests cannot see
// the translation. When INFINITRANSEON_OVERLAY_DUMP_DIR names a folder (Debug builds only), every
// applied overlay update writes the captured game frame with the overlay composed on top by the
// compositor's own drawing code, plus a JSON sidecar describing what was drawn.
class OverlayDump final
{
public:
    // Dumps kept in the folder; older ones are deleted. 32 covers a test scene sequence while a
    // forgotten variable stays near 32 frames (about 100 MB at 1080p, 400 MB at 4K).
    static constexpr std::size_t retained_dumps = 32U;

    // The process-wide dump, or null when the variable is unset or this is a Release build.
    [[nodiscard]] static OverlayDump* active() noexcept;

    using restore_reports = std::map<overlay::identity, std::vector<overlay::restored_box>>;
    using source_lines = std::map<overlay::identity, std::vector<std::u16string>>;

    // frame: the captured target in BGRA, in the same pixel space as the state's coordinates.
    void write(
        const overlay::desired_state& state,
        float dpi_scale,
        const overlay::background_frame& frame,
        const restore_reports& reports,
        const source_lines& sources) noexcept;

private:
    explicit OverlayDump(std::filesystem::path directory);
    void prune() noexcept;

    std::filesystem::path directory_;
    std::mutex gate_;
    std::uint64_t next_sequence_{1U};
};
} // namespace infini::runtime
