#pragma once

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <string_view>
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

// Where generated UTF-8 stands: how many continuation bytes the current character still needs and
// the range the next one must fall in (no overlong forms, no surrogates, nothing past U+10FFFF, as
// a strict decoder requires).
struct utf8_state {
    uint8_t needed = 0;
    uint8_t low = 0x80;
    uint8_t high = 0xBF;

    // Appends bytes; false, leaving the state as it was, when they do not continue UTF-8 from here.
    bool feed(std::string_view bytes) noexcept {
        utf8_state next = *this;
        for (const unsigned char byte : bytes) {
            if (next.needed > 0) {
                if (byte < next.low || byte > next.high) {
                    return false;
                }
                --next.needed;
                next.low = 0x80;
                next.high = 0xBF;
            } else if (byte >= 0xC2 && byte <= 0xDF) {
                next.needed = 1;
            } else if (byte >= 0xE0 && byte <= 0xEF) {
                next.needed = 2;
                next.low = byte == 0xE0 ? 0xA0 : 0x80;
                next.high = byte == 0xED ? 0x9F : 0xBF;
            } else if (byte >= 0xF0 && byte <= 0xF4) {
                next.needed = 3;
                next.low = byte == 0xF0 ? 0x90 : 0x80;
                next.high = byte == 0xF4 ? 0x8F : 0xBF;
            } else if (byte >= 0x80) {
                return false;
            }
        }
        *this = next;
        return true;
    }
};

inline void write_error(char* destination, size_t capacity, const char* message) noexcept {
    if (destination == nullptr || capacity == 0) {
        return;
    }
    const size_t length = std::min(std::strlen(message), capacity - 1);
    std::memcpy(destination, message, length);
    destination[length] = '\0';
}

}  // namespace infini_model_runtime
