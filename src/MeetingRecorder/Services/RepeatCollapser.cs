using System.Text;

namespace MeetingRecorder.Services;

/// <summary>
/// Shrinks the decoder's loop inside one line — "our Korea, Korea, Korea,
/// Korea, Korea" or "let's just start off let's just start off let's just
/// start off" — back to one occurrence. A word has to come four times in a
/// row and a phrase of two to eight words three times before it is touched,
/// because people do say "no, no, no". Pure logic, both editions (#50).
/// </summary>
public static class RepeatCollapser
{
    /// <summary>The same single word this many times in a row is a loop.</summary>
    public const int MinWordRun = 4;

    /// <summary>The same phrase of two or more words this many times in a row is a loop.</summary>
    public const int MinPhraseRun = 3;

    /// <summary>Longest phrase, in words, that is looked for.</summary>
    public const int MaxPhraseWords = 8;

    /// <summary>The line with each loop reduced to one occurrence, and how many loops were reduced.</summary>
    public static (string Text, int Collapsed) Collapse(string text)
    {
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < MinWordRun) return (text, 0);
        var keys = tokens.Select(Key).ToArray();

        var output = new List<string>(tokens.Length);
        var collapsed = 0;
        var i = 0;
        while (i < tokens.Length)
        {
            int bestN = 0, bestRuns = 0;
            for (var n = 1; n <= MaxPhraseWords && i + n * 2 <= tokens.Length; n++)
            {
                var runs = Runs(keys, i, n);
                if (runs < (n == 1 ? MinWordRun : MinPhraseRun)) continue;
                if (runs * n > bestRuns * bestN) { bestN = n; bestRuns = runs; }
            }

            if (bestN == 0)
            {
                output.Add(tokens[i]);
                i++;
                continue;
            }

            // Keep the first occurrence, but end it with the punctuation the
            // last one ended with, so what closed the loop closes the phrase.
            for (var k = 0; k < bestN - 1; k++) output.Add(tokens[i + k]);
            output.Add(TrimEnd(tokens[i + bestN - 1]) + TrailingPunctuation(tokens[i + bestN * bestRuns - 1]));
            i += bestN * bestRuns;
            collapsed++;
        }

        return collapsed == 0 ? (text, 0) : (string.Join(' ', output), collapsed);
    }

    private static string TrimEnd(string word)
    {
        var end = word.Length;
        while (end > 0 && !char.IsLetterOrDigit(word[end - 1])) end--;
        return end == 0 ? word : word[..end];
    }

    private static string TrailingPunctuation(string word)
    {
        var trimmed = TrimEnd(word);
        return trimmed.Length == word.Length || trimmed == word ? "" : word[trimmed.Length..];
    }

    /// <summary>How many times the phrase of <paramref name="n"/> words at <paramref name="i"/> occurs back to back.</summary>
    private static int Runs(string[] keys, int i, int n)
    {
        for (var k = 0; k < n; k++)
            if (keys[i + k].Length == 0) return 1;

        var runs = 1;
        while (i + (runs + 1) * n <= keys.Length)
        {
            var at = i + runs * n;
            var same = true;
            for (var k = 0; k < n && same; k++) same = keys[at + k] == keys[i + k];
            if (!same) break;
            runs++;
        }
        return runs;
    }

    /// <summary>A word reduced to lower-case letters and digits.</summary>
    public static string Key(string word)
    {
        var key = new StringBuilder(word.Length);
        foreach (var c in word)
            if (char.IsLetterOrDigit(c)) key.Append(char.ToLowerInvariant(c));
        return key.ToString();
    }

    /// <summary>
    /// Word-level similarity of two lines, 0 to 1: one minus the word edit
    /// distance over the longer line's word count.
    /// </summary>
    public static double Similarity(string a, string b)
    {
        var x = Words(a);
        var y = Words(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        var prev = new int[y.Length + 1];
        var cur = new int[y.Length + 1];
        for (var j = 0; j <= y.Length; j++) prev[j] = j;
        for (var i = 1; i <= x.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= y.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return 1.0 - (double)prev[y.Length] / Math.Max(x.Length, y.Length);
    }

    private static string[] Words(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Key).Where(k => k.Length > 0).ToArray();
}
