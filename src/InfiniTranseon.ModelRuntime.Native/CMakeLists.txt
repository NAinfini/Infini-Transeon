include(FetchContent)

# Dependencies are built from immutable upstream commits or fixed-hash release archives.
# They are implementation details of this DLL and are never accepted from a model package.

# llama.cpp runs the GGUF models: the Hy-MT3 translators and, through its mtmd library, the
# PaddleOCR-VL recognizer. ggml must be shared libraries for its
# backends to load at run time: the CPU backend is built for every x64 instruction-set level and
# the best one the machine supports is picked, and the Vulkan backend loads only where a GPU driver
# provides vulkan-1.dll, so a machine without one still translates on the CPU. OpenMP stays off:
# MSVC's runtime for it is a redistributable DLL a clean Windows installation does not have.
option(INFINI_LLAMA_VULKAN
    "Build the llama.cpp Vulkan GPU backend (needs the Vulkan SDK's headers, loader and glslc)" ON)
set(GGML_BACKEND_DL ON CACHE BOOL "" FORCE)
set(GGML_CPU_ALL_VARIANTS ON CACHE BOOL "" FORCE)
set(GGML_NATIVE OFF CACHE BOOL "" FORCE)
set(GGML_OPENMP OFF CACHE BOOL "" FORCE)
set(GGML_CCACHE OFF CACHE BOOL "" FORCE)
set(GGML_VULKAN ${INFINI_LLAMA_VULKAN} CACHE BOOL "" FORCE)
set(LLAMA_BUILD_COMMON OFF CACHE BOOL "" FORCE)
set(LLAMA_OPENSSL OFF CACHE BOOL "" FORCE)
# mtmd feeds an image to a vision model; its video path runs an ffmpeg subprocess we never use.
set(LLAMA_BUILD_MTMD ON CACHE BOOL "" FORCE)
set(MTMD_VIDEO OFF CACHE BOOL "" FORCE)
FetchContent_Declare(
    llama_cpp
    URL https://github.com/ggml-org/llama.cpp/archive/refs/tags/b12925.tar.gz
    URL_HASH SHA256=6CA1AC2770B7413EE196F534E92D1EF4CEC3FA37878A0C10D3FF4D6AF3B499CA
    DOWNLOAD_EXTRACT_TIMESTAMP TRUE
    EXCLUDE_FROM_ALL
)
# llama.dll and ggml-base.dll hand each other FILE pointers and heap blocks, which a CRT linked
# statically into each DLL cannot share. The Windows-provided Universal CRT is linked dynamically
# instead (the "hybrid CRT"): one C runtime for every DLL, and still no Visual C++ redistributable.
if(MSVC)
    add_link_options(
        "/NODEFAULTLIB:libucrt$<$<CONFIG:Debug>:d>.lib"
        "ucrt$<$<CONFIG:Debug>:d>.lib"
    )
endif()
# ggml-vulkan builds its shader generator as an ExternalProject under
# <build>/_deps/llama_cpp-build/ggml/src/ggml-vulkan/vulkan-shaders-gen-prefix/src/vulkan-shaders-gen-build,
# where MSBuild's try-compile logs pass 260 characters on CI (FileTracker FTK1011). EP_BASE is an
# inherited directory property, so it moves that build to <build>/e/Build/vulkan-shaders-gen: the
# deepest try-compile log is then 197 characters under D:\a\Infini-Transeon\Infini-Transeon.
set_property(DIRECTORY PROPERTY EP_BASE "${CMAKE_BINARY_DIR}/e")
# Shared only inside llama.cpp's scope. llama.cpp is C++17: its u8 literals are char8_t in C++20.
set(BUILD_SHARED_LIBS ON)
set(CMAKE_CXX_STANDARD 17)
FetchContent_MakeAvailable(llama_cpp)
unset(CMAKE_CXX_STANDARD)
unset(BUILD_SHARED_LIBS)

add_library(InfiniTranseon.ModelRuntime.Native SHARED
    src/llama_runtime.cpp
    src/gpu_adapter.cpp
)

target_include_directories(InfiniTranseon.ModelRuntime.Native
    PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}/include"
)
target_compile_features(InfiniTranseon.ModelRuntime.Native PRIVATE cxx_std_20)
target_link_libraries(InfiniTranseon.ModelRuntime.Native PRIVATE
    llama
    mtmd
    dxgi
    gdi32
)
# llama.cpp writes llama.dll, ggml*.dll and every backend to <build>/bin/<config>; the worker
# loads them from beside this library, where the release layout puts them too.
add_custom_command(TARGET InfiniTranseon.ModelRuntime.Native POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_directory_if_different
        "${CMAKE_BINARY_DIR}/bin/$<CONFIG>"
        "$<TARGET_FILE_DIR:InfiniTranseon.ModelRuntime.Native>"
    VERBATIM
)
set_target_properties(InfiniTranseon.ModelRuntime.Native PROPERTIES
    OUTPUT_NAME "InfiniTranseon.ModelRuntime.Native"
)

if(MSVC)
    target_compile_options(InfiniTranseon.ModelRuntime.Native PRIVATE
        /W4
        /WX
        /permissive-
        /sdl
    )
endif()

if(BUILD_TESTING)
    add_executable(infini_model_runtime_abi_tests
        tests/model_runtime_abi_tests.cpp
    )
    target_compile_features(infini_model_runtime_abi_tests PRIVATE cxx_std_20)
    target_link_libraries(infini_model_runtime_abi_tests PRIVATE
        InfiniTranseon.ModelRuntime.Native
    )
    if(MSVC)
        target_compile_options(infini_model_runtime_abi_tests PRIVATE
            /W4
            /WX
            /permissive-
            /sdl
        )
    endif()
    add_custom_command(TARGET infini_model_runtime_abi_tests POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "$<TARGET_FILE:InfiniTranseon.ModelRuntime.Native>"
            "$<TARGET_FILE_DIR:infini_model_runtime_abi_tests>"
        VERBATIM
    )
    add_test(
        NAME infini_model_runtime_abi_tests
        COMMAND infini_model_runtime_abi_tests
    )
endif()
