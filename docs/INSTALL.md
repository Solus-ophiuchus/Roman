# Installing Roman

Roman installs **per user** - no administrator rights, nothing is written outside your own profile (except the Start menu shortcut and the
"start with Windows" entry, both in your own account).

## 1. Before you start

| You need | Notes |
|---|---|
| Windows 10 (version 2004 or newer) or Windows 11, **64-bit** | Check: *Settings -> System -> About*. |
| A microphone | And **Settings -> Privacy & security -> Microphone -> "Let desktop apps access your microphone"** turned **on**. |
| English speech support from Windows | Used *only* to notice "Hey Roman". *Settings -> Time & language -> Language & region -> English (United States) -> Language options -> Speech*. Roman tells you with a balloon if it is missing. |
| 8 GB RAM or more | Roman Brain (the language model) needs about 3 GB while working. On a PC with under 6 GB, Roman leaves it off and still works with its built-in rules. |
| ~3.5 GB free disk | 574 MB installer + 2.4 GB Roman Brain + working space. |
| *(optional)* A Vulkan-capable graphics card | NVIDIA, AMD or Intel Arc. Roman then runs speech recognition and the language model on it (6-10x faster). It tests the card safely first. |
| *(optional)* Internet | Only for downloading the installer / Roman Brain once, and for "install <app>" later. Roman itself works offline. |

## 2. Install Roman

1. Open the repository's **Releases** page and download **`RomanSetup-2.3.1.msi`** (574 MB).
   Optionally verify it: `Get-FileHash .\RomanSetup-2.3.1.msi -Algorithm SHA256` must equal the value in `SHA256SUMS.txt` from the same release.
2. **Double-click** the `.msi`.
   * Windows SmartScreen may warn **"Windows protected your PC - Unknown publisher"**. The installer is not code-signed (a signing certificate costs money and this is a hobby project).
     Click **More info -> Run anyway**. You can inspect everything: the source is in this repository and the installer is built by `installer\build.ps1`.
3. Welcome page -> **Next**. Choose the install folder (default `C:\Users\<you>\AppData\Local\Programs\Roman`) -> **Next** -> **Install**.
4. On the last page leave **"Start Roman now"** ticked -> **Finish**.
5. Look near the clock (you may need to click the **^** arrow): a round Roman icon is the tray icon. First start shows a balloon:
   *"Say 'Hey Roman' (or press Ctrl+Alt+R), wait for the beep, then a command..."*

Roman now works with its **built-in rules** (volume, media, Wi-Fi/Bluetooth, open apps and folders, search, voice typing, timers, notes, window control, calculator, clipboard text tools that need no model...).
To unlock everything that needs understanding or writing (loose wording, questions, translation, rewriting, "answer this question", "fix this"), add **Roman Brain**.

## 3. Add Roman Brain (the offline language model, 2.4 GB)

Roman Brain is `Qwen3-4B-Instruct-2507-Q4_K_M.gguf` (Apache-2.0). It is too big for an installer or a GitHub release, so it is downloaded from its public home on Hugging Face.

**Online (recommended):**

1. From the release page download **`Get Roman Brain.cmd`** *and* **`Get-RomanBrain.ps1`** into the **same folder** (e.g. Downloads).
2. Double-click **`Get Roman Brain.cmd`**. A console window shows a progress bar. It:
   * finds your Roman installation (the installer records it in the registry),
   * checks you have the free disk space,
   * downloads the file **resumably** (if the connection drops, run it again - it continues),
   * verifies the **SHA-256 checksum** (`8cdb57cb...82641fc`) and **refuses and deletes** a file that does not match,
   * moves it to `<Roman folder>\models\llm\`.
3. Restart Roman: right-click the tray icon -> **Exit**, then start **Roman** from the Start menu. Roman loads the model by itself (first start prepares it for ~30 s in the background).

**Offline / from a USB stick:** copy the `.gguf` onto the PC, then in PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File .\Get-RomanBrain.ps1 -FromFile D:\Qwen3-4B-Instruct-2507-Q4_K_M.gguf
```

(Still checksum-verified.) Or simply copy the file into `%LOCALAPPDATA%\Programs\Roman\models\llm\` yourself.
If you installed Roman somewhere else, add `-InstallDir "D:\Apps\Roman"`.

> Windows Installer cannot hold a file of 2 GiB or more, which is why the model is not inside the `.msi`.

## 4. First-run checks (2 minutes)

1. Say **"Hey Roman"**. You should hear **one short high beep**. (No beep? See *Troubleshooting* below.)
2. Say **"volume 30"**. You hear a **rising two-tone** (done) and the volume changes.
3. Say **"Hey Roman"** ... **"what time is it"** - a small window appears top-right with the time.
4. With Roman Brain: **"Hey Roman"** ... **"who wrote Hamlet"** - the answer appears in the same kind of window.
5. Prefer the keyboard? Press **Ctrl+Alt+R** instead of saying "Hey Roman" (change it with `"Hotkey"` in `config.json`).

Beeps: *one short high beep* = listening - *rising two tones* = done - *one low tone* = not understood (it keeps listening a few seconds) - *falling two tones* = cancelled.

**Self-test.** Open Command Prompt and run (replace `report.txt` with any path):

```bat
"%LOCALAPPDATA%\Programs\Roman\app\Roman.exe" --selftest report.txt
```

Then open `report.txt`. It must end with `RESULT: OK` and tells you whether the speech model and the language model load, and whether they run on **GPU** or **CPU**.

**See what Roman would do with a sentence (without doing it):** put sentences in a text file, one per line, and run
`Roman.exe --understand sentences.txt result.txt`.

## 5. Where things are

| What | Where |
|---|---|
| Program | `%LOCALAPPDATA%\Programs\Roman\app` |
| Speech model (Whisper) | `%LOCALAPPDATA%\Programs\Roman\models\ggml-small.en.bin` |
| Roman Brain | `%LOCALAPPDATA%\Programs\Roman\models\llm\*.gguf` |
| Your settings and commands | `%APPDATA%\Roman\config.json` (edit, then Exit Roman from the tray and start it again) |
| What Roman heard and did | `%APPDATA%\Roman\roman.log` |
| Everything it learned / saved | `%APPDATA%\Roman\*.json`, `notes.txt` - see the manual's *Files and data* chapter |

## 6. Upgrading

Download the newer `RomanSetup-x.y.z.msi` and double-click it. It **replaces** the old version in place (a running Roman is closed automatically),
keeps your settings, learned sentences, routines and notes, and keeps Roman Brain. Start Roman again afterwards.
(The installer refuses to *downgrade*; uninstall first if you really want an older version.)

## 7. Uninstalling

**Settings -> Apps -> Installed apps -> Roman -> Uninstall.** This removes the program, the speech model, Roman Brain, the start-with-Windows entry and the Start-menu shortcut.
Your own data in `%APPDATA%\Roman` (settings, log, routines, notes) is **kept**; delete that folder to remove it too.

## 8. Troubleshooting the install

| Problem | What to do |
|---|---|
| SmartScreen blocks the installer | **More info -> Run anyway** (unsigned installer). |
| "A newer version of Roman is already installed" | Uninstall the newer one first. |
| No beep after "Hey Roman" | Microphone permission off (see section 1); no English speech pack (Roman shows a balloon); wrong default microphone in *Settings -> System -> Sound -> Input*. Check `roman.log` - lines starting `idle wake` show what Windows heard and its confidence. Lower `"MinConfidence"` (default 0.8) to 0.7 if it hears you but rejects you. |
| It reacts to the TV / false wake-ups | Raise `"MinConfidence"` to 0.9. |
| Understanding feels slow | Run `--selftest`: *Whisper runs on* and *language model runs on* should say GPU if you have a graphics card. See the manual's *GPU* chapter. |
| Roman Brain download stops | Run `Get Roman Brain.cmd` again; it resumes. Use `-FromFile` for offline copies. |
| Corporate PC blocks MSI / scripts | The `.cmd` runs PowerShell with `-ExecutionPolicy Bypass` for that one script only. If policy forbids it, copy the `.gguf` by hand into `models\llm`. |

More in [MANUAL.md](MANUAL.md#15-troubleshooting).
