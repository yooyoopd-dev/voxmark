# CLAUDE.md

Guidance for Claude (and any other agent or contributor) working in this
repository. Adapted from the Karpathy-inspired guidelines at
[multica-ai/andrej-karpathy-skills](https://github.com/multica-ai/andrej-karpathy-skills)
for this project specifically.

## What this is

**VoxMark** — a Windows 11 desktop app, called "Meeting Recorder & Speaker
Marker" in the design guide below; VoxMark is the shipping name, and the one
the assembly, the exe and the `Documents\VoxMark\` folder all use. One PC
sits in a meeting room, records the whole meeting to a single MP3, and lets
one operator mark who is speaking by clicking a tile or pressing a number
key. Output is that MP3 plus a Markdown file of speaker segments and
timestamp gaps, meant to be handed to an LLM to produce a per-speaker
transcript. The full edition can also recognise the speech itself, on the
same machine, and writes the words into that Markdown under the speaker the
operator marked. Offline only — no accounts, no network calls, no cloud
sync; speech recognition included, see "Speech recognition" below.

The full spec is [`docs/recorder-design-guide.html`](docs/recorder-design-guide.html)
(an archived copy of the `claude.ai/design` doc this was built from — read
it as text, don't open it in a browser, see the comment at its top).
**Read it before changing behaviour, not just this file** — this file
summarises the decisions that affect how you build, not every screen and
interaction rule.

> The original written brief described an Android phone app; the design
> guide resolved that to **Windows 11 desktop only** — desktop wins, every
> phone-specific assumption is dropped. If a task ever points back at
> "Android," treat that as stale and confirm before acting on it.

## Working principles

1. **Think before coding.** State assumptions out loud. If a request has
   more than one reasonable reading, ask or name the interpretation you're
   going with — don't silently guess on anything user-facing (mark timing,
   file formats, the Markdown contract in particular, see below).
2. **Simplicity first.** Ship the minimal code that satisfies the stated
   requirement. Don't build toward "Scope of this build — deferred" items
   speculatively; that list exists so they're deliberate follow-ups, not
   gaps to quietly fill in.
3. **Surgical changes.** Touch only what the task requires. Match existing
   style; don't reformat or "clean up" unrelated code in the same commit.
4. **Goal-driven execution.** Turn a task into a checkable outcome:
   `[change] → verify: [how to confirm it worked]`. For this repo,
   "verify" almost always means "the CI build in
   `.github/workflows/build-windows-exe.yml` produces `VoxMark.exe`"
   since a WPF app can't be run or built headless in this Linux dev
   environment — see below.

## Tech stack

- **.NET 8, WPF, C#.** The design guide's own "Build notes" section
  suggests WinUI 3 + MSIX packaging; this repo uses **WPF + a
  self-contained single-file exe instead**, because the task's own
  requirement — one standalone `.exe`, no pre-install setup — conflicts
  with MSIX (which needs either Store distribution or enabling Windows
  sideloading/dev mode plus a trusted certificate, i.e. *more* setup, not
  less). The design guide explicitly allows this substitution ("If WinUI 3
  is not viable for you, ask before switching to WPF — the layout survives
  either, the dependency story does not"); this was confirmed with the
  user before building. Keep this decision when extending the app — don't
  reintroduce WinUI3/MSIX to chase visual fidelity with the guide.
- **NAudio** for capture (`WaveInEvent`) and **NAudio.Lame** for MP3
  encoding (bundles `libmp3lame.dll`, x86+x64, as content — no ffmpeg
  process, no runtime download, matching the design guide's build note).
- **Whisper.net 1.8.1** for speech recognition, in the Full edition only,
  with its CPU, CUDA and Vulkan runtimes. See "Speech recognition" below for
  why it is not faster-whisper, why the version is pinned, and which engine
  loads where.
- Layout: `src/MeetingRecorder/`
  - `Theme/` — `Tokens.xaml` (the section 02 colour tokens), `Controls.xaml`
    (button/input/scrollbar skins), `Palette.cs` (the same tokens for the
    code-built parts: tiles, waveform, block lane). Keep the XAML and the
    C# palette in step.
  - `Models/` — `Speaker`, `MarkKey`, `Mark`, `OpenMark`, `Gap`,
    `SessionOptions`, `Preset`, `RecordingSession`. Plain data, no logic;
    `RecordingSession` is what `session.json` serialises.
  - `Services/` — `AudioCaptureService` (capture, MP3 encode, file-time
    tracking, device fallback), `InputLevelMeter` (setup mic check, no file
    written), `MarkingEngine` (the tap-toggle state machine *and* the live
    repair operations — pure logic, no UI dependency), `MarkJournal`
    (`marks.jsonl`, fsync per operation), `SessionStore` / `PresetStore`
    (the on-disk session folder and presets), `MarkdownExporter` (the output
    contract), `GlobalHotkeyService`, `PowerKeepAwake`, `KeyMap`, `DiskInfo`,
    `BuildProfile` (which edition this exe is), `AppSettingsStore` (the
    app-wide settings, in `%LocalAppData%` — see "Settings vs. Setup").
    Speech recognition adds `WhisperRuntime` (finds the natives and the model
    file) and `TranscriptionService` (the pipeline) — **the only files
    that name a Whisper.net type, with `FinalTranscriber`, `ChunkDecoder`
    and `SpeedTest` (and `SpeedTester`, which only starts it), and the only
    six Lite removes from compilation**; plus `TranscriptStore` (`transcript.jsonl`, fsync per
    segment), `TranscriptMapper` (segment → mark attribution) and
    `TranscriptionSettingsStore`, all of which build into both editions so
    Lite can still open and export a session Full recorded.
  - `Controls/` — `TitleBar`, `WaveformView`, `BlockLaneView`, `SpeakerTile`,
    `RosterRow`, `MarksDock`, `Dropdown`, `TranscriptView`. Custom-drawn
    where the guide asks for something WPF has no primitive for.
  - `Views/` — `ShellWindow` (shared 40px chrome), `LibraryWindow` (S1),
    `SetupWindow` (S2), `RecordingWindow` (S3+S4), `ExportWindow` (S5),
    `SettingsWindow` (the app-wide settings dialog, see below),
    `ToastWindow` (the mini bar), `Ui` (small layout builders). UI is built
    in code rather than XAML data-binding, to keep behaviour traceable in
    one place.

## Scope of this build — implemented vs. deferred

All five screens in the guide are built: **S1 Library → S2 Setup → S3 Record
& mark → S4 Marks dock → S5 Stop & export.**

Implemented, with the guide section each answers to:

- **02 tokens** — the colour ramp, the speaker palette (16 slots since the roster grew past the guide's 12), monospaced
  tabular timecodes, 4px spacing scale, 72×160 minimum tile. The speaker
  palette is **not** the guide's single-lightness OKLCH ring any more: even
  30° spacing gave three greens and two blues, because neighbours differed on
  one axis only. The set in `Palette.Speakers` varies hue, chroma and
  lightness together and adds the tan and grey a categorical palette needs to
  reach twelve, and every slot measures **at least 5:1** against the well
  behind it — `#1428A0`, briefly slot 01, measured 1.45:1, which on this dark
  theme is a block you cannot find. Slot 01 is still blue. Colour stays a
  secondary cue; the slot number and the title are the primary identifiers.
- **04 recording** — live 45 s waveform with chapter-marker flags at every
  speaker change, whole-session minimap with the live viewport **and the turn
  in progress drawn as a growing block** (`BlockLaneView.SetLive` — undimmed
  and capped with a bright edge, because a minimap showing every speaker
  except the one talking is missing the one the operator is checking), the
  Marks / Speaking now / Input / Written to disk header, dropped-buffer
  count surfaced rather than swallowed. The waveform is auto-gained against
  the loudest thing in the visible window and contrast-shaped, with the gain
  named in its own label — a room mic sits far below full scale, and a
  linear trace uses a tenth of the lane however tall the lane is.
- **05 grid** — column count and tile height derived from speaker count
  alone (2→4 / 5–6 / 7–9 / 10–12 / 13–16), roster order fixed for the session.
  **Up to 16 speakers**, at the user's request (`Speaker.MaxSpeakers`): slots
  13–16 take keys ⇧3–⇧6 and four added palette colours, and 13–16 tiles go
  to **six columns** rather than a fourth row, because a fourth row does not
  fit the height budget below and six 160px tiles still fit the 1180px
  minimum width — so the three-row worst case, and its arithmetic, still hold. Tiles
  are sized so the whole grid fits the default window height without a
  scrollbar — an operator hunting for a tile that scrolled out of sight is an
  operator not marking. Two things hold that:
  section 02's **72px floor**, which 7–12 speakers already sit on without
  transcription — with the live strip on, the tiles go **below** it, to
  54px, by the user's explicit request to trade tile height for three more
  transcript lines (`SpeakerTile.HeightFor`, `CompactFloor`); and the fact that there is **no
  "＋ Add" cell in the grid**. That cell used to take a whole tile slot, which
  pushed 4, 6 and 9 speakers onto an extra row and was the single reason the
  grid did not fit — the header's "＋ Add speaker" and Ctrl+N are the same
  action for no height at all. Any future addition to the top of this screen
  has to be paid for out of the waveform, the minimap or the dock; see
  "The recording screen's height budget" below for the arithmetic.
  Each tile carries ✎ edit (title and subtitle, #52) and ✕ remove in its top-right corner, opening
  a popup over that tile; both swallow their own click so neither ever
  marks. Removal is refused for a speaker who already has marks — their
  rows would have nobody to name — and asks twice otherwise.
- **06 marks dock** — collapsed live-repair rows and the expanded dock.
  Collapsed, the mark that is *open right now* leads the list and offers
  reassign and nothing else: mid-meeting the only correction that cannot
  wait is who the current turn belongs to, and a reassign there repaints the
  tile, the waveform flag and the transcript colours immediately. Expanded:
  filters, inline reassign, 0.5 s / 0.1 s nudges, split at the review
  playhead, merge, insert-into-gap, immediate delete with a 6 s undo toast,
  neighbour trimming with a notice, and self-flagged suspects (marks under
  2 s, sub-0.3 s gaps between different speakers).
- **07 setup & library** — two-pane setup with meeting metadata, presets,
  the unskippable input check with a dB scale and free-disk readout, roster
  rows with per-speaker key cells (duplicates rejected at keystroke time),
  absent speakers that keep their slot, overlap and mark-offset options; the
  library lists past sessions and offers one-click recovery.
- **08 stop & export** — inline stop confirmation (never a modal), auto-close
  of the open mark, the finalise-pass export screen with per-speaker talk
  time and an honest "Unmarked" row, plus a ⚙ Settings button (#53), off
  while a final pass runs, that rebuilds the Final pass card on return.
- **Mark start offset defaults to 0** (`SessionOptions.MarkStartOffsetSeconds`).
  The offset exists because an operator reacting to the room presses the key
  after the speaker has begun — but it is wrong for one watching the waveform
  and stamping the boundary they can see, and that is the case it costs most:
  a shifted mark moves the handover back into the previous speaker's words and
  hands their last sentence to the wrong name. Settings still offers −0.4 to
  −1.6 s, the raw press time is still journalled per mark, and **a settings
  file that already names a value keeps it** — a new default does not overwrite
  a preference.
- **Only a deliberate close arms the double-tap repair.** `MarkingEngine.Close`
  takes `armReopen`: re-tapping a speaker's own key or pressing Space arms it,
  a close caused by handing over to somebody else does not. Arming on every
  close meant two speakers alternating faster than `ReopenWindowSeconds`
  (1.2 s) had every handover arm the repair, so the next tap deleted the mark
  just made, swallowed the other speaker's turn and reopened the older one —
  the timeline appeared to jump backwards.
- **Mouse corrections (#35-A)** — right-click a tile to give the current
  turn (the open mark, or the newest closed one) to that speaker
  (`MarkingEngine.ReassignLatest`). For a missed handover, click the waveform
  or minimap where it happened, then right-click the speaker:
  `ReassignFrom` splits the mark there and reassigns the rest, or closes the
  open mark there and opens the new speaker from that point. One undo step,
  and the dock's undo notice. Adds no height.
- **Mini mode (#69)** — ▭ in the header or **Ctrl+M** (focus-only, never
  global) folds the recording screen into a small window: no title bar, a
  status line (rec dot, clock, who is speaking and for how long, PAUSED, a ⚠
  for any notice or dropped buffers that opens the full screen when clicked,
  📌 always-on-top, ⤢ back), the transcript strip at half height
  (`TranscriptView.MiniStripHeight`, 98px) and `MiniKeyBar` — one small chip
  per speaker with only its key, in its colour; click marks, right-click
  reassigns, as on the tiles. It is the same window with the full-screen
  parts collapsed, not a second window, so nothing about recording changes;
  `FitTranscriptToGrid` stands down while it is up. Esc returns to the full
  screen and asks to stop there; Ctrl+N and Ctrl+E return first; the dock's
  arrow/Enter/Tab/Delete keys do nothing in mini mode (they act on rows
  nobody can see). The hotkey toast is skipped while the mini window is on
  screen. Position, width and the pin are remembered per PC in
  `AppSettingsStore`. The full screen's height budget is unaffected.
- **09 keyboard** — 1–9/0 and Shift+1…6, Space, Ctrl+Z/Ctrl+Y (unlimited,
  snapshot-based), Ctrl+P, Ctrl+E, Ctrl+N, ↑↓/Enter/Tab/←→, Esc; plus
  **Ctrl+Alt+1…0 / Ctrl+Alt+Shift+1…6 global hotkeys** (#54), with the 2-second,
  focus-free mini-bar toast, and refused registrations named in the header
  and kept for Settings' **Global shortcuts** card. Ctrl+Alt is the default
  because Alt+digit is often another app's and Alt+Shift is the Windows
  input-language switch; `AppSettingsStore.HotkeyModifier` = `alt` brings
  the older Alt+digit scheme back for the marking keys only. Close and undo
  are **not** global (#59): v1.5.4's Ctrl+Alt+Space collided with other
  apps, and a global key takes it from them for the whole meeting, so Space
  and Ctrl+Z work only while VoxMark has focus. Don't add them back.
- **10 output contract** — unchanged in shape; see below.
- **11 non-negotiables** — `marks.jsonl` fsync'd per operation, sleep and
  display-off inhibited, device-unplugged fallback that keeps recording and
  writes a note into the Markdown, timestamps from the audio sample count.
  See "Losing the input device" below for what that fallback actually has to
  survive.
- **Speech recognition (Full edition)** — beyond the guide: an opt-in
  on-device whisper pass, a nine-line live transcript strip under the
  minimap, and a `## Transcript` section mapping the words onto the marks
  (which then stands in for the segments and gaps tables — see below).
  Clicking a line in the strip opens it for editing: whisper is good but not
  right, and a name or a piece of jargon it mangles is obvious to the person
  in the room and unrecoverable to everyone downstream. The correction goes
  into the segment the session already holds — so the export is right with no
  further wiring — plus an `{"op":"edit"}` line appended to
  `transcript.jsonl`, which `Replay` applies over the original. Appended, not
  patched: the file is opened for append and fsync'd per line precisely so a
  crash cannot cost what came before. Two more repairs use the same journal:
  **✕ strike-out** (`{"op":"delete"}`) for a line nobody said — whisper's
  hallucinations over silence are not correctable by typing — and **⤒ join**
  onto the line above (an `edit` carrying the new `end`, then a `delete`), for
  a sentence whisper cut in two. Tab and Shift+Tab commit and step to the
  neighbouring line; the edit field is borderless (#51) so the line does not
  move when it opens. The strip's **⤢** toggle doubles its height out of the
  grid's share (`TranscriptView.ExpandedStripHeight`), remembered per PC in
  `AppSettingsStore.TranscriptStripExpanded`.
  After the meeting, **Review transcript…** on the export screen opens
  `TranscriptEditorWindow` — every line with the speaker it will be filed
  under, click-to-edit, strike-out and join, a filter box and **Replace all**
  for the name whisper got wrong the same way forty times. The export screen
  then lists **Corrections you made**: `TranscriptStore.ReadEdits` reads each
  edited line back beside its original — the journal keeps both, which is the
  other thing append-only buys — `TranscriptDictionary.Diff` reduces the pair
  to the words that were swapped — less any Hangul both sides end with, so a
  particle the operator left alone ("엔비디아가" → "NVIDIA가") does not end
  up in the rule — and each swap gets an "Add to dictionary"
  button. One at a time, never "add all": a swap that was right for one
  sentence is not automatically a rule. The review window appends to the
  same `transcript.jsonl` through `TranscriptStore` and the export rewrites
  every Markdown when it closes with changes, so the corrected words reach
  the file by the path the originals took. It names no Whisper.net type, so a
  Lite machine can review and re-export a session a Full one recorded.
  See "Speech recognition" and "Editions" below.

**Deliberately deferred — confirm scope with the user before building:**

- **Audition playback** in the marks dock. The guide wants it enabled only
  with headphones, and there is no reliable way to detect them; the button
  ships in the guide's own disabled state with its "connect headphones"
  label rather than risking playback feeding back into the recording.
- **Bundled Inter / JetBrains Mono.** The guide names those faces; shipping
  font files fights the "one small self-contained exe" requirement, so the
  app substitutes Segoe UI Variable and Cascadia Mono with fallbacks.
- **System-audio capture as a second lane.** The guide puts it out of scope;
  the pre-existing loopback *device* option is kept, and the true format is
  written into `audio_format` rather than assumed.
- **WinUI 3 / MSIX** — see the tech stack note above. Not a gap to close.
- **Bundling a speech model, or downloading one.** Not a gap either: the
  model is deliberately the operator's own local file. See "Speech
  recognition" below.
- **Shared or multi-machine libraries**, calendar/Teams integration,
  diarisation, audio editing — all out of scope per section 11.

**Planned, not built yet** — agreed with the user and tracked as issues;
[`docs/recognition-accuracy-plan.md`](docs/recognition-accuracy-plan.md)
holds the reasoning. Nothing below describes the current code; update this
list and the sections it touches as each issue lands.

- **#27 Stop-path crash safety** — guard the whisper segment callback (an
  exception inside a native callback kills the process unlogged), stop
  writing to a disposed `TranscriptStore`, and write a `{base}_autosave.md`
  every minute while recording.
- **#33 Post-recording flow** — finishing the export screen around the
  final pass below; live corrections offered as dictionary rules first.
- **#32 Test matrix** — run on the user's laptop; its results set the
  defaults, including whether 24 s live chunks stay.

## Speech recognition

An addition on top of the design guide, not something it asked for. It is
governed by one rule that outranks every other consideration here — section
11's **recording never stops for any reason**. Transcription is a passive tap
on the audio: the capture thread only copies samples into a queue, everything
expensive or fallible happens on a worker thread that cannot reach the
encoder, and every failure path (no model, no runtime, a whisper crash, a
lost GPU, falling behind) degrades to "no text" plus a sentence in the UI.
**If a change here could ever make a recording fail, it is the wrong
change.**

### Whisper.net, not faster-whisper

The request that started this named
[faster-whisper](https://github.com/SYSTRAN/faster-whisper). It is a Python
library on CTranslate2, so shipping it means either embedding a Python
runtime plus cuDNN (~2–3 GB) or telling users to `pip install` first — and
that collides head-on with this repo's one-exe, no-setup requirement.
**Whisper.net** runs the same Whisper models through whisper.cpp, in-process,
as a NuGet, and survives `PublishSingleFile`. This was confirmed with the
user before building; don't "fix" it back to faster-whisper.

**Pinned to 1.8.1 deliberately.** On `net8.0`, 1.8.1 has *zero* managed
dependencies; 1.9.x pulls `Microsoft.Extensions.AI.Abstractions` and
`System.Text.Json 10` into what is otherwise a two-package app. Every API
this code uses is identical in both. Upgrade only with a reason.

### The model is always a local file

There is no download button, no cache fetch and no first-run step. The
operator supplies a ggml `.bin`, which VoxMark finds in
`Documents\VoxMark\Models\` or via Browse. This is not laziness — the target
machine sits behind a filtering corporate proxy, and it is also the only way
"offline only — no network calls" stays literally true. **Do not add a
downloader.**

### Finding the natives is the fragile part

`Whisper.net`'s loader does not P/Invoke by name: it walks the disk for
`<root>/runtimes/win-x64/whisper.dll` and loads it by path. In a single-file
exe those files are wherever the host extracted them, so `WhisperRuntime.Probe`
searches candidate roots (`NATIVE_DLL_SEARCH_DIRECTORIES` is the one that
matters for a published exe) and hands the answer over via
`RuntimeOptions.LibraryPath`. That is also why the Full build sets
`IncludeAllContentForSelfExtract` — it is what keeps the `runtimes/...` tree
intact instead of flattening it. If transcription ever stops finding its
engine, start there, and remember `Documents\VoxMark\whisper-runtime\` is the
manual override.

### The GPU is opt-in by what the machine already has

The Full exe carries whisper.cpp's CUDA engine (`ggml-cuda-whisper.dll`, ~390
MB extracted) but **not** NVIDIA's `cudart64_12` / `cublas64_12` /
`cublasLt64_12`, which are ~700 MB between them — bundling them would
quadruple an exe whose requirement is being one small file. So the CUDA
backend loads only on a machine that already has them, and Whisper.net falls
back **silently** when it cannot. Since v1.4.0 the fallback is not straight to
the CPU: the exe also carries the **Vulkan** engine (`ggml-vulkan-whisper.dll`,
~21 MB), which needs nothing but the display driver already installed and runs
on the same NVIDIA card, on Intel Arc / Xe graphics and on AMD. The order is
CUDA → Vulkan → CPU, set on every `Probe` by `WhisperRuntime.UseEngine` from
`TranscriptionSettingsStore.Engine` (`auto` / `cuda` / `vulkan` / `cpu` — the
explicit choices exist for a GPU driver that misbehaves under one engine).
The loader runs once per process and remembers, so an engine chosen after a
meeting has transcribed applies at the next launch; Settings says so.

A CPU fallback still costs roughly a five-fold slowdown, which shows up to
the operator only as a live transcript drifting further behind the room, so it
is named in three places: predicted on Setup and in Settings by
`WhisperRuntime.InspectGpu` + `PredictEngine` (a files-on-disk check, no
factory needed — `vulkan-1.dll` in System32 is the Vulkan tell, `nvcuda.dll`
the NVIDIA one), and confirmed from `TranscriptionService.DiagnoseRuntime` once
the loader has actually run, which also writes the full picture to the
Settings Log.

`Documents\VoxMark\cuda\` is the escape hatch for a machine that cannot run
NVIDIA's installer — drop the three DLLs there and `Probe` puts the folder on
the process PATH before whisper is loaded. Process-local, nothing written to
the system. That folder is only the *default*: `TranscriptionSettingsStore.
CudaPath` can point it at any drive (700 MB is a lot to ask of a full C:), so
`CudaFolder` reads the setting fresh every time rather than caching it, and
`UseCudaFolder` runs on **every** `Probe` call rather than once — a folder
chosen in Settings after the first probe would otherwise never be searched. **Don't "fix" any of this by bundling the CUDA libraries**, and
don't remove the fallback notice: a five-times-slower engine that says nothing
is the failure mode this exists to prevent.

### What the decoder is told, and what it is not allowed to say

Five levers in `TranscriptionService.Begin`, all reading
`TranscriptionSettingsStore` at start rather than `SessionOptions`, because
they are properties of the machine and the company, not of a meeting:

- **Vocabulary → initial prompt** (`WithPrompt`). Names, products and
  abbreviations the operator typed in Settings, comma-joined and capped at
  600 characters by `BuildPrompt` — whisper keeps the *tail* of an over-long
  prompt, so the cap is what keeps the first-typed terms in play. It biases
  the decoder and nothing more: it helps, and nothing proves it helped.
- **Corrections → rewrite after decoding** (`TranscriptDictionary`). One
  `heard => correct` rule per line, applied to every recognised line in
  `OnSegment` before it is journalled, and counted (`DictionaryFixes`, shown
  on the strip as "N dictionary fixes") — the deterministic fix for a word
  that comes back wrong the same way however it is prompted. Each rule's
  right-hand side also joins the prompt. Latin text matches on word
  boundaries; Hangul matches as a substring, because Korean attaches its
  particles to the word. All rules apply in **one pass** over the line as
  recognised, longest heard text first, and a match claims its stretch — so
  no rule rewrites what another rule just wrote (applied in turn,
  `John => Jon` undid `Jon => John`). `TranscriptDictionary` names no Whisper.net type and
  builds into both editions.
- **Both lists are per language**, English and Korean
  (`Vocabulary`/`Corrections` and `VocabularyKo`/`CorrectionsKo` — the
  unsuffixed pair is English because it predates the split). The meeting's
  language picks the list; Auto-detect and every other language get both,
  since nothing says which applies.
- **Accuracy → sampling.** Beam search of five (OpenAI's own default) on a
  GPU, greedy on a CPU; `best` and `fast` force either. Beam costs about
  twice the decode and finds visibly better text.
- **Flash attention** (`WhisperFactoryOptions.UseFlashAttention`) only when
  CUDA is *predicted* to load. The Vulkan build may hand the fused attention
  op back to the CPU, which would make the GPU path slower than no flash
  attention at all, and the option has to be set before the load that would
  confirm the engine.
- **Chunk lengths follow the engine.** whisper.cpp pads every chunk to its 30 s
  window before the encoder sees it, so the encoder costs the same for 6 s of
  speech as for 20. On the CPU, where the encoder dominates, the chunker uses
  10–22 s instead of the GPU's 6–18 (`CpuTuning.MinChunkSeconds`) —
  fewer encoder passes per minute of meeting, at the price of latency the CPU
  strip was already paying. A marked handover still cuts early.

- **The CPU encoder runs over the chunk, not over 30 s (#74).** On the CPU
  engine only, `ChunkDecoder` sets `audio_ctx` to the chunk's length plus 256
  positions, which halves the time. It cost nothing measurable in Korean or
  with small.en, so those always use it; everything else switches
  (`EncoderWindow`) only once the last minute ran above 0.65 of real time,
  because dropped audio costs more than the 0–2 points it loses. The final
  pass uses it on the CPU too, except with Accuracy `best`. The window is
  fixed when a processor is built, so each chunk builds its own, and a
  failure falls back to the full window. Threads on the CPU start at the
  physical core count (minus one from six up), not logical minus two.

**Changes here are scored, not guessed.** `ChunkDecoder` is the one place the
decoder is configured, used by live, the final pass and `tests/accuracy`,
which CI runs against the base branch on 30 minutes of audio per language
(`accuracy.yml`, #72). The operator cannot test every build, so keep that
path shared; `docs/cpu-accuracy-plan.md` holds the measurements.

### The PC is measured, not guessed (#75)

`SpeedTester` starts `VoxMark.exe --speed-test` (`SpeedTest`) once per model
and engine it has no figure for, from the Library and after Settings closes.
A child process, because an engine can be chosen once per process and a
driver crash must not take the app down. **It never runs during a recording
or a final pass**: both call `SpeedTester.Stop()` first, which kills the
child. The child decodes one embedded sentence whose text is known, so an
engine that returns the wrong words is excluded, not just timed.

Results go to `%LocalAppData%\VoxMark\speed.json` (`SpeedStore`; not
Documents, which OneDrive may share between PCs). A live meeting's own speed
is blended in afterwards. `ModelChoice` holds the rules, pure and tested:

- **Live:** the most accurate file in the Models folder at or under 0.65 of
  real time. Unmeasured, a CPU gets the best small model and a GPU the best
  one. English-only files are candidates for English meetings only.
- **Final pass:** the most accurate file, if it beats the live model.
- **Engine on `auto`:** CUDA where it loads; otherwise Vulkan unless the CPU
  measured better. A slow GPU gets the CPU's chunk lengths and no beam.
- **A model the operator named is never replaced**; Setup and Settings say
  how many minutes of text it would lose instead.

CI runs the finished exe's speed test on Windows, from a Hangul path.

**No context between chunks** (`WithNoContext`). Carrying the previous
chunk's text into the next is how one repeated or invented sentence feeds
itself forward; the vocabulary prompt is still applied to every chunk.

And the filters, because whisper invents text where there is none: a chunk
whose loudest sample is under −60 dBFS (`SilencePeak`) is a muted input, not
a quiet room, and is not decoded at all; a segment that is only non-speech
annotation (`[BLANK_AUDIO]`, `(music)`, `♪` — `NonSpeechOnly`) or that
whisper itself rated as probably-silent *and* low-confidence
(`NoSpeechProbabilityFloor` / `HallucinationProbabilityCeiling`, which needs
`WithProbabilities()`) is dropped. So is a segment that **starts after the
chunk's own audio has ended** — whisper pads every chunk to 30 s and can
decode a sentence out of the padding, typically the one it just produced. And
a line **identical to the one before it** within `RepeatWindowSeconds` is the
decoder's loop (reported on a large-v3-turbo model as one sentence stamped out
every second or two): dropped outright from `SubstantialRepeatLength` letters
up, and from the third in a row for an interjection, since people do say
"Yeah." twice. Since #50 the check also looks at the last three lines within
30 s (`WideRepeatWindowSeconds`), which catches A-B-A and a repeat across a
chunk boundary, and from 20 letters up it treats 90 % word similarity as a
repeat. A loop **inside** one line ("Korea, Korea, Korea, …") is shrunk to
one occurrence by `RepeatCollapser`: a word four times in a row, or a phrase of
two to eight words three times; "no, no, no" stays. whisper.cpp's own
temperature fallback (entropy 2.4, logprob −1.0) is already on by default in
1.8.1 and is left alone. Every count is surfaced on the strip's status line rather than
hidden, the same way dropped audio is. **Tighten these
only against recordings**: a filter that eats a quiet interjection is worse
than one that lets a hallucination through for the operator to strike out.

### Non-ASCII model paths

whisper.cpp decodes the model path as UTF-8 (`wstring_convert<codecvt_utf8>`
in `whisper.dll`) and throws a C++ `range_error` on anything else, which
reaches .NET as a bare `SEHException` — "External component has thrown an
exception". Whisper.net 1.8.1 declares that P/Invoke `CharSet.Ansi`, so on
Korean Windows the path arrives as CP949 and **any Hangul in it kills the
load**: a Korean user name, or Documents moved by OneDrive to `OneDrive\문서`,
which is what a new Galaxy Book does by default. First seen on a Core Ultra
laptop, but it has nothing to do with the CPU.

The fix is `app.manifest`'s `activeCodePage` = UTF-8: the process's ANSI code
page becomes UTF-8, so ANSI marshalling produces exactly what whisper.cpp
reads. CI checks both exes carry it. `WhisperRuntime.NativeSafePath` is the
fallback for a Windows that ignored it — the 8.3 short name if it is ASCII,
otherwise a sentence telling the operator to move the file. Don't drop the
manifest to "simplify" the project; and if Whisper.net is ever upgraded,
check how it marshals that path before assuming this is still needed.

### Timestamps

Segment times must land on the same timebase as the marks or the whole
feature is decorative. **The recorder's file time is carried with the audio,
never re-derived here**: `PcmAvailable` hands each buffer the position of its
first sample, every queued block keeps that tag, and a chunk's start is its
head block's tag plus however far into it the queue has been consumed.

It used to be `consumedSourceFrames / sourceSampleRate` — the pipeline
counting what it had been given — and that measured the *subscription*, not
the recording. The tap was attached only after `WhisperFactory.FromPath` had
loaded the model, several seconds in, so the pipeline treated its own first
sample as time zero and every segment came out early by exactly that gap, for
the whole meeting. That is the v1.2.6 sync bug. Anything that reintroduces a
locally-accumulated clock here brings it back.

`Start` is therefore split in two: `Prepare` does the cheap checks and learns
the sample rate, the caller attaches the tap, and `Begin` does the model load.
Audio arriving during the load queues instead of being discarded
(`MaxBacklogSeconds` bounds it), so the opening of the meeting is transcribed
too.

Chunks are resampled to 16 kHz one at a time rather than as a continuous
stream, which costs a few ms of filter warm-up per boundary (inaudible to a
decoder) and buys a chunk that is exactly the samples it claims to be. Don't
replace it with a streaming resampler without solving the drift it
reintroduces.

### Chunks end where the operator marked a handover

Whisper picks its own segment boundaries and knows nothing about the roster,
so a chunk holding the tail of one speaker and the opening of the next can
come back as **one segment** — which `TranscriptMapper` then has to award
whole, putting a sentence under the wrong name. The app knows exactly where
the handover was, and a chunk that *ends* there cannot produce that segment.

`RecordingWindow.NoteBoundary` feeds every mark and every Space-close to
`TranscriptionService.NoteSpeakerChange`, and `ChooseChunk` prefers a pending
boundary over `QuietestCut`'s answer. A boundary also counts as "enough
audio", so a handover three seconds in is not sailed past while waiting out
`MinChunkSeconds`. `MinBoundaryChunkSeconds` (2.5 s) is the floor: below it
the decode degrades enough to lose the words the cut was made to place, so a
handover that close is left to be resolved by overlap as before.

### Two recognition modes (#29)

**Standard** is the pipeline above, for every language. **English accuracy**
loads `TranscriptionSettingsStore.EnglishModelPath` (the operator's own
`ggml-distil-large-v3.5.bin`, never auto-picked from the Models folder), fixes
the language to `en` and lets live chunks run to 24 s. Settings holds the
default (`EnglishMode`), Setup offers the choice only for an English meeting,
and a saved plan keeps its own value. `UsesEnglishMode` is the single rule:
anything but an English meeting with an English model set runs Standard, and
the strip says why. The mode used is in `transcription:` (`… / english mode`
or `… / standard`). `FinalPass` is stored for #30 and does nothing yet.

### Final pass (#30) and scoring (#31)

`FinalTranscriber` (Full only) decodes the MP3s
again after Stop — the live processor is already disposed — with chunks of
16–28 s planned by `ChunkPlanner.Plan` around every mark boundary, into
`transcript.final.jsonl`. It is only more accurate than live if it uses a
better model (#66): `FinalTranscriber.PlanFor` takes `retranscribe.json`'s
model, then Settings' **Final pass model** (`FinalModelPath`), then the best
file in the Models folder if it beats the live model (#75), then the model
the meeting itself used (`session.Options`, not today's Settings); an
English-only final model is not used for a non-English meeting. It always uses
beam 5 unless Accuracy is `fast`, skips silent chunks like live
(`ChunkPlanner.IsSilent`), and shows a one-line run summary (model, engine,
beam, chunks, filtered lines, RTF) on the card and in `final-run.json`. The
16 s floor matters: the quietest cut is searched from 60 % of the window, and
at 24–28 s that left four seconds to find a pause, so chunks were cut through
words. The export window is titled **Meeting result** and the Library's
**Review…** reopens it for a finished meeting (#67); reopened, it always offers
the Final pass card (whatever `FinalPass` says) and never starts it by itself. Each chunk ends with an `{"op":"chunk"}` line, so a
stopped pass is trimmed back to its last whole chunk and resumes; a
`{"op":"complete"}` line sets `RecordingSession.HasFinal`. `transcript.jsonl`
is never touched. Since #55 the two stay separate: `{base}.md` is always the
live transcript, the final one writes `{base}_final.md` (`_final_full.md`
and per-part `_final` files when split, `transcription:` from
`FinalTranscriptionDescription`), and `{base}_compare.md` lists each final
chunk with its `live:` and `final:` words (`TranscriptDiff`, struck = only
live, bold = only final). `MarkdownExporter.WriteAll` writes the whole set,
for the export screen and the Library's Finish export alike. Review edits go
to the final journal once one exists (`TranscriptPath`, `ReviewTranscript`),
so they reach `_final.md` only. `CompareWindow` shows the same comparison
side by side, from the Final pass card and the Library row; it names no
Whisper.net type, so Lite opens it. Offered on the export screen when Settings' `FinalPass` is `ask`,
started by itself on `auto`, and offered whatever it says when live text is
missing (`TranscriptionDroppedSeconds`, which includes what was still queued
when Stop's wait ran out, #73) — a slow PC must not end a meeting with holes
nobody mentioned. `Documents\VoxMark\retranscribe.json` overrides
model, chunk lengths, beam, prompt, context, temperature and label for test
runs (and shows a "Test transcription" button); `nst` is read and ignored,
since Whisper.net 1.8.1 has no option for it. Engine, elapsed time and RTF go
to the Log and `final-run.json`; a session folder holding `reference.txt`
also gets `test-<label>.txt/.json` scored by `WerScorer` (WER with S/D/I,
CER, vocabulary term accuracy).

## Editions — Lite and Full

Two exes from this one source tree, selected by an MSBuild property:

```powershell
-p:Edition=Full   # default: whisper.cpp + CUDA + Vulkan, ~235 MB, compressed
-p:Edition=Lite   # no speech recognition, 157 MB, today's recorder exactly
```

Lite defines `VOXMARK_LITE`, references none of the Whisper packages, and
`<Compile Remove>`s `WhisperRuntime.cs`, `TranscriptionService.cs`,
`FinalTranscriber.cs`, `ChunkDecoder.cs`, `SpeedTest.cs` and `SpeedTester.cs`. Its
Setup screen has no transcription row at all — **compiled out, not greyed
out**, which is the user's explicit choice: an operator who only ever marks
speakers should see the screen they already know.

Keep the `#if !VOXMARK_LITE` surface as small as it is now — the
speech parts of `SetupWindow`, `RecordingWindow`, `SettingsWindow` and
`ExportWindow`, a few lines in `LibraryWindow` and `App.xaml.cs` for the
speed test, and the six removed files. Anything
that does not name a Whisper.net type belongs in both editions, so that a
session recorded on a Full machine still opens, exports and reads correctly
in Lite.

`AssemblyName` is `VoxMark` in both, so crash logs, session folders and the
Markdown `tool:` field do not fork; CI renames the Lite output. The running
app names its own edition through `BuildProfile`, on the library screen.

## The recording screen's height budget

The speaker grid gets whatever the rest of the screen does not take, so every
pixel added above it comes out of the tiles. It is worth doing the arithmetic
rather than eyeballing it: v1.2.8 shortened the tiles and claimed the grid fit,
without multiplying rows × row height against what was actually left, and it
did not fit at 4, 6, 7, 8, 9, 10, 11 or 12 speakers.

Default window 1360×860 less the 40px `TitleBar` is **820px of body**. Text
blocks measure `FontSize × 1.33`. The tightest case is the Full edition with
transcription on (`_compactLayout`):

| block | px |
|---|---|
| header (36px buttons set the row; margins 10/8) | 54 |
| header rule | 1 |
| waveform well + margin | 156 |
| minimap row + margin | 23 |
| transcript row + margin (`StripHeight` 197, nine lines) | 203 |
| speakers header + margin | 32 |
| marks dock (`CompactCollapsedDockHeight`) | 150 |
| **left for the grid** | **201** |

The grid needs `rows × (tile + 8) + 12`, worst case 3 rows of 54px compact
tiles = 198 — 3px spare. A compact tile is two text rows (name, then sub
title and talk time), and the open mark's start replaces the sub title while
the mark is open, because there is no height for the middle row a full tile
has. Without transcription the strip is absent and the 72px floor holds.

That 197px is the strip's **minimum**, sized for the three-row worst case.
With one or two rows of tiles the grid leaves height empty, and
`RecordingWindow.FitTranscriptToGrid` hands it to the strip
(`TranscriptView.SetFitHeight`) on every resize and roster change, so the
transcript grows instead of the screen showing a gap under the tiles. It
solves against grid area + strip growth, a sum the rest of the screen fixes,
so the two cannot chase each other. A notice banner shrinks the strip back
toward the minimum before the grid has to scroll. Two limits that follow from this and are *not* bugs:

- **A visible notice banner costs ~60px**, so the densest rosters scroll while
  one is up. A notice is exceptional and the scrollbar is there for it; "no
  scroll" describes the normal case, not an invariant.
- **The expanded transcript strip costs another 103px** (`ExpandedStripHeight`
  300 against `StripHeight` 197), so the grid scrolls whenever it is up. That
  is the operator's own trade, made with the ⤢ toggle and remembered per PC,
  and the nine-line default is what the budget above is written for.
- **The guarantee is for the default 860px height**, not the 1180×760 minimum
  section 05 sets. At 760 the grid gets 162px and scrolls, which is what a
  scrollable grid is for.

## Settings vs. Setup — what belongs to the PC, what to the meeting

Two homes for what looks like one pile of options, and the line between them
is *what the value is about*, not how often it changes:

- **`SettingsWindow`, reached from the Library** — the machine. Where
  recordings are saved (`AppSettingsStore.SessionsRoot`), the mark-start
  offset and the MP3 bitrate a new meeting starts from, the whisper model
  file, its language, engine, accuracy and the per-language dictionary
  (`TranscriptionSettingsStore`), and the copyable diagnostics Log. An
  operator sets these once on this PC.
- **`SetupWindow`, before every meeting** — the meeting. Title, date, room,
  the roster and its keys, presets, split interval, overlapping marks, and
  the Live-transcription on/off toggle. Plus the **unskippable input check**
  — device and level meter — which the design guide's section 07 makes a
  ritual, so it never moves to Settings.

Both screens write `transcription.json`, and both must **read-modify-write**
it. `SetupWindow.RememberTranscription` once saved a brand-new `Settings`
object holding only the three fields that screen owns, which silently reset
`CudaPath` every time the operator flipped the Live-transcription toggle —
the folder chosen in Settings was gone by the next launch, and speech
recognition was back on the CPU with nothing to explain why. Any new field on
that type inherits the same trap.

Setup shows a read-only echo with a "Settings" link for each value it no
longer owns, so nobody starts a recording without seeing where it will land.
The echo takes its value from `_options`, which is seeded from the app
defaults but **overridden by a saved plan** — a `MeetingPlan` records what it
was saved with, and reopening it must not silently retune it. Coming back
from the dialog adopts the app defaults, because the operator just chose
them there deliberately.

Two path rules fall out of this and are easy to break:

- `AppPaths.EnsureRoot()` creates `Documents\VoxMark\` and
  `AppPaths.EnsureCreated()` creates that **and** the (redirectable)
  sessions folder. Anything writing an app-level file — `plans.json`,
  `presets.json`, `transcription.json` — calls `EnsureRoot`. They were once
  the same call, and a redirected save location meant `Documents\VoxMark\`
  was never created, so the next `plans.json` write threw
  `FileNotFoundException` from a click handler and took the app down.
- Every store write reachable from a click handler is wrapped, and its
  diagnostic goes to `AppPaths.Note` for the Settings Log. An unhandled
  exception on the dispatcher is not an error message, it is a closed app.

## Losing the input device mid-meeting

Section 11 says recording never stops, and the input device is the most
common way it tries to. Three rules hold this together, all in
`AudioCaptureService`:

- **A watchdog, not just an event.** `RecordingStopped` is the polite way a
  driver says it has gone, and it is not always sent — a device can simply
  stop delivering buffers. A one-second timer notices three seconds of
  silence-from-the-device (not a silent room; no buffers at all) and runs the
  same recovery. It also keeps trying: if nothing can be opened right now it
  says so **once** and the next tick tries again, so a meeting resumes by
  itself rather than needing the app restarted.
- **A different format is accepted, by rolling a new file.** The old code
  refused any replacement whose `WaveFormat` differed from the open MP3's,
  which is precisely the Bluetooth-headset case — Windows re-shuffles the
  inputs and the replacement is 16 or 48 kHz where the file was 44.1 — and
  that refusal is what used to end the meeting for good. An MP3 is encoded
  for one format from its first frame, so the answer is to finish that file
  and continue into the next one. `audio_format` then names both, and a
  session that never asked for a split can legitimately end up with
  `meeting.mp3` and `meeting_part02.mp3`.
- **The clock counts what reached a file.** `ElapsedSeconds` accumulates
  `bytes ÷ AverageBytesPerSecond` per buffer instead of dividing one byte
  total by one constant, because a format change makes that constant a lie.
  It is still the sample count and still never the wall clock; the two wall
  clocks in this file (`_lastBufferAt`, `_lastWriterRetry`) answer "is the
  hardware alive?" and nothing else.

**System audio (WASAPI loopback) is opened on a thread-pool thread and
disposed off the UI thread** (`AudioDevices.OpenLoopback` / `Close`, #62).
Built on WPF's STA thread, NAudio's capture thread reads its COM objects
through the UI thread, and `Dispose` joining that thread from the UI froze
the app the moment Setup's meter reopened or switched the device. Don't
"simplify" it back to a plain `new WasapiLoopbackCapture()` on the UI thread.
More generally, **Setup never lists, opens or closes a device on the UI
thread** (#64): `AudioDevices.ListAsync`, `InputLevelMeter.StartAsync` and
`CloseInBackground` run on the thread pool with timeouts, the meter opens
once (not on the selection and again on `Loaded`), and each step is written
to `voxmark-crash.log` with `AppPaths.Trace`, because a driver that hangs
leaves no other record once the app is force-closed.

`TranscriptionService.Push` re-stretches a buffer whose rate changed back to
the rate the pipeline started at, because its whole timebase is
`framesConsumed ÷ sourceSampleRate` — a drifting transcript clock would be
worse than a slightly rougher chunk.

## Output contract (read section 10 before touching `MarkdownExporter`)

The Markdown file is the meeting's record. The design guide calls its format
"a contract, not a suggestion": front-matter field order, the separate
`## Gaps` table, and the `HH:MM:SS.mmm` timestamp format (offset from the
start of `audio_file`, not wall-clock) are all load-bearing. Don't reshape
this without re-reading section 10 and confirming — the guide itself flags
the format as *its* proposal, not a settled requirement, so if it needs to
change, that's a real decision, not a refactor.

**The file carries the record and nothing else** — at the user's
request, every piece of guidance aimed at a downstream reader is gone:

- **No `## Agent Instructions`.** There used to be a standing brief for an
  LLM — routes, alignment steps, a `transcript.md` layout, cautions about
  recognition errors and abbreviations — placed first in every file. The
  user wants the original transcript, not a prompt wrapped around it.
  Don't bring it back from git history or the design guide.
- **No explanatory prose.** No paragraph under the table headings, no
  "transcribe these, but attribute with care", no Notes bullets restating
  the timebase, the attribution rule or that overlap was *not* allowed.
  `## Notes` holds only facts about this recording — pauses, recognition
  that fell behind, auto-closed marks, overlap allowed, dropped buffers,
  device fallbacks — and is left out when there are none.
- **Each time is printed once.** The timebase is stated once, in the front
  matter's `timebase:` key. A combined file lists `audio_files` and no longer
  repeats it as `audio_file: N files` and `audio_parts: N`. And see below.

**With a transcript, the transcript is the timeline.** A session with
recognised speech gets a `## Transcript` section and **no** segments or gaps
tables, because every mark appears in it anyway: one `### N · S1 · Name —
start → end` heading per turn, carrying the mark's own times (the operator's
handover, not whisper's segment span), the recognised segments under it one
per line exactly as whisper returned them (trimmed, never joined into a
paragraph), and `_(no speech recognised)_` under a mark nothing was heard
in, so no mark is lost. Speech while no speaker was marked gets an
`### unmarked — start → end` heading spanning its own words. A segment goes
to the mark it overlaps most (`TranscriptMapper`); that is no longer stated
in the file. A session with no transcript — every Lite export — keeps the
`## Speaker segments` and `## Gaps` tables, which are then all it has to say.
`transcription:` and `transcript_coverage:` are appended to the front matter
only when there is a transcript.

A session with a completed final pass also gets `{base}_final.md` (same
contract, the final transcript) and `{base}_compare.md`; see "Final pass"
above. `{base}.md` stays the live record.

A split session also gets **one further Markdown covering the whole
meeting**, `{base}_full.md`, written by `MarkdownExporter.BuildCombined`. The
split is a property of the audio, not of the meeting: the marks, gaps and
transcript already share one continuous timeline, so the combined document is
exactly the unsplit one plus an `audio_files` list saying which MP3 holds
which stretch. The per-part files are still written, and `Build`'s `split`
flag still means "this document is one part of several", which is why none of
the per-part clipping runs for the combined file. The MP3s are *not* joined;
that would mean re-encoding, and a single large file is usually what the
split was avoiding. The suffix is `_full` rather than the bare stem because a
session that rolled a file after an input change already has `{base}.mp3` as
its part 1.

The roster front matter names each speaker with `title:` and `subtitle:`
(`name:`/`role:` before v1.3.0). The app never reads its own Markdown back, so
this only matters to whatever consumes the file downstream.

The guide's sample Notes bullet "Mark starts are shifted N s earlier than the
operator's key press" is **not** written either — the user asked for it gone
before the rest. The raw press time is still journalled per mark.

## Windows build & packaging

**The deliverable for Windows users is one `.exe` file, self-contained, no
setup.** This is a project requirement, not a default to optimize away — and
it holds for *both* editions.

```powershell
dotnet publish src/MeetingRecorder/MeetingRecorder.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:Edition=Full `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/full

dotnet publish src/MeetingRecorder/MeetingRecorder.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:Edition=Lite `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/lite
```

This is already encoded in `MeetingRecorder.csproj` (`SelfContained`,
`PublishSingleFile`, `RuntimeIdentifiers=win-x64`, and for Full
`IncludeAllContentForSelfExtract` + `EnableCompressionInSingleFile`) and in
the CI workflow — don't remove those properties to "simplify" the project
file. The workflow also asserts that neither publish directory contains
anything but the exe, because a loose DLL beside it is exactly how this
requirement gets broken by accident.

**Prerequisites, precisely:**

- *To run the built `.exe`:* nothing. Self-contained — the .NET runtime
  and the MP3 encoder are embedded in the file. Only requirement is
  64-bit Windows 10/11. Don't add a step asking end users to install the
  .NET runtime, or to install ffmpeg for MP3 — both defeat the point.
- *To build from source:* the .NET 8 SDK, and Windows (or CI's
  `windows-latest`) — WPF's reference assemblies for `net8.0-windows` only
  exist on Windows. This dev sandbox is Linux, so builds here are
  validated by reading the code and by CI, not by running `dotnet build`
  locally.
- *One unavoidable rough edge:* the exe is unsigned, so first launch shows
  a Windows SmartScreen warning. There's no free way to remove that — tell
  users **"More info" → "Run anyway."** Don't add registry tweaks or
  unblock scripts asking users to lower their system's security settings.

CI (`.github/workflows/build-windows-exe.yml`) publishes both exes on every
push to `main` and uploads them as build artifacts; pushing a `v*` tag also
attaches both to a GitHub Release — and then strips the `.exe` assets from
every release **older than the previous one**, since two 150–230 MB binaries
per version count against the repository's storage forever. The newest and
the one just before it keep their exes, at the user's request, so there is
always a build to fall back to. Older releases keep their tag, notes and source archives, and
gain a line saying where the binaries went. "Older" is measured against the
release the run just published, so re-running an old tag never strips a newer
one. If you change build flags, make sure that
workflow still produces two working single-file exes — it's the actual proof
the packaging requirement is met, since it can't be verified locally here.

## Repo conventions

- Default branch: `main`. Feature work happens on branches, opened as PRs
  into `main` — see the repo's CI checks before merging.
- Keep commits scoped to one logical change with a clear message.
- **Work is tracked in GitHub issues.** Every bug report and improvement
  request gets an issue (labels `bug`, `enhancement`, `refactor`, `task`)
  before work starts; something found out of scope during a task becomes
  its own issue rather than a quiet extra change. A PR names what it closes
  with `Closes #N` in its body so merging closes the issue, and release
  notes list the issues a release closed.
- Don't commit recordings, session output, or `bin/`/`obj/`/`publish/` —
  see `.gitignore`.
