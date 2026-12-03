#include "infini_model_runtime.h"
#include "../src/runtime_common.hpp"

#include <array>
#include <cstring>
int main() {
    if (infini_model_runtime_abi_version() != 5) {
        return 1;
    }

    std::array<char, 128> error{};
    int32_t uses_gpu = 1;
    void* runtime = reinterpret_cast<void*>(1);
    if (infini_llama_runtime_create(nullptr, nullptr, -1, 1, &runtime, &uses_gpu, error.data(), error.size()) !=
            INFINI_MODEL_INVALID_ARGUMENT ||
        runtime != nullptr || uses_gpu != 0 || error[0] == '\0' ||
        infini_llama_runtime_chat_template(nullptr) != nullptr) {
        return 4;
    }

    // An empty projector path is a caller error, not a text model.
    error.fill('\0');
    if (infini_llama_runtime_create("model.gguf", "", -1, 1, &runtime, &uses_gpu, error.data(), error.size()) !=
            INFINI_MODEL_INVALID_ARGUMENT || runtime != nullptr || error[0] == '\0') {
        return 5;
    }

    // An image request needs a vision runtime and pixels.
    std::array<char, 16> output{};
    size_t output_bytes = 1;
    const uint8_t pixel[3] = {0, 0, 0};
    error.fill('\0');
    if (infini_llama_runtime_generate_with_image(nullptr, "OCR:", 1, 1, pixel, 8, output.data(),
            output.size(), &output_bytes, error.data(), error.size()) != INFINI_MODEL_INVALID_ARGUMENT ||
        output_bytes != 0 || error[0] == '\0') {
        return 6;
    }

    // So does a batch without a runtime.
    output_bytes = 1;
    error.fill('\0');
    if (infini_llama_runtime_generate_batch(nullptr, "a\0b", 2, 8, output.data(), output.size(), &output_bytes,
            error.data(), error.size()) != INFINI_MODEL_INVALID_ARGUMENT || output_bytes != 0 || error[0] == '\0') {
        return 10;
    }

    const char* marker = infini_llama_runtime_media_marker();
    if (marker == nullptr || std::strlen(marker) == 0) {
        return 7;
    }

    // Whatever this machine has, the device choice is described.
    std::array<char, 512> device{};
    uint64_t free_bytes = 1;
    uint64_t total_bytes = 1;
    const int32_t gpu = infini_llama_runtime_device(device.data(), device.size(), &free_bytes, &total_bytes);
    if ((gpu != 0 && gpu != 1) || device[0] == '\0' || (gpu == 0 && (free_bytes != 0 || total_bytes != 0)) ||
        free_bytes > total_bytes) {
        return 8;
    }

    // The DXGI choice names a Vulkan driver exactly when it found an adapter, and never lists the
    // chosen driver among the others.
    std::array<char, 512> adapter{};
    std::array<char, 260> driver{};
    std::array<char, 512> others{};
    const int32_t found = infini_model_runtime_preferred_adapter(
        adapter.data(), adapter.size(), driver.data(), driver.size(), others.data(), others.size());
    if ((found != 0 && found != 1) || (found == 1) != (adapter[0] != '\0') || (found == 1) != (driver[0] != '\0') ||
        (driver[0] != '\0' && std::strstr(others.data(), driver.data()) != nullptr)) {
        return 9;
    }
    // Generation keeps only tokens that continue the text as UTF-8: a character spelled byte by byte
    // across tokens is accepted, and a lone continuation byte (PaddleOCR-VL's answer to an icon), a
    // broken-off character, an overlong form and a surrogate are refused without changing the state.
    infini_model_runtime::utf8_state text;
    if (!text.feed("ok \xE2") || !text.feed("\x86") || text.needed != 1 || !text.feed("\x97") || text.needed != 0 ||
        text.feed("\xA3") || !text.feed("\xE2\x86") || text.feed("x") || text.needed != 1 || !text.feed("\x97") ||
        text.feed("\xC0\x80") || text.feed("\xED\xA0\x80") || text.feed("\xF4\x90\x80\x80") || text.needed != 0) {
        return 11;
    }
    infini_llama_runtime_destroy(nullptr);
    return 0;
}
