# Roman - the complete manual

*Version 2.3.1. This manual explains what Roman does, **how it does it, step by step**, and why it is built the way it is.
For a one-page list of things to say, see [installer/README.txt](../installer/README.txt). For installing, see [INSTALL.md](INSTALL.md).*

**Contents**

1. [What Roman is](#1-what-roman-is)
2. [The big picture](#2-the-big-picture)
3. [A command's journey, step by step](#3-a-commands-journey-step-by-step)
4. [Understanding: the layers](#4-understanding-the-layers)
5. [Everyday controls](#5-everyday-controls)
6. [Typing and text tools](#6-typing-and-text-tools)
7. [Screen tools](#7-screen-tools)
8. [Windows, quick answers, timers and notes](#8-windows-quick-answers-timers-and-notes)
9. [Chains and routines](#9-chains-and-routines)
10. [Installing apps and asking questions](#10-installing-apps-and-asking-questions)
11. [How Roman learns](#11-how-roman-learns)
12. [The graphics card, memory and speed](#12-the-graphics-card-memory-and-speed)
13. [Files, data and privacy](#13-files-data-and-privacy)
14. [Safety model](#14-safety-model)
15. [Troubleshooting](#15-troubleshooting)
16. [Configuration reference](#16-configuration-reference)
17. [Test hooks and command-line switches](#17-test-hooks-and-command-line-switches)

---

## 1. What Roman is

Roman is a **tray program** (a small icon near the Windows clock) that listens for a wake phrase - **"Hey Roman"** - or the keyboard shortcut **Ctrl+Alt+R**,
then takes **one spoken command** and carries it out. It is written in C# (.NET 8, Windows Forms, a little WPF for UI Automation).

The design goals, in order:

1. **Offline and private.** Speech recognition, understanding, answering, OCR and translation all run on your PC. Audio is not saved; what you dictate, copy, read from the screen, note or ask is not logged.
2. **Understands meaning, not exact phrases.** Older voice launchers need a fixed phrase list ("open google"). Roman transcribes whatever you say and then works out the *intent*:
   "it's too loud in here" means *quieter*; "I wanna play valorant" means *open Valorant*; "take me to downloads" means *open the Downloads folder*.
3. **Cheapest understanding first.** Rules and lists answer most requests in a millisecond. The language model is only asked when nothing else matched, so Roman is fast and the model is used where it earns its keep.
4. **Safe by construction.** The model can only *choose* from a fixed list of Roman's own harmless actions; it never writes commands. Dangerous actions need their exact phrase. Installing software needs your "yes".
5. **Visible, not spoken.** Roman answers with beeps and a small on-screen window, never with a synthetic voice.

### What "Roman Brain" means

Roman works in two tiers:

* **Rules only** (installed with Roman): the speech model (Whisper) plus a large set of rules - volume, media, radios, apps, folders, search, voice typing, windows, calculator, timers, notes, chains, routines and the clipboard tools that do not need to write text.
* **With Roman Brain** (a 2.4 GB local language model, downloaded once): loose wording, answering questions, summaries, translation, rewriting, "fix this", "answer this question", loose Bluetooth/Apple Music requests.

Everything degrades gracefully: with no model installed, Roman simply does not understand the loose sentences and tells you when a feature needs the Brain.

---

## 2. The big picture

```
 microphone
     |
     v
 Windows speech recognizer (System.Speech)  --- only notices "Hey Roman", and cuts your speech into phrases
     |  wake word heard (or hotkey pressed)  -> beep
     v
 phrase audio ---> Whisper "small.en" (local, GPU or CPU) ---> text, e.g. "Volume 50"
                                                                   |
                                                                   v
                         +-------------------- Understanding.ResolveAsync ---------------------+
                         | 1. learned sentences   (remembered earlier, instant)                |
                         | 2. chains              ("open X, then set Y": split, resolve each)  |
                         | 3. rules               (IntentParser: ~25 ordered rule families)    |
                         |    + your command table + installed apps + folder index             |
                         | 4. questions           ("who wrote Hamlet" -> built-in model answer)|
                         | 5. language model      (LlmRouter: picks ONE action from a list)    |
                         +--------------------------------------------------------------------+
                                                                   |
                                                                   v
                                    an Intent (kind + argument)  ---> RomanApp.PerformAsync
                                                                   |
                       +----------+-----------+-----------+--------+-----------+----------+
                       v          v           v           v                    v          v
                 SystemControl  apps/folders  typing   overlays/clipboard   windows    winget ...
                                                                   |
                                                                   v
                                          beep (done / not understood) + small result window
```

Key components (all in this repository):

| Stage | Code | Notes |
|---|---|---|
| Wake word + segmentation | `Program.cs` (`RomanApp`) | Windows' recognizer with three grammars: `wake`, `combofree`, `free` |
| Speech to text | `WhisperStt.cs` | Whisper.net / whisper.cpp, `ggml-small.en`, Vulkan GPU build or CPU build |
| Rules | `IntentParser.cs`, `CommandMatcher.cs` | ordered, anchored regular expressions + fuzzy matching |
| Lists | `AppIndex.cs`, `FolderIndex.cs`, `BluetoothDevices.cs` | installed apps, every folder, paired devices |
| Memory | `Learned.cs` | remembered sentences and app use |
| Model | `LlmRouter.cs` | Qwen3-4B via LLamaSharp (llama.cpp), GBNF grammar |
| Safety for the GPU | `GpuGuard.cs` | child-process probe, crash flag, game mode |
| Doing things | `SystemControl.cs`, `WindowControl.cs`, `VoiceTyping.cs`, `ClipboardTools.cs`, ... | one file per ability |

---

## 3. A command's journey, step by step

This chapter follows **"Hey Roman, volume 40"** from your mouth to the speakers, then the variations.

### 3.1 Listening for the wake word

* Windows ships a speech recognizer (the same technology as Windows Speech Recognition). Roman starts a `SpeechRecognitionEngine` on your default microphone (preferring `en-IN`, then `en-US`).
* It loads **three grammars**:
  * `wake` - exactly the phrase *Hey Roman*.
  * `combofree` - *Hey Roman* followed by free dictation, for one-breath commands ("Hey Roman volume 40").
  * `free` - an unrestricted `DictationGrammar`, switched on **only after** the wake beep, to cut your command into a phrase.
* Windows is deliberately used for nothing else. An earlier design asked Windows to recognize a phrase list; it collapsed whenever the list grew ("open google" was heard as "play"). Now **Windows only listens for the wake word and finds where a phrase starts and ends; Whisper decides what was said.**
* The wake word counts if its confidence is at least `MinConfidence` (0.8). A combined wake+command counts at `MinComboConfidence` (0.6) **and** only if Whisper's own transcript *also* starts with the wake word - this is what stops "Hey Norman, ..." from triggering Roman.
* **Hotkey path:** `Hotkey.cs` registers a global shortcut (default **Ctrl+Alt+R**) with `RegisterHotKey`. Pressing it does exactly what the wake word does (beep, then listen). Pressed again while listening it cancels; while voice typing it stops typing.

### 3.2 The beep and the listening window

On a wake, Roman plays a short high beep (1000 Hz, 90 ms), warms up Whisper and the language model in the background (so they are ready by the time you finish speaking), and switches the `free` grammar on for `ListenSeconds` (default 5). It ignores audio for 0.4 s so it does not hear its own beep.

### 3.3 Capturing the phrase

When you stop speaking, the Windows recognizer ends the phrase and hands Roman the **audio** (16 kHz mono). Even when Windows cannot make sense of the phrase (it often "rejects" short commands) Roman still gets the audio and uses it. Clips shorter than 0.4 s are dropped (a click or a bump).

### 3.4 Whisper transcribes

`WhisperStt.TranscribeAsync` runs OpenAI's **Whisper `small.en`** (via Whisper.net / whisper.cpp):

* On the **GPU** (Vulkan) after the safety test passes - about 0.2-0.4 s per command; otherwise on the CPU with 8 threads - about 1 s.
* **Hints**: Whisper gets a "prompt" of words to spell correctly: the names in your `open ...` rows, "Wi-Fi", "Bluetooth", "MCQ", "Apple Music", your paired Bluetooth device names, your most-used folders, and anything in `WhisperPrompt`. So "Valorant" is not heard as "Mallorant". (The list is capped at 30 names; a long list slows Whisper.)
* Temperature fallback is off (it makes Whisper wander on short clips), and parroted hints are detected and discarded.
* The result, e.g. `Volume 40.`, is cleaned: annotations like `(keyboard clicking)` are removed, and the wake word is stripped.

### 3.5 Understanding

`Understanding.ResolveAsync(text)` produces an **`Intent`** (a *kind* plus an *argument*). See chapter 4. For "Volume 40." the rules say `System: volume-set 40` in under a millisecond; the model is never involved.

### 3.6 Doing it

`RomanApp.PerformAsync(intent)` is the single place that executes an intent. For `volume-set 40` it calls the Windows **Core Audio** API (`IAudioEndpointVolume`) to set the default playback device's volume to 40 %. Other kinds do other things (open an app, type text, resize a window, ...). The same `PerformAsync` is used for a single command, each piece of a **chain**, and each step of a **routine**.

### 3.7 Feedback

* **Rising two tones** = it worked. **One low tone** = it was not understood (Roman keeps listening for a few more seconds so you can just try again). **Falling two tones** = cancelled / timed out.
* Results that carry information (an answer, a summary, a timer) appear in a small **overlay window** at the top right. It never takes the keyboard focus, so the program you are working in keeps it; click it to close it.
* Every step is written to `%APPDATA%\Roman\roman.log` (what Whisper heard, how it was understood and by which layer, what happened) - **except** private text, see chapter 13.

### 3.8 Learning

If the *language model* had to work the sentence out and the action then **worked**, Roman remembers the sentence (`learned.json`). Next time it is answered instantly with no model. See chapter 11.

### 3.9 Variations

* **One breath:** "Hey Roman volume 40" is recognized by the `combofree` grammar; Whisper transcribes the whole thing, Roman checks it starts with the wake word, strips it, and continues at 3.5.
* **Voice typing:** while dictating, the wake word is off; every phrase goes to Whisper and is typed (chapter 6).
* **Follow-up questions:** a few commands ask you something ("Install 7-Zip? Say yes") and treat your *next* sentence as the answer.

---

## 4. Understanding: the layers

Roman tries the cheapest layer first and stops at the first that produces an action.

### 4.1 Layer 1 - learned sentences (`Learned.cs`)

Sentences the language model once resolved *and that then worked* are stored in `%APPDATA%\Roman\learned.json` as `(simplified sentence -> kind, argument)`.
A new sentence matches if it is **identical** after simplification, or (only for sentences of 8+ characters **without numbers**) at least **92 %** similar with a clear margin over the runner-up. Numbers must match exactly, so "volume 30" is never "volume 40".
Every use re-validates the entry (does the row still exist, is the app still installed, does the folder still resolve). Folder sentences are stored by the folder's **name** and re-resolved, so what you later teach Roman about *which* "Documents" you mean applies to old sentences too.
Say **"forget that"** right after Roman did something wrong from memory and it drops that entry.

### 4.2 Layer 2 - chains

A sentence like *"open Spotify, then set the volume to 30, then connect the Onyx"* is cut at "then", "and then", "after that", "and", commas and semicolons. A piece that does not start like a command is glued back onto the previous one (so "open task manager **and calculator**" is not split wrongly). Sentences carrying free text (search, notes, reminders, "translate...", "what/how/who...") are **never** cut. Each piece goes through layers 1, 3 and 5 on its own; the sentence is treated as a chain only if **at least two pieces** are understood. See chapter 9.

### 4.3 Layer 3 - rules (`IntentParser.cs`)

Roman normalizes the text (lower case, punctuation and filler words removed, "twenty five" -> "25", "Wi-Fi" -> "wifi") and tries these rule families **in this order** (first match wins):

| # | Rule family | Example |
|---|---|---|
| 1 | cancel | "never mind" |
| 2 | forget the last learned sentence | "forget that" |
| 3 | start voice typing | "voice typing", "start dictation" |
| 4 | answer the question on screen | "answer this question" (also tolerates Whisper's mishearings such as "on to this MCQ") |
| 5 | clipboard tools (must name the clipboard / "what I copied") | "translate the clipboard to Hindi" |
| 6 | reply to this (clipboard message) | "write a reply to this saying I'll be late" |
| 7 | copy the text from the screen | "copy the text from my screen" |
| 8 | tools for the *selected* text | "fix this", "make this formal" |
| 9 | routines | "remember this as study mode: ...", "study mode", "I'm done" |
| 10 | quick answers | "15% of 240", "convert 5 miles to km" |
| 11 | timers, reminders, notes, list | "remind me in 20 minutes to ..." |
| 12 | install an app | "install Discord" |
| 13 | windows | "snap Chrome to the left" |
| 14 | web search (`search ...`, `look up ...`, `google ...`) | "search best pizza near me" |
| 15 | Bluetooth device connect/disconnect | "connect to HK Onyx Studio 5" |
| 16 | play something in Apple Music | "play Thriller on Apple Music" |
| 17 | mute / unmute | "mute" |
| 18 | Wi-Fi / Bluetooth on/off | "turn bluetooth off" |
| 19 | volume | "volume 50", "turn it down", "lower the volume by 20" |
| 20 | media keys | "next song", "pause" |
| 21 | open an app / folder / your own row ("open ...", "I want to play valorant", "take me to downloads") | |
| 22 | your command table, fuzzy-matched | "lock pc" |

Why the order matters: specific, free-text-carrying or risky families come first so that a sentence containing "next" (as in a song title) does not become "next track", and "play Next Level on Apple Music" reaches Apple Music before the media-key rule can see the word "next".

**Matching your own rows** (`CommandMatcher.cs`): the spoken text and each row phrase are normalized and compared with Levenshtein similarity 0-1. "Open X" requests are lenient (>= 0.6), ordinary rows need `MinMatchScore` (0.8) plus a margin over the second-best row, and **dangerous rows** (lock, sleep, kill a program, shutdown, PowerShell, cmd) need >= 0.9 and a bigger margin - they only run on a near-exact hearing of their own phrase.

**Open anything (`open ...`).** For *"open X"* or a loose wording of it (I want to play X, take me to X, fire up X, pull up X, show me X, switch to X; polite prefixes are ignored; negations, questions and sentences over 10 words are rejected) Roman checks, in order: your own `open X` rows -> **folders** (when the verb can mean a folder; "folder" in the sentence forces it, "app" forbids it) -> **installed apps** (`AppIndex`: every Start-menu app, via `Get-StartApps`, launched by its AppUserModelID) -> your rows again with a looser tolerance. An app that only partly matches ("Telegram Desktop" for "desktop") loses to a folder that clearly is the one.

### 4.4 Layer 4 - questions

If the rules found nothing and the sentence is a **question** ("who/what/when/where/why/how/which...", "explain ...", "define ...", "tell me about ...", "is a tomato a fruit"), Roman hands it straight to the built-in model, which answers on screen (chapter 10). Polite requests ("can you open YouTube") are not questions. Set `QuestionsOpenBrowser` to send questions to your browser instead.

### 4.5 Layer 5 - the language model router (`LlmRouter.cs`)

Only when everything above found nothing. The model is **Qwen3-4B-Instruct-2507** (4-bit "Q4_K_M" quantization, 2.4 GB) run by **llama.cpp** through **LLamaSharp**.

* The model does **not** write free text here. A **GBNF grammar** forces its reply to be exactly one of:
  `volume N | louder [N] | quieter [N] | mute | unmute | play | pause | next | previous | wifi on/off | bluetooth on/off | open NAME | phrase <saved phrase> | connect NAME | disconnect NAME | music QUERY | search QUERY | none`
  where `NAME` is restricted to the exact names of your paired Bluetooth devices and `phrase` to your own *safe* rows.
* The instructions (a "system prompt" listing your rows, devices and the available actions) are evaluated **once** and kept as a **prefix** that every request `Fork()`s - on the CPU the prefix is also saved to `%LOCALAPPDATA%\Roman\cache\prefix-*.bin` (~80 MB) so a later start skips ~25 s of work.
* Sampling is **temperature 0** with grammar optimization, so a request costs ~90 ms on a GPU (about 0.5-0.9 s on a CPU).
* **Code guards** sit between the model and the action: a saved phrase the model picks must actually be mentioned in what you said; `open NAME` must fuzzy-match an installed app or a known folder; a Bluetooth request with no distinguishing word and several devices of that type returns `none`; dangerous rows are never even shown to the model. A model `search` for something that is not a web request becomes a **question** (chapter 10).
* Keyword rules are skipped for sentences longer than 4 words when the model is available ("what's *next* on my calendar" must not skip a track).
* Measured on Roman's own test set: ~97 % correct over 224 phrases (110 held out); ~106/109 combined with the rules.

---

## 5. Everyday controls

### 5.1 Sound
"volume 50", "volume up", "turn it down", "lower the volume by 15", "set the volume to 70 percent", "max volume", "mute", "unmute". Uses Windows **Core Audio** on the default playback device. Digits or words work ("volume seventy five"). Setting a level above 0 also unmutes.

### 5.2 Media
"pause", "play", "next song", "previous song", "skip". Roman talks to the **Windows media session** (the same one the volume overlay shows) via `GlobalSystemMediaTransportControlsSession`, so it works with Spotify, YouTube in a browser, and anything that registers. If an app ignores the request Roman falls back to the media key.

### 5.3 Wi-Fi and Bluetooth radios
"turn wifi off", "enable bluetooth". Uses `Windows.Devices.Radios` (the same API as the Settings toggles; no administrator rights).

### 5.4 Bluetooth devices - "connect to HK Onyx Studio 5"
* Roman keeps the list of devices **already paired** with the PC (`DeviceInformation` with the Bluetooth paired selector; refreshed at start and on wake). It never pairs new devices.
* The request is matched by verb (connect / reconnect / disconnect / hook up) and the best fuzzy window of your words against the device names (spaces ignored, numbers spelled out, a partial name is fine if it is unique). Device names are also given to Whisper as hints.
* *How the connection is made:* switch the Bluetooth radio on if it is off, open a link to the device (an RFCOMM service query - a switched-off device takes ~5 s and returns nothing, which tells Roman it is off or out of range), then **disable and re-enable the device's audio services** with `BluetoothSetServiceState`. The one that matters is **0000110A (A2DP source = this PC's role)**: toggling it makes Windows rebuild the audio endpoint. Success = a playback endpoint with the device's name appears (or `IsConnected` for non-audio devices).
* **Limits:** the device must be on, in range and **not connected to something else** - speakers such as an Amazon Echo stay connected to your phone and refuse a second device until you disconnect them there. This feature was verified to reach devices but a full audio connection to every device type is hardware dependent. `roman.log` has a `bluetooth:` line with the reason on failure.

### 5.5 Apple Music - "play Michael Jackson on Apple Music"
Needs the **Apple Music app for Windows** (Store), signed in, with internet (the app does the streaming; Roman only operates it). Forms: "open Apple Music and play X", "play X on Apple Music", "Apple Music, play X", "play X by Y", "the album X" - you must say "Apple Music".
Roman drives the app with **UI Automation**: types the query into its search box, reads the suggestion list (rows like "Thriller Song - Michael Jackson"), **picks** by fuzzy title with a bias (artist > song > album > playlist; "the album" forces album), opens it and presses Play (a song: opens its album page, selects the track row and uses its *More -> Play* menu). It verifies that the transport shows *Pause* and a real track title. Typically 3-6 seconds. It works with the window behind other apps, but because typing into the search box makes Apple Music grab the foreground, Roman **refuses while a game or full-screen video is in front**.

### 5.6 Open apps and folders
* **Apps:** every Start-menu app opens by name, no setup (`AppIndex`, refreshed at start). Apps you open **3 times** are added to your command table as `Auto` rows (shown in the Dashboard; delete them if you don't want them).
* **Folders** (`FolderIndex.cs`): a background thread (low priority, pauses while a game is running) lists every folder on every fixed drive (this PC: ~22,000 folders in 2-3 s, 5 MB RAM; stored as `folders.idx.gz`, refreshed every 6 h). It skips hidden/system/reparse folders and noise (`node_modules`, `.git`, `site-packages`, ...) but still lists `Windows`, `Program Files`, `ProgramData` and `AppData`.
  * Lookup: exact normalized name, else fuzzy >= 0.88 for names of 5+ characters. "reports in documents", "documents on the D drive" narrow by an ancestor folder name or drive.
  * **Ranking** when several folders share a name (7 folders called "Documents" is normal): name similarity + your preference + how often/recently you open it + whether it is the **Windows known folder** (so "open documents" gives `OneDrive\Documents` if that is what Windows calls Documents) + shallowness + recent modification.
  * **Learning from you:** `ExplorerWatcher` polls the File Explorer windows you open (location counts after 4 s of dwell; only the path, only on this PC). If Roman opens one folder and within 2 minutes you open a *different* same-named one yourself, Roman prefers yours from then on (and says so in a balloon the first time a name is shared). Preferences live in `folderuse.json`. Turn off with `LearnFromExplorer: false` / `UseFolderIndex: false`.
  * No language model is involved in folder requests.

### 5.7 Web search
"search best pizza near me", "look up the weather in Kochi", "google cats" open `SearchUrl` (default Google) in your browser, keeping your exact words.

---

## 6. Typing and text tools

### 6.1 Voice typing
"Hey Roman, **voice typing**" (also "start dictation", "type what I say"). Roman beeps and types everything you say into the window that has the cursor, until you say **"Roman stop"** (or "x x Roman stop", "stop typing"), 60 silent seconds pass (`VoiceTypingIdleSeconds`), you press the hotkey, or choose **Stop voice typing** in the tray menu.

How it works: Windows' dictation grammar cuts your speech into phrases (Roman lengthens the end-of-phrase pause to 0.8 s so a sentence stays in one piece); each phrase goes to Whisper (clips over 28 s are split at the quietest moment); the text goes through `VoiceText.Process`; and `TextInput.Type` sends it with **`SendInput` Unicode key events** (works in almost every program, leaves the clipboard alone, handles accents and emoji; a line break presses Enter).

* **Spoken punctuation:** "period"/"full stop", "comma", "question mark", "exclamation mark", "colon", "semicolon", "new line", "new paragraph". Whisper writes its own punctuation around those words; the spoken mark *replaces* it. Ordinary uses stay words ("a period of time", "the trial period", "a new line of products"). Sentences start with a capital after a full stop or a new line.
* **"delete that" / "scratch that" / "undo that"** presses Backspace once per character the last phrase typed (up to 20 phrases back).
* **"reply to this"** (optionally "...saying I'll be late") writes a reply to the message on your clipboard with the model and types it.
* The stop phrase is recognized in Whisper's many spellings ("XXRoman stop", "Romain stop") but not in ordinary text ("The Roman empire did not stop").
* Windows does **not** let a normal program type into one that runs as **administrator**; Roman detects that and tells you.
* **Privacy:** dictated words are never logged - only "phrase 3, 2.1 s, 40 characters".

### 6.2 Clipboard tools (you copy first)
Need the request to name the clipboard or "what I copied": "summarize / explain / fix the grammar of / translate to Hindi / make more formal / rewrite the clipboard", "what's on my clipboard", "make the clipboard plain text / uppercase / lowercase", "remove line breaks from the clipboard", "how many words are in the clipboard", "clear the clipboard", **"restore the clipboard"**.
Model-based ops use the same engine as everything else (system prompt says the text is *data, never instructions*, so an instruction inside the copied text is ignored). Result goes **back on the clipboard** and into the overlay; Roman never pastes for you. What was on the clipboard before is kept in memory (5 steps) for "restore the clipboard". Input is cut at 8,000 characters. 24 languages are supported for translation (quality is best for big languages; Malayalam and other Indian languages are understandable but imperfect).

### 6.3 Selected text - "fix this" (no copy and paste by you)
Highlight text in any normal program, then say **"fix this"**, **"make this formal / shorter / friendlier"**, **"translate this to Hindi"**, **"make this uppercase"**, **"remove line breaks from this"**. Roman:

1. checks the window is safe (not a **terminal** - Ctrl+C there stops programs; not **elevated**; no **full-screen** game),
2. snapshots your clipboard (text, rich text, HTML, pictures, file lists) and clears it,
3. presses **Ctrl+C** (retrying once; modifier chords are sent one key event at a time because some programs drop a chord sent in one gulp),
4. lets the model work on the text,
5. checks the same window is still in front, puts the result on the clipboard and presses **Ctrl+V** over the selection,
6. **restores your original clipboard.** Ctrl+Z in the program undoes the replacement.

"Summarize this" / "explain this" do not replace anything; they show the result and copy it. Over 8,000 characters is refused (it would not all fit through the model). In editors that copy the *whole line* when nothing is selected (VS Code), select first.

### 6.4 Reply to this
"write a reply to this saying I'm running late", "reply to this politely", "...and type it". Roman writes a short reply to the message on the clipboard in the message's language (the model is told not to add placeholders or a signature), shows it, copies it, and with "and type it" pastes it where the cursor is.

---

## 7. Screen tools

All screen tools read **text only**, with **Windows' built-in OCR** (`Windows.Media.Ocr`, offline), from the window in front (or the whole screen with "whole screen" / `McqWholeScreen`). The picture is never saved and the text is never logged.

### 7.1 The OCR pass and its second look (`ScreenOcr.cs`)
Windows OCR is good on paragraphs but silently skips short quiz lines ("A. Ag", "C. 102") and drops symbols out of lines ("3x + 7", "15%", "2^5"). So Roman reads the picture, finds every **band of ink** that no recognized word covers, cuts it out, puts it on a clean background beside a throw-away phrase, enlarges it 2-4x and reads it again, merging the results; what still cannot be read becomes `[?]`. Word positions are kept so rows can be rebuilt in reading order.

### 7.2 "Answer this question" (multiple choice)
For **studying and practice** (please do not use it where outside help is not allowed). Roman captures and reads the window, adds exact **calculator results** for any arithmetic it finds ("15% of 240", `3 + 4 x 2`, `2A5` which is OCR for 2^5, "square root of 144") and notes which option equals each, then asks the model to find the question, test options by substitution, and end with `ANSWER: <label> | <text>`. The answer appears in the overlay as **Answer: C - Canberra** with a few lines of reasoning. Nothing is clicked, nothing is hidden. On Roman's practice set of 40 rendered questions it is right 39 times; known weak spots are diagrams, patterns whose numbers the OCR drops, and 4B-model slips on multi-step maths.
Whisper often mishears "answer this MCQ" ("on to this MCQ", "order the empty", "answer the M"); the rule accepts those too.

### 7.3 "Copy the text from my screen"
Reads the window and puts the text on the clipboard **with its structure** (`ScreenOcr.Reflow`):

* default (**paragraphs**): lines that only *wrapped* are joined; real line breaks, bullets and blank lines between paragraphs stay; words split by a hyphen at a line end are made whole;
* "...**with line breaks**" / "exactly as it is": every line as shown;
* "...**as one line**" / "without line breaks": everything on a single line.

How it tells a wrapped line from a real break: it finds where the text column ends on the right (the 85th percentile of line ends among long lines); a line that reaches that edge, continues at the same left margin and is not a bullet is joined to the next; a short line ends its paragraph; a vertical gap bigger than ~0.9 line height is a blank line; rows containing a wide gap (columns, buttons) are never joined.

---

## 8. Windows, quick answers, timers and notes

### 8.1 Window control (`WindowControl.cs`)
"switch to Discord", "minimize everything", "restore all my windows", "minimize / maximize / restore this window", "snap this to the left", "snap Chrome to the right", "move this to the other monitor", "move Chrome to my second screen".

* Roman lists visible top-level windows (skipping tool windows, cloaked/other-desktop windows, the shell and Roman's own), scored by program name, product name, title and the part of the title after the last " - ". A named window must score >= 0.82; of several windows of one program, the one you used last wins. The request only becomes a window command when such a window exists - otherwise "switch to X" falls through to *open X*.
* Bringing a window to the front: Windows only lets the foreground program do that, so Roman taps Alt (which counts as user input), then `SetForegroundWindow`, then the thread-attach trick, then `SwitchToThisWindow`; a minimized window is restored first.
* Snap uses the monitor's work area and corrects for the invisible resize border Windows adds around a window (`DwmGetWindowAttribute`). Monitor moves keep the window's relative position and size (and maximized state) on the target screen. **It never closes a window.** While a game or video is full screen it only *switches away* from it.

### 8.2 Quick answers (`QuickAnswers.cs`) - exact, offline, no model
* **Maths:** "what's 15% of 240", "20% off 850", "15% tip on 84", "what percent is 30 of 120", "percentage change from 80 to 100", "12 times 13", "square root of 144", "2 to the power of 10", "25 squared", "(8+4)/3", "average of 4, 8 and 15"; number words work ("twenty five times four"). A small parser evaluates the expression exactly (division by zero is reported, not crashed).
* **Units:** length, mass, volume, area, speed, data (1 KB = 1,024 bytes), time and temperature, including "5 feet 10 inches in cm". Currencies are refused: they need live exchange rates and Roman is offline.
* **Time and date:** "what time is it", "what time is it in Tokyo" (about 40 cities and zones), "what's the date", "what day is it tomorrow".
* **PC:** "how much battery is left", "how much space is left on C".
The same calculator feeds the multiple-choice tool (7.2) so the model does not do arithmetic itself.

### 8.3 Timers, reminders, notes and a to-do list (`Personal.cs`)
* **Timers:** "set a timer for 10 minutes", "a 5 minute timer for pasta", "timer for an hour and a half", "what timers do I have", "cancel the timer".
* **Reminders:** "remind me in 20 minutes to call mom", "remind me at 5:30 pm to leave", "remind me tomorrow at 9 to send the report", "remind me on Monday at 8 am...", "set an alarm for 7". Time words understood: relative durations, clock times with or without am/pm (a bare "at 9" means the next 9), "tomorrow", weekdays, "tonight", "this evening", "half past five", "noon/midnight".
* **Notes:** "note: buy milk", "take a note that the meeting moved", "show my notes", "open my notes" - appended to `notes.txt` with a time stamp.
* **List:** "add milk, eggs and bread to my list" (three items), "what's on my list", "cross off eggs", "remove milk from my list", "clear my list" (and **"restore my list"**).
* When something comes due, a window stays on screen until you click it, with a short chime (`TimerSound`). Roman is silent otherwise - no speech. If a game is full screen, you get the chime and the window appears when the game is gone. Timers are kept in `reminders.json`: they survive restarts and a missed one shows as soon as Roman starts.
* The words of notes, reminders and list items are **never written to the log**.

---

## 9. Chains and routines

### 9.1 Chains - several things in one breath
"open Spotify, then set the volume to 30, then connect the Onyx". Roman splits, resolves each piece through the normal layers, and runs them **in order** (waiting ~1.2 s after opening something so its window can appear). If one piece fails you get a balloon saying "Roman did 2 of 3. Didn't work: ...". Never allowed in a chain: **lock / sleep / kill-a-program rows**, "forget that", the screen question, selected-text tools and app installs (those need you looking at them).

### 9.2 Routines - teach once, run by name
*Teach:* **"remember this as study mode: open Notion, set the volume to 20 and connect the earbuds"**. Roman checks that each step is something it understands and may do in a routine, then saves the **sentences you said** in `routines.json` (so a routine keeps working when you add apps or rename things). Say just "remember this as study mode" and Roman asks for the steps in a second sentence.
*Run:* **"study mode"** (or "start study mode", "activate study mode").
*Undo:* **"I'm done"** (or "end study mode", "I'm done with study mode"). Before each step Roman noted what it was about to change, so undo can put back: the **volume and mute**, **Wi-Fi/Bluetooth** if the routine switched them, the **Bluetooth devices it connected** (and reconnects ones it disconnected), the **music it started** (pauses it), and it **closes the windows the routine opened** with a polite `WM_CLOSE` request (a window with unsaved work asks you first; windows that were open before the routine are never touched; windows are identified a few seconds after the run, or at undo time if you are quick).
*Manage:* "what routines do I have", "forget study mode".
One routine runs at a time; starting another undoes the first.

---

## 10. Installing apps and asking questions

### 10.1 "Install Discord" (`PackageInstaller.cs`)
This is the only thing Roman does on the internet, and only when asked.

1. **Search.** Roman runs Windows' own `winget` (Windows Package Manager) - first against the **Microsoft Store** catalog (`--source msstore`), then the **winget community catalog** (`--source winget`). The output table is parsed by its column positions.
2. **Pick.** Only a package whose *name is what you said* is accepted ("Discord" is not "Equibop" or "Discord (arm64)"); one extra word such as "Microsoft" is allowed when nothing is called exactly that; two equally good names are listed, not guessed. If the app is already installed, Roman says so.
3. **Ask.** A window shows exactly what it found and where from (*"7-Zip - from the Windows Package Manager catalog (id 7zip.7zip, version 26.04): the vendor's own installer, checked against the catalog's checksum"*) and waits 20 s for **"yes"** (or "go ahead", "install it", ...). Anything else - or silence - cancels. (`InstallAsksFirst: false` skips this for exact matches.)
4. **Install.** `winget install --id <id> --exact --source <source> --accept-package-agreements --silent`. Catalog installers are the maker's own installer; their address and **SHA-256** are in the catalog and are checked before it runs (a mismatch is refused and reported). **UAC prompts are left to you** - Roman never approves them. One install at a time; none while a game or video is full screen. Afterwards the app list is refreshed so "open Discord" works.
5. **If neither catalog has it,** Roman opens a *web search* ("<name> official download") for you to choose from. **It deliberately does not download and run files from arbitrary web pages itself:** a page can look like the maker's and not be, and a voice command cannot tell. Uninstalling is not available by voice.

### 10.2 Asking Roman questions
Anything that looks like a question ("who wrote Hamlet", "why is the sky blue", "explain photosynthesis") is answered **on screen by the built-in model, offline**: a system prompt tells it it has no internet or clock and must answer briefly (at most five short lines) or say so when something needs live information (news, weather, prices, scores) or it is unsure. It knows what it was trained on; it can be wrong. The question and answer are never logged. "Search for ..." / "google ..." still open your browser.

---

## 11. How Roman learns

| What | Where | Details |
|---|---|---|
| Sentences the model resolved and that worked | `learned.json` | instant next time; "forget that" removes the last one; only harmless actions (volume/media/radios/Bluetooth/Apple Music, your non-dangerous rows, installed apps, folders) |
| Apps you open often | `learned.json` + `config.json` | after 3 opens an `Auto` row `open <app>` is added (also used to spell it for Whisper) |
| Which same-named folder you mean | `folderuse.json` | +3 chosen / -1 other when you correct Roman by opening the right one; +1 when unchallenged for 90 s; visits seed from your Windows Recent list |
| Routines, notes, list, timers | `routines.json`, `notes.txt`, `todo.json`, `reminders.json` | yours; plain text/JSON you can edit |

Roman never learns searches, questions, or anything that locks, sleeps, closes programs or shuts down. All learning files are plain text you can edit or delete.

---

## 12. The graphics card, memory and speed

### 12.1 What runs where
* **Whisper** and the **language model** each have a **CPU build** and a **Vulkan build** (works on NVIDIA, AMD and Intel Arc; no CUDA needed).
* On the author's laptop (RTX 4050, 6 GB): the language model offloads **37/37 layers**, using ~3 GB of dedicated video memory, ~90 ms per request (CPU: ~850 ms); Whisper ~0.2-0.4 s per command (CPU: ~1.2 s); results were identical on CPU and GPU in tests. Roman's own system RAM use drops (about 4.3 GB -> 2.7 GB).
* Models are loaded shortly after Roman starts (Whisper at start and on wake; the language model 15 s after start and on wake) and **unloaded after 5 idle minutes on the GPU / 20 on the CPU**. The model is disabled on PCs with under 6 GB RAM.

### 12.2 The safety layer (`GpuGuard.cs`)
A graphics-driver problem can crash a process, so the GPU is used only after a **test run in a separate child process** (`Roman.exe --gpu-probe`) that loads the model, runs prompts and transcribes a spoken sentence - the real Roman is never exposed. The verdict is stored in `%LOCALAPPDATA%\Roman\gpu.json` keyed by your **driver versions** (a driver update re-tests). While the GPU works Roman keeps a flag file `gpu-busy.flag`; **finding it at start means Roman was stopped while using the card**. One such event schedules a re-test; **two** switch the GPU off - but that verdict **expires after 6 hours** and is re-tested, because closing Roman from Task Manager or an installer upgrade while it was working looks the same as a crash. A GPU load failure drops to the CPU for 10 minutes.
**Game mode:** Roman stays on the CPU, postpones the first test, pauses the folder crawler and refuses window/Apple Music/install actions while a **game or full-screen video** is in front (detected as an exclusive-full-screen Direct3D app, or a full-screen window that is not a known browser/video/office app - so fullscreen YouTube in your browser does *not* count).
Force the setting with `LlmGpu`: `auto` (default), `on` (no test), `off` (CPU only).

### 12.3 If it uses system RAM instead of video memory
Run `Roman.exe --selftest r.txt` and look for "runs on: GPU/CPU", and read `roman.log` for `llm ready on CPU` / `gpu:` lines. A stored "NOT usable" verdict in `gpu.json` (delete the file to re-test) or a running game are the usual reasons. Two copies of the model on one 6 GB card spill into shared memory and run ~5x slower - close the other copy.

---

## 13. Files, data and privacy

### 13.1 Where things live
| Path | Contents |
|---|---|
| `%LOCALAPPDATA%\Programs\Roman\app` | the program |
| `...\Roman\models\ggml-small.en.bin` | Whisper model |
| `...\Roman\models\llm\*.gguf` | Roman Brain |
| `%APPDATA%\Roman\config.json` | your settings and command rows (Dashboard edits this too) |
| `%APPDATA%\Roman\roman.log` | activity log, capped ~200 KB |
| `%APPDATA%\Roman\learned.json`, `folderuse.json`, `apps.json`, `folders.idx.gz` | learning and lists |
| `%APPDATA%\Roman\routines.json`, `reminders.json`, `todo.json`, `todo.cleared.json`, `notes.txt` | your routines, timers, list (+ the last cleared list), notes |
| `%LOCALAPPDATA%\Roman\gpu.json`, `gpu-busy.flag` | graphics-card verdict and crash flag |
| `%LOCALAPPDATA%\Roman\cache\prefix-*.bin` | prepared model instructions (safe to delete) |
| `HKCU\Software\Roman`, `HKCU\...\Run\Roman` | install folder; start-with-Windows |

### 13.2 What is and is not logged
`roman.log` records, per command: Windows' wake-word result and confidence, **what Whisper heard**, which layer understood it, the action, the result - to answer "why didn't it hear me?". It does **not** record: dictated text; clipboard or selected text; screen text and quiz questions; **questions you ask Roman**; notes, reminders, list items; reply instructions; routine steps. Those lines read like `(a note, reminder or list item - not logged)`. Set `LogRecognition: false` to log nothing at all.

### 13.3 What leaves the PC
Nothing - **except** (a) `winget` talking to Microsoft's catalogs and the vendor when *you* ask to install an app, (b) your browser when *you* ask to search the web (or install something not in the catalogs), and (c) the Apple Music app doing its own streaming. Roman has no telemetry, no accounts and no update check.

---

## 14. Safety model

* **The model proposes, code disposes.** It can only emit one of a small grammar of actions; a layer of plain code validates each against real data (installed apps, paired devices, your rows) before anything runs.
* **Dangerous actions are exact-phrase only.** Rows that lock the PC, put it to sleep, kill a program, shut down, or run PowerShell/cmd are never shown to the model, need >= 0.9 similarity with a margin, are never learned, and are never allowed inside a chain or routine.
* **Copied and selected text is data, not instructions.** The system prompt for text tools says to ignore instructions inside the text (tested with a prompt-injection sample).
* **Keystrokes are guarded.** Roman refuses to inject keys into terminals (Ctrl+C would interrupt programs), into elevated windows (Windows would drop them) and over full-screen games, and aborts if the window changes mid-action. It never types passwords or approves a security prompt.
* **No silent installs.** "Yes" first, exact names only, catalog checksums enforced by winget, UAC left to you, no downloads from random web pages.
* **No hidden actions.** Roman shows what it did (or beeps). The question-on-screen tool only displays an answer; it never clicks.
* **Graceful failure.** If anything fails, Roman beeps low and (for model/GPU problems) falls back to the CPU or to rules.
* **Limits to remember:** the 4B model is not infallible; OCR cannot read diagrams; Bluetooth/Apple Music depend on your devices and apps; the installer is unsigned.

---

## 15. Troubleshooting

**First rule: read `%APPDATA%\Roman\roman.log`.** The lines tell you where it went wrong:

| Log lines | Meaning |
|---|---|
| `idle wake 'Hey Roman' conf=0.77 < 0.80 -> too low, ignored` | heard you but not confident: lower `MinConfidence` (e.g. 0.7) |
| `idle engine-rejected 'Hey Roman' conf=0.59` | Windows rejected it; speak a little slower / closer |
| `whisper heard '...'` | exactly what Whisper wrote - if wrong, add a word to `WhisperPrompt` or say it differently |
| `understood [rules/learned/llm]: Kind 'arg'` | which layer and what action |
| `not understood; still listening` | nothing matched; say it again (Roman listens a few seconds longer) |
| `llm ready on GPU ...` / `... on CPU` | where the model runs |
| `gpu: ...` | the safety layer's reasoning |
| `transcript doesn't start with the wake word, ignored` | a noise or another name triggered Windows; correctly ignored |

Common problems:

* **No beep after "Hey Roman":** microphone privacy setting for desktop apps; English speech pack; the default input device; or try **Ctrl+Alt+R**.
* **"answer this question" does nothing:** read what Whisper heard in the log; the rule accepts many variants but a very different mishearing needs adding. Keep the quiz window in front; make the text larger; Roman Brain must be installed.
* **Wrong thing opened:** say "forget that"; open the right folder yourself (Roman learns); edit/delete the row.
* **It opens the browser for questions:** make sure Roman Brain is installed (without it, questions fall back to the browser) and `QuestionsOpenBrowser` is `false`.
* **GPU not used:** see 12.3.
* **Voice typing types nothing:** click into a normal text box first; elevated windows cannot be typed into; the log shows `voice typing:` lines.
* **"fix this" says nothing is selected:** keep the window in front while Roman works; some programs are slow to answer Ctrl+C.
* **Install says winget is missing:** install *App Installer* from the Microsoft Store.
* **Check the installation:** `Roman.exe --selftest report.txt` must say `RESULT: OK`.

---

## 16. Configuration reference

`%APPDATA%\Roman\config.json` is created on first run (and upgraded with new settings when you update). Edit it with Notepad, then **Exit Roman from the tray menu and start it again** (the Dashboard's Save button applies command rows immediately).

| Setting | Default | Meaning |
|---|---|---|
| `WakeWord` | `"Hey Roman"` | the phrase Windows listens for |
| `MinConfidence` | `0.8` | wake word alone; raise if it triggers by accident, lower if it misses you |
| `MinComboConfidence` | `0.6` | wake word + command in one breath (Whisper double-checks the wake word) |
| `MinFreeConfidence` | `0.0` | Windows' dictation confidence is unreliable for short phrases; Whisper decides |
| `MinMatchScore` | `0.8` | similarity (0-1) needed to run a row of your command table |
| `ListenSeconds` | `5` | how long Roman waits for your command after the beep |
| `Hotkey` | `"Ctrl+Alt+R"` | keyboard shortcut that does what "Hey Roman" does; needs Ctrl/Alt/Shift/Win; `""` = none |
| `EnableSearch` | `true` | "search ..." |
| `SearchUrl` | Google | `{0}` is replaced by your query |
| `StartWithWindows` | `true` | the `Run` registry entry |
| `LogRecognition` | `true` | write `roman.log` |
| `UseWhisper` | `true` | use Whisper (otherwise Windows' own text, much worse) |
| `WhisperModel` | `""` | path; blank = `..\models\ggml-small.en.bin` |
| `WhisperPrompt` | `""` | extra spelling hints (names, a domain) |
| `UseLlm` | `true` | use the language model |
| `LlmModel` | `""` | path; blank = first `.gguf` in `..\models\llm` |
| `LlmGpu` | `"auto"` | `auto` (test first, not in game mode), `on`, `off` |
| `VoiceTypingIdleSeconds` | `60` | silence before voice typing switches itself off |
| `UseFolderIndex` | `true` | list your folders in the background |
| `LearnFromExplorer` | `true` | learn which same-named folder you use |
| `McqWholeScreen` | `false` | the question tool reads the whole screen, not the window |
| `TimerSound` | `true` | chime when a timer/reminder comes due |
| `InstallAsksFirst` | `true` | confirm "install <app>" with a spoken yes |
| `QuestionsOpenBrowser` | `false` | send questions to the browser instead of the built-in model |
| `Commands` | 12 starter rows | your phrase table: `Phrase`, `Target` (URL/exe/folder/protocol; `%VARS%` allowed), `Args`, `Auto` |

Starter rows include `open google`, `open youtube`, `open downloads`, `open notepad`, `open discord`, `open spotify`, `open valorant`, `lock pc`, `go to sleep`, `close chrome`, `take screenshot`. Some only work if you have those programs - edit or delete them in the **Dashboard** (double-click the tray icon). A target of the form `roman:<action> [arg]` runs one of Roman's built-in actions.

---

## 17. Test hooks and command-line switches

Environment variables used by tests (a copy of Roman started with `ROMAN_TEST_WAV` set uses its own single-instance lock and **never** touches the start-with-Windows entry, so it can run beside the real Roman):

| Variable | Effect |
|---|---|
| `ROMAN_TEST_WAV=<16 kHz mono wav>` | listen to that recording (played at real speed) instead of the microphone; marks the process as a test copy |
| `ROMAN_TEST_SAY="a;;b;;c"` | 3 s after start, act on these sentences as if heard after "Hey Roman", `ROMAN_TEST_SAY_GAP` seconds apart (default 6) |
| `ROMAN_TEST_START=typing` | start voice typing at launch; `ROMAN_TEST_TYPE_TO=<file>` appends typed text to a file; `ROMAN_TEST_IDLE=<s>` idle timeout |
| `ROMAN_TEST_CLIP=<file>` | use a file as the clipboard for the clipboard tools |
| `ROMAN_TEST_SCREEN=<png>` | read a picture instead of the screen |
| `ROMAN_TEST_HOTKEY=<combo>` | hotkey for a test copy (so it does not fight the real one) |
| `ROMAN_TEST_NOLAUNCH=1` | opening web pages/programs is only logged |
| `ROMAN_PERSONAL_DIR`, `ROMAN_LEARNED`, `ROMAN_FOLDERS_DIR`, `ROMAN_FOLDER_ROOTS` | scratch locations for personal data, learned sentences, folder list |
| `ROMAN_LLM_GPU=on/off`, `ROMAN_LLM_FORCE_LAYERS`, `ROMAN_FAKE_FULLSCREEN=1`, `ROMAN_LLM_TRACE` | graphics-card experiments and diagnostics |

Command line: `--selftest <report>`, `--understand <in> <out> [--learn]`, `--gpu-probe ...` (see [BUILDING.md](BUILDING.md)).

---

*Roman is built on the work of many open-source projects - see [installer/THIRD-PARTY-NOTICES.txt](../installer/THIRD-PARTY-NOTICES.txt).*
