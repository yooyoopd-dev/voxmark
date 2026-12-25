# VoxMark

VoxMark captures live meetings with precision speaker tagging, giving you
audio and timestamps for your LLM.

> **VoxMark** is an offline Windows meeting recorder. You tap a key when the
> speaker changes. VoxMark records one MP3 and can transcribe the speech on
> your own PC. Each line lands under the right speaker, in a Markdown file
> ready to hand to an LLM for minutes and summaries.
>
> **VoxMark**은 오프라인 Windows 회의 녹음기입니다. 화자가 바뀔 때 키 하나를
> 누르면 됩니다. 회의 전체가 MP3 한 파일로 녹음되고, 음성 인식도 내 PC에서
> 바로 할 수 있습니다. 모든 문장이 해당 화자 아래로 정리된 Markdown이 나오며,
> LLM에 넘기면 회의록과 요약이 바로 나옵니다.

| | English | 한국어 |
|---|---|---|
| 🎙 | **One-key speaker marking** — number keys or tiles, global hotkeys, live repair and undo | **키 하나로 화자 마킹** — 숫자키·타일 클릭, 전역 단축키, 실시간 수정·되돌리기 |
| 📝 | **On-device live transcript** — Whisper on NVIDIA CUDA, any Vulkan GPU (Intel Arc, AMD) or CPU | **PC 내 실시간 받아쓰기** — Whisper, NVIDIA CUDA·Vulkan GPU(Intel Arc, AMD)·CPU 지원 |
| ✏️ | **Fix it as you go** — edit, strike out or join lines live, then review with find and replace all | **바로 고치는 자막** — 녹음 중 줄 수정·삭제·합치기, 끝나고 검색·일괄 치환 |
| 📖 | **A dictionary that learns** — English and Korean lists with `heard => correct` rules, built from your own edits | **배우는 사전** — 영어·한국어 분리, `오인식 => 정답` 규칙, 내가 고친 단어로 자동 제안 |
| 🤖 | **LLM-ready Markdown** — speaker segments, gaps and the recognised transcript, nothing else | **LLM용 Markdown** — 화자 구간·공백·원본 자막만 담음 |
| 🔒 | **Offline, one exe** — no install, no account, no network, and recording never stops | **오프라인 단일 exe** — 설치·계정·네트워크 불필요, 녹음은 절대 멈추지 않음 |

One Windows PC sits in the meeting room, records the whole thing to a single
MP3, and lets one operator mark who is speaking by clicking a tile or
pressing a number key. On Stop it writes that MP3 plus a Markdown file of
speaker segments and timestamp gaps — hand both to an LLM and you get a
per-speaker transcript.

It can also do the transcribing itself: turn on **live transcription** and
VoxMark recognises the speech on your own PC while you mark, then writes the
words into the Markdown under the speaker you marked.

Offline only — no accounts, no network calls, no cloud sync. That includes
speech recognition: the model is a file you supply, and VoxMark never
downloads anything.

## Download

**[⬇ Download the latest release](https://github.com/yooyoopd-dev/voxmark/releases/latest)**

There are two files in the Assets list. Both are the same app; pick one.

| | Size | Speech recognition |
|---|---|---|
| **`VoxMark-Lite.exe`** | 157 MB | No — records and marks, exactly as before |
| **`VoxMark.exe`** | 229 MB | Yes — whisper on your GPU or CPU |

**Take Lite unless you want transcription.** Everything else about the two is
identical, and a session recorded with one opens in the other.

Both are large because each one carries the entire .NET runtime and WPF — that
is the price of an exe that needs no install. The full build adds the whisper
engine and its CUDA kernels on top, but is compressed, which is why the gap
between them is smaller than the payload it carries.

No GitHub account, no login, no sign-up — release files are public, so you
can download them on any PC.

> **Note:** the per-build files under the repository's *Actions* tab are
> GitHub *artifacts*, and those always require a GitHub login to download,
> even on a public repository. That's a GitHub restriction, not a setting
> this project can change. Use the Releases page above instead.

## Install and run

There is no installer. `VoxMark.exe` **is** the whole app:

1. Copy `VoxMark.exe` anywhere you like — Desktop, `C:\Tools\`, a USB stick.
2. Double-click it.
3. Windows SmartScreen will warn you the first time, because the file is not
   code-signed. Click **More info → Run anyway**.

That's it. Nothing is written to `Program Files`, nothing is added to the
registry, and there is no uninstaller — to remove VoxMark, delete the file.

**Requirements:** 64-bit Windows 10 or 11. Nothing else. You do **not** need
to install the .NET runtime, ffmpeg, or any codec — the .NET runtime and the
MP3 encoder are embedded inside the exe, which is why it is a fairly large
download. The full build is compressed, so its first launch takes a few
seconds longer while it unpacks; after that it starts normally.

For GPU-accelerated transcription you need a reasonably current display driver
— NVIDIA, Intel Arc / Xe or AMD. The exe carries two GPU engines: NVIDIA
**CUDA**, the fastest, which needs NVIDIA's CUDA 12 runtime libraries on the
machine (see below), and **Vulkan**, which needs nothing beyond the driver and
runs on any of those GPUs. Without a usable GPU it falls back to the CPU on its
own, and says so.

## Live transcription

Only in `VoxMark.exe` (the full build), and off until you turn it on.

**1. Get a model.** VoxMark does not download one — that is what keeps the
offline promise true on a locked-down network. You need a whisper *ggml*
model file, which is a single `.bin`. The usual source is Hugging Face's
[`ggerganov/whisper.cpp`](https://huggingface.co/ggerganov/whisper.cpp/tree/main)
repository. On a machine with no access, download it somewhere that has
access and copy the file across.

| Meeting | With an NVIDIA GPU | Without one: live | Without one: after the meeting |
|---|---|---|---|
| Korean, other languages | `ggml-large-v3-turbo-q8_0.bin` (~870 MB) | `ggml-small-q8_0.bin` (~260 MB) | `ggml-large-v3-turbo-q8_0.bin` |
| English | `ggml-distil-large-v3.5.bin` (~1.5 GB, below) | `ggml-small.en.bin` (~490 MB) | `ggml-distil-large-v3.5.bin` |

**Without an NVIDIA GPU** a large model usually cannot keep up, and the live
text then skips parts of the meeting (the MP3 never does). Put both files of
your language's row in the Models folder and leave the models on **automatic**
in Settings. VoxMark times each one on this PC in the background, never while
recording, and uses the most accurate model that keeps up during the meeting.
The more accurate one transcribes the MP3 afterwards, when you ask for it on
the screen after Stop, which also says roughly how long it will take.
**Settings → Speed on this PC** shows the measurements. A model you pick with
**Browse** is never replaced.

The `.en` models are English-only and noticeably better at English than the
multilingual ones of the same size.

**English meetings on an NVIDIA GPU — distil-large-v3.5.** For English, the
recommended model is `distil-large-v3.5`, from Hugging Face's
[`distil-whisper/distil-large-v3.5-ggml`](https://huggingface.co/distil-whisper/distil-large-v3.5-ggml)
repository. Get it from the
[direct download](https://huggingface.co/distil-whisper/distil-large-v3.5-ggml/resolve/main/ggml-model.bin)
(`ggml-model.bin`, f16, ~1.5 GB). After it downloads, rename it to
`ggml-distil-large-v3.5.bin` so you can tell it apart from other models.

- The original page,
  [`distil-whisper/distil-large-v3.5`](https://huggingface.co/distil-whisper/distil-large-v3.5),
  holds the PyTorch weights, which VoxMark cannot load. Use the `-ggml` repository.
- The model is English-only. Do not use it for Korean or Auto-detect meetings.
  Until the English recognition mode ships (#29), set the meeting language to
  English by hand.

**2. Drop it in.** Put the `.bin` in `Documents\VoxMark\Models\` and VoxMark
finds it by itself. (Or use **Browse** on the setup screen to point at it
anywhere.)

**2-1. Set up CUDA acceleration.** Create a folder (e.g., D:\CUDA or wherever you prefer) and copy `cudart64_12.dll`, `cublas64_12.dll`, and `cublasLt64_12.dll` into it. Then, add that folder path to your system PATH (or place the three .dll files directly in the VoxMark application directory).

**2-2. Teach it your words (optional).** **Settings → Speech recognition →
Dictionary** holds two lists, kept separately for **English** and **Korean**
(pick the language at the top of the block; a meeting set to Auto-detect or
another language uses both):

- **Vocabulary** — the names, products and abbreviations your meetings are
  full of, one per line. Whisper is told it has already heard them, which
  makes those spellings more likely. It is a nudge, not a guarantee.
- **Corrections** — one rule per line, written `heard => correct`, for
  example `in video => NVIDIA`. Whenever the recogniser produces the left
  side, it is rewritten to the right side. This is the fix for a word that
  keeps coming back wrong the same way, and the strip counts the rewrites
  ("3 dictionary fixes") so you can see the rule working.

You do not have to write the rules from memory: after a meeting, the export
screen lists **Corrections you made** — every word you changed by hand in the
transcript, most-repeated first — and adds any of them to the dictionary in
one click.

**Accuracy** chooses between beam search (better words, about twice the work
— the default on a GPU) and greedy decoding (the default on a CPU).

**3. Turn it on.** Setup → Recording options → **Live transcription**. The
line underneath tells you which model it found, which **language** whisper will
listen for (English unless you change it in Settings; the recording screen
shows it again beside the transcript), and whether it is running on
`CUDA`, `Vulkan` or `CPU`. If something is missing it says what, and recording
still goes ahead without a transcript — transcription can never stop a
recording.

While recording, a nine-line strip under the minimap shows the words as they
are recognised, a few seconds behind the room, with each line's timecode in
the colour of whoever was marked at that moment. Scroll it back to re-read;
it stops following the live edge until you scroll to the bottom again.

**Click a line to correct it.** Whisper is good but not right, and a name or a
piece of jargon it mangles is obvious to you in the room and unrecoverable to
whoever reads the file later. Enter commits, Esc abandons, Tab moves on to the
next line, and the correction goes into the exported Markdown as well as the
on-disk journal. While a line is open, **✕** strikes it out (whisper does
invent a sentence over a silence now and then) and **⤒** joins it onto the
line above when a sentence came back cut in two. The **⤢** chip in the strip's
corner makes it twice as tall — the speaker grid scrolls to make room — and
VoxMark remembers the choice.

**Review it afterwards.** The export screen's **Review transcript…** opens
every line with the speaker it will be filed under, click-to-edit, strike-out
and join, a filter box, and **Replace all** for the name that came back wrong
the same way forty times. Closing it rewrites the Markdown with the corrected
words. Works in the Lite build too, for a session recorded on a Full one.

The minimap under the waveform shows the turn in progress as a growing
coloured block, so the speaker being marked right now is visible there and not
only on the tile.

The strip appearing a few seconds behind is the decoder working, not a
mistiming: each line carries the timecode of the audio it came from, which is
the same clock the marks are on. Recognition also **ends a chunk wherever you
marked a speaker change**, so a sentence spoken across a handover is not
decoded as one block and then handed wholesale to one of the two speakers.

### Running it on the GPU

Speech recognition works on the CPU with no setup at all, but it runs at
roughly the speed of the meeting itself — so on a long meeting the live
transcript settles about twenty seconds behind the room. On an NVIDIA GPU the
same model runs several times faster than real time and the strip stays within
a few seconds. **The words are identical either way; only the delay changes.**

`VoxMark.exe` already carries the CUDA engine (`ggml-cuda-whisper.dll`, about
390 MB of the download). What it does **not** carry are NVIDIA's own CUDA 12
libraries — `cudart64_12.dll`, `cublas64_12.dll` and `cublasLt64_12.dll` —
which come to roughly 700 MB between them and would quadruple a file whose
whole point is being one small exe. Those have to be on the machine, and
**the NVIDIA display driver does not install them**: it provides `nvcuda.dll`
and nothing else. If they are missing the CUDA engine cannot load, VoxMark
falls back to the CPU, and the setup screen says so before you start.

**No CUDA libraries? You still get the GPU.** Since 1.4.0 the exe also carries
a **Vulkan** engine, which runs on the same NVIDIA card — and on Intel Arc / Xe
and AMD graphics — with only the display driver installed. The engines are
tried in the order CUDA → Vulkan → CPU, so a machine without the CUDA runtime
lands on Vulkan rather than the CPU. CUDA remains the faster of the two on an
NVIDIA card, which is why the routes below are still worth taking there.
**Settings → Speech recognition → Engine** can force any one of the three if a
GPU driver misbehaves; the change applies from the next launch.

**How to tell which one you are on:** the line under *Live transcription* on
the setup screen, or **Settings → Speech recognition**. During a recording,
the status beside the transcript strip reads `… / CUDA`, `… / Vulkan` or
`… / CPU`.

**Requirements:** an NVIDIA GPU and driver 527 or newer (run `nvidia-smi` — the
"CUDA Version" it prints is the highest your driver supports, and it needs to
be 12.0 or above). VRAM is rarely the limit: `small.en` needs about 1 GB.

Then pick whichever route your machine allows.

**Route 1 — install the CUDA runtime.** Download the *CUDA Toolkit 12.x*
installer from NVIDIA, choose **Custom**, and untick everything except
**CUDA → Runtime**. That puts the three libraries on the PATH and VoxMark
finds them on the next start. Nothing else about VoxMark changes.

**Route 2 — copy three files (no installer, no admin).** For a machine that
cannot run the NVIDIA installer, copy the three DLLs into:

```
Documents\VoxMark\cuda\
```

VoxMark adds that folder to its own search path at startup — nothing is
written to the system, and no other program is affected. The files live in
`%CUDA_PATH%\bin\` on any machine with the toolkit installed, and are also
in NVIDIA's `nvidia-cuda-runtime-cu12` and `nvidia-cublas-cu12` redistributable
packages. Copy them from a machine that has them the same way you copied the
model file across.

**Anywhere else is fine too.** The three files come to about 700 MB, so if the
C: drive is tight, put them on another drive and point VoxMark at it:
**Settings → Speech recognition → CUDA libraries → Browse…** (`D:\cuda\`, a
network share you have mapped, anywhere). **Reset** goes back to the folder
under Documents. VoxMark only adds whichever folder you name to its own search
path and never writes to it, so the same folder can be shared with other
software.

> **Tip — keeping it off a full C: drive.** A single-file exe unpacks itself
> into `%TEMP%\.net\VoxMark\` on first run, and the full build's CUDA engine
> makes that about 400 MB *per version you have run*. Old folders there are
> never cleaned up automatically; deleting all but the newest is safe — the
> next start simply unpacks again.
>
> To move the unpacking itself off C:, set the environment variable
> `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a folder on another drive before
> launching (`setx DOTNET_BUNDLE_EXTRACT_BASE_DIR D:\voxmark-temp`, then open a
> new session). That is read by the .NET host before VoxMark starts, so it
> cannot be a setting inside the app. Between that, **Save recordings to**, the
> model file and **CUDA libraries**, everything large VoxMark touches can live
> on a different drive.

## Where your recordings go

Everything stays on the machine that recorded it, under your Documents
folder:

```
Documents\VoxMark\
  presets.json                          ← saved rosters
  plans.json                            ← meetings set up in advance
  Sessions\
    2026-03-12_weekly-product-review\
      weekly-product-review_2026-03-12.mp3   ← the audio
      weekly-product-review_2026-03-12.md    ← speaker segments + gaps, for the LLM
      session.json                           ← app state
      marks.jsonl                            ← append-only journal (crash recovery)
      transcript.jsonl                       ← recognised speech (only if transcription was on)
  Models\
    ggml-small.en.bin                     ← speech models you supply (full build only)
```

The `.mp3` and the `.md` are the two files you hand to an LLM. Deleting a
session inside the app only unlists it — VoxMark never deletes your audio.

## Using it

1. **Library** — every past meeting is a folder on this machine. Start a new
   one, or finish exporting a session the app never got to close.
2. **Setup** — title the meeting, pick the input device and watch the level
   meter (it defaults to whatever Windows itself calls the default input, and
   says plainly whether a quiet meter means silence or a device that is not
   sending anything), build the roster. Each speaker has a **Title** and a
   **Sub title** — a name and whatever else helps you pick them out mid-meeting
   (role, team, seat) — and a marking key (1-9, 0, then Shift+1 … Shift+6, up to 16 speakers) you can
   reassign by clicking its key cell; absent people keep their slot and colour.
   Both lines show on the speaker's tile while recording. Save the roster as a
   preset to reuse it.
3. **Record & mark** — press a speaker's key (or click their tile) when they
   start; press another speaker's key to hand over in one boundary. Every
   mark start is backdated 0.8 s, because a human always presses late.

   | | |
   |---|---|
   | `1`…`9`, `0` | mark speakers 1-10 |
   | `Shift+1` … `Shift+6` | speakers 11-16 |
   | `Alt+1`…`0` | the same, from any other app — a toast confirms |
   | `Space` | close the open mark without opening another |
   | `Ctrl+Z` / `Ctrl+Y` | undo / redo, unlimited |
   | `Ctrl+P` | pause — the audio is cut and rejoined |
   | `Ctrl+E` | expand the marks dock to repair marks live |
   | `Ctrl+N` | add a speaker mid-meeting |
   | `↑` `↓` `Enter` | move and open a mark in the dock |
   | `←` `→` (`Shift` for 0.5 s) | trim the open mark's start by 0.1 s |
   | `Esc` | stop — asks once, inline |

   The arrow keys are the quick fix for pressing a beat late: they move the
   open mark's start, and the speaker tile and the waveform flag both show
   that time as it moves. The handover boundary travels with it, so a nudge
   never opens a gap. (Once a row is selected in the expanded dock, the
   arrows edit that row instead.)

   The dock flags its own suspects: marks under 2 seconds, and sub-0.3-second
   gaps between two different speakers. Recording never stops while you edit.
4. **Stop** — writes the MP3 and the Markdown into the session folder shown
   above. With transcription on, the Markdown's body is a `## Transcript`
   section in place of the tables, with the recognised words grouped under
   the speaker you marked, one recognised line per line:

   ```markdown
   ### 7 · S2 · Jane Park — 00:12:04.100 → 00:12:41.800
   The words spoken during that mark,
   each recognised segment on its own line.

   ### unmarked — 00:12:41.800 → 00:12:50.000
   Anything said while no speaker was marked shows up here instead.
   ```

   Every mark keeps its heading even when nothing was recognised in it, so
   the transcript carries the whole timeline and the segments and gaps tables
   would only repeat it. Without transcription the file is those two tables.

### Marking on the beat

Every mark can be shifted back automatically, on the theory that you press the
key a moment after the speaker starts. **The default is 0 s** — no shift —
because most operators watch the waveform and stamp the boundary they can see,
and a shifted mark moves the handover back into the previous speaker's words,
which is how their last sentence ends up under the next speaker's name.

If you mark by ear instead, Settings ▸ **Mark start offset** offers −0.4 to
−1.6 s. VoxMark journals the raw key-press time with every mark either way, so
the choice is never destructive. Upgrading does not change a value you already
chose — a saved setting is a preference, not a default.

### Setting a meeting up in advance

The Date & time field is the meeting's own time, not a clock — type when the
meeting is. **Save setup** (Ctrl+S) stores the whole thing (title, time, room,
roster, options), and it appears at the top of the library as *Ready to
record*. Walk into the room, pick it, press Start.

### Splitting a long meeting

Under Recording options, **Split recording** rolls to a new MP3 every 1, 2, 5,
10, 15, 30 or 60 minutes instead of writing one large file — useful when whatever
consumes the recording has an upload or context limit. Each MP3 gets its own
Markdown, and **timestamps keep counting from the first file** rather than
restarting, so a time means the same thing in every chunk. Each file says
where it sits:

```yaml
audio_file: weekly-product-review_2026-03-12_part02.mp3
audio_part: 2 of 4
audio_part_start: 00:15:00.000
timebase: offset from the start of part 1, continuing across every part;
          subtract audio_part_start to seek inside audio_file
```

A turn that runs across a boundary appears in both files, cut at the
boundary, so no speech is lost.

Alongside those per-part files, a split session also writes one
`..._full.md` covering the **whole meeting** — every mark, gap and transcript
line on one continuous timeline, with a list of which MP3 holds which stretch
of audio:

```yaml
audio_file: 4 files — see audio_files
audio_files:
  - file: weekly-product-review_2026-03-12_part01.mp3
    start: 00:00:00.000
    end: 00:15:00.000
  ...
audio_parts: 4 (this file covers all of them)
```

That is the file to hand an LLM: it says the same thing as the four together,
without asking anything to stitch them back into one meeting. The audio is
*not* joined — merging MP3s would mean re-encoding them, and a single large
file is usually the thing the split was avoiding.

## Build from source

Building requires **Windows** and the
[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) — WPF's
reference assemblies for `net8.0-windows` only exist on Windows.

```powershell
# run it directly
dotnet run --project src/MeetingRecorder

# the full exe, with speech recognition
dotnet publish src/MeetingRecorder/MeetingRecorder.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:Edition=Full `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/full

# the lite exe, without it
dotnet publish src/MeetingRecorder/MeetingRecorder.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:Edition=Lite `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish/lite
```

Each produces a `VoxMark.exe` — one file, the entire deliverable. `Edition`
defaults to `Full`; the release ships the Lite one renamed to
`VoxMark-Lite.exe`. Lite compiles the transcription code out rather than
disabling it, so its setup screen has no row for it at all.

## Releasing a new version

[`.github/workflows/build-windows-exe.yml`](.github/workflows/build-windows-exe.yml)
builds both exes on every push to `main` and on every pull request, and
checks that each one really is a single file with nothing loose beside it.
Publishing a release attaches `VoxMark.exe` and `VoxMark-Lite.exe` to it,
which is what makes the builds downloadable without a login. There are two
ways to trigger that:

**From the Actions tab** — open *Build Windows EXE*, click **Run workflow**,
and type the version (`v1.1.0`). The workflow creates the tag and the release
itself, so this needs no local git and no push rights.

**By pushing a tag:**

```bash
git tag -a v1.1.0 -m "VoxMark 1.1.0"
git push origin v1.1.0
```

Either way the exe appears under that release's Assets once the run
finishes.

## Design and scope

The full behavioural spec is the design guide this was built from —
[`docs/recorder-design-guide.html`](docs/recorder-design-guide.html), meant
to be read as text rather than opened in a browser. Development conventions
and what's implemented vs. deferred are in [`CLAUDE.md`](CLAUDE.md).

All five screens in the design guide are built — library, setup, record,
marks dock, export — along with the global hotkeys, the crash-recovery
journal, presets and live mark repair. Speech recognition is an addition on
top of the guide rather than something it asked for; with it on, a
`## Transcript` section replaces the guide's segments and gaps tables.

Two things are deliberately left out, and both are judgement calls rather
than gaps: **audition playback** in the marks dock (the guide only wants it
with headphones attached, which cannot be detected reliably, so the button
ships in its documented disabled state) and **bundled Inter / JetBrains
Mono** (shipping font files fights the one-small-exe requirement, so the app
substitutes Segoe UI Variable and Cascadia Mono). See "Scope of this build"
in [`CLAUDE.md`](CLAUDE.md) for the full list and the reasoning.

## Coming next

None of the following is built yet. The plan is in
[`docs/recognition-accuracy-plan.md`](docs/recognition-accuracy-plan.md),
and each item is tracked as a GitHub issue.

- **v1.4.6 — crash safety on stop (#27).** A slow PC could crash while
  stopping a long recording and lose the session. This release:
  - Guards the whisper callback.
  - Stops writes to a transcript file that has already been closed.
  - Writes a readable `{base}_autosave.md` every minute while recording.
- **v1.5.0 — two recognition modes (#28, #29).**
  - **Standard** is today's multilingual pipeline, and the only mode for Korean.
  - **English accuracy** is for English meetings. It uses `distil-large-v3.5`
    (see above), fixes the language to `en`, and cuts live chunks of 6–24 s.
  - You choose the mode per meeting on Setup, and set the default in Settings.
- **v1.5.0 — final pass after recording (#30, #33).** Once the meeting ends,
  the whole MP3 is transcribed again with longer chunks (24–28 s) cut at the
  speaker marks, and the result replaces the Markdown. This takes at most
  30 minutes per hour of audio. The live transcript is kept, and corrections
  you made live are offered as dictionary rules first.
- **v1.5.0 — accuracy scorer (#31).** If a session folder has a
  `reference.txt`, a test run scores the transcript as WER for English or CER
  for Korean. The settings are chosen from those numbers (#32).

## For Whisper Model & CUDA 12 Runtime

https://huggingface.co/ggerganov/whisper.cpp/tree/main

Galaxy Book 4 Ultra (CUDA RTX 4050): ggml-large-v3-turbo-q8_0.bin

English meetings on CUDA: ggml-distil-large-v3.5.bin — https://huggingface.co/distil-whisper/distil-large-v3.5-ggml/resolve/main/ggml-model.bin

Galaxy Book (Non-CUDA): ggml-small-q8_0.bin and ggml-large-v3-turbo-q8_0.bin (English: ggml-small.en.bin and ggml-distil-large-v3.5.bin)

https://developer.nvidia.com/cuda-12-0-0-download-archive

The speed test's two spoken sentences are from Google's
[FLEURS](https://huggingface.co/datasets/google/fleurs), CC BY 4.0.
