#include "infini_model_runtime.h"
#include "runtime_common.hpp"

#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <vector>

#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <Windows.h>

#if defined(_MSC_VER)
#pragma warning(push, 0)
#endif
#include <ggml-backend.h>
#include <llama.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#endif

namespace {

using infini_model_runtime::decoding_threads;
using infini_model_runtime::write_error;

constexpr size_t kMaximumPromptBytes = 64 * 1024;
constexpr uint32_t kContextTokens = 4096;
// The model card's repetition penalty. Sampling is otherwise greedy: the same caption must
// translate to the same text every time it appears, or the overlay flickers between wordings.
constexpr float kRepetitionPenalty = 1.05F;
constexpr int32_t kRepetitionWindow = 64;

void ignore_log(ggml_log_level, const char*, void*) {}

// The backends are separate libraries beside this one: the CPU backend built for each x64 level,
// and the GPU backend that loads only where its driver is present.
void load_backends_once() {
    static std::once_flag once;
    std::call_once(once, [] {
        llama_log_set(ignore_log, nullptr);
        HMODULE module = nullptr;
        std::wstring path(MAX_PATH, L'\0');
        if (GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&load_backends_once),
                &module)) {
            DWORD length = 0;
            while ((length = GetModuleFileNameW(module, path.data(), static_cast<DWORD>(path.size()))) ==
                   path.size()) {
                path.resize(path.size() * 2);
            }
            path.resize(length);
        } else {
            path.clear();
        }
        const size_t separator = path.find_last_of(L"\\/");
        std::string directory;
        if (separator != std::wstring::npos) {
            const int bytes = WideCharToMultiByte(
                CP_UTF8, 0, path.data(), static_cast<int>(separator), nullptr, 0, nullptr, nullptr);
            directory.resize(static_cast<size_t>(bytes));
            WideCharToMultiByte(CP_UTF8, 0, path.data(), static_cast<int>(separator),
                directory.data(), bytes, nullptr, nullptr);
        }
        ggml_backend_load_all_from_path(directory.empty() ? nullptr : directory.c_str());
    });
}

struct llama_runtime {
    llama_model* model = nullptr;
    llama_context* context = nullptr;
    llama_sampler* sampler = nullptr;
    bool gpu = false;

    ~llama_runtime() {
        if (sampler != nullptr) llama_sampler_free(sampler);
        if (context != nullptr) llama_free(context);
        if (model != nullptr) llama_model_free(model);
    }
};

bool has_gpu_device() {
    for (size_t index = 0; index < ggml_backend_dev_count(); ++index) {
        const auto type = ggml_backend_dev_type(ggml_backend_dev_get(index));
        if (type == GGML_BACKEND_DEVICE_TYPE_GPU || type == GGML_BACKEND_DEVICE_TYPE_IGPU) {
            return true;
        }
    }
    return false;
}

bool open_model(llama_runtime& runtime, const char* path, int32_t gpu_layers) {
    llama_model_params model_params = llama_model_default_params();
    model_params.n_gpu_layers = gpu_layers;
    runtime.model = llama_model_load_from_file(path, model_params);
    if (runtime.model == nullptr) {
        return false;
    }
    llama_context_params context_params = llama_context_default_params();
    context_params.n_ctx = kContextTokens;
    context_params.n_batch = kContextTokens;
    context_params.n_seq_max = 1;
    const auto threads = static_cast<int32_t>(decoding_threads());
    context_params.n_threads = threads;
    context_params.n_threads_batch = threads;
    context_params.no_perf = true;
    runtime.context = llama_init_from_model(runtime.model, context_params);
    if (runtime.context == nullptr) {
        llama_model_free(runtime.model);
        runtime.model = nullptr;
        return false;
    }
    runtime.gpu = gpu_layers != 0 && has_gpu_device();
    return true;
}

}  // namespace

uint32_t INFINI_MODEL_CALL infini_model_runtime_abi_version(void) {
    return 2;
}

int32_t INFINI_MODEL_CALL infini_llama_runtime_create(
    const char* model_path_utf8,
    int32_t gpu_layers,
    void** runtime,
    int32_t* uses_gpu,
    char* error_utf8,
    size_t error_capacity) {
    if (runtime != nullptr) {
        *runtime = nullptr;
    }
    if (uses_gpu != nullptr) {
        *uses_gpu = 0;
    }
    if (model_path_utf8 == nullptr || model_path_utf8[0] == '\0' || runtime == nullptr ||
        uses_gpu == nullptr) {
        write_error(error_utf8, error_capacity, "invalid runtime paths");
        return INFINI_MODEL_INVALID_ARGUMENT;
    }
    try {
        load_backends_once();
        auto created = std::make_unique<llama_runtime>();
        // A GPU without room for the whole model fails the load; the CPU always has a way.
        if (!open_model(*created, model_path_utf8, gpu_layers) &&
            (gpu_layers == 0 || !open_model(*created, model_path_utf8, 0))) {
            write_error(error_utf8, error_capacity, "local model could not be loaded");
            return INFINI_MODEL_LOAD_FAILED;
        }
        const llama_vocab* vocab = llama_model_get_vocab(created->model);
        llama_sampler_chain_params chain_params = llama_sampler_chain_default_params();
        chain_params.no_perf = true;
        created->sampler = llama_sampler_chain_init(chain_params);
        llama_sampler_chain_add(created->sampler, llama_sampler_init_penalties(
            llama_vocab_n_tokens(vocab), kRepetitionWindow, kRepetitionPenalty, 0.0F, 0.0F));
        llama_sampler_chain_add(created->sampler, llama_sampler_init_greedy());
        *uses_gpu = created->gpu ? 1 : 0;
        *runtime = created.release();
        return INFINI_MODEL_OK;
    } catch (const std::bad_alloc&) {
        write_error(error_utf8, error_capacity, "local model memory limit exceeded");
        return INFINI_MODEL_OUT_OF_MEMORY;
    } catch (const std::exception&) {
        write_error(error_utf8, error_capacity, "local model could not be loaded");
        return INFINI_MODEL_LOAD_FAILED;
    }
}

int32_t INFINI_MODEL_CALL infini_llama_runtime_generate(
    void* runtime,
    const char* prompt_utf8,
    size_t maximum_output_tokens,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity) {
    if (output_bytes != nullptr) {
        *output_bytes = 0;
    }
    if (runtime == nullptr || prompt_utf8 == nullptr || prompt_utf8[0] == '\0' ||
        maximum_output_tokens == 0 || output_utf8 == nullptr || output_capacity == 0 ||
        output_bytes == nullptr || std::strlen(prompt_utf8) > kMaximumPromptBytes) {
        write_error(error_utf8, error_capacity, "invalid translation request");
        return INFINI_MODEL_INVALID_ARGUMENT;
    }
    try {
        auto* state = static_cast<llama_runtime*>(runtime);
        const llama_vocab* vocab = llama_model_get_vocab(state->model);
        const auto prompt_length = static_cast<int32_t>(std::strlen(prompt_utf8));
        const int32_t needed = -llama_tokenize(vocab, prompt_utf8, prompt_length, nullptr, 0, false, true);
        if (needed <= 0 || static_cast<size_t>(needed) + maximum_output_tokens >
                llama_n_ctx(state->context)) {
            write_error(error_utf8, error_capacity, "translation request is too long");
            return INFINI_MODEL_INVALID_ARGUMENT;
        }
        std::vector<llama_token> tokens(static_cast<size_t>(needed));
        if (llama_tokenize(vocab, prompt_utf8, prompt_length, tokens.data(), needed, false, true) != needed) {
            write_error(error_utf8, error_capacity, "source tokenization failed");
            return INFINI_MODEL_TRANSLATION_FAILED;
        }

        llama_memory_clear(llama_get_memory(state->context), true);
        llama_sampler_reset(state->sampler);
        if (llama_decode(state->context, llama_batch_get_one(tokens.data(), needed)) != 0) {
            write_error(error_utf8, error_capacity, "local model translation failed");
            return INFINI_MODEL_TRANSLATION_FAILED;
        }
        std::string generated;
        char piece[256];
        for (size_t produced = 0; produced < maximum_output_tokens; ++produced) {
            llama_token token = llama_sampler_sample(state->sampler, state->context, -1);
            if (llama_vocab_is_eog(vocab, token)) {
                break;
            }
            const int32_t length = llama_token_to_piece(vocab, token, piece, sizeof(piece), 0, false);
            if (length < 0) {
                write_error(error_utf8, error_capacity, "result detokenization failed");
                return INFINI_MODEL_TRANSLATION_FAILED;
            }
            generated.append(piece, static_cast<size_t>(length));
            if (llama_decode(state->context, llama_batch_get_one(&token, 1)) != 0) {
                write_error(error_utf8, error_capacity, "local model translation failed");
                return INFINI_MODEL_TRANSLATION_FAILED;
            }
        }
        if (generated.size() + 1 > output_capacity) {
            write_error(error_utf8, error_capacity, "translation output buffer is too small");
            return INFINI_MODEL_OUTPUT_TOO_LARGE;
        }
        std::memcpy(output_utf8, generated.data(), generated.size());
        output_utf8[generated.size()] = '\0';
        *output_bytes = generated.size();
        return INFINI_MODEL_OK;
    } catch (const std::bad_alloc&) {
        write_error(error_utf8, error_capacity, "local model memory limit exceeded");
        return INFINI_MODEL_OUT_OF_MEMORY;
    } catch (const std::exception&) {
        write_error(error_utf8, error_capacity, "local model translation failed");
        return INFINI_MODEL_TRANSLATION_FAILED;
    }
}

const char* INFINI_MODEL_CALL infini_llama_runtime_chat_template(void* runtime) {
    return runtime == nullptr
        ? nullptr
        : llama_model_chat_template(static_cast<llama_runtime*>(runtime)->model, nullptr);
}

void INFINI_MODEL_CALL infini_llama_runtime_destroy(void* runtime) {
    delete static_cast<llama_runtime*>(runtime);
}
