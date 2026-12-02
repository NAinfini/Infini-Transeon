#include "infini_model_runtime.h"

#include <array>
int main() {
    if (infini_model_runtime_abi_version() != 2) {
        return 1;
    }

    std::array<char, 128> error{};
    int32_t uses_gpu = 1;
    void* runtime = reinterpret_cast<void*>(1);
    if (infini_llama_runtime_create(nullptr, -1, &runtime, &uses_gpu, error.data(), error.size()) !=
            INFINI_MODEL_INVALID_ARGUMENT ||
        runtime != nullptr || uses_gpu != 0 || error[0] == '\0' ||
        infini_llama_runtime_chat_template(nullptr) != nullptr) {
        return 4;
    }
    infini_llama_runtime_destroy(nullptr);
    return 0;
}
