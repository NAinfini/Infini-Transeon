# Changelog / 更新日志

Each release section below is also the release note on GitHub.
以下每个版本小节同时作为 GitHub Release 的发布说明。

## 0.3.3

### English

**Works out of the box**
- Step 3 shows text recognition (on this PC by default, or a cloud OCR with its key fields) and the local translators with their download size.
- When a local model is missing, **Download and start** downloads it from Hugging Face with progress and starts translating when it finishes. If huggingface.co cannot be reached, the app says so and suggests a network that can reach it (for example a VPN).
- Online services start as soon as their key is filled in.

**Better local translation**
- New local translators: Hy-MT2-1.8B (fast, runs well on the CPU) and Hy-MT2-7B (accurate; uses the graphics card through Vulkan when available).
- A dialog box is translated as whole sentences instead of line by line, so a sentence wrapped over two lines is no longer half-invented.

**Look**
- New logo for the app, window, tray and installer.

### 简体中文

**开包即用**
- 第 3 步直接显示文字识别（默认本机，也可选云端 OCR 并填写密钥）和本地翻译模型及其下载大小。
- 缺少本地模型时，“下载并开始”会从 Hugging Face 下载并显示进度，下载完自动开始翻译；连不上 huggingface.co 时会提示换用能访问的网络（例如 VPN）。
- 在线服务填好密钥即可直接开始。

**本地翻译更准**
- 新增本地翻译模型：Hy-MT2-1.8B（快速，CPU 即可）和 Hy-MT2-7B（精准，有显卡时通过 Vulkan 使用显卡）。
- 对话框按整句翻译，不再逐行翻译，跨两行的句子不会再被编造补全。

**外观**
- 应用、窗口、托盘和安装包使用新 logo。

## 0.3.2

### English

**New interface**
- The settings window is now a web interface hosted in WebView2 with a three-step main flow: pick the game window, draw the areas to translate, choose a translation service and start.
- Recent games start again with one click; advanced options (profiles, services, models, history, settings, channels) are under **Advanced**.
- Custom OpenAI-compatible services can be added right in step 3, including servers on this PC over plain HTTP (for example Ollama or LM Studio at `http://127.0.0.1`).

**Translations that look like the game's own text**
- The new default **restore** background erases the original text and rebuilds the scenery behind it instead of covering it with a dark box; it keeps the surface grain and falls back to a soft translucent backing only when the scene is too busy.
- Translations take the measured size, weight and serif/sans style of the original; lines of one block share one size.
- Subtitles over busy scenery are read and restored, including white text with drop shadows and outlines.

**More reliable recognition**
- Text changes are picked up within about a second, and a translation disappears when its original text does.
- Text over busy backgrounds is isolated by colour before recognition; lines that are not text are no longer translated.
- After a window resize or a display-scale change the overlay follows the new size without a restart.
- When the game window closes, the app says so instead of showing "Translating".

**New features**
- Hotkey-only areas, translated once per key press.
- In-game history panel.
- Optional vision-model fallback for text that OCR cannot read.
- Glossary suggestions for recurring names.
- Read new translations aloud with Windows voices.
- Startup update check: when a newer release exists the app asks whether to update; nothing is downloaded unless you choose to.

**Fixes**
- The released single-file build finds its engine, model worker and model catalog beside the executable (0.3.1 could not start translating and showed no local models; it was never published).
- A failed start keeps your choices on step 3 and explains the cause in one sentence.
- OpenAI-compatible base URLs are posted to their `/chat/completions` route.
- The window list shows only windows that can be a game, largest first.

### 简体中文

**全新界面**
- 设置窗口改为 WebView2 承载的网页界面，主流程只有三步：选游戏窗口 → 框选要翻译的区域 → 选翻译服务并开始。
- “最近游戏”一键重新开始；档案、服务、模型、历史、设置、通道等高级选项放在“高级”里。
- 第 3 步可直接添加 OpenAI 兼容服务，支持本机 HTTP 服务（例如 `http://127.0.0.1` 上的 Ollama、LM Studio）。

**译文看起来像游戏自带的**
- 新的默认“还原”背景：擦掉原文并补回后面的画面，不再盖一块黑底；保留表面纹理，只有画面太杂时才退回柔和的半透明底。
- 译文沿用原文测得的字号、粗细和衬线/无衬线风格，同一段文字统一字号。
- 繁杂背景上的字幕（包括带阴影、描边的白字）也能识别并擦除还原。

**识别更可靠**
- 文字变化约 1 秒内跟上；原文消失后译文随之消失。
- 繁杂背景上的文字先按颜色分离再识别；不是文字的内容不再被翻译。
- 窗口改尺寸或系统缩放变化后，覆盖层自动跟随，无需重启。
- 游戏窗口关闭时会明确提示，而不是继续显示“正在翻译”。

**新功能**
- 仅热键区域：按一次热键翻译一次。
- 游戏内历史面板。
- 可选的视觉模型兜底，处理 OCR 读不出的文字。
- 反复出现的人名会被建议加入术语表。
- 用 Windows 语音朗读新译文。
- 启动时检查更新：有新版本时询问是否更新，不选“更新”就不会下载。

**修复**
- 单文件发布版能在程序旁找到引擎、模型进程和模型目录（0.3.1 无法开始翻译、看不到本地模型，未发布）。
- 启动失败时停留在第 3 步并保留选择，用一句话说明原因。
- OpenAI 兼容服务的基础地址会正确请求 `/chat/completions`。
- 窗口列表只列出可能是游戏的窗口，按大小排序。

## 0.2.0

See the [v0.2.0 release](https://github.com/NAinfini/Infini-Transeon/releases/tag/v0.2.0).
见 [v0.2.0 发布页](https://github.com/NAinfini/Infini-Transeon/releases/tag/v0.2.0)。

## 0.1.0

See the [v0.1.0 release](https://github.com/NAinfini/Infini-Transeon/releases/tag/v0.1.0).
见 [v0.1.0 发布页](https://github.com/NAinfini/Infini-Transeon/releases/tag/v0.1.0)。
