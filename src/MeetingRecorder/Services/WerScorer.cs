using System.Text;
using System.Text.RegularExpressions;

namespace MeetingRecorder.Services;

/// <summary>
/// Word and character error rates between a reference transcript and a
/// recognised one, so recognition settings are chosen by measurement (#31).
/// Pure logic, in both editions.
/// </summary>
public static class WerScorer
{
    public readonly record struct Score(int Reference, int Substitutions, int Deletions, int Insertions)
    {
        public double Rate => Reference == 0 ? 0 : (Substitutions + Deletions + Insertions) / (double)Reference;
    }

    private static readonly Regex Punctuation = new(@"[^\p{L}\p{N}\s]", RegexOptions.Compiled);

    /// <summary>Lowercase, punctuation stripped, whitespace collapsed.</summary>
    public static string Normalise(string? text) =>
        string.Join(' ', Punctuation.Replace((text ?? "").ToLowerInvariant(), " ")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static Score Wer(string reference, string hypothesis) =>
        Align(Normalise(reference).Split(' ', StringSplitOptions.RemoveEmptyEntries),
              Normalise(hypothesis).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Character error rate over the normalised text without spaces — the measure for Korean.</summary>
    public static Score Cer(string reference, string hypothesis) =>
        Align(Normalise(reference).Replace(" ", "").Select(c => c.ToString()).ToArray(),
              Normalise(hypothesis).Replace(" ", "").Select(c => c.ToString()).ToArray());

    /// <summary>
    /// Word difference between two transcripts of one meeting, added up over
    /// five-minute stretches: aligned whole, a long meeting would need
    /// gigabytes. A sentence on a stretch's edge can count on both sides.
    /// </summary>
    public static double Difference(IEnumerable<(double Start, string Text)> reference,
                                    IEnumerable<(double Start, string Text)> hypothesis)
    {
        static ILookup<int, string> Stretches(IEnumerable<(double Start, string Text)> lines) =>
            lines.ToLookup(l => (int)(l.Start / 300), l => l.Text);
        var (r, h) = (Stretches(reference), Stretches(hypothesis));
        int words = 0, wrong = 0;
        foreach (var at in r.Select(g => g.Key).Union(h.Select(g => g.Key)))
        {
            var score = Wer(string.Join(' ', r[at]), string.Join(' ', h[at]));
            words += score.Reference;
            wrong += score.Substitutions + score.Deletions + score.Insertions;
        }
        return words == 0 ? 0 : wrong / (double)words;
    }

    /// <summary>
    /// Share of the vocabulary terms in the reference that the hypothesis also
    /// has, counted per occurrence. Null when the reference holds none.
    /// </summary>
    public static double? TermAccuracy(string reference, string hypothesis, IEnumerable<string> terms)
    {
        var r = " " + Normalise(reference) + " ";
        var h = " " + Normalise(hypothesis) + " ";
        int expected = 0, found = 0;
        foreach (var term in terms.Select(Normalise).Where(t => t.Length > 0).Distinct())
        {
            var inRef = Count(r, " " + term + " ");
            expected += inRef;
            found += Math.Min(inRef, Count(h, " " + term + " "));
        }
        return expected == 0 ? null : found / (double)expected;
    }

    private static int Count(string text, string needle)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length - 1; }
        return n;
    }

    /// <summary>Levenshtein alignment, then a walk back counting each kind of edit.</summary>
    private static Score Align(string[] reference, string[] hypothesis)
    {
        int n = reference.Length, m = hypothesis.Length;
        var d = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++) d[i, 0] = i;
        for (var j = 0; j <= m; j++) d[0, j] = j;
        for (var i = 1; i <= n; i++)
        for (var j = 1; j <= m; j++)
        {
            var cost = reference[i - 1] == hypothesis[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(d[i - 1, j - 1] + cost, Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1));
        }

        int s = 0, del = 0, ins = 0, x = n, y = m;
        while (x > 0 || y > 0)
        {
            if (x > 0 && y > 0 && d[x, y] == d[x - 1, y - 1] + (reference[x - 1] == hypothesis[y - 1] ? 0 : 1))
            {
                if (reference[x - 1] != hypothesis[y - 1]) s++;
                x--; y--;
            }
            else if (x > 0 && d[x, y] == d[x - 1, y] + 1) { del++; x--; }
            else { ins++; y--; }
        }
        return new Score(n, s, del, ins);
    }
}
