<p align="center"><img src="assets/brand/logo-256.png" alt="Infini-Transeon" width="128"></p>

# Infini-Transeon

[English](README.md) | [简体中文](README.zh-CN.md)

Infini-Transeon is an open-source Windows game-translation overlay. It captures a
window, monitor, or fixed desktop area; recognizes visible text; translates it
through services or local models selected by the user; and renders the result
over or near the original text.

> [!WARNING]
> The current MSI and application binaries are not Authenticode-signed. Windows
> shows **Unknown publisher**, and SmartScreen may warn. Download builds only
> from this repository's [GitHub Releases](https://github.com/NAinfini/Infini-Transeon/releases).
> The in-app updater verifies an Ed25519-signed manifest, file size, and SHA-256
> hash before offering an installer.

## Requirements

- Windows 11 x64, build 22621 (22H2) or newer
- A windowed or borderless-fullscreen game; exclusive fullscreen is not supported
- User-supplied credentials for online OCR, translation, or LLM services
- Optional local models are downloaded only after explicit confirmation

Windows 10 and unsupported Windows 11 releases are rejected explicitly rather
than silently degraded.

## Highlights

- A three-step main flow: pick the game window, draw the areas, choose a service
  and start; recent games restart with one click
- Translations that look like the game's own text: the original is erased and the
  scenery behind it restored, and the translation takes the original's size,
  weight and serif/sans style
- Hotkey-only areas, an in-game history panel, an optional vision-model fallback,
  glossary suggestions for recurring names, and read-aloud with Windows voices
- Startup update check that asks before downloading anything
- Multiple simultaneous windows, monitors, and fixed desktop regions
- Per-game profiles with multiple named, normalized capture regions
- Full-window automatic scanning alongside user-defined high-priority regions
- Per-region OCR cadence, priority, line-break behavior, translation groups, and
  one to four stable result slots
- Parallel translators, direct contextual LLM translation, and optional LLM
  refinement
- Built-in global and China-accessible translation services, OpenAI-compatible
  endpoints, and configurable REST adapters
- In-place replacement, translucent or blurred backing, offset text, and hover
  panel overlay modes
- Light, dark, high-contrast, English, and Simplified Chinese interfaces
- Global hotkeys and a notification-area menu designed to avoid leaving the game
- Versioned profile import/export without API keys, history, screenshots, models,
  or personal paths
- Optional per-profile history with time and storage limits
- Explicit performance degradation, diagnostics, and per-region degradation locks

## Install and start

1. Download `Infini-Transeon.msi` or `Infini-Transeon-portable.zip` from
   [Releases](https://github.com/NAinfini/Infini-Transeon/releases).
2. Accept the unsigned-publisher warning only if the download came from this
   repository.
3. Start the game, then in Infini-Transeon pick its window (step 1), draw the
   areas that hold text (step 2), and choose the languages and a translation
   service — adding its key or an OpenAI-compatible endpoint there if needed —
   and press **Start translating** (step 3).
4. Play. Use global hotkeys or the tray menu; the window can be closed and the
   translation keeps running in the tray. Profiles, multiple targets, channels
   and overlay styles are under **Advanced**.

On every start the app checks this repository's releases. When a newer version
exists it asks whether to update; choosing **Not now** downloads nothing. The
check can be turned off in Settings.

See [CHANGELOG.md](CHANGELOG.md) for what changed in each release.

The portable build stores user data under `%LOCALAPPDATA%\InfiniTranseon`; it
does not place credentials or history beside the executable.

## Privacy and cost

Cloud OCR and translation send configured text or image crops to the providers
the user selects. Strict offline mode blocks those requests. Infini-Transeon
does not operate a crash-log collection server, and local models are neither
bundled nor downloaded automatically. Diagnostics record application state and
errors, not OCR text or translation content.

## Build from source

The repository requires the .NET 10 SDK, CMake, Visual Studio 2026 with the
Desktop development with C++ workload, and a Windows 11 SDK.

```powershell
dotnet tool restore
dotnet restore InfiniTranseon.sln
dotnet test --solution InfiniTranseon.sln --configuration Release --no-restore
cmake --preset windows-x64 -DINFINI_ENABLE_LOCAL_MODEL_RUNTIME=ON
cmake --build --preset windows-x64-release
ctest --test-dir artifacts/cmake/windows-x64 -C Release --output-on-failure
```

The local translation runtime also needs the
[Vulkan SDK](https://vulkan.lunarg.com/) (its headers, loader library and
`glslc`) for llama.cpp's GPU backend; without it, configure with
`-DINFINI_LLAMA_VULKAN=OFF` and GGUF models run on the CPU only.

### Native translation dependencies

The native translation library builds its engines from pinned upstream sources:
CTranslate2 and SentencePiece run MADLAD-400, and llama.cpp (tag `b12410`, MIT)
runs the GGUF models (Hy-MT2). llama.cpp is there because Hy-MT2 ships only as
a decoder LLM in GGUF form, which CTranslate2 does not load, and because its
ggml backends load at run time: the CPU backend is built for every x64
instruction-set level, and the Vulkan backend loads only where a GPU driver
provides `vulkan-1.dll`, so one installer uses an NVIDIA, AMD or Intel GPU when
present and the CPU otherwise. Vulkan rather than CUDA keeps the GPU backend
inside the installer (tens of MB instead of several hundred MB of CUDA runtime).
The library calls llama.cpp's C API directly in `src/llama_runtime.cpp`; to
replace it, swap that file and the `llama_cpp` FetchContent block in
`src/InfiniTranseon.ModelRuntime.Native/CMakeLists.txt` for another runtime that
loads GGUF and keep the three `infini_llama_runtime_*` exports.

### Local models in a source build

A source build has no local models: the signed catalog, the model worker, and
the native translation library are release artifacts, and the application looks
for all three beside its executable. Assemble them into a build output once, and
both local translation and local OCR packages become installable from Settings:

```powershell
./scripts/build-signed-model-catalog.ps1 -TemplatePath packaging/model-catalog.template.json -OutputPath packaging/model-catalog.json -CatalogSequence 1
./scripts/prepare-local-model-runtime.ps1 -Configuration Release
```

The first command signs the catalog and needs `RELEASE_ED25519_PRIVATE_KEY` and
`RELEASE_ED25519_KEY_ID`; only the key owner can run it, and its output stays
out of version control. Anyone holding an already-signed catalog can skip it and
pass `-CatalogPath` instead. Sequence 1 is deliberate: the catalog a release
publishes carries a higher sequence, so a developer copy can never roll one back.

Release packaging, signing requirements, and the customer-release acceptance
checklist are documented in [RELEASING.md](RELEASING.md).

## License

Licensed under the [Apache License 2.0](LICENSE). Third-party notices are
published with every release.
