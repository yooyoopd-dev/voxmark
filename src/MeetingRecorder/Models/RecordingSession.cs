using System.IO;
using System.Text.Json.Serialization;

namespace MeetingRecorder.Models;

/// <summary>
/// Everything about one meeting. Serialised to <c>session.json</c> beside the
/// audio (section 10, "Session folder"), which is also what lets the library
/// list a session and offer to finish an interrupted one.
/// </summary>
public sealed class RecordingSession
{
    public string Title { get; set; } = "";
    public string Room { get; set; } = "";
    public string SessionFolder { get; set; } = "";

    /// <summary>The first (or only) MP3. Kept for the library and the summary screen.</summary>
    public string AudioFileName { get; set; } = "";

    /// <summary>File name stem without the extension — parts append "_partNN" to it.</summary>
    public string AudioBaseName { get; set; } = "";

    /// <summary>
    /// Every MP3 this session wrote, in order. One entry unless the operator
    /// asked to split the recording; each entry carries where it sits on the
    /// session-wide timeline.
    /// </summary>
    public List<AudioPart> AudioParts { get; set; } = new();

    public List<Speaker> Speakers { get; set; } = new();
    public SessionOptions Options { get; set; } = new();

    public string InputDeviceName { get; set; } = "";

    /// <summary>Written verbatim into the Markdown's <c>audio_format</c> field.</summary>
    public string AudioFormatDescription { get; set; } = "mp3 / 128 kbps / 44100 Hz / mono";

    /// <summary>
    /// When the meeting was scheduled for, as typed on the setup screen. It
    /// names the session folder and lets a plan be prepared in advance; the
    /// Markdown's <c>date</c> stays <see cref="StartedAt"/>, the moment
    /// recording actually began.
    /// </summary>
    public DateTimeOffset ScheduledAt { get; set; }

    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }

    /// <summary>Length of the written MP3 (paused spans are absent from the file, so from it too).</summary>
    public double AudioDurationSeconds { get; set; }

    /// <summary>Wall-clock time spent paused. Front-matter only — never a timestamp base.</summary>
    public double PausedTotalSeconds { get; set; }
    public int PauseCount { get; set; }

    /// <summary>Capture buffers the encoder could not accept. Surfaced in the header, not swallowed.</summary>
    public int DroppedBufferCount { get; set; }

    public List<Mark> Marks { get; set; } = new();
    public List<Gap> Gaps { get; set; } = new();

    /// <summary>Extra lines appended to the Markdown's "## Notes" — device fallbacks, mostly.</summary>
    public List<string> Notes { get; set; } = new();

    /// <summary>
    /// What speech recognition ran, verbatim for the Markdown's
    /// <c>transcription</c> field — "small.en / en / CUDA". Empty when none
    /// ran, which is what makes the whole field disappear from the output.
    /// </summary>
    public string TranscriptionDescription { get; set; } = "";

    /// <summary>Seconds of audio the transcriber could not keep up with. Surfaced, never swallowed.</summary>
    public double TranscriptionDroppedSeconds { get; set; }

    /// <summary>
    /// Recognised speech, chronological. Deliberately *not* in session.json:
    /// an hour of dialogue would swamp a file that exists to be a summary.
    /// It lives in transcript.jsonl and <see cref="Services.SessionStore"/>
    /// rehydrates it on load, which is also what makes an interrupted
    /// meeting recoverable with its words rather than just its timings.
    /// </summary>
    [JsonIgnore] public List<TranscriptSegment> Transcript { get; set; } = new();

    /// <summary>
    /// The final pass's transcript (#55), empty until one has completed. The
    /// live <see cref="Transcript"/> always writes <c>{base}.md</c>; this one
    /// writes <c>{base}_final.md</c>.
    /// </summary>
    [JsonIgnore] public List<TranscriptSegment> FinalTranscript { get; set; } = new();

    /// <summary>What the final pass ran with; <see cref="TranscriptionDescription"/> stays the live one.</summary>
    public string FinalTranscriptionDescription { get; set; } = "";

    /// <summary>True once a final pass has completed.</summary>
    [JsonIgnore] public bool HasFinal => Services.TranscriptStore.IsComplete(FinalTranscriptPath);

    /// <summary>
    /// The transcript the review window edits: the final one when it exists,
    /// so those corrections reach <c>_final.md</c> only — the same journal
    /// <see cref="TranscriptPath"/> names.
    /// </summary>
    [JsonIgnore] public List<TranscriptSegment> ReviewTranscript => HasFinal ? FinalTranscript : Transcript;

    /// <summary>Load both transcripts from their journals.</summary>
    public void LoadTranscripts()
    {
        Transcript = Services.TranscriptStore.Replay(LiveTranscriptPath);
        FinalTranscript = HasFinal ? Services.TranscriptStore.Replay(FinalTranscriptPath) : new();
    }

    /// <summary>False until the export pass has written the Markdown; drives the library's recovery row.</summary>
    public bool Completed { get; set; }

    [JsonIgnore] public string Mp3Path => Path.Combine(SessionFolder, AudioFileName);
    [JsonIgnore] public string MarkdownPath => Path.Combine(SessionFolder, Path.ChangeExtension(AudioFileName, ".md"));
    [JsonIgnore] public string SessionJsonPath => Path.Combine(SessionFolder, "session.json");
    [JsonIgnore] public string JournalPath => Path.Combine(SessionFolder, "marks.jsonl");
    /// <summary>
    /// The journal in use: the final pass's once it has completed (#30), the
    /// live one otherwise. The live journal is never touched by the pass, and
    /// review edits go to whichever this returns.
    /// </summary>
    [JsonIgnore] public string TranscriptPath =>
        Services.TranscriptStore.IsComplete(FinalTranscriptPath) ? FinalTranscriptPath : LiveTranscriptPath;

    [JsonIgnore] public string LiveTranscriptPath => Path.Combine(SessionFolder, "transcript.jsonl");
    [JsonIgnore] public string FinalTranscriptPath => Path.Combine(SessionFolder, "transcript.final.jsonl");

    /// <summary>The Markdown rewritten every minute while recording; deleted once the export has written the real one.</summary>
    [JsonIgnore] public string AutosavePath => Path.Combine(SessionFolder, CombinedStem() + "_autosave.md");

    /// <summary>Speakers that appear in the Markdown roster — absent ones keep their slot but are left out.</summary>
    [JsonIgnore] public IEnumerable<Speaker> PresentSpeakers => Speakers.Where(s => !s.IsAbsent);

    /// <summary>True when the recording was rolled into more than one MP3.</summary>
    [JsonIgnore] public bool IsSplit => AudioParts.Count > 1;

    public Speaker? SpeakerForSlot(int slot) => Speakers.FirstOrDefault(s => s.SlotIndex == slot);

    /// <summary>Absolute path of one part's MP3.</summary>
    public string PathOf(AudioPart part) => Path.Combine(SessionFolder, part.FileName);

    /// <summary>The Markdown that goes with one part — same stem, ".md".</summary>
    public string MarkdownPathOf(AudioPart part) =>
        Path.Combine(SessionFolder, Path.ChangeExtension(part.FileName, ".md"));

    /// <summary>
    /// The one Markdown covering every part of a split session:
    /// <c>meeting_full.md</c> beside <c>meeting_part01.md</c> and its
    /// siblings. The suffix is not decoration — a session that rolled a
    /// second file mid-meeting (a replacement input device with another
    /// sample rate) has <c>meeting.mp3</c> as part 1, so the bare stem is
    /// already taken by that part's own Markdown.
    ///
    /// Only meaningful when <see cref="IsSplit"/>; an unsplit session's
    /// single Markdown already covers everything.
    /// </summary>
    [JsonIgnore]
    public string CombinedMarkdownPath => Path.Combine(SessionFolder, CombinedStem() + "_full.md");

    /// <summary>
    /// The session's file-name stem. <see cref="AudioBaseName"/> is it,
    /// except for a session written before that field existed — there the
    /// only stem available is part 1's own file name, and it has to have its
    /// "_partNN" taken back off to name the set rather than one member of it.
    /// </summary>
    /// <summary><c>meeting.md</c> → <c>meeting_final.md</c> (#55).</summary>
    public static string FinalPathOf(string markdownPath) =>
        Path.Combine(Path.GetDirectoryName(markdownPath) ?? "",
            Path.GetFileNameWithoutExtension(markdownPath) + "_final.md");

    /// <summary>The split session's whole-meeting final Markdown.</summary>
    [JsonIgnore] public string CombinedFinalMarkdownPath => Path.Combine(SessionFolder, CombinedStem() + "_final_full.md");

    /// <summary>Live against final, chunk by chunk (#55).</summary>
    [JsonIgnore] public string CompareMarkdownPath => Path.Combine(SessionFolder, CombinedStem() + "_compare.md");

    private string CombinedStem()
    {
        if (AudioBaseName.Length > 0) return AudioBaseName;

        var stem = Path.GetFileNameWithoutExtension(AudioFileName);
        var part = stem.LastIndexOf("_part", StringComparison.OrdinalIgnoreCase);
        return part > 0 ? stem[..part] : stem;
    }

    /// <summary>
    /// The parts as they should be treated for export. A session recorded
    /// before parts existed, or recovered from an older folder, still has to
    /// produce exactly one file, so it gets a synthetic single part.
    /// </summary>
    public List<AudioPart> EffectiveParts()
    {
        if (AudioParts.Count > 0) return AudioParts;
        return new List<AudioPart>
        {
            new()
            {
                Index = 1,
                FileName = AudioFileName,
                StartSeconds = 0,
                EndSeconds = AudioDurationSeconds,
            },
        };
    }
}
