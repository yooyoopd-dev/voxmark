using System.Text.RegularExpressions;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

/// <summary>
/// Decides which recognised lines reach the transcript, and rewrites the ones
/// that do. Holds the filters for what whisper produces that nobody said —
/// annotation-only lines, likely hallucinations, text decoded from the
/// padding after a chunk's audio, and the decoder's repeat loop — and then
/// the operator's dictionary. No Whisper.net type, so it builds into both
/// editions. Not thread-safe: one gate per decoding thread, because the
/// repeat guard remembers the line before.
/// </summary>
public sealed class SegmentGate
{
    /// <summary>
    /// A segment whose window whisper itself rated this likely to hold no
    /// speech, and whose words it was this unsure of, is a hallucination far
    /// more often than a quiet remark. Both thresholds have to agree before a
    /// segment is dropped: confident words in a window rated as silence are
    /// usually real — a short interjection after a pause.
    /// </summary>
    public const double NoSpeechProbabilityFloor = 0.75;

    public const double HallucinationProbabilityCeiling = 0.5;

    /// <summary>
    /// A line identical to the one before it, starting within this many
    /// seconds of it, is whisper stuck in a loop rather than somebody
    /// repeating themselves. The loop is a known failure of the decoder —
    /// worse on the turbo models and on short chunks — and what it looks like
    /// to the operator is one sentence stamped out again every second or two.
    /// </summary>
    public const double RepeatWindowSeconds = 8.0;

    /// <summary>
    /// Letters in a line (punctuation and case aside) from which an immediate
    /// repeat is dropped outright. Below it the line is an interjection —
    /// "Yeah.", "Okay." — which people really do say twice, so one repeat is
    /// let through and only the third in a row is treated as a loop.
    /// </summary>
    public const int SubstantialRepeatLength = 12;

    /// <summary>
    /// How far back, and over how many lines, a substantial line is checked
    /// for being a repeat (#50). Wider than <see cref="RepeatWindowSeconds"/>
    /// because the loop also comes back A-B-A and across a 24 s chunk boundary.
    /// </summary>
    public const double WideRepeatWindowSeconds = 30.0;

    public const int RecentLines = 3;

    /// <summary>
    /// Letters from which a line that is merely nearly the same as a recent
    /// one — a word or two apart — counts as a repeat.
    /// </summary>
    public const int SimilarRepeatLength = 20;

    public const double SimilarRepeatThreshold = 0.9;

    /// <summary>
    /// The non-speech annotations whisper emits for silence and noise —
    /// <c>[BLANK_AUDIO]</c>, <c>(music)</c>, <c>(웃음)</c>, <c>♪</c> and the
    /// like. A line that is nothing but these carries no words for the
    /// Markdown and is dropped; one with words around them is kept whole,
    /// annotation included, because stripping it would be editing speech.
    /// </summary>
    private static readonly Regex NonSpeechOnly = new(
        @"^(\s*(\[[^\]]*\]|\([^\)]*\)|（[^）]*）|\*[^\*]*\*|♪+|[\.\-–—…·,!?]+))*\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The operator's corrections: the rewritten line and how many places changed.</summary>
    private readonly Func<string, (string Text, int Fixes)>? _rewrite;

    private string _lastLineKey = "";
    private double _lastLineEndSeconds;
    private int _repeatRun;
    private readonly List<(string Key, string Text, double End)> _recent = new();

    public SegmentGate(Func<string, (string Text, int Fixes)>? rewrite = null) => _rewrite = rewrite;

    /// <summary>Lines withheld as non-speech annotations, padding, or likely hallucinations.</summary>
    public int Suppressed { get; private set; }

    /// <summary>Lines withheld because they repeated the line before them.</summary>
    public int Repeated { get; private set; }

    /// <summary>Loops inside one line shrunk to one occurrence. See <see cref="RepeatCollapser"/>.</summary>
    public int Collapsed { get; private set; }

    /// <summary>Places a dictionary correction rewrote recognised text.</summary>
    public int DictionaryFixes { get; private set; }

    /// <summary>
    /// One segment as whisper returned it, with times relative to its chunk.
    /// Returns the segment on the recording's timebase, or null when it is
    /// filtered out.
    /// </summary>
    public TranscriptSegment? Admit(string? rawText, double start, double end, double noSpeechProbability,
                                    double probability, double chunkStartSeconds, double chunkDurationSeconds)
    {
        var text = rawText is { } raw ? raw.Trim() : "";
        if (text.Length == 0) return null;

        // Three kinds of line the recogniser produces that nobody said. The
        // annotation-only line is certain; the low-confidence line in a
        // window whisper itself rated as probably silent is the shape its
        // hallucinations take; and a line that starts after the chunk's audio
        // has ended was decoded from the silence whisper pads its 30 s window
        // with — there is no sound there for it to be a transcript of.
        // None is hidden: the count is on the strip, like dropped audio is.
        if (NonSpeechOnly.IsMatch(text) ||
            start >= chunkDurationSeconds ||
            (noSpeechProbability >= NoSpeechProbabilityFloor &&
             probability < HallucinationProbabilityCeiling))
        {
            Suppressed++;
            return null;
        }

        end = Math.Min(end, chunkDurationSeconds);

        var startSeconds = chunkStartSeconds + start;
        var endSeconds = chunkStartSeconds + end;

        // The decoder's loop inside the line: one word or phrase stamped out
        // over and over. Shrunk to one occurrence, never dropped — the rest
        // of the line is usually real.
        var (collapsedText, loops) = RepeatCollapser.Collapse(text);
        if (loops > 0)
        {
            text = collapsedText;
            Collapsed += loops;
        }

        // The decoder's loop: the same sentence again, a second or two on.
        var key = LineKey(text);
        if (key.Length > 0 && key == _lastLineKey && startSeconds - _lastLineEndSeconds < RepeatWindowSeconds)
        {
            _repeatRun++;
            _lastLineEndSeconds = Math.Max(_lastLineEndSeconds, endSeconds);
            if (key.Length >= SubstantialRepeatLength || _repeatRun >= 2)
            {
                Repeated++;
                return null;
            }
        }
        else if (RepeatsRecent(key, text, startSeconds))
        {
            Repeated++;
            return null;
        }
        else
        {
            _lastLineKey = key;
            _lastLineEndSeconds = endSeconds;
            _repeatRun = 0;
        }

        _recent.Add((key, text, endSeconds));
        if (_recent.Count > RecentLines) _recent.RemoveAt(0);

        // The operator's corrections, last: the rules are written against
        // what whisper produces, and the journal and the strip should both
        // show the corrected line.
        if (_rewrite is not null)
        {
            var (rewritten, fixes) = _rewrite(text);
            text = rewritten;
            DictionaryFixes += fixes;
        }

        return new TranscriptSegment
        {
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Text = text,
            Probability = probability,
        };
    }

    /// <summary>
    /// A substantial line that one of the last few, within the wide window,
    /// already said — word for word, or from <see cref="SimilarRepeatLength"/>
    /// letters up nearly word for word.
    /// </summary>
    private bool RepeatsRecent(string key, string text, double startSeconds)
    {
        if (key.Length < SubstantialRepeatLength) return false;
        foreach (var r in _recent)
        {
            if (startSeconds - r.End >= WideRepeatWindowSeconds) continue;
            if (r.Key == key) return true;
            if (key.Length >= SimilarRepeatLength && r.Key.Length >= SimilarRepeatLength &&
                RepeatCollapser.Similarity(text, r.Text) >= SimilarRepeatThreshold) return true;
        }
        return false;
    }

    /// <summary>A line reduced to lower-case letters and digits, so punctuation and capitals do not hide a repeat.</summary>
    private static string LineKey(string text)
    {
        var key = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) key.Append(char.ToLowerInvariant(c));
        }
        return key.ToString();
    }
}
