# Building Roman from source

## Prerequisites

| Tool | Why | Get it |
|---|---|---|
| **.NET 8 SDK** (Windows) | compiles Roman (C#, WinForms + a little WPF for UI Automation) | https://dotnet.microsoft.com/download/dotnet/8.0 |
| **WiX Toolset 5** + extensions | builds the `.msi` (only for the installer) | `dotnet tool install --global wix --version 5.0.2` then `wix extension add --global WixToolset.UI.wixext/5.0.2` and `WixToolset.Util.wixext/5.0.2` |
| The **Whisper model** `ggml-small.en.bin` | speech recognition (465 MB) | https://huggingface.co/ggerganov/whisper.cpp (file `ggml-small.en.bin`, MIT) |
| *(optional)* **Roman Brain** `Qwen3-4B-Instruct-2507-Q4_K_M.gguf` | language model (2.4 GB) | `installer\Get-RomanBrain.ps1` or https://huggingface.co/lmstudio-community/Qwen3-4B-Instruct-2507-GGUF |

Roman's NuGet dependencies restore automatically: `System.Speech`, `Whisper.net` (+ `.Runtime`, `.Runtime.Vulkan`), `LLamaSharp` (+ `.Backend.Cpu`, `.Backend.Vulkan`).

## Run it from source

Roman looks for its models relative to the program folder: `..\models\ggml-small.en.bin` and `..\models\llm\*.gguf`. Easiest layout:

```
C:\dev\Roman\                     <- the repository
C:\Users\you\Roman\app\           <- where you publish the program
C:\Users\you\Roman\models\        <- ggml-small.en.bin   and   llm\Qwen3-...gguf
```

```powershell
# publish the program next to the models (framework-dependent: needs the .NET 8 desktop runtime)
dotnet publish Roman.csproj -c Release -r win-x64 --self-contained false -o $env:USERPROFILE\Roman\app
& $env:USERPROFILE\Roman\app\Roman.exe
```

Or set the model paths explicitly in `%APPDATA%\Roman\config.json`: `"WhisperModel"` and `"LlmModel"`.

Only one copy of Roman runs at a time (a mutex). Stop the old one first (tray icon -> Exit).

### Useful command-line switches

| Command | What it does |
|---|---|
| `Roman.exe --selftest report.txt` | loads Whisper, the language model and the native engines the way a real command would; lists devices, apps, folders; writes `RESULT: OK` or `PROBLEM` |
| `Roman.exe --understand in.txt out.txt [--learn]` | runs each line through the **same** understanding pipeline as a spoken command and writes what Roman *would* do, with timings - perfect for testing wording. `--learn` also remembers what the model decided |
| `Roman.exe --gpu-probe <llm\|-> <whisper\|-> <report>` | internal: the safe graphics-card test, run in a child process |

## Build the installer

```powershell
# the two models must exist (see paths above); then:
powershell -File installer\build.ps1            # version defaults to the one in the script
powershell -File installer\build.ps1 -Version 2.4.0 -ModelDir D:\models -BrainFile D:\models\llm\Qwen3-4B-Instruct-2507-Q4_K_M.gguf
```

What it does (`installer\build.ps1`):

1. `dotnet publish` a **self-contained** win-x64 build (its own .NET runtime inside, so the user needs nothing installed). Removes the ARM64/x86 native folders.
2. Copies the app-local **Visual C++ runtime DLLs** next to **every** native engine folder (Windows resolves a native library's dependencies from its *own* folder first; a clean PC may lack them).
3. Builds `RomanSetup-<version>.msi` with WiX (`installer\Package.wxs`): per-user, wizard UI, Start-menu shortcut, "start with Windows", `MajorUpgrade` (fixed `UpgradeCode`), closes a running Roman, cleans `models\llm\*.gguf` and the language-model cache on uninstall. Runs Windows Installer validation (ICE38/64/91 are suppressed - normal for per-user MSIs).
4. Writes `dist\Roman-<version>\`: the MSI, `Install Roman.cmd` (MSI then Brain), `Install Roman Brain.cmd` (copies a local Brain), `Get Roman Brain.cmd` + `Get-RomanBrain.ps1` (downloads it), `README.txt`, and `SHA256SUMS.txt`.

Why the Brain is not in the MSI: Windows Installer / WiX reject any single file of 2 GiB or more.

To change the version bump `<Version>` in `Roman.csproj` *and* pass `-Version` (or change the default in `build.ps1`). A same-version MSI will not reinstall over itself.

## Project layout

| File | Role |
|---|---|
| `Program.cs` | entry point, `Config`, tray app (`RomanApp`): speech engine, wake word, command flow, all "do it" glue, overlays, dashboard |
| `IntentParser.cs` | rule-based understanding: the ordered list of rules turning text into an `Intent` |
| `Understanding.cs` | the pipeline: learned -> chains -> rules -> questions -> language model |
| `LlmRouter.cs` | local language model (LLamaSharp/llama.cpp): the grammar-constrained router and free-text generation; GPU/CPU loading |
| `WhisperStt.cs` | Whisper transcription (GPU/CPU), audio conversion |
| `GpuGuard.cs` | the graphics-card safety layer (probe in a child process, crash flag, game mode) |
| `CommandMatcher.cs` | fuzzy matching (Levenshtein) of spoken phrases, wake-word check |
| `AppIndex.cs`, `FolderIndex.cs`, `ExplorerWatcher.cs` | installed-apps list; folder list + ranking + learning from File Explorer |
| `Learned.cs` | remembered sentences, app-use counts |
| `SystemControl.cs`, `BluetoothDevices.cs`, `AppleMusic.cs` | volume/mute/media/radios; Bluetooth connect; Apple Music via UI Automation |
| `VoiceTyping.cs` | dictation: spoken punctuation, `SendInput` typing, delete-that, reply |
| `ClipboardTools.cs`, `SelectionTools.cs` | clipboard and selected-text tools (shared text engine) |
| `ScreenQuestion.cs`, `ScreenOcr.cs`, `ScreenText.cs` | screen capture, Windows OCR with recovery, MCQ answering, text copy with line reconstruction, the overlay window |
| `QuickAnswers.cs` | exact calculator, units, time/date/battery/disk |
| `Personal.cs` | timers, reminders, notes, to-do list |
| `Routines.cs` | chains and routines (+ undo) |
| `WindowControl.cs` | switch / snap / minimize / monitor moves |
| `PackageInstaller.cs` | "install <app>" through winget |
| `Hotkey.cs` | the global Ctrl+Alt+R shortcut |
| `TestHooks.cs` | environment-variable switches used by tests (see the manual) |
| `installer\` | WiX package, build script, README shown to users, notices, Brain downloader, icon/art assets |

## Testing notes

There is no unit-test project in the repository; Roman was tested with throw-away harnesses that compile the same source files, plus end-to-end runs of a test copy driven by
environment variables (`ROMAN_TEST_WAV`, `ROMAN_TEST_SAY`, ... listed in the manual's *Test hooks* section). The quickest check of any wording change is `Roman.exe --understand`.
