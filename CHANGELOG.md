# Changelog / 更新日志

Each release section below is also the release note on GitHub.
以下每个版本小节同时作为 GitHub Release 的发布说明。

## 0.3.7

### English

**Fixes**
- With text recognition left on Automatic (the default), PaddleOCR-VL was never loaded, although step 3 showed the accurate tier with PaddleOCR-VL: Automatic read with the Windows recognizer, or with the CPU recognizer for a language Windows cannot read. Automatic now reads with PaddleOCR-VL on the graphics card wherever its models are installed and a usable graphics card is present, which is what step 3 shows. Without them it reads as before (Windows for a language Windows reads, the CPU recognizer for the rest), and Activity says once why.
- Program code on English pages (Python examples, JavaScript functions) was translated with text recognition on Automatic: the Windows recognizer read it, split its lines and dropped `>>>` and `=`, so the lines no longer looked like code. Automatic reads these pages with PaddleOCR-VL now. A comment read as a box of its own beside a `>>>` line, without the space after `#` (`#2 to the power of 7`), and a JavaScript statement such as `let myFunc;` or `return result;`, are now left untranslated as code too.

### 简体中文

**修复**
- 文字识别保持“自动”（默认）时，PaddleOCR-VL 从未加载，而第 3 步显示的是使用 PaddleOCR-VL 的精确档：“自动”实际用 Windows 识别器读取，Windows 读不了的语言则用 CPU 识别器。现在只要装好了 PaddleOCR-VL 的模型、并有可用的显卡，“自动”就在显卡上用 PaddleOCR-VL 读取，与第 3 步显示的一致；不满足时照旧读取（Windows 能读的语言用 Windows，其余用 CPU 识别器），并在“活动”中说明一次原因。
- 文字识别为“自动”时，英文网页上的程序代码（Python 示例、JavaScript 函数）被翻译了：读取它的 Windows 识别器把代码行拆开，丢掉了 `>>>` 和 `=`，这些行看上去不再像代码。现在“自动”用 PaddleOCR-VL 读取这些页面。`>>>` 行旁边被单独读成一块、且 `#` 后的空格丢失的注释（`#2 to the power of 7`），以及 `let myFunc;`、`return result;` 这样的 JavaScript 语句，现在也作为代码保持原样不翻译。

## 0.3.6

### English

**Fixes**
- With a data folder a little deep (a path of about 130 characters), the local model process for translation and text recognition did not start (local.workerStartFailed): its temporary folder was named after every model package it loads, and the path went past 260 characters. The temporary folder now has a short name; when a path is still too long, the running page says the data folder is too deep (local.workerPathTooLong).
- Installed with the installer (in Program Files), local translation never started: the local model process could not be launched there and every line failed. It now starts. When the local model process cannot start, the running page says that local translation failed, instead of claiming that no usable graphics card was found; Activity names the cause.
- Local text recognition no longer shows formula markup: raised, lowered or underlined text (footnote marks, underlined titles) that PaddleOCR-VL wrote as `\(^{[a]}\)` or `\(\underline{\text{…}}\)` is now plain text.
- Text below the 64th line of an area was never translated, with nothing logged. Every line is translated now; only beyond the 256 lines an area's overlay carries are lines left out, and Activity says so once.
- The wrapped lines of a paragraph are translated together as one passage and laid out over the paragraph, instead of line by line with the meaning broken at each line end. Short standalone lines (menu items, headings, buttons) stay separate.
- Translations are sized from the text they replace and no longer spill past it: a size measured from a button frame or an icon is replaced by the size of the lines around it, a single word is not drawn wider than its original, and a word in another colour (a link) is removed with the rest of its line.
- Text read by the CPU while the graphics-card model was still loading is read again once that model is ready, also when the screen does not change.
- A block of text that has not changed is no longer read again when something else on the screen changes, so its translation stays as it was.
- When the EngineHost process died and releasing it also reported errors, it was not restarted and the app kept showing it as running while every command failed. It is now restarted (or shown as failed when it keeps dying), and Activity records both errors.
- After scrolling, the translation took 4 to 7 seconds to catch up. Lines that only moved are now recognised from their earlier reading instead of being read by the vision model again, and the lines that need translating are translated together on the graphics card instead of one after another; on the test pages the translation now catches up in about half the time.
- A translation or recognition cancelled while the local model process was answering could leave the connection to it misaligned, or hold it for good so that later recognition and translation waited forever. The answer is now read in full and thrown away; a model process that does not answer within 60 s is restarted.
- One failure of the local model process no longer moved text recognition to the CPU for the rest of the session: once the process is running again, the graphics-card model reads again. A block the model cannot read is read on the CPU on its own, and Activity says so once.
- A downloaded update installer is checked again against the signed release once it is in place and then stays locked until the installer has finished with it, so the file cannot be swapped before it is installed; a changed file is refused and Activity says so.
- Switching the profile while translating, or text recognition falling behind, restarted EngineHost and blanked the translations for a few seconds: a recognition result that no longer matched the current profile, or a crop that waited past its deadline, ended the event loop. Such work is now dropped and Activity records it once per reason, and window and recognition events keep flowing while all recognition slots are busy.
- A new line of text could stay untranslated until the screen changed again: with a short recognition interval (50 or 100 ms), or when the first reading of the line waited for a free reader, the reading that should confirm the line was rejected as too soon and the unchanged screen was never read again. The confirming reading is now taken once the screen has stayed unchanged for 150 ms and is no longer rejected, so a line that is still being typed out is not confirmed half-drawn.
- Program code on screen (source lines, shell commands, `>>>` prompts and what they print) was joined with the prose around it into one paragraph, and translated and drawn over. Code is now left as it is on screen, untranslated; the prose around it is still translated, and Activity notes once per area that code was left.
- Changing a setting while translating (history retention, a service key, a glossary entry) could restart EngineHost: the text areas were read again at once while their earlier crops were still being read, more crop data arrived than the app holds, and the connection was dropped (Activity showed the settings change failing with IOException). A text area whose crop is still being read now waits for that reading before it is read again. After such a restart every further settings change failed and restarted EngineHost again, until something was translated; it now applies.
- A line whose box also held a solid shape (a filled marker, an icon, a highlight) took its weight and face from that shape and was drawn in a heavy serif face with broken strokes. Such a shape no longer sets the weight or the face.
- Local text recognition used the newest installed copy of each recognition model without checking it, so an unfinished newer copy hid a working older one, and a model file changed in place to other bytes of the same size was still loaded (and still shown as installed). Each model file is now checked against its recorded SHA-256 (once after it changes, not on every start); a copy that fails is not used, the newest intact one is, and the failing copy shows as damaged, with Activity saying once why. The check reads the files in the background, so the window stays responsive meanwhile.
- PaddleOCR-VL sometimes answered a block holding a symbol it has no character for (an icon, a box) with bytes that are not text, such as a lone piece of a character; the block failed as an invalid answer and its area was read again on the CPU. The model now continues only with tokens that keep the text valid, so it gives its likeliest readable answer instead.
- When the overlay kept rejecting the final translation of each batch, one error per batch was held in memory and the problem appeared only when translation stopped. It is now reported the first time it happens, repeats are counted under one entry, and stopping no longer reports it again.
- A local model set as a fallback or refinement step was loaded when translation started and stayed in memory and on the graphics card the whole session, even when the first translator never failed. Only the translators that lines start with are loaded at start now; a fallback or refinement model loads the first time it is needed (that line takes about 8 to 11 s longer on an RTX 4080) and is unloaded after 60 s without use.
- Local text recognition checked its model files only against the record written when they were installed, so a model whose files and record were both changed afterwards was still used. Its files are now checked against the signed model list; a model that does not match is not used, and Activity says once why.
- In a window with a title bar (a browser, a windowed game), the window's own title was read and translated like game text. Only the window's content is captured now, also when the window draws its title bar itself; translations stay where the text is. Borderless and fullscreen games are unchanged.
- In a caption next to a picture (a figure caption on a web page), parts of the original text stayed visible around the translation, a link most of all, and the picture's colours were smeared into the restored background. The edge of a picture, a frame line or a neighbouring line beside a box no longer counts as the background the text is erased to; the caption's own plain background does.
- Small text drawn with coloured sub-pixel edges (common at 125 % display scale) was translated in the colour of those edges, such as orange or light blue, instead of its own. The text colour is now the one that accounts for most of the glyphs' ink, edges included.
- After every settings change while translating, the translations disappeared and came back about 2 seconds later: the overlay was cleared, the captured background the original text is erased against was thrown away, and every line was translated again before anything was drawn. The translations now stay on screen until the new ones are ready, and the captured background is kept for every text area that did not move.
- The window froze for half a second or more just after it opened, while the saved profiles were read and the window list in step 1 took its thumbnails. These now run in the background, and so do the model file checks that testing recognition, testing a local translation service or starting translation can trigger.

### 简体中文

**修复**
- 数据文件夹稍深时（例如路径约 130 个字符），本地翻译和本地文字识别的模型进程无法启动（local.workerStartFailed）：它的临时文件夹以全部模型包名称命名，路径超过了 260 个字符。现在临时文件夹用一个短名称；路径实在太长时，运行页面会说明数据文件夹太深（local.workerPathTooLong）。
- 用安装程序安装（位于 Program Files）时，本地翻译从未启动：本地模型进程在那里无法启动，每一行都翻译失败。现在可以正常启动。本地模型进程无法启动时，运行页面会说明本地翻译失败，而不再声称没有找到可用的显卡；原因记录在“活动”中。
- 本地文字识别不再显示公式标记：PaddleOCR-VL 把上标、下标或带下划线的文字（脚注标记、带下划线的标题）写成 `\(^{[a]}\)`、`\(\underline{\text{…}}\)`，现在会转为普通文字。
- 一个区域第 64 行以下的文字从未被翻译，也没有任何记录。现在每一行都会翻译；只有超出区域覆盖层可容纳的 256 行时才会略去，并在“活动”中记录一次。
- 同一段落中折行的各行会作为一段整体翻译，并排布在整段的位置上，而不再逐行翻译、在每个行尾把意思截断。独立的短行（菜单项、标题、按钮）仍分开翻译。
- 译文按所替换文字的大小排布，不再超出原文范围：从按钮边框或图标测出的字号会改用周围各行的字号，单个词不会画得比原文更宽，颜色不同的词（链接）会和所在行的其余文字一起被擦除。
- 显卡上的识别模型还在加载时由 CPU 读取的文字，会在该模型就绪后重新读取一次，即使画面没有变化。
- 画面其他地方变化时，没有变化的文字块不再被重新读取，它的译文保持不变。
- EngineHost 进程意外退出、且释放它时也报错时，它不会被重启，应用仍显示运行中，而每个操作都失败。现在会重启它（反复退出时显示为故障），两个错误都记录在“活动”中。
- 滚动页面后，译文要 4 到 7 秒才能跟上。现在只是移动了位置的行会沿用之前的识别结果，不再交给视觉模型重新读取；需要翻译的各行在显卡上一起翻译，而不是逐行依次翻译。在测试页面上，译文跟上所需的时间约减少一半。
- 本地模型进程正在回答时取消一次翻译或识别，可能让与它的连接错位，或一直占住连接，使之后的识别和翻译永远等待。现在会把回答完整读完再丢弃；60 秒内不回答的模型进程会被重启。
- 本地模型进程出错一次后，文字识别不再在本次会话余下的时间里一直改用 CPU：进程重新运行后，显卡上的模型会重新读取。模型读不出的单个文字块会单独改用 CPU 读取，并在“活动”中记录一次。
- 下载的更新安装程序放到位后会再次按签名发布信息核对，之后一直锁定到安装程序用完为止，安装前无法被替换；文件被改动时会拒绝安装，并记录在“活动”中。
- 翻译时切换配置，或文字识别跟不上时，EngineHost 会被重启，译文消失几秒：与当前配置不再对应的识别结果，或等待超过时限的截图，会结束事件循环。现在这类工作会被丢弃，每种原因在“活动”中记录一次；所有识别槽都在忙时，窗口和识别事件也照常处理。
- 新出现的一行文字可能一直不翻译，直到画面再次变化：识别间隔较短（50 或 100 毫秒）时，或这一行的第一次读取在等待空闲的识别器时，用来确认这一行的那次读取会因“太快”被拒绝，而画面没变就不会再读。现在确认读取在画面保持不变 150 毫秒后才进行，不再被拒绝；逐字打出的一行在打完之前不会被确认为半句。
- 屏幕上的程序代码（源代码行、命令行、`>>>` 提示符及其输出）曾与周围正文合并成一个段落，并被翻译、覆盖。现在代码保持屏幕原样，不翻译；周围的正文照常翻译，每个区域在“活动”中记录一次留下了代码。
- 翻译过程中修改设置（历史保留期、服务密钥、术语表条目）可能导致 EngineHost 重启：各文字区域在先前的截图还在识别时就立刻被重新截取，传来的截图数据超出应用可容纳的量，连接被断开（“活动”中显示设置应用失败，IOException）。现在文字区域会等先前的截图识别完再重新识别。此类重启之后，每次修改设置都会失败并再次重启 EngineHost，直到有内容被翻译为止；现在可以正常应用。
- 文字框里同时有实心图形（实心标记、图标、高亮）的行，会从该图形取粗细和字体，被画成笔画断裂的粗衬线字体。现在这类图形不再决定粗细和字体。
- 本地文字识别直接使用每个识别模型最新安装的副本而不做核对，因此未装完的新副本会遮住可用的旧副本，被原地改成同样大小、不同内容的模型文件也照常加载（并仍显示为已安装）。现在每个模型文件都按记录的 SHA-256 核对（文件改动后核对一次，而不是每次启动都核对）；核对不通过的副本不会被使用，改用最新的完好副本，该副本显示为已损坏，并在“活动”中记录一次原因。核对在后台读取文件，期间窗口保持响应。
- PaddleOCR-VL 读到它没有对应字符的符号（图标、方框）时，有时会返回不是文字的字节，例如一个字符的残片；该文字块会被当作无效回答而失败，所在区域改由 CPU 重新读取。现在模型只会接着生成能保持文字有效的词元，因此会给出它认为最可能的可读结果。
- 覆盖层持续拒收每批的最终译文时，每批的错误都会留在内存中，问题直到停止翻译时才显示。现在第一次出现时就会报告，重复出现只在同一条记录下计数，停止时不再重复报告。
- 设为备用或润色步骤的本地模型在开始翻译时就被加载，整个会话一直占用内存和显存，即使首选翻译从未失败。现在开始时只加载各行首先使用的翻译；备用或润色模型在第一次需要时才加载（在 RTX 4080 上那一行会慢约 8 到 11 秒），闲置 60 秒后卸载。
- 本地文字识别只按安装时写下的记录核对模型文件，因此文件和记录在安装后都被改动的模型仍会被使用。现在模型文件按签名的模型列表核对；不符的模型不会被使用，并在“活动”中记录一次原因。
- 带标题栏的窗口（浏览器、窗口模式的游戏）里，窗口自己的标题会被当作游戏文字识别并翻译。现在只截取窗口内容，窗口自绘的标题栏也不算在内；译文位置不变。无边框和全屏游戏不受影响。
- 图片旁的说明文字（网页上的图注）翻译后，周围仍露出部分原文，链接尤其明显，图片的颜色也被抹进还原的背景里。现在框旁的图片边缘、边框线或相邻的行不再被当作擦除原文所用的背景，改用说明文字本身的纯色背景。
- 带彩色亚像素边缘的小号文字（显示缩放为 125% 时常见）的译文曾被画成这些边缘的颜色，如橙色或浅蓝色，而不是文字本身的颜色。现在文字颜色取能解释字形大部分墨迹（含边缘）的那一种。
- 翻译过程中每次修改设置后，译文都会消失约 2 秒才重新出现：覆盖层被清空，用来擦除原文的已截取背景被丢弃，所有行都要重新翻译后才会绘制。现在译文会一直保留到新译文就绪，没有移动的文字区域也会保留已截取的背景。
- 窗口刚打开时会卡住半秒或更久：这时在读取已保存的配置，第 1 步的窗口列表也在截取缩略图。现在这些都在后台进行；测试识别、测试本地翻译服务或开始翻译时可能触发的模型文件核对也在后台进行。

## 0.3.5

### English

**Better local models**
- Local text recognition reads with PaddleOCR-VL 1.6 on the graphics card. Without a usable graphics card it reads with PP-OCRv6 on the CPU, and the running page says so.
- The default local translator is now Hy-MT3-1.8B. Hy-MT3-7B is available for the best quality and needs about 5.5 GB of graphics memory. Hy-MT2 and PP-OCRv6 medium are no longer offered.
- Recognition and translation share one model process on one graphics card, about 4.3 GB together. The graphics card with the most memory is chosen before any driver loads.
- In step 3, **Download and start** fetches every local model in one go.

**Faster**
- When a second area changes at the same time, its local translation no longer waits about three seconds behind the first.
- An unchanged screen is no longer read twice before it is translated.
- With local models, new text is translated on screen about 0.1 s sooner: the confirming second look is taken as soon as it is due, wrapped dialogue lines are read one by one instead of twice, and a fading translation no longer holds up the next one.
- With local models on the graphics card, a new line after a pause is read and translated about 0.2 s sooner: while translation runs, the model process keeps the graphics card from dropping to its idle clocks (an RTX 4080 drew 30 to 70 W more while the screen showed no new text; it stops after 1 minute without new text).

**Vertical text**
- The columns of a vertical passage are translated together as one text instead of column by column. The translation is laid out horizontally over the columns and does not shrink below a readable size.

**Fixes**
- On PCs with an AMD integrated GPU beside another graphics card, the local model process no longer crashes in the AMD driver.
- The app no longer closes when it checks the local models a second time.
- If the engine's event queue overflows, the engine now restarts, and the page shows **Starting…** while it does. Before, it stopped translating while still showing it was running.

### 简体中文

**本地模型更好用**
- 本地文字识别改用显卡上的 PaddleOCR-VL 1.6。没有可用显卡时改用 CPU 上的 PP-OCRv6，并在运行页面上说明。
- 默认本地翻译模型改为 Hy-MT3-1.8B。追求最佳质量可选用 Hy-MT3-7B，约需 5.5 GB 显存。不再提供 Hy-MT2 和 PP-OCRv6 medium。
- 识别和翻译放在同一个模型进程里、用同一张显卡，合计约 4.3 GB 显存。程序在加载任何显卡驱动之前，先选出显存最大的显卡。
- 第 3 步的“下载并开始”会一次下载全部本地模型。

**更快**
- 两个区域同时变化时，第二个区域的本地翻译不再排在第一个后面等大约 3 秒。
- 画面没有变化时，不再识别两遍才开始翻译。
- 使用本地模型时，新文字的译文出现在屏幕上约快 0.1 秒：用于确认的第二次查看一到时间就进行；换行的对话逐行识别，不再识别两遍；正在淡入的译文不再拖住下一条译文。
- 在显卡上使用本地模型时，停顿之后出现的新文字识别和翻译约快 0.2 秒：翻译运行期间，模型进程让显卡不降到空闲频率（画面没有新文字时，RTX 4080 多耗 30 到 70 W；1 分钟没有新文字后停止）。

**竖排文字**
- 竖排段落的各列合成一段一起翻译，不再逐列翻译。译文在原来那几列的位置上横排显示，字号不会缩到看不清。

**修复**
- 在 AMD 核显和另一张显卡并存的电脑上，本地模型进程不再因 AMD 驱动崩溃。
- 第二次检查本地模型时，应用不再自动退出。
- 引擎事件队列溢出时，引擎现在会自动重启，重启期间页面显示“正在启动…”。以前它会停止翻译，页面却仍显示正在运行。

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
