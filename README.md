# Inkling Widget

Inkling Widget is a native Windows desktop widget for local inference. See which models are loaded in RDNA4, llama.cpp, Ollama, and LM Studio. For a monitored Inkling 2 Mini instance, the widget shows context usage, input and output throughput, and activity from Copilot and OpenCode sessions.

## Screenshots

### Compact view

![Compact Inkling Widget showing context usage and live token throughput](docs/widget-preview.png)

### Details view

![Expanded Inkling Widget showing the runtime, VRAM, token limits, and Copilot sessions](docs/widget-details-preview.png)

The screenshots show the widget rendered on Windows with sample data.

## Install

Build the installer using the instructions below, then run `dist\InklingWidget-Setup-0.1.0-x64.exe` on 64-bit Windows 10 or 11. Open **Inkling Widget** from the Start menu.

The installer puts the compiled C# widget and backend in one executable and installs it for your account without administrator access. Logs and runtime state stay in `%LOCALAPPDATA%\InklingWidget\state` after uninstall.

### Connect Inkling 2 Mini

The model list works with supported runtimes that are already running. To start and stop Inkling 2 Mini from the widget, configure your existing `ie-serve.exe` and its model files. The engine listens on loopback port 8090 and the relay listens on 8091. The relay uses the API key from the **Local llama.cpp (compact tools)** group in `%APPDATA%\Code\User\chatLanguageModels.json`, or `INKLING_WIDGET_RELAY_KEY` if that group has no key. Use a random key of at least 32 characters.

Set the following Windows user environment variables for your installation, then reopen the widget. Use direct engine arguments or a launcher that starts only the engine. The widget starts and owns the relay.

| Variable | What to set |
| --- | --- |
| `INKLING_WIDGET_ENGINE` | Full path to `ie-serve.exe` |
| `INKLING_WIDGET_ENGINE_ARGUMENTS` | JSON array of argument strings for direct engine launch |
| `INKLING_WIDGET_INKLING_DIR` | Directory containing `start-inkling-rdna4.ps1` when using an existing launcher |
| `INKLING_WIDGET_PROMPT_CACHE` | Optional private local SSD directory for the managed engine's prompt checkpoints |

#### Live context loading

The [RDNA4 prefill patch](engine-patches/rdna4-prefill-progress.patch) lets the engine report how much context is already loaded while it works. This drives the progress bar, loaded token count, and live input throughput. The engine includes cached tokens in the loaded count and measures throughput using freshly computed tokens.

Apply the patch to [rdna4-amd-infer revision `90c7d21`](https://github.com/SaloQT/rdna4-amd-infer/tree/90c7d2193cfe75249b1122ec4044403330ae15e0), then build `ie-serve.exe` with that project's Windows build instructions.

```powershell
git -C "<rdna4-checkout>" apply --whitespace=nowarn "<widget-checkout>/engine-patches/rdna4-prefill-progress.patch"
```

Standalone engines without the patch still supply their final usage metrics.

#### Resuming a chat after another agent runs

The [checkpoint writer patch](engine-patches/rdna4-checkpoint-writer.patch) applies to the same RDNA4 revision. It lets the engine write completed blocks while it copies the next ones from the GPU. The write queue applies backpressure within a single long checkpoint. A snapshot larger than the queue budget proceeds on its own.

```powershell
git -C "<rdna4-checkout>" apply "<widget-checkout>/engine-patches/rdna4-checkpoint-writer.patch"
```

When `INKLING_WIDGET_PROMPT_CACHE` is set, the widget passes the path to its engine with an 8 GB disk budget, no permanent RAM tier, a 125 MB write queue and a 125 MB pinned buffer budget. Cached files contain prompt tokens. An existing engine cache configuration takes precedence. After rebuilding the engine, its `dcache_io_check` test exercises bounded writes, exact restores and concurrent reads and writes. The runtime log reports the prefix length restored on a session switch.

### GPU kernel versions

Open **Details → Kernel** to choose the module for the next Inkling start. The check mark identifies the selection. **(running)** identifies the module confirmed by the engine. While a change is pending the button reads **Next**. Use the existing power button to stop and start the engine when your session is ready. Choose the previous version in the same menu to roll back.

For a new installation, choose **Import versions…** and open the Workbench `rdna4/kernel-versions.json`. The native backend imports the available modules from the Workbench cache or the configured engine, verifies SHA-256, and keeps a local copy. A version with an ellipsis lets you locate a matching compiled `.hsaco`. **Use engine default** restores the installation's normal module resolution. [Workbench kernel catalog](https://github.com/Thejuampi/local-model-workbench/tree/main/rdna4)

### OpenCode Desktop

Open **OpenCode** from the Start menu or desktop shortcut. In a new session, choose **inkling-minimal** from the native agent picker. The bundled configuration makes **inkling-minimal** and **Inkling 2 Mini** the defaults for new sessions where the project has no override. OpenCode sessions appear alongside Copilot sessions under **Details** in the widget. Turn on Inkling in the widget when the engine is off.

For first-time setup, copy [opencode/opencode.jsonc](opencode/opencode.jsonc) to `~/.config/opencode/opencode.jsonc` or merge its entries into that file. Put the widget's local relay key in `~/.config/opencode/.inkling-relay-key`. This works with OpenCode Desktop 2 and its normal session store.

The agent keeps project instructions and native reading, search, editing, terminal, and question tools. Terminal commands require approval. The model provides a 256K context window with 24K reserved for output. Initial token usage varies with the project instructions and first message.

## Project layout

| Folder | Contents |
| --- | --- |
| `widget/` | WinForms interface and application manifest |
| `backend/` | Model inventory, telemetry, Inkling supervision, and inference relay in C# |
| `installer/` | Build scripts and Inno Setup configuration |
| `opencode/` | Native OpenCode Desktop profile |
| `engine-patches/` | Optional source patch for live RDNA4 prefill telemetry |
| `tests/` | Backend and native UI checks |
| `docs/` | Screenshots |
| `dist/` | Generated installer |
| `state/` | Logs and runtime state when running the widget from the project |

## Build and test the widget

Run these commands from the project root with Windows PowerShell. The build writes `InklingWidget.exe` to the project root. Python and Pillow are used by the optional render check.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build-widget.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\check-native.ps1
python -B -m tests.check_widget_render .\InklingWidget.exe .\dist\render-check
```

The optional live inventory check takes paths to `llama-server.exe` and two compatible GGUF test models as arguments.

```powershell
python -B -m tests.check_inventory "<llama-server>" "<llama-test-model>" "<qwen-test-model>"
```

Enable the repository's publication check after cloning.

```powershell
git config core.hooksPath .githooks
python -B scripts/check_outgoing.py --base origin/main
```

## Build the installer

With Windows PowerShell and Inno Setup 6 or 7 installed, run this command from the project root. [Download Inno Setup](https://jrsoftware.org/isdl.php)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

The script compiles the widget and backend with the Windows .NET Framework compiler and writes the installer to `dist`. Use `-Version` to set the installer version or `-InnoCompiler` to supply the path to `ISCC.exe`.
