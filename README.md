# Roman

**An offline voice assistant for Windows that understands what you *mean*, not just what you say.**

Say **"Hey Roman"** (or press **Ctrl+Alt+R**), wait for the beep, and talk:

> "volume 40" · "open Spotify" · "connect to my speaker" · "play Thriller on Apple Music" ·
> "answer this question" · "fix this" · "translate this to Hindi" · "minimize everything" ·
> "remind me in 20 minutes to call mom" · "install Discord" · "who wrote Hamlet?" ·
> "open Notion, then set the volume to 20, then connect the earbuds"

Roman is a small tray program. Your voice is turned into text on your own PC (Whisper), a rule engine and a local language model
(Qwen3-4B) decide what you meant, and Roman does it. **Nothing you say, read or copy leaves your computer.** The only thing Roman ever does
on the internet is install an app, and only when you ask it to.

![License: MIT](https://img.shields.io/badge/license-MIT-green) ![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-blue) ![.NET 8](https://img.shields.io/badge/.NET-8-purple) ![offline](https://img.shields.io/badge/runs-offline-green)

---

## What it can do

| | |
|---|---|
| **Sound & media** | volume (any wording), mute, play/pause/next/previous for Spotify, YouTube and anything in the Windows media overlay |
| **Radios & devices** | Wi-Fi / Bluetooth on and off, **connect / disconnect a paired Bluetooth device by name** |
| **Apps & folders** | open **any** Start-menu app or **any folder** on your drives ("open documents", "go to downloads") - learns which same-named folder you mean |
| **Apple Music** | "play Michael Jackson on Apple Music" - drives the Apple Music app for you |
| **Voice typing** | dictate into any window, with spoken punctuation, "new line", "delete that", and "reply to this" |
| **Selected text** | highlight text, say "fix this", "make this formal", "translate this to Hindi" - it is replaced in place |
| **Clipboard tools** | summarize, explain, translate, rewrite, fix grammar, plain text, upper/lower, restore the clipboard |
| **Questions** | ask anything ("why is the sky blue?") - the built-in model answers on screen, no browser |
| **Question on screen** | "answer this question" reads a multiple-choice question (practice tests) and shows the answer |
| **Screen text** | "copy the text from my screen" keeps lines and paragraphs |
| **Windows** | switch to a window, snap left/right, maximize, minimize everything, move to another monitor |
| **Quick answers** | exact maths ("15% of 240"), unit conversion, time in other cities, date, battery, disk space |
| **Timers, reminders, notes, list** | "remind me tomorrow at 9...", "note: buy milk", "add eggs to my list" |
| **Chains & routines** | several things in one breath; teach a **routine** by voice ("remember this as study mode: ...") and undo it with "I'm done" |
| **Install apps** | "install Discord" - Microsoft Store first, then the Windows Package Manager catalog, after you say yes |
| **Learns from you** | remembers sentences it had to work out, promotes apps you open often, learns your folders |

It is **Whisper-first**: Windows' built-in recognizer only notices the wake word; everything you say is transcribed by OpenAI's Whisper
(`small.en`) running locally - on your **graphics card** when you have one (about 0.2 s per command), otherwise on the CPU.

## Install (about 10 minutes)

**Requirements:** 64-bit Windows 10 (2004+) or Windows 11, a microphone, 8 GB RAM or more, ~3.5 GB free disk space.
A graphics card with Vulkan support (NVIDIA / AMD / Intel Arc) is optional but makes it ~6-10x faster.

1. Go to the **[latest release](../../releases/latest)** and download **`RomanSetup-2.3.1.msi`** (574 MB: the program, the Whisper speech model and the engines).
2. Double-click it. Windows SmartScreen may say *"Unknown publisher"* (the installer is not code-signed): click **More info -> Run anyway**.
   No administrator rights are needed; it installs for your user only (`%LOCALAPPDATA%\Programs\Roman`).
3. Tick **"Start Roman now"** on the last page. A small Roman icon appears next to the clock.
4. *(Recommended)* Get **Roman Brain**, the offline language model (2.4 GB), so Roman understands loose wording, answers questions and rewrites text.
   Download **`Get-RomanBrain.cmd`** and **`Get-RomanBrain.ps1`** from the same release into one folder and double-click `Get-RomanBrain.cmd`.
   It downloads the model from Hugging Face, **verifies its SHA-256 checksum**, and puts it next to Roman. Then right-click the tray icon -> **Exit**, and start Roman again from the Start menu.
5. Say **"Hey Roman"**, wait for the beep, then **"volume 50"**.

Full step-by-step with screenshots-in-words, offline installs, upgrading and uninstalling: **[docs/INSTALL.md](docs/INSTALL.md)**.

## Documentation

| Document | What is in it |
|---|---|
| **[docs/MANUAL.md](docs/MANUAL.md)** | **The complete manual**: how a command travels from your voice to an action, every feature in detail, the GPU guard, safety design, configuration, data files, troubleshooting |
| [docs/INSTALL.md](docs/INSTALL.md) | Installing, offline installation, first-run checks, upgrading, uninstalling |
| [docs/BUILDING.md](docs/BUILDING.md) | Building Roman and the installer from source |
| [installer/README.txt](installer/README.txt) | The short "what can I say" cheat sheet that ships inside the installer |
| [installer/THIRD-PARTY-NOTICES.txt](installer/THIRD-PARTY-NOTICES.txt) | Licenses of everything Roman is built on |

## Privacy and safety in one paragraph

Roman runs fully offline except for app installs. Speech, understanding, answers, OCR and translation all happen on your PC. Your microphone is
only used by Windows' speech recognizer and Whisper; audio is never saved. What you dictate, read from the screen, copy, note or ask is **never written to Roman's log**.
The language model can only choose from a fixed list of Roman's own actions - it can never lock, sleep, close programs, shut down or delete anything; those run only on their exact phrase.
Installing an app always asks for your "yes" first. See [the safety chapter of the manual](docs/MANUAL.md#14-safety-model).

## Build from source

```powershell
git clone https://github.com/Solus-ophiuchus/Roman.git
cd Roman
dotnet build -c Release            # needs the .NET 8 SDK
```

See [docs/BUILDING.md](docs/BUILDING.md) for running, the installer build (WiX 5) and the test hooks.

## Status

Roman is a personal project that has grown into a daily driver. It was developed and tested on one Windows 11 laptop (Core Ultra 9, RTX 4050 6 GB).
Several features (Bluetooth connect for some devices, Apple Music, multi-monitor moves) depend on your hardware and apps; the manual says exactly what each one does and does not do.
Issues and pull requests are welcome.

> **Honest limits:** Roman is not a general chatbot - the 4B model knows what it was trained on and is sometimes wrong; the question-on-screen tool is meant for studying and practice, reads text only (no diagrams), and can be wrong on maths-heavy pages.

## License

Roman's own code is released under the [MIT License](LICENSE). It is built on other open-source projects and ships with third-party models, each under its own license (the speech model is MIT, the language model Roman Brain is Apache-2.0) - see [installer/THIRD-PARTY-NOTICES.txt](installer/THIRD-PARTY-NOTICES.txt).
