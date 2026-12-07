ROMAN  -  offline voice assistant for Windows
=============================================

Say "Hey Roman", wait for the short beep, then say what you want.
Everything is understood on YOUR PC. Nothing is sent to the internet.

HOW TO INSTALL
--------------
  Double-click  "Install Roman.cmd"  - it installs Roman, then copies in Roman Brain.
  Keep these together in one folder:  Install Roman.cmd, Install Roman Brain.cmd, RomanSetup-<version>.msi, and the
  folder named "Brain".
  Roman Brain is the offline language model (2.4 GB, the file inside the Brain folder). It is optional: without it
  Roman still works; with it Roman also understands loose, everyday wording.
  * Roman only (no Brain):          double-click RomanSetup-<version>.msi
  * Add the Brain to an existing Roman:  double-click "Install Roman Brain.cmd"
  Windows may say "Windows protected your PC" because these installers are not signed:
  click "More info", then "Run anyway".

WHAT YOU CAN SAY (after "Hey Roman" and the beep, or all in one breath)
-----------------------------------------------------------------------
  Sound      "volume 50"   "volume up"   "turn it down"   "lower the volume by 20"
             "max volume"  "mute"        "unmute"
  Music      "pause"   "play"   "next song"   "previous song"   (works with Spotify,
             YouTube in a browser, and anything that shows in the Windows media overlay)
  Wi-Fi      "wifi off"   "turn bluetooth on"   "enable bluetooth"   "disconnect wifi"
  Bluetooth  "connect to HK Onyx Studio 5"   "disconnect from my speaker"   "connect my earbuds"
             Roman connects devices that are ALREADY paired with Windows (it never pairs new ones). It switches Bluetooth on first
             if it is off. The device must be switched on, in range, and not connected to another device such as your phone.
             With Roman Brain you can say it loosely: "hook up my speaker", "disconnect the sony earbuds".
  Apple Music "open Apple Music and play Michael Jackson"   "play Billie Jean on Apple Music"
             "play Thriller by Michael Jackson on Apple Music"   "Apple Music, play the album Thriller"   (say "Apple Music" every time)   (needs the Apple Music app for Windows, signed in, with internet - Roman
             types the name into the app's own search box and presses Play, exactly as you would; a song is picked over an
             album of the same name, an artist over playlists named after them, say "the album ..." for the album.
             Roman refuses while a game or video is full screen, because Apple Music would pop up over it.)
  Voice typing  "voice typing"   "do voice typing"   "start dictation"   "type what I say"
             Roman beeps, then types whatever you say into the window that has the cursor (a document, a browser, a chat box -
             any ordinary program). To end it say "Roman stop" (or "x x Roman stop", "hey Roman stop", "stop typing"); those
             words are never typed, and words said just before them in the same breath still are. It also switches itself off
             after a minute without speech (setting "VoiceTypingIdleSeconds"), and the tray icon's menu has "Stop voice typing".
             While it is on, Roman does not listen for "Hey Roman" - everything you say is text. Windows does not let Roman
             type into a program that runs as administrator (Roman tells you). What you dictate is never written to roman.log.
             While typing you can say the punctuation: "period" (or "full stop"), "comma", "question mark", "exclamation mark",
             "colon", "semicolon", "new line", "new paragraph" ("a period of time" and "a new line of products" stay words), and
             "delete that" / "scratch that" takes back what the last phrase typed (up to 20 phrases back). Sentences start with a
             capital letter after a full stop or a new line.
  Web        "search best pizza near me"   "look up the weather in Kochi"
  Any app    "open calculator"   "open task manager"   "open snipping tool"   "open Visual Studio Code"
             (every app in your Start menu works - no setup needed)
  Questions  "answer this question"   "solve this MCQ"   "which option is correct"   "check my screen and answer"
             (needs Roman Brain) Roman reads the window you are in (Windows' own offline text recognition), the language model
             works out the multiple-choice question, and the answer appears in a small window at the top right (it never takes
             the keyboard focus, click it to close; nothing is read aloud; "McqWholeScreen": true reads the whole screen instead
             of the window). Roman never clicks anything for you and the picture of your
             screen is never saved or sent anywhere. It reads text only - not diagrams or pictures - and can be wrong, especially
             on maths where the text recognition garbles symbols (a % or ^ may be misread), so check answers that matter.
             It is meant for studying and practice: please don't use it where outside help is not allowed.
  Clipboard  "summarize the clipboard"   "translate what I copied to Hindi"   "fix the grammar of the clipboard"   "explain the clipboard"
             "make the clipboard more formal / shorter / friendlier"   "rewrite the clipboard"   (need Roman Brain)
             "what's on my clipboard"   "make the clipboard plain text"   "make the clipboard uppercase / lowercase"
             "remove line breaks from the clipboard"   "how many words are in the clipboard"   "clear the clipboard"   (no model needed)
             Roman works on the text you copied (Ctrl+C), puts the result back on the clipboard - paste it with Ctrl+V - and shows it
             in a small window. It never pastes for you. "Restore the clipboard" brings back what was there before Roman changed
             it (up to 5 changes back). The text stays on this PC and is never written to the log. A text longer than about 8,000
             characters is cut there. Translation is best into the big languages; Malayalam and other Indian languages are
             understandable but not perfect, so read them over.
  Selected text  "fix this"   "make this formal"   "translate this to Hindi"   "make this shorter"   "make this uppercase"
             "summarize this"   "explain this"   (need Roman Brain, except uppercase / lowercase)
             Highlight text in any ordinary program, then say it. Roman copies the selection (Ctrl+C), the language model works on
             it, and Roman pastes the result over the selection (Ctrl+V) - no copying and pasting by you. Your own clipboard is put
             back afterwards, and Ctrl+Z in that program undoes the change. "Summarize this" and "explain this" don't replace
             anything: they show the result and put it on the clipboard. Roman won't do this in a terminal (Ctrl+C stops running
             programs there), in a window that runs as administrator, while a game or video is full screen, or for more than about
             8,000 characters at once. In a code editor that copies the whole line when nothing is selected, select the text first.
  Reply      "reply to this"   "write a reply to this saying I'll be late"   "reply to this politely"   "reply to this and type it"
             Roman writes a reply to the message on the clipboard (copy it first) and shows it; "...and type it" also pastes it
             where the cursor is. While you are voice typing, say "reply to this" and the reply is typed for you.
  Screen text  "copy the text from my screen"   "copy the text from this window with line breaks"   "copy the text from my screen as one line"
             "copy all the text on the whole screen"   Roman reads the window (or the whole screen) and puts the text on the clipboard.
             Lines that only wrapped are joined, real line breaks and blank lines between paragraphs stay, and words cut by a hyphen
             at the end of a line are made whole. "with line breaks" keeps every line exactly as shown, "as one line" removes them all.
  Windows    "switch to Discord"   "minimize everything"   "restore all my windows"   "minimize this window"   "maximize Chrome"
             "snap this to the left"   "snap Chrome to the right"   "move this to the other monitor"   "move Chrome to my second screen"
             Roman looks at the windows that are open and picks the one you name (by program name or title). It never closes a window.
             While a game or full-screen video is in front it only switches away from it.
  Quick answers  "what's 15% of 240"   "12 times 13"   "square root of 144"   "20% off 850"   "what time is it"   "what time is it in Tokyo"
             "what's the date"   "how much battery is left"   "how much space is left on C"   "convert 5 miles to kilometers"
             "how many feet in a mile"   "72 fahrenheit in celsius"   The answer appears in a small window (no model, no internet:
             the arithmetic is done in code, so it is exact). Money can't be converted, because exchange rates need the internet.
  Timers and notes  "set a timer for 10 minutes"   "remind me in 20 minutes to call mom"   "remind me tomorrow at 9 to send the report"
             "note: buy milk"   "show my notes"   "add eggs to my list"   "what's on my list"   "cross off eggs"   "clear my list"
             "what timers do I have"   "cancel the timer"   When a timer or reminder comes due a window stays on screen until you click
             it, with a short chime ("TimerSound": false switches the chime off). Nothing is read aloud. A reminder that comes due
             while a game is full screen gets the chime and shows up when the game is gone. Everything is in plain files in
             %APPDATA%\Roman (reminders.json, todo.json, notes.txt). The words of notes, reminders and list items are never written
             to the log.
  Several things  "open Spotify, then set the volume to 30, then connect the Onyx"   "turn off wifi and then mute"
             Say them in one breath, separated by "then", "and" or a pause. Roman does them in order; if one doesn't work it
             tells you which. Lock, sleep and close-program rows are never run as part of a chain.
  Routines   "remember this as study mode: open Notion, set the volume to 20 and connect the earbuds"   then just  "study mode"
             "I'm done"   puts back what the routine changed: the volume and mute, Wi-Fi/Bluetooth, the devices it connected, the
             music it started, and it politely closes the windows it opened (a window with unsaved work asks you first).
             Say "remember this as study mode" on its own and Roman asks for the steps. "what routines do I have", "forget study mode".
             The steps are saved as the sentences you said, in %APPDATA%\Roman\routines.json.
  Questions to Roman  "who wrote Hamlet"   "what is the capital of Australia"   "explain photosynthesis"   "why is the sky blue"
             (needs Roman Brain) The built-in language model answers on screen in a few lines - no browser, no internet. It only knows
             what it was trained on: for news, weather, prices or scores it says it can't know, and it can be wrong, so check anything
             important. "Search for ..." / "google ..." still open your browser; set "QuestionsOpenBrowser": true in config.json to
             send questions to the browser as before. The question and answer are never written to the log.
  Install apps  "install Discord"   "install Visual Studio Code"   "install VLC media player"   "download the Zoom app"
             Roman looks for the app in the Microsoft Store first, then in the Windows Package Manager catalog (winget), tells you exactly
             what it found and where from, and installs it when you say "yes" ("no", or silence, leaves it alone). Catalog installs
             are the maker's own installer, whose address and checksum are recorded in the catalog and checked by Windows before it
             runs. If Windows asks permission (UAC), click Yes yourself - Roman never approves that for you. When it is done you
             can say "open <app>". It needs the internet and Windows' winget (comes with Windows 11 / the App Installer); it does not
             install while a game or video is full screen, and does one install at a time. If neither catalog has the app Roman opens
             a web search for you - it deliberately does not download files from web pages by itself, because a page can look like
             the maker's and not be. "InstallAsksFirst": false in config.json skips the yes/no when the name matches exactly.
             This is the only thing Roman does on the internet, and only when you ask. Nothing is ever uninstalled by voice.
  Folders    "open documents"   "open the pictures folder"   "go to downloads"   "open swapnachitra"   "open program files"
             "open reports in documents"   "open documents on the D drive"
             Roman lists every folder on your drives in the background (a few seconds to a minute the first time, then every few hours),
             so ANY folder you name opens - no setup, and no language model is used for it. If several folders share the name
             (C:\Users\you\Documents, OneDrive\Documents ...) Roman picks the one you use: see "Roman learns from you" below.
             Say "folder" ("open the claude folder") when an app has the same name; say "app" for the opposite.
  Your rows  "open google"   "open youtube"   "open downloads"   "open notepad"   "open spotify"
             "open discord"   "open valorant"   "take a screenshot"
  PC         "lock pc"   "go to sleep"   "close chrome"
  Cancel     "never mind"          Forget the last thing Roman learned:  "forget that"

  With Roman Brain you can also say it your own way:
             "it's too loud in here"      "I can't hear anything"      "skip this song"
             "I want to play valorant"    "pull up the calculator"     "who wrote Hamlet"
             "I need bluetooth for my speaker"   "put Thriller on in Apple Music"
  Roman Brain only ever picks one of Roman's own actions (volume, music, Wi-Fi, Bluetooth, Apple Music, open an app or
  one of your rows, search). It can never lock, sleep, close programs, shut down or delete anything by itself - those
  only run when you say their exact phrase.

  Examples in one breath:  "Hey Roman, volume 50"   "Hey Roman, open Spotify"

  KEYBOARD SHORTCUT  Press Ctrl+Alt+R instead of saying "Hey Roman": Roman beeps and listens for one command. Press it again while
  Roman is listening to cancel, or while voice typing to stop typing. Change it with "Hotkey" in config.json ("Ctrl+Shift+Space",
  "Win+F9"...; "" turns it off). It needs Ctrl, Alt, Shift or Win with the key, because a plain key (or Ctrl+R alone) would be taken
  away from every program - Ctrl+R would break Reload in your browser. If another program already uses the combination Roman
  tells you with a balloon at start-up. The shortcut only wakes Roman: no other key you press is ever read.

ROMAN LEARNS FROM YOU
---------------------
  * Loosely worded requests for your own apps and folders need no language model:  "I want to play valorant",
    "take me to youtube", "fire up discord", "show me my downloads"  work like "open valorant" etc.
  * When Roman Brain had to work out a sentence, and it worked, Roman remembers it
    (%APPDATA%\Roman\learned.json). Saying that sentence again is instant and uses no model at all.
  * Apps you open often (3 times) are added to your command table by Roman itself, marked "Auto" in the Dashboard.
    Delete those rows if you don't want them.
  * If Roman got something wrong and remembered it, say  "forget that"  right after - it drops the last remembered
    sentence. (You can also edit or delete learned.json.)
  * Folders with the same name: Roman starts with the folder Windows itself calls Documents / Downloads / Desktop / Pictures /
    Music / Videos, then the folders in your Windows "Recent" list, then the ones you open in File Explorer (it notices the
    folders you stay in for a few seconds - only their path, only on this PC, only while Roman runs). When Roman opens the
    wrong one, just open the right one yourself within two minutes: Roman prefers it from then on, and tells you in a
    balloon which one it opened and that others share the name. Folders you open often also help it spell what it hears.
    Sentences the language model had to work out ("let me see my pictures") are remembered by the folder's NAME, so the
    answer follows what you taught Roman since. To stop it watching File Explorer set "LearnFromExplorer": false; to turn
    the folder list off set "UseFolderIndex": false (both in config.json). What it learned is in folderuse.json: edit or delete it.
  Roman never remembers searches, and never remembers anything that locks, sleeps, closes programs or shuts down.

SOUNDS
------
  one short high beep ..... I'm listening, say your command
  rising two tones ........ done
  one low tone ............ I didn't understand (I keep listening for a few seconds, just try again)
  falling two tones ....... cancelled / timed out

ADD YOUR OWN COMMANDS
---------------------
  Double-click the Roman icon near the clock (system tray) to open the Dashboard.
  Each row is  Phrase | Target | Args.  The Target can be a website, a program,
  a folder, or an app link.  Example:  "open photoshop"  ->  C:\Program Files\...\Photoshop.exe
  Volume, mute, Wi-Fi, Bluetooth, music, search and any Start-menu app are built in - they need no rows.
  Some default rows (Valorant, Discord, Projects) only work if you have those installed;
  edit or delete rows you don't need.

REQUIREMENTS
------------
  * Windows 10 (version 2004 or newer) or Windows 11, 64-bit
  * A microphone, and "Let desktop apps access your microphone" turned on
    (Settings > Privacy & security > Microphone)
  * English speech support from Windows, used only to notice "Hey Roman":
    Settings > Time & language > Language & region > English (United States) > Language options > Speech
  * About 1 GB of free memory while it is working out a command (it is released a minute and a half later)
  * Graphics card (optional, automatic): if your PC has one that supports Vulkan (NVIDIA, AMD, Intel Arc), Roman runs the speech
    recognizer and the language model on it after a one-time safe test (about 30 seconds, the first time only, and again
    after a graphics-driver update). That makes understanding about 6-10 times faster (a command is understood in about a
    third of a second). It uses about 3 GB of video memory while working and lets go after 5 idle minutes, and Roman stays
    off the graphics card while a game or video is full screen. To turn it off, set "LlmGpu": "off" in config.json.
  * Roman Brain (optional): 2.5 GB of disk space and a PC with at least 8 GB of memory (it uses about 3 GB while
    working and is unloaded after 20 minutes idle). On a PC with less than 6 GB memory Roman leaves it switched off.
    The first time it starts, Roman prepares it in the background for about half a minute.

FILES
-----
  Program ........ %LOCALAPPDATA%\Programs\Roman      (or the folder you chose)
  Language model . <program folder>\models\llm         (only with Roman Brain)
  Your settings .. %APPDATA%\Roman\config.json         (edit it, then exit Roman from the tray and start it again;
                                                        "UseLlm": false turns the language model off)
  Activity log ... %APPDATA%\Roman\roman.log           (what Roman heard and did, as text, kept on this PC;
                                                        set "LogRecognition": false in config.json to turn it off)
  App list ....... %APPDATA%\Roman\apps.json           (the Start-menu apps Roman can open; refreshed at every start)
  Learned ........ %APPDATA%\Roman\learned.json        (sentences and app counts Roman learned; edit or delete freely)
  Folder list .... %APPDATA%\Roman\folders.idx.gz      (every folder on your drives except system and program folders; rebuilt every few hours)
  Folder habits .. %APPDATA%\Roman\folderuse.json      (which folders you open, and which of several same-named ones you prefer)
  Routines ....... %APPDATA%\Roman\routines.json       (what you taught with "remember this as ...")
  Timers ......... %APPDATA%\Roman\reminders.json, todo.json, notes.txt   (timers, reminders, your list and your notes)
  Graphics test .. %LOCALAPPDATA%\Roman\gpu.json       (result of the safe graphics-card test; delete it to test again)
  Cache .......... %LOCALAPPDATA%\Roman\cache          (prepared language-model instructions, about 80 MB; safe to delete)

TROUBLESHOOTING
---------------
  * It never reacts to "Hey Roman": check the microphone setting above, and that the English speech
    pack is installed. A balloon from the tray icon tells you if the speech pack is missing.
  * It hears you but does the wrong thing: open roman.log - the lines starting "whisper heard" show
    exactly what it understood, and "llm" lines show what the language model decided.
  * "connect to <device>" says it didn't connect: first check the device is on and close to the PC, then that it isn't connected
    to something else (speakers like the Amazon Echo stay connected to your phone and refuse a second device until you
    disconnect it there). roman.log has a "bluetooth:" line with the reason. The device must show as paired in
    Settings > Bluetooth & devices.
  * "answer this question" says it can't see a question or gives a wrong answer: keep the quiz window in front when you say it (Roman
    reads the window that has the focus), make the text larger or zoom in on the page, and check roman.log: the "screen question:"
    line says how many characters were read and which option the model chose (never the question itself). If Windows has no English
    text recognition installed (Settings > Time & language > Language & region > English > Language options > Optional features), Roman
    says so.
  * "open <folder>" doesn't find a folder you made today: the list is rebuilt every few hours (and a folder you have opened in
    File Explorer is added at once). System, program and tool folders (Windows, node_modules, .git...) are not in the list, but
    "open program files", "open appdata" and "open programdata" work. roman.log has "folder index:" and "folder:" lines.
  * Voice typing types nothing, or the wrong words: click into the text box first (the typing goes wherever the cursor is),
    speak in whole sentences and pause about a second between them (that is when a phrase is typed; text appears 1-2 seconds
    after you stop speaking). roman.log has "voice typing:" lines with how many phrases and characters were typed (never the
    words). If it says Windows refused the keystrokes, the window you are in runs as administrator.
  * "play ... on Apple Music" says it couldn't find it or didn't start: the Apple Music app has to be installed, signed in
    and online, and its window must not be stuck on a sign-in or update screen. roman.log has "apple music:" lines showing
    what Roman picked and how long each step took. It does not work in a different Apple Music (the web player, iTunes).
  * "fix this" / "translate this" says nothing is selected: highlight the text first and keep that window in front while Roman works
    (if you click elsewhere Roman stops and tells you, and your clipboard is put back). Some programs are slow to answer Ctrl+C; try again.
  * "switch to <program>" does nothing: Roman can only switch to a window that is open (not minimized to the tray). Say the program's
    name or a word from its title. Roman will not minimize, move or resize a game or full-screen video.
  * A routine did something unexpected: say "I'm done" to undo it, "what routines do I have" to see its steps, "forget <name>" to
    delete it, or edit %APPDATA%\Roman\routines.json. Roman never closes a window with unsaved work without asking you.
  * A timer or reminder didn't ring: they are kept in %APPDATA%\Roman\reminders.json and only count while Roman is running; one that
    came due while Roman was off shows as soon as it starts again.
  * "wifi on" does nothing: Windows may have Wi-Fi switched off with a hardware key or Airplane mode.
  * Too many accidental wake-ups: raise "MinConfidence" in config.json (0.8 is the default, 0.9 is stricter).
  * Roman seems slow, or you want to know whether the graphics card is being used: run the --selftest below and look for
    "Whisper runs on" and "language model runs on" (GPU or CPU). roman.log also says "llm ready on GPU ..." or "on CPU".
    If Roman once stopped while using the graphics card it tests again, and after a second time stays on the CPU; delete
    %LOCALAPPDATA%\Roman\gpu.json to let it try again, or set "LlmGpu": "on" to force it.
  * "open <app>" says it can't find the app: the app must have a Start-menu entry. Add a row in the Dashboard instead.
  * Check the installation: in a Command Prompt run   "%LOCALAPPDATA%\Programs\Roman\app\Roman.exe" --selftest report.txt
    then open report.txt - it says whether the speech model, the language model and the engines load on this PC.
  * See what Roman would do with a sentence, without doing it: put sentences in a text file (one per line) and run
    "%LOCALAPPDATA%\Programs\Roman\app\Roman.exe" --understand sentences.txt result.txt

UNINSTALL
---------
  Settings > Apps > Installed apps > Roman (and "Roman Brain") > Uninstall.
  Your settings and log in %APPDATA%\Roman are kept; delete that folder to remove them too.
