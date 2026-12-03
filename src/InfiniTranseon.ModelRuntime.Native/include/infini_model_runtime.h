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

/* The GPU a worker should use, chosen from DXGI before any Vulkan code runs: among the hardware
 * adapters whose display driver registers a Vulkan driver, the one with the most dedicated video
 * memory. Writes a one-line description of it (UTF-8), the file name of its Vulkan driver manifest
 * (a value for VK_LOADER_DRIVERS_SELECT) and the manifest file names of the other adapters,
 * comma-separated. Returns 1 when there is such an adapter, 0 (all three outputs empty) when there
 * is none. Loads no Vulkan driver. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_model_runtime_preferred_adapter(
    char* adapter_utf8,
    size_t adapter_capacity,
    char* vulkan_driver_utf8,
    size_t vulkan_driver_capacity,
    char* other_drivers_utf8,
    size_t other_drivers_capacity);

/* The device every runtime in this process loads onto, chosen once when the first runtime is
 * created: the discrete GPU with the most memory, else the integrated GPU with the most memory,
 * else the CPU. Writes a one-line description of the choice and why (UTF-8) and the GPU's free and
 * total memory at the time of the call (both 0 for the CPU), and returns 1 when the device is a
 * GPU, 0 for the CPU. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_llama_runtime_device(
    char* description_utf8,
    size_t description_capacity,
    uint64_t* free_bytes,
    uint64_t* total_bytes);

/* GGUF models on llama.cpp. projector_path_utf8 is the mmproj file of a vision model, or NULL for a
 * text model. gpu_layers < 0 offloads every layer to the chosen device (see above), 0 keeps the
 * model on the CPU. A model that does not fit the GPU is loaded on the CPU instead; uses_gpu
 * reports where it ended up. sequences (1 to 256, llama.cpp's bound) is how many prompts
 * infini_llama_runtime_generate_batch decodes side by side; they share the context's tokens. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_llama_runtime_create(
    const char* model_path_utf8,
    const char* projector_path_utf8,
    int32_t gpu_layers,
    uint32_t sequences,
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

/* As infini_llama_runtime_generate for each of prompt_count prompts, given back to back, each ended
 * by a NUL byte. They are decoded together, as many at a time as the runtime's sequences and its
 * context hold, and their texts are written in the same order, each ended by a NUL byte;
 * output_bytes counts the NUL bytes too. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_llama_runtime_generate_batch(
    void* runtime,
    const char* prompts_utf8,
    size_t prompt_count,
    size_t maximum_output_tokens,
    char* output_utf8,
    size_t output_capacity,
    size_t* output_bytes,
    char* error_utf8,
    size_t error_capacity);

/* As infini_llama_runtime_generate, for a runtime created with a projector: prompt_utf8 holds the
 * media marker (infini_llama_runtime_media_marker) once, where the image goes. rgb is width x height
 * pixels, three bytes each, red first, rows top to bottom with no padding. */
INFINI_MODEL_API int32_t INFINI_MODEL_CALL infini_llama_runtime_generate_with_image(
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
    size_t error_capacity);

/* The text that stands for the image in a prompt (static storage). */
INFINI_MODEL_API const char* INFINI_MODEL_CALL infini_llama_runtime_media_marker(void);

/* The chat template the GGUF file carries (owned by the runtime), or NULL when it has none. */
INFINI_MODEL_API const char* INFINI_MODEL_CALL infini_llama_runtime_chat_template(void* runtime);

INFINI_MODEL_API void INFINI_MODEL_CALL infini_llama_runtime_destroy(void* runtime);

#ifdef __cplusplus
}
#endif
