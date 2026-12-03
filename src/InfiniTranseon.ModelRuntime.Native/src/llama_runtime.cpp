#include "infini_model_runtime.h"
#include "runtime_common.hpp"

#include <algorithm>
#include <cmath>
#include <cstdio>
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
#include <mtmd-helper.h>
#include <mtmd.h>
#if defined(_MSC_VER)
#pragma warning(pop)
#endif

namespace {

using infini_model_runtime::decoding_threads;
using infini_model_runtime::utf8_state;
using infini_model_runtime::write_error;

constexpr size_t kMaximumPromptBytes = 64 * 1024;
constexpr uint32_t kContextTokens = 4096;
// The longest side of an image the runtime accepts; PaddleOCR-VL itself scales anything larger
// down to about a megapixel, so a bigger image only costs the copy.
constexpr uint32_t kMaximumImageSide = 8192;
constexpr size_t kMebibyte = 1024 * 1024;
// llama.cpp's own bound on the sequences of one context (LLAMA_MAX_SEQ, which it does not export).
constexpr uint32_t kMaximumSequences = 256;

void ignore_log(ggml_log_level, const char*, void*) {}

struct device_choice {
    ggml_backend_dev_t device = nullptr;
    std::string reason;
};

device_choice& chosen_device() {
    static device_choice choice;
    return choice;
}

std::string describe(ggml_backend_dev_t device) {
    size_t free = 0;
    size_t total = 0;
    ggml_backend_dev_memory(device, &free, &total);
    char text[512];
    std::snprintf(text, sizeof(text), "%s (%s, %s, %zu MiB free of %zu MiB)",
        ggml_backend_dev_name(device), ggml_backend_dev_description(device),
        ggml_backend_dev_type(device) == GGML_BACKEND_DEVICE_TYPE_GPU ? "discrete" : "integrated",
        free / kMebibyte, total / kMebibyte);
    return text;
}

// Every runtime in the process loads onto one device, so the OCR model and the translator share
// one GPU context. A machine with an integrated and a discrete GPU shows both to Vulkan, and the
// integrated one shares system memory and is several times slower, so the discrete GPU with the
// most memory wins; an integrated GPU is used only when it is the only one; no GPU means the CPU.
void choose_device() {
    device_choice& choice = chosen_device();
    ggml_backend_dev_t best = nullptr;
    size_t best_total = 0;
    size_t gpus = 0;
    for (const auto wanted : {GGML_BACKEND_DEVICE_TYPE_GPU, GGML_BACKEND_DEVICE_TYPE_IGPU}) {
        for (size_t index = 0; index < ggml_backend_dev_count(); ++index) {
            ggml_backend_dev_t device = ggml_backend_dev_get(index);
            if (ggml_backend_dev_type(device) != wanted) {
                continue;
            }
            ++gpus;
            size_t free = 0;
            size_t total = 0;
            ggml_backend_dev_memory(device, &free, &total);
            if (best == nullptr || (ggml_backend_dev_type(best) == wanted && total > best_total)) {
                best = device;
                best_total = total;
            }
        }
    }
    choice.device = best;
    if (best == nullptr) {
        choice.reason = "CPU: no GPU backend found a usable device (no Vulkan driver, or no GPU)";
        return;
    }
    char reason[160];
    std::snprintf(reason, sizeof(reason), ": the %s GPU with the most memory of %zu GPU%s",
        ggml_backend_dev_type(best) == GGML_BACKEND_DEVICE_TYPE_GPU ? "discrete" : "integrated (no discrete one)",
        gpus, gpus == 1 ? "" : "s");
    choice.reason = reason;
}

// The backends are separate libraries beside this one: the CPU backend built for each x64 level,
// and the GPU backend that loads only where its driver is present.
void load_backends_once() {
    static std::once_flag once;
    std::call_once(once, [] {
        llama_log_set(ignore_log, nullptr);
        mtmd_helper_log_set(ignore_log, nullptr);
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
        choose_device();
    });
}

struct llama_runtime {
    llama_model* model = nullptr;
    llama_context* context = nullptr;
    llama_sampler* sampler = nullptr;
    mtmd_context* vision = nullptr;
    llama_batch_ext* batch = nullptr;
    bool gpu = false;
    // Each token's text, and the tokens whose text is not whole characters: the bytes a model spells
    // a character with when it has no token for it (or, in a byte-level vocabulary, part of one).
    std::vector<std::string> pieces;
    std::vector<llama_token> partial;

    ~llama_runtime() {
        if (batch != nullptr) llama_batch_ext_free(batch);
        if (vision != nullptr) mtmd_free(vision);
        if (sampler != nullptr) llama_sampler_free(sampler);
        if (context != nullptr) llama_free(context);
        if (model != nullptr) llama_model_free(model);
    }
};

bool open_model(llama_runtime& runtime, const char* path, bool gpu, uint32_t sequences) {
    ggml_backend_dev_t devices[2] = {gpu ? chosen_device().device : nullptr, nullptr};
    llama_model_params model_params = llama_model_default_params();
    model_params.n_gpu_layers = gpu ? -1 : 0;
    model_params.devices = devices;
    runtime.model = llama_model_load_from_file(path, model_params);
    if (runtime.model == nullptr) {
        return false;
    }
    llama_context_params context_params = llama_context_default_params();
    context_params.n_ctx = kContextTokens;
    context_params.n_batch = kContextTokens;
    // Several prompts decode side by side as separate sequences of one context; they share its
    // tokens, so a single request still has the whole context.
    context_params.n_seq_max = sequences;
    context_params.kv_unified = sequences > 1;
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
    runtime.gpu = gpu;
    return true;
}

bool open_projector(llama_runtime& runtime, const char* path) {
    mtmd_context_params params = mtmd_context_params_default();
    params.use_gpu = runtime.gpu;
    params.device = runtime.gpu ? chosen_device().device : nullptr;
    params.print_timings = false;
    params.n_threads = static_cast<int>(decoding_threads());
    params.warmup = true;
    runtime.vision = mtmd_init_from_file(path, runtime.model, params);
    return runtime.vision != nullptr && mtmd_support_vision(runtime.vision);
}

bool read_pieces(llama_runtime& runtime) {
    const llama_vocab* vocab = llama_model_get_vocab(runtime.model);
    const int32_t count = llama_vocab_n_tokens(vocab);
    runtime.pieces.resize(static_cast<size_t>(count));
    for (llama_token token = 0; token < count; ++token) {
        std::string& piece = runtime.pieces[static_cast<size_t>(token)];
        piece.resize(16);
        int32_t length = llama_token_to_piece(vocab, token, piece.data(), static_cast<int32_t>(piece.size()), 0, false);
        if (length < 0) {
            piece.resize(static_cast<size_t>(-length));
            length = llama_token_to_piece(vocab, token, piece.data(), static_cast<int32_t>(piece.size()), 0, false);
        }
        if (length < 0) {
            return false;
        }
        piece.resize(static_cast<size_t>(length));
        utf8_state text;
        if (!text.feed(piece) || text.needed != 0) {
            runtime.partial.push_back(token);
        }
    }
    return true;
}

// Greedy decoding takes the likeliest token even when its bytes do not continue the text as UTF-8:
// PaddleOCR-VL, reading a symbol it has no token for, answered with a lone continuation byte
// (0xA3) or broke off a character it was spelling byte by byte, and the whole block failed as an
// invalid answer. Such tokens are ruled out here, so the model's likeliest valid token is taken.
// An end-of-generation token (no text) stays possible; the caller drops an unfinished last character.
void keep_utf8(const llama_runtime& state, const utf8_state& text, float* logits) {
    if (text.needed > 0) {
        for (size_t token = 0; token < state.pieces.size(); ++token) {
            utf8_state next = text;
            if (!next.feed(state.pieces[token])) {
                logits[token] = -INFINITY;
            }
        }
        return;
    }
    for (const llama_token token : state.partial) {
        utf8_state next = text;
        if (!next.feed(state.pieces[static_cast<size_t>(token)])) {
            logits[token] = -INFINITY;
        }
    }
}

// Decodes `count` text tokens at positions n_past.. and leaves logits for the last one.
bool decode_tokens(llama_runtime& state, const llama_token* tokens, size_t count, llama_pos& n_past) {
    const size_t limit = llama_n_batch(state.context);
    for (size_t start = 0; start < count; start += limit) {
        llama_batch_ext_clear(state.batch);
        const size_t end = std::min(count, start + limit);
        int32_t index = -1;
        for (size_t token = start; token < end; ++token) {
            index = llama_batch_ext_add_token(state.batch, 0, tokens[token]);
            if (index < 0) {
                return false;
            }
            const llama_pos position = n_past++;
            llama_batch_ext_set_pos(state.batch, index, &position);
        }
        if (end == count) {
            llama_batch_ext_set_output_logits(state.batch, index, true);
        }
        if (llama_process(state.context, LLAMA_PROCESS_TYPE_DECODE, state.batch) != 0) {
            return false;
        }
    }
    return true;
}

// Samples greedily from the logits the prompt left, continuing at n_past.
int32_t generate_from(
    llama_runtime& state,
    llama_pos n_past,
    size_t maximum_output_tokens,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity) {
    const llama_vocab* vocab = llama_model_get_vocab(state.model);
    std::string generated;
    utf8_state text;
    for (size_t produced = 0; produced < maximum_output_tokens; ++produced) {
        keep_utf8(state, text, llama_get_logits_ith(state.context, -1));
        llama_token token = llama_sampler_sample(state.sampler, state.context, -1);
        if (llama_vocab_is_eog(vocab, token)) {
            break;
        }
        const std::string& piece = state.pieces[static_cast<size_t>(token)];
        text.feed(piece);
        generated.append(piece);
        if (!decode_tokens(state, &token, 1, n_past)) {
            write_error(error_utf8, error_capacity, "local model generation failed");
            return INFINI_MODEL_TRANSLATION_FAILED;
        }
    }
    if (generated.size() + 1 > output_capacity) {
        write_error(error_utf8, error_capacity, "output buffer is too small");
        return INFINI_MODEL_OUTPUT_TOO_LARGE;
    }
    std::memcpy(output_utf8, generated.data(), generated.size());
    output_utf8[generated.size()] = '\0';
    *output_bytes = generated.size();
    return INFINI_MODEL_OK;
}

bool valid_output(const char* prompt_utf8, size_t maximum_output_tokens, char* output_utf8,
    size_t output_capacity, size_t* output_bytes) {
    return prompt_utf8 != nullptr && prompt_utf8[0] != '\0' && maximum_output_tokens != 0 &&
        output_utf8 != nullptr && output_capacity != 0 && output_bytes != nullptr &&
        std::strlen(prompt_utf8) <= kMaximumPromptBytes;
}

}  // namespace

uint32_t INFINI_MODEL_CALL infini_model_runtime_abi_version(void) {
    return 5;
}

int32_t INFINI_MODEL_CALL infini_llama_runtime_device(
    char* description_utf8,
    size_t description_capacity,
    uint64_t* free_bytes,
    uint64_t* total_bytes) {
    if (free_bytes != nullptr) {
        *free_bytes = 0;
    }
    if (total_bytes != nullptr) {
        *total_bytes = 0;
    }
    try {
        load_backends_once();
        const device_choice& choice = chosen_device();
        if (choice.device == nullptr) {
            write_error(description_utf8, description_capacity, choice.reason.c_str());
            return 0;
        }
        // Free memory changes as models load, so the line is rebuilt on every call.
        size_t free = 0;
        size_t total = 0;
        ggml_backend_dev_memory(choice.device, &free, &total);
        if (free_bytes != nullptr) {
            *free_bytes = free;
        }
        if (total_bytes != nullptr) {
            *total_bytes = total;
        }
        write_error(description_utf8, description_capacity, (describe(choice.device) + choice.reason).c_str());
        return 1;
    } catch (const std::exception&) {
        write_error(description_utf8, description_capacity, "device query failed");
        return 0;
    }
}

int32_t INFINI_MODEL_CALL infini_llama_runtime_create(
    const char* model_path_utf8,
    const char* projector_path_utf8,
    int32_t gpu_layers,
    uint32_t sequences,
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
        uses_gpu == nullptr || (projector_path_utf8 != nullptr && projector_path_utf8[0] == '\0') ||
        sequences == 0 || sequences > kMaximumSequences) {
        write_error(error_utf8, error_capacity, "invalid runtime paths");
        return INFINI_MODEL_INVALID_ARGUMENT;
    }
    try {
        load_backends_once();
        auto created = std::make_unique<llama_runtime>();
        const bool gpu = gpu_layers != 0 && chosen_device().device != nullptr;
        // A GPU without room for the whole model fails the load; the CPU always has a way.
        if (!open_model(*created, model_path_utf8, gpu, sequences) &&
            (!gpu || !open_model(*created, model_path_utf8, false, sequences))) {
            write_error(error_utf8, error_capacity, "local model could not be loaded");
            return INFINI_MODEL_LOAD_FAILED;
        }
        if (projector_path_utf8 != nullptr && !open_projector(*created, projector_path_utf8)) {
            write_error(error_utf8, error_capacity, "local model image projector could not be loaded");
            return INFINI_MODEL_LOAD_FAILED;
        }
        if (!read_pieces(*created)) {
            write_error(error_utf8, error_capacity, "local model vocabulary could not be read");
            return INFINI_MODEL_LOAD_FAILED;
        }
        created->batch = llama_batch_ext_init(created->context);
        llama_sampler_chain_params chain_params = llama_sampler_chain_default_params();
        chain_params.no_perf = true;
        created->sampler = llama_sampler_chain_init(chain_params);
        // Greedy, as measured: the same caption must read and translate to the same text every
        // time it appears, or the overlay flickers between wordings.
        llama_sampler_chain_add(created->sampler, llama_sampler_init_greedy());
        if (created->batch == nullptr) {
            write_error(error_utf8, error_capacity, "local model could not be loaded");
            return INFINI_MODEL_LOAD_FAILED;
        }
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
    if (runtime == nullptr ||
        !valid_output(prompt_utf8, maximum_output_tokens, output_utf8, output_capacity, output_bytes)) {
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
        llama_pos n_past = 0;
        if (!decode_tokens(*state, tokens.data(), tokens.size(), n_past)) {
            write_error(error_utf8, error_capacity, "local model translation failed");
            return INFINI_MODEL_TRANSLATION_FAILED;
        }
        return generate_from(*state, n_past, maximum_output_tokens, output_utf8, output_capacity,
            output_bytes, error_utf8, error_capacity);
    } catch (const std::bad_alloc&) {
        write_error(error_utf8, error_capacity, "local model memory limit exceeded");
        return INFINI_MODEL_OUT_OF_MEMORY;
    } catch (const std::exception&) {
        write_error(error_utf8, error_capacity, "local model translation failed");
        return INFINI_MODEL_TRANSLATION_FAILED;
    }
}

int32_t INFINI_MODEL_CALL infini_llama_runtime_generate_batch(
    void* runtime,
    const char* prompts_utf8,
    size_t prompt_count,
    size_t maximum_output_tokens,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity) {
    if (output_bytes != nullptr) {
        *output_bytes = 0;
    }
    auto* state = static_cast<llama_runtime*>(runtime);
    if (state == nullptr || prompts_utf8 == nullptr || prompt_count == 0 || maximum_output_tokens == 0 ||
        output_utf8 == nullptr || output_capacity == 0 || output_bytes == nullptr) {
        write_error(error_utf8, error_capacity, "invalid translation request");
        return INFINI_MODEL_INVALID_ARGUMENT;
    }
    struct sequence {
        std::vector<llama_token> prompt;
        std::string text;
        utf8_state utf8;
        llama_pos n_past = 0;
        size_t produced = 0;
        llama_token next = 0;
        int32_t output = -1;
        llama_seq_id slot = -1;
        bool started = false;
    };
    try {
        const llama_vocab* vocab = llama_model_get_vocab(state->model);
        const size_t context_tokens = llama_n_ctx(state->context);
        const size_t batch_tokens = llama_n_batch(state->context);
        std::vector<sequence> sequences(prompt_count);
        const char* prompt = prompts_utf8;
        for (sequence& item : sequences) {
            const size_t length = std::strlen(prompt);
            if (length == 0 || length > kMaximumPromptBytes) {
                write_error(error_utf8, error_capacity, "invalid translation request");
                return INFINI_MODEL_INVALID_ARGUMENT;
            }
            const int32_t needed = -llama_tokenize(vocab, prompt, static_cast<int32_t>(length), nullptr, 0, false, true);
            if (needed <= 0 || static_cast<size_t>(needed) + maximum_output_tokens > context_tokens ||
                static_cast<size_t>(needed) > batch_tokens) {
                write_error(error_utf8, error_capacity, "translation request is too long");
                return INFINI_MODEL_INVALID_ARGUMENT;
            }
            item.prompt.resize(static_cast<size_t>(needed));
            if (llama_tokenize(vocab, prompt, static_cast<int32_t>(length), item.prompt.data(), needed, false, true) !=
                needed) {
                write_error(error_utf8, error_capacity, "source tokenization failed");
                return INFINI_MODEL_TRANSLATION_FAILED;
            }
            prompt += length + 1;
        }

        llama_memory_t memory = llama_get_memory(state->context);
        llama_memory_clear(memory, true);
        llama_sampler_reset(state->sampler);
        std::vector<llama_seq_id> slots;
        for (llama_seq_id slot = static_cast<llama_seq_id>(llama_n_seq_max(state->context)); slot-- > 0;) {
            slots.push_back(slot);
        }
        std::vector<size_t> waiting;
        for (size_t index = prompt_count; index-- > 0;) {
            waiting.push_back(index);  // back() is the next prompt in order
        }
        std::vector<size_t> active;
        size_t used = 0;  // tokens the active sequences hold in the context
        while (!waiting.empty() || !active.empty()) {
            // Admit prompts in order while the context and one batch hold them and a step of every sequence.
            size_t step_tokens = active.size();
            while (!waiting.empty() && !slots.empty()) {
                const sequence& next = sequences[waiting.back()];
                if (used + next.prompt.size() + active.size() + 1 > context_tokens ||
                    step_tokens + next.prompt.size() > batch_tokens) {
                    break;
                }
                sequence& admitted = sequences[waiting.back()];
                waiting.pop_back();
                admitted.slot = slots.back();
                slots.pop_back();
                used += admitted.prompt.size();
                step_tokens += admitted.prompt.size();
                active.push_back(static_cast<size_t>(&admitted - sequences.data()));
            }
            // A context too full for the next step of every sequence gives back the latest one, which
            // starts again once there is room.
            while (active.size() > 1 && used + active.size() > context_tokens) {
                sequence& evicted = sequences[active.back()];
                active.pop_back();
                llama_memory_seq_rm(memory, evicted.slot, -1, -1);
                used -= evicted.started ? static_cast<size_t>(evicted.n_past) : evicted.prompt.size();
                slots.push_back(evicted.slot);
                evicted = sequence{std::move(evicted.prompt)};
                waiting.push_back(static_cast<size_t>(&evicted - sequences.data()));
            }
            llama_batch_ext_clear(state->batch);
            for (const size_t index : active) {
                sequence& item = sequences[index];
                int32_t entry = -1;
                if (!item.started) {
                    for (const llama_token token : item.prompt) {
                        entry = llama_batch_ext_add_token(state->batch, item.slot, token);
                        if (entry < 0) {
                            write_error(error_utf8, error_capacity, "local model translation failed");
                            return INFINI_MODEL_TRANSLATION_FAILED;
                        }
                        const llama_pos position = item.n_past++;
                        llama_batch_ext_set_pos(state->batch, entry, &position);
                    }
                    item.started = true;
                } else {
                    entry = llama_batch_ext_add_token(state->batch, item.slot, item.next);
                    if (entry < 0) {
                        write_error(error_utf8, error_capacity, "local model generation failed");
                        return INFINI_MODEL_TRANSLATION_FAILED;
                    }
                    const llama_pos position = item.n_past++;
                    llama_batch_ext_set_pos(state->batch, entry, &position);
                    ++used;
                }
                llama_batch_ext_set_output_logits(state->batch, entry, true);
                item.output = entry;
            }
            if (llama_process(state->context, LLAMA_PROCESS_TYPE_DECODE, state->batch) != 0) {
                write_error(error_utf8, error_capacity, "local model generation failed");
                return INFINI_MODEL_TRANSLATION_FAILED;
            }
            // Greedy, as one prompt alone: each sequence stops at an end-of-generation token or after
            // maximum_output_tokens.
            for (size_t position = active.size(); position-- > 0;) {
                sequence& item = sequences[active[position]];
                keep_utf8(*state, item.utf8, llama_get_logits_ith(state->context, item.output));
                const llama_token token = llama_sampler_sample(state->sampler, state->context, item.output);
                bool finished = llama_vocab_is_eog(vocab, token);
                if (!finished) {
                    const std::string& piece = state->pieces[static_cast<size_t>(token)];
                    item.utf8.feed(piece);
                    item.text.append(piece);
                    item.next = token;
                    finished = ++item.produced == maximum_output_tokens;
                }
                if (finished) {
                    llama_memory_seq_rm(memory, item.slot, -1, -1);
                    used -= static_cast<size_t>(item.n_past);
                    slots.push_back(item.slot);
                    item.slot = -1;
                    active.erase(active.begin() + static_cast<std::ptrdiff_t>(position));
                }
            }
        }

        size_t written = 0;
        for (const sequence& item : sequences) {
            if (written + item.text.size() + 1 > output_capacity) {
                write_error(error_utf8, error_capacity, "output buffer is too small");
                return INFINI_MODEL_OUTPUT_TOO_LARGE;
            }
            std::memcpy(output_utf8 + written, item.text.data(), item.text.size());
            written += item.text.size();
            output_utf8[written++] = '\0';
        }
        *output_bytes = written;
        return INFINI_MODEL_OK;
    } catch (const std::bad_alloc&) {
        write_error(error_utf8, error_capacity, "local model memory limit exceeded");
        return INFINI_MODEL_OUT_OF_MEMORY;
    } catch (const std::exception&) {
        write_error(error_utf8, error_capacity, "local model translation failed");
        return INFINI_MODEL_TRANSLATION_FAILED;
    }
}

int32_t INFINI_MODEL_CALL infini_llama_runtime_generate_with_image(
    void* runtime,
    const char* prompt_utf8,
    uint32_t width,
    uint32_t height,
    const uint8_t* rgb,
    size_t maximum_output_tokens,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity) {
    if (output_bytes != nullptr) {
        *output_bytes = 0;
    }
    auto* state = static_cast<llama_runtime*>(runtime);
    if (state == nullptr || state->vision == nullptr || rgb == nullptr || width == 0 || height == 0 ||
        width > kMaximumImageSide || height > kMaximumImageSide ||
        !valid_output(prompt_utf8, maximum_output_tokens, output_utf8, output_capacity, output_bytes)) {
        write_error(error_utf8, error_capacity, "invalid image request");
        return INFINI_MODEL_INVALID_ARGUMENT;
    }
    try {
        std::unique_ptr<mtmd_bitmap, decltype(&mtmd_bitmap_free)> bitmap(
            mtmd_bitmap_init(width, height, rgb), &mtmd_bitmap_free);
        std::unique_ptr<mtmd_input_chunks, decltype(&mtmd_input_chunks_free)> chunks(
            mtmd_input_chunks_init(), &mtmd_input_chunks_free);
        if (bitmap == nullptr || chunks == nullptr) {
            write_error(error_utf8, error_capacity, "local model memory limit exceeded");
            return INFINI_MODEL_OUT_OF_MEMORY;
        }
        const mtmd_input_text text{prompt_utf8, std::strlen(prompt_utf8), false, true};
        const mtmd_bitmap* bitmaps[] = {bitmap.get()};
        if (mtmd_tokenize(state->vision, chunks.get(), &text, bitmaps, 1) != 0 ||
            mtmd_helper_get_n_tokens(chunks.get()) + maximum_output_tokens > llama_n_ctx(state->context)) {
            write_error(error_utf8, error_capacity, "image request could not be prepared");
            return INFINI_MODEL_INVALID_ARGUMENT;
        }
        llama_memory_clear(llama_get_memory(state->context), true);
        llama_sampler_reset(state->sampler);
        llama_pos n_past = 0;
        if (mtmd_helper_eval_chunks(state->vision, state->context, chunks.get(), 0, 0,
                static_cast<int32_t>(llama_n_batch(state->context)), true, &n_past) != 0) {
            write_error(error_utf8, error_capacity, "local model image reading failed");
            return INFINI_MODEL_TRANSLATION_FAILED;
        }
        return generate_from(*state, n_past, maximum_output_tokens, output_utf8, output_capacity,
            output_bytes, error_utf8, error_capacity);
    } catch (const std::bad_alloc&) {
        write_error(error_utf8, error_capacity, "local model memory limit exceeded");
        return INFINI_MODEL_OUT_OF_MEMORY;
    } catch (const std::exception&) {
        write_error(error_utf8, error_capacity, "local model image reading failed");
        return INFINI_MODEL_TRANSLATION_FAILED;
    }
}

const char* INFINI_MODEL_CALL infini_llama_runtime_media_marker(void) {
    return mtmd_default_marker();
}

const char* INFINI_MODEL_CALL infini_llama_runtime_chat_template(void* runtime) {
    return runtime == nullptr
        ? nullptr
        : llama_model_chat_template(static_cast<llama_runtime*>(runtime)->model, nullptr);
}

void INFINI_MODEL_CALL infini_llama_runtime_destroy(void* runtime) {
    delete static_cast<llama_runtime*>(runtime);
}
