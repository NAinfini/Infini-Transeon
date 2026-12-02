#pragma once

#include <algorithm>
#include <cstring>
#include <thread>

namespace infini_model_runtime {

// Runtimes otherwise fall back to a few computation threads whatever the machine offers, so a
// desktop CPU decodes a caption on a sixth of its cores while the rest idle and the pipeline's
// attempt deadline runs out. Half the logical processors leaves the concurrent capture, OCR and
// interface stages the other half; the upper bound reflects that one short sentence stops scaling
// well before that.
[[nodiscard]] inline size_t decoding_threads() noexcept {
    const size_t logical = std::thread::hardware_concurrency();
    if (logical == 0) {
        return 4;
    }
    return std::clamp<size_t>(logical / 2, 2, 16);
}

inline void write_error(char* destination, size_t capacity, const char* message) noexcept {
    if (destination == nullptr || capacity == 0) {
        return;
    }
    const size_t length = std::min(std::strlen(message), capacity - 1);
    std::memcpy(destination, message, length);
    destination[length] = '\0';
}

}  // namespace infini_model_runtime
