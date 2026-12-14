using System.IO;
using System.Text;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

/// <summary>
/// Writes the session Markdown: front matter, then the recognised transcript
/// under each speaker turn — or, for a session with no transcript, the
/// section 10 segments and gaps tables. Timestamps are <c>HH:MM:SS.mmm</c>
/// measured from the start of <c>audio_file</c>, and each time is printed
/// once. No instructions for a downstream agent are written; the file is the
/// record, and what to do with it is left to whoever reads it.
///
/// UTF-8, LF, no BOM.
/// </summary>
public static class MarkdownExporter
{
    /// <summary>
    /// The <c>tool:</c> field. Taken from the build rather than typed here,
    /// because a hardcoded string is one more thing to forget on a release —
    /// this one had said 1.2 since v1.2.0.
    /// </summary>
    public static string ToolVersion =>
        BuildProfile.Version.Length > 0 ? "VoxMark " + BuildProfile.Version : "VoxMark";

    /// <summary>
    /// Write every Markdown for a session: <c>{base}.md</c> (and per-part,
    /// <c>_full</c>) from the live transcript always, and once a final pass
    /// has completed the same set with <c>_final</c> from its transcript plus
    /// <c>{base}_compare.md</c> (#55). UTF-8, LF, no BOM.
    /// </summary>
    public static void WriteAll(RecordingSession session, IReadOnlyList<AudioPart> parts)
    {
        var utf8 = new UTF8Encoding(false);
        foreach (var part in parts)
            File.WriteAllText(session.MarkdownPathOf(part), Build(session, part, parts.Count), utf8);
        if (parts.Count > 1)
            File.WriteAllText(session.CombinedMarkdownPath, BuildCombined(session, parts), utf8);

        if (!session.HasFinal || session.FinalTranscript.Count == 0) return;

        // The same contract, built from the other transcript. Swapped in and
        // back rather than threading a second list through every builder.
        var live = session.Transcript;
        var liveDescription = session.TranscriptionDescription;
        try
        {
            session.Transcript = session.FinalTranscript;
            if (session.FinalTranscriptionDescription.Length > 0)
                session.TranscriptionDescription = session.FinalTranscriptionDescription;

            foreach (var part in parts)
                File.WriteAllText(RecordingSession.FinalPathOf(session.MarkdownPathOf(part)),
                    Build(session, part, parts.Count), utf8);
            if (parts.Count > 1)
                File.WriteAllText(session.CombinedFinalMarkdownPath, BuildCombined(session, parts), utf8);
        }
        finally
        {
            session.Transcript = live;
            session.TranscriptionDescription = liveDescription;
        }

        File.WriteAllText(session.CompareMarkdownPath,
            TranscriptDiff.BuildCompare(session.Title, CompareChunks(session),
                session.Transcript.Count, session.FinalTranscript.Count), utf8);
    }

    /// <summary>
    /// The final pass's chunks with the live and final words inside each, and
    /// the speaker whose mark covers most of it.
    /// </summary>
    public static List<TranscriptDiff.Chunk> CompareChunks(RecordingSession session)
    {
        var windows = TranscriptStore.ReadChunks(session.FinalTranscriptPath);
        if (windows.Count == 0)
        {
            var end = Math.Max(session.AudioDurationSeconds,
                session.FinalTranscript.Concat(session.Transcript).Select(t => t.EndSeconds).DefaultIfEmpty(0).Max());
            windows.Add((0, end));
        }

        string Text(IEnumerable<TranscriptSegment> segments, double start, double end) => string.Join(" ",
            segments.Where(t => t.StartSeconds >= start && t.StartSeconds < end)
                .OrderBy(t => t.StartSeconds).Select(t => t.Text.Trim()));

        var chunks = new List<TranscriptDiff.Chunk>();
        foreach (var (start, end) in windows.OrderBy(w => w.Start))
        {
            var mark = session.Marks
                .Select(m => (Mark: m, Overlap: Math.Min(m.EndSeconds, end) - Math.Max(m.StartSeconds, start)))
                .Where(x => x.Overlap > 0)
                .OrderByDescending(x => x.Overlap)
                .Select(x => x.Mark)
                .FirstOrDefault();
            var speaker = mark is null ? null : session.SpeakerForSlot(mark.SpeakerSlot);
            var label = speaker is null ? "unmarked" : "S" + (speaker.SlotIndex + 1) + " · " + speaker.Name;
            chunks.Add(new TranscriptDiff.Chunk(start, end, label,
                Text(session.Transcript, start, end), Text(session.FinalTranscript, start, end)));
        }
        return chunks;
    }

    /// <summary>The Markdown for a whole, unsplit session.</summary>
    public static string Build(RecordingSession session)
    {
        var whole = new AudioPart
        {
            Index = 1,
            FileName = session.AudioFileName,
            StartSeconds = 0,
            EndSeconds = session.AudioDurationSeconds,
        };
        return Build(session, whole, partCount: 1);
    }

    /// <summary>
    /// One Markdown covering the whole session, for a recording that was
    /// split into several MP3s.
    ///
    /// The per-part files are still written and still carry the section 10
    /// contract each on its own; this one exists because the split is a
    /// property of the <em>audio</em>, not of the meeting. Handing an agent
    /// six files and asking it to stitch them back together is work the
    /// exporter can simply do once, here — the marks, the gaps and the
    /// transcript are already on a single continuous timeline, so the whole
    /// session is exactly the unsplit document plus a list of which file
    /// holds which stretch of audio. The MP3s are deliberately left alone:
    /// concatenating them would mean re-encoding, and the reason the
    /// recording was split is usually that a single file was unwanted.
    /// </summary>
    public static string BuildCombined(RecordingSession session, IReadOnlyList<AudioPart> parts)
    {
        var whole = new AudioPart
        {
            Index = 1,
            FileName = parts.Count > 0 ? parts[0].FileName : session.AudioFileName,
            StartSeconds = 0,
            EndSeconds = session.AudioDurationSeconds,
        };
        return Build(session, whole, parts.Count, parts);
    }

    /// <summary>
    /// The Markdown for one audio file of a session.
    ///
    /// With <paramref name="partCount"/> at 1 this is exactly the section 10
    /// contract. When a session was split into several MP3s, each file gets
    /// its own Markdown covering only the marks in that file — but the
    /// timestamps keep counting from the start of part 1 rather than
    /// restarting, so a given time means the same thing in every file. The
    /// extra <c>audio_part_start</c> field is what lets a reader seek inside
    /// the file it is holding: subtract it from any timestamp here.
    /// </summary>
    public static string Build(RecordingSession session, AudioPart part, int partCount,
                               IReadOnlyList<AudioPart>? combined = null)
    {
        var sb = new StringBuilder();

        // Three shapes, not two: one file for one MP3 (the plain contract),
        // one file per part, and — when combined is given — one file for
        // every part at once. "split" stays "this document is one part of
        // several", so all the per-part clipping below is skipped for the
        // combined document exactly as it is for an unsplit session.
        var whole = combined is { Count: > 0 };
        var split = partCount > 1 && !whole;

        var all = session.Marks.OrderBy(m => m.StartSeconds).ThenBy(m => m.Id).ToList();

        // Session-wide numbering: a mark keeps its number in whichever file
        // it lands in, so a note about "mark 27" resolves across the set.
        var numbers = new Dictionary<long, int>();
        for (var i = 0; i < all.Count; i++) numbers[all[i].Id] = i + 1;

        var marks = split
            ? all.Where(m => part.Covers(m.StartSeconds, m.EndSeconds))
                 .Select(m => Clip(m, part))
                 .ToList()
            : all;

        var gaps = split
            ? session.Gaps.Where(g => part.Covers(g.Start, g.End))
                          .Select(g => new Gap
                          {
                              Start = Math.Max(g.Start, part.StartSeconds),
                              End = Math.Min(g.End, part.EndSeconds),
                          })
                          .Where(g => g.Duration > 0)
                          .ToList()
            : session.Gaps;

        // Clipped into the part's own boundaries the same way marks are
        // (Clip(mark, part), below) — otherwise a segment whose audio
        // straddles a part boundary would appear in full in both files'
        // Markdown, with a displayed time past that file's own end,
        // contradicting the Notes' own claim that a boundary-crossing turn
        // is "cut at the boundary."
        var segments = split
            ? session.Transcript.Where(t => part.Covers(t.StartSeconds, t.EndSeconds))
                     .Select(t => ClipSegment(t, part))
                     .ToList()
            : session.Transcript;

        sb.Append("---\n");
        sb.Append("title: ").Append(Yaml(session.Title)).Append('\n');
        sb.Append("date: ").Append(session.StartedAt.ToString("yyyy-MM-ddTHH:mm:sszzz")).Append('\n');
        sb.Append("duration: ").Append(Timestamp(part.DurationSeconds)).Append('\n');

        if (whole)
        {
            // One list of every file, rather than one file named plus a count
            // of the rest that said the same thing twice.
            sb.Append("audio_files:\n");
            foreach (var each in combined!)
            {
                sb.Append("  - file: ").Append(each.FileName).Append('\n');
                sb.Append("    start: ").Append(Timestamp(each.StartSeconds)).Append('\n');
                sb.Append("    end: ").Append(Timestamp(each.EndSeconds)).Append('\n');
            }
        }
        else
        {
            sb.Append("audio_file: ").Append(part.FileName).Append('\n');
        }

        sb.Append("audio_format: ").Append(session.AudioFormatDescription).Append('\n');

        // The timebase is stated here once. It used to be repeated under the
        // table heading and again in the Notes.
        if (whole)
        {
            sb.Append("timebase: offset from the start of the first file, continuous across every file\n");
        }
        else if (split)
        {
            sb.Append("audio_part: ").Append(part.Index).Append(" of ").Append(partCount).Append('\n');
            sb.Append("audio_part_start: ").Append(Timestamp(part.StartSeconds)).Append('\n');
            sb.Append("audio_part_end: ").Append(Timestamp(part.EndSeconds)).Append('\n');
            sb.Append("session_duration: ").Append(Timestamp(session.AudioDurationSeconds)).Append('\n');
            sb.Append("timebase: offset from the start of part 1; ");
            sb.Append("subtract audio_part_start to seek inside audio_file\n");
        }
        else
        {
            sb.Append("timebase: offset from start of audio_file\n");
        }

        sb.Append("paused_total: ").Append(Timestamp(session.PausedTotalSeconds)).Append('\n');
        sb.Append("wall_clock_end: ").Append(session.EndedAt.ToString("yyyy-MM-ddTHH:mm:sszzz")).Append('\n');
        sb.Append("speakers:\n");

        // Absent speakers keep their slot but are left out of the roster, so
        // an id can legitimately be missing from this list (section 10).
        foreach (var speaker in session.PresentSpeakers.OrderBy(s => s.SlotIndex))
        {
            sb.Append("  - id: ").Append(speaker.Id).Append('\n');
            sb.Append("    title: ").Append(Yaml(speaker.Name)).Append('\n');
            sb.Append("    subtitle: ").Append(Yaml(speaker.Role)).Append('\n');
        }

        sb.Append("unmarked_duration: ").Append(Timestamp(gaps.Sum(g => g.Duration))).Append('\n');

        var blocks = TranscriptMapper.Blocks(segments, marks);
        if (blocks.Count > 0)
        {
            sb.Append("transcription: ").Append(Yaml(session.TranscriptionDescription.Length > 0
                ? "whisper " + session.TranscriptionDescription
                : "whisper")).Append('\n');
            sb.Append("transcript_coverage: ")
              .Append(Timestamp(TranscriptMapper.Coverage(segments))).Append('\n');
        }

        sb.Append("tool: ").Append(ToolVersion).Append('\n');
        sb.Append("---\n\n");

        sb.Append("# ").Append(session.Title);
        if (split) sb.Append(" — part ").Append(part.Index).Append(" of ").Append(partCount);
        if (whole) sb.Append(" — complete session");
        sb.Append("\n\n");

        // With a transcript, the transcript *is* the speaker timeline: every
        // mark appears there under its own start and end, so the segments
        // table and the gaps table would only print the same times again.
        // Without one, those two tables are all the file has to say.
        if (blocks.Count > 0)
        {
            AppendTranscript(sb, session, marks, blocks, numbers);
        }
        else
        {
            AppendTables(sb, session, marks, gaps, numbers);
        }

        AppendNotes(sb, session, marks, segments, numbers);

        return sb.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>
    /// The operator's marks and the unmarked ranges, for a session with no
    /// recognised speech.
    /// </summary>
    private static void AppendTables(StringBuilder sb, RecordingSession session,
                                     IReadOnlyList<Mark> marks, IReadOnlyList<Gap> gaps,
                                     IReadOnlyDictionary<long, int> numbers)
    {
        sb.Append("## Speaker segments\n\n");
        sb.Append("| # | speaker | name | start | end | duration |\n");
        sb.Append("|---|---------|------|-------|-----|----------|\n");

        foreach (var mark in marks)
        {
            var speaker = session.SpeakerForSlot(mark.SpeakerSlot);
            sb.Append("| ").Append(numbers.TryGetValue(mark.Id, out var number) ? number : 0)
              .Append(" | ").Append(speaker?.Id ?? "S?")
              .Append(" | ").Append(Cell(speaker?.Name ?? "Unknown"))
              .Append(" | ").Append(Timestamp(mark.StartSeconds))
              .Append(" | ").Append(Timestamp(mark.EndSeconds))
              .Append(" | ").Append(Timestamp(mark.DurationSeconds))
              .Append(" |\n");
        }

        if (gaps.Count == 0) return;

        sb.Append("\n## Gaps\n\n");
        sb.Append("| start | end | duration |\n");
        sb.Append("|-------|-----|----------|\n");
        foreach (var gap in gaps)
        {
            sb.Append("| ").Append(Timestamp(gap.Start))
              .Append(" | ").Append(Timestamp(gap.End))
              .Append(" | ").Append(Timestamp(gap.Duration))
              .Append(" |\n");
        }
    }

    /// <summary>
    /// Facts about this recording that the timeline alone does not show.
    /// Written only when there is at least one; general remarks about how the
    /// file is laid out or how recognition works are deliberately not here.
    /// </summary>
    private static void AppendNotes(StringBuilder sb, RecordingSession session,
                                    IReadOnlyList<Mark> marks, IReadOnlyList<TranscriptSegment> segments,
                                    IReadOnlyDictionary<long, int> numbers)
    {
        var notes = new List<string>();

        if (session.PauseCount > 0)
        {
            notes.Add("Recording was paused " + session.PauseCount +
                      (session.PauseCount == 1 ? " time" : " times") +
                      "; the paused time is absent from the audio.");
        }

        if (segments.Count > 0 && session.TranscriptionDroppedSeconds >= 1)
        {
            notes.Add("Recognition fell behind; " + Timestamp(session.TranscriptionDroppedSeconds) +
                      " of audio was not transcribed (it is complete in the MP3).");
        }

        foreach (var mark in marks)
        {
            if (!mark.AutoClosed) continue;
            var speaker = session.SpeakerForSlot(mark.SpeakerSlot);
            notes.Add("Mark " + (numbers.TryGetValue(mark.Id, out var number) ? number : 0) +
                      " (" + (speaker?.Id ?? "S?") + ", " + Timestamp(mark.StartSeconds) +
                      ") was auto-closed when recording stopped.");
        }

        if (session.Options.AllowOverlappingMarks)
        {
            notes.Add("Overlapping marks were allowed; two turns may cover the same range.");
        }

        if (session.DroppedBufferCount > 0)
        {
            notes.Add(session.DroppedBufferCount +
                      " capture buffer(s) were dropped during encoding; the audio may skip briefly.");
        }

        notes.AddRange(session.Notes);

        if (notes.Count == 0) return;

        if (!sb.ToString().EndsWith("\n\n", StringComparison.Ordinal)) sb.Append('\n');
        sb.Append("## Notes\n\n");
        foreach (var note in notes)
        {
            sb.Append("- ").Append(note).Append('\n');
        }
    }

    /// <summary>
    /// The recognised words, one turn per heading in chronological order.
    ///
    /// A marked turn's heading carries the mark's own start and end, the
    /// operator's record of the handover; an unmarked run carries the span of
    /// its own words. A mark with no recognised speech still gets its heading,
    /// so the transcript loses none of the timeline the segments table held.
    ///
    /// Each recognised segment stays on its own line, as whisper returned it,
    /// rather than being joined into one paragraph — the line breaks are where
    /// the recogniser paused, and they are worth keeping for whoever reads it.
    /// </summary>
    private static void AppendTranscript(StringBuilder sb, RecordingSession session,
                                         IReadOnlyList<Mark> marks, IReadOnlyList<TranscriptMapper.Block> blocks,
                                         IReadOnlyDictionary<long, int> numbers)
    {
        var spoken = new HashSet<Mark>(blocks.Where(b => b.Mark is not null).Select(b => b.Mark!),
                                       ReferenceEqualityComparer.Instance);

        // Blocks first, then the silent marks, so the stable sort keeps a
        // block ahead of a silent mark that starts at the same instant.
        var entries = blocks
            .Select(b => (At: b.StartSeconds, Block: (TranscriptMapper.Block?)b, Mark: b.Mark))
            .Concat(marks.Where(m => !spoken.Contains(m))
                         .Select(m => (At: m.StartSeconds, Block: (TranscriptMapper.Block?)null, Mark: (Mark?)m)))
            .OrderBy(e => e.At)
            .ToList();

        sb.Append("## Transcript\n\n");

        foreach (var entry in entries)
        {
            sb.Append("### ");
            if (entry.Mark is { } mark)
            {
                var speaker = session.SpeakerForSlot(mark.SpeakerSlot);
                sb.Append(numbers.TryGetValue(mark.Id, out var number) ? number : 0)
                  .Append(" · ").Append(speaker?.Id ?? "S?")
                  .Append(" · ").Append(speaker?.Name ?? "Unknown")
                  .Append(" — ").Append(Timestamp(mark.StartSeconds))
                  .Append(" → ").Append(Timestamp(mark.EndSeconds));
            }
            else
            {
                sb.Append("unmarked — ").Append(Timestamp(entry.Block!.StartSeconds))
                  .Append(" → ").Append(Timestamp(entry.Block!.EndSeconds));
            }
            sb.Append("\n\n");

            if (entry.Block is null)
            {
                sb.Append("_(no speech recognised)_\n\n");
                continue;
            }

            foreach (var segment in entry.Block.Segments)
            {
                var line = segment.Text.Trim();
                if (line.Length > 0) sb.Append(line).Append('\n');
            }
            sb.Append('\n');
        }
    }

    /// <summary>
    /// A mark cut down to the span that actually falls inside one part. The
    /// clone keeps the original id so a turn spanning a boundary carries the
    /// same number in both files.
    /// </summary>
    private static Mark Clip(Mark mark, AudioPart part)
    {
        if (mark.StartSeconds >= part.StartSeconds && mark.EndSeconds <= part.EndSeconds) return mark;

        var clipped = mark.Clone();
        clipped.StartSeconds = Math.Max(mark.StartSeconds, part.StartSeconds);
        clipped.EndSeconds = Math.Min(mark.EndSeconds, part.EndSeconds);
        return clipped;
    }

    /// <summary>The transcript-segment equivalent of <see cref="Clip"/>, same shape.</summary>
    private static TranscriptSegment ClipSegment(TranscriptSegment segment, AudioPart part)
    {
        if (segment.StartSeconds >= part.StartSeconds && segment.EndSeconds <= part.EndSeconds) return segment;

        var clipped = segment.Clone();
        clipped.StartSeconds = Math.Max(segment.StartSeconds, part.StartSeconds);
        clipped.EndSeconds = Math.Min(segment.EndSeconds, part.EndSeconds);
        return clipped;
    }

    /// <summary>HH:MM:SS.mmm, offset from the start of the audio file.</summary>
    public static string Timestamp(double totalSeconds)
    {
        if (totalSeconds < 0 || double.IsNaN(totalSeconds)) totalSeconds = 0;
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ((int)ts.TotalHours).ToString("00") + ":" + ts.Minutes.ToString("00") + ":" +
               ts.Seconds.ToString("00") + "." + ts.Milliseconds.ToString("000");
    }

    /// <summary>Quote a YAML scalar only when it would otherwise be misread.</summary>
    private static string Yaml(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        var needsQuotes = value.IndexOfAny(new[] { ':', '#', '"', '\'', '\n', '\r', '\t' }) >= 0
                          || value != value.Trim()
                          || "-?[]{}&*!|>%@`,".Contains(value[0]);
        if (!needsQuotes) return value;
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"")
                           .Replace("\r", "").Replace("\n", " ") + "\"";
    }

    /// <summary>A pipe inside a name would split the table row.</summary>
    private static string Cell(string value) => value.Replace("|", "\\|");
}
