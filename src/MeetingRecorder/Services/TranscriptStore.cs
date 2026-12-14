using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

/// <summary>
/// <c>transcript.jsonl</c> — the recognised speech, appended one segment per
/// line as it arrives.
///
/// It follows <see cref="MarkJournal"/>'s durability contract rather than
/// session.json's: an fsync per write, so a meeting that ends in a crash
/// keeps every word it had already recognised. That matters more here than
/// for marks, because the audio can be re-transcribed but only at the cost of
/// running the whole meeting through whisper again.
///
/// Compiled into both editions. Lite never writes one, but it must still be
/// able to read a file a Full machine wrote and export it.
/// </summary>
public sealed class TranscriptStore : IDisposable
{
    private readonly FileStream _stream;
    private readonly object _lock = new();
    private bool _disposed;

    public TranscriptStore(string path)
    {
        _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    public void Append(TranscriptSegment segment)
    {
        Write("{\"start\":" + Number(segment.StartSeconds) +
              ",\"end\":" + Number(segment.EndSeconds) +
              ",\"p\":" + Number(segment.Probability) +
              ",\"text\":" + JsonSerializer.Serialize(segment.Text) + "}");
    }

    /// <summary>
    /// Record that the operator corrected a line's words.
    ///
    /// Appended rather than rewritten: the file is opened for append and
    /// fsync'd per line precisely so a crash cannot cost what came before,
    /// and seeking back into it to patch a line would give that up. Replay
    /// applies the edits over the originals, so the last word wins and the
    /// recogniser's first guess stays on the record.
    ///
    /// Segments are identified by their start time, which is unique because
    /// they are produced in order and never overlap.
    /// </summary>
    public void AppendEdit(TranscriptSegment segment)
    {
        // The end travels too, so a merge — which lengthens the surviving
        // line — replays with the span it now covers. Harmless for a plain
        // correction, where it restates what the line already had.
        Write("{\"op\":\"edit\",\"start\":" + Number(segment.StartSeconds) +
              ",\"end\":" + Number(segment.EndSeconds) +
              ",\"text\":" + JsonSerializer.Serialize(segment.Text) + "}");
    }

    /// <summary>
    /// Record that the operator struck a line out — a hallucinated phrase, a
    /// neighbour's conversation the microphone caught. Appended like an edit,
    /// for the same durability reason; <see cref="Replay"/> drops the line it
    /// names. The recogniser's original stays on the record above it.
    /// </summary>
    public void AppendDelete(TranscriptSegment segment)
    {
        Write("{\"op\":\"delete\",\"start\":" + Number(segment.StartSeconds) + "}");
    }

    /// <summary>Final pass (#30): one chunk fully written, so a resumed pass can skip it.</summary>
    public void AppendChunkDone(double start, double end) =>
        Write("{\"op\":\"chunk\",\"start\":" + Number(start) + ",\"end\":" + Number(end) + "}");

    /// <summary>Final pass (#30): every chunk is in. Only a journal with this line replaces the live one.</summary>
    public void AppendComplete() => Write("{\"op\":\"complete\",\"start\":0}");

    /// <summary>True when the journal ends a finished final pass.</summary>
    public static bool IsComplete(string path)
    {
        try
        {
            return File.Exists(path) && File.ReadLines(path).Any(l => l.StartsWith("{\"op\":\"complete\"", StringComparison.Ordinal));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Cut an unfinished final journal back to its last whole chunk and return
    /// where that chunk ended (0 when none). Lines after it are segments of a
    /// chunk the pass died inside; it will be decoded again.
    /// </summary>
    public static double TrimToLastChunk(string path)
    {
        if (!File.Exists(path)) return 0;
        var lines = File.ReadAllLines(path);
        var last = Array.FindLastIndex(lines, l => l.StartsWith("{\"op\":\"chunk\"", StringComparison.Ordinal));
        double end = 0;
        if (last >= 0)
        {
            using var doc = JsonDocument.Parse(lines[last]);
            end = doc.RootElement.GetProperty("end").GetDouble();
        }
        File.WriteAllLines(path + ".tmp", lines.Take(last + 1));
        File.Move(path + ".tmp", path, overwrite: true);
        return end;
    }

    private void Write(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        lock (_lock)
        {
            // A late segment from a decode that outlived Stop. Dropped rather
            // than thrown: the throw used to land in a native callback and
            // take the process down.
            if (_disposed) return;
            _stream.Write(bytes, 0, bytes.Length);
            // Not Flush(): the point is to survive a power cut, so the OS
            // write-back cache has to reach the device too.
            _stream.Flush(true);
        }
    }

    /// <summary>Round-trippable, culture-invariant, never scientific notation for these ranges.</summary>
    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _stream.Dispose();
        }
    }

    /// <summary>
    /// Every line the operator corrected, as the recogniser produced it and
    /// as they left it. This is what the append-only journal is for beyond
    /// durability: the original stays on the record under its edits, so the
    /// corrections can be read back afterwards and offered as dictionary
    /// rules. Struck-out lines are left out — a line that was deleted says
    /// nothing about how its words should have been spelled.
    /// </summary>
    public static List<(string Original, string Final)> ReadEdits(string path)
    {
        var edits = new List<(string Original, string Final)>();
        if (!File.Exists(path)) return edits;

        // Keyed by start time in milliseconds, which is how the file itself
        // identifies a segment (three decimals, see Number).
        var originals = new Dictionary<long, string>();
        var finals = new Dictionary<long, string>();

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var key = (long)Math.Round(root.GetProperty("start").GetDouble() * 1000);
                    var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";

                    if (!root.TryGetProperty("op", out var op))
                    {
                        originals[key] = text;
                        finals.Remove(key);
                        continue;
                    }

                    switch (op.GetString())
                    {
                        case "edit":
                            if (originals.ContainsKey(key)) finals[key] = text;
                            break;
                        case "delete":
                            originals.Remove(key);
                            finals.Remove(key);
                            break;
                    }
                }
                catch (Exception)
                {
                    // A torn line; everything else is still good.
                }
            }
        }
        catch (Exception)
        {
            // An unreadable journal costs the suggestions, nothing else.
        }

        foreach (var (key, final) in finals.OrderBy(f => f.Key))
        {
            if (originals.TryGetValue(key, out var original) && !string.Equals(original, final, StringComparison.Ordinal))
            {
                edits.Add((original, final));
            }
        }

        return edits;
    }

        /// <summary>Read a transcript back. A half-written last line is what a crash leaves; it is skipped.</summary>
    /// <summary>The final pass's chunk windows, in file order (#55).</summary>
    public static List<(double Start, double End)> ReadChunks(string path)
    {
        var chunks = new List<(double, double)>();
        try
        {
            if (!File.Exists(path)) return chunks;
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith("{\"op\":\"chunk\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    chunks.Add((doc.RootElement.GetProperty("start").GetDouble(), doc.RootElement.GetProperty("end").GetDouble()));
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return chunks;
    }

    public static List<TranscriptSegment> Replay(string path)
    {
        var segments = new List<TranscriptSegment>();
        if (!File.Exists(path)) return segments;

        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var start = root.GetProperty("start").GetDouble();
                    var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";

                    // An operator correction, replayed over the line it
                    // corrects. Applied in file order, so the newest wins.
                    if (root.TryGetProperty("op", out var op))
                    {
                        var target = segments.FirstOrDefault(s => Math.Abs(s.StartSeconds - start) < 0.005);
                        switch (op.GetString())
                        {
                            case "edit":
                                if (target is null) break;
                                target.Text = text;
                                if (root.TryGetProperty("end", out var end) && end.TryGetDouble(out var endSeconds) &&
                                    endSeconds > target.StartSeconds)
                                {
                                    target.EndSeconds = endSeconds;
                                }
                                break;
                            case "delete":
                                if (target is not null) segments.Remove(target);
                                break;
                        }
                        continue;
                    }

                    segments.Add(new TranscriptSegment
                    {
                        StartSeconds = start,
                        EndSeconds = root.GetProperty("end").GetDouble(),
                        Probability = root.TryGetProperty("p", out var p) ? p.GetDouble() : 0,
                        Text = text,
                    });
                }
                catch (Exception)
                {
                    // Everything before the torn line is still good.
                }
            }
        }
        catch (Exception)
        {
            // An unreadable transcript costs the words, never the session.
        }

        return segments.OrderBy(s => s.StartSeconds).ToList();
    }
}
