#pragma once

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define INFINI_MODEL_API __declspec(dllexport)
#define INFINI_MODEL_CALL __cdecl
#else
#define INFINI_MODEL_API
#define INFINI_MODEL_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

enum infini_model_status {
    INFINI_MODEL_OK = 0,
    INFINI_MODEL_INVALID_ARGUMENT = 1,
    INFINI_MODEL_LOAD_FAILED = 2,
    INFINI_MODEL_TRANSLATION_FAILED = 3,
    INFINI_MODEL_OUTPUT_TOO_LARGE = 4,
    INFINI_MODEL_OUT_OF_MEMORY = 5,
};

INFINI_MODEL_API uint32_t INFINI_MODEL_CALL infini_model_runtime_abi_version(void);

INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_model_runtime_create(
    const char* model_directory_utf8,
    const char* sentencepiece_model_utf8,
    void** runtime,
    char* error_utf8,
    size_t error_capacity);

INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_model_runtime_translate(
    void* runtime,
    const char* target_token_utf8,
    const char* source_text_utf8,
    size_t maximum_output_characters,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity);

INFINI_MODEL_API void INFINI_MODEL_CALL infini_model_runtime_destroy(void* runtime);

/* GGUF models on llama.cpp. gpu_layers < 0 offloads every layer to the best GPU backend that
 * loaded (none loads without a GPU driver), 0 keeps the model on the CPU. A model that does not
 * fit the GPU is loaded on the CPU instead; uses_gpu reports where it ended up. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_llama_runtime_create(
    const char* model_path_utf8,
    int32_t gpu_layers,
    void** runtime,
    int32_t* uses_gpu,
    char* error_utf8,
    size_t error_capacity);

/* Continues prompt_utf8 (already in the model's chat format) greedily until an end-of-generation
 * token or maximum_output_tokens, and returns the generated text without special tokens. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_llama_runtime_generate(
    void* runtime,
    const char* prompt_utf8,
    size_t maximum_output_tokens,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity);

/* The chat template the GGUF file carries (owned by the runtime), or NULL when it has none. */
INFINI_MODEL_API const char* INFINI_MODEL_CALL infini_llama_runtime_chat_template(void* runtime);

INFINI_MODEL_API void INFINI_MODEL_CALL infini_llama_runtime_destroy(void* runtime);

#ifdef __cplusplus
}
#endif
