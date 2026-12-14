using System.Globalization;
using System.Text;

namespace MeetingRecorder.Services;

/// <summary>
/// Live transcript against the final pass's (#55), word by word. Pure logic —
/// no WPF, no Whisper.net — so it builds into both editions and the tests.
/// Words are compared through <see cref="WerScorer.Normalise"/>, so a changed
/// comma or capital is not reported as a changed word.
/// </summary>
public static class TranscriptDiff
{
    public enum Op { Same, Removed, Added }

    public readonly record struct Token(Op Op, string Word);

    /// <summary>One final-pass chunk with the live and final text inside it.</summary>
    public sealed record Chunk(double Start, double End, string Speaker, string Live, string Final)
    {
        public int Changed => Edits(Live, Final);
        public int LiveWords => Words(Live).Length;
    }

    public static string[] Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Substitutions + deletions + insertions, live taken as the reference.</summary>
    public static int Edits(string live, string final)
    {
        var score = WerScorer.Wer(live, final);
        return score.Substitutions + score.Deletions + score.Insertions;
    }

    /// <summary>Longest-common-subsequence alignment of the two word lists.</summary>
    public static List<Token> Diff(string live, string final)
    {
        var a = Words(live);
        var b = Words(final);
        var ka = a.Select(WerScorer.Normalise).ToArray();
        var kb = b.Select(WerScorer.Normalise).ToArray();

        var n = a.Length;
        var m = b.Length;
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        for (var j = m - 1; j >= 0; j--)
            lcs[i, j] = ka[i] == kb[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var tokens = new List<Token>();
        int x = 0, y = 0;
        while (x < n && y < m)
        {
            if (ka[x] == kb[y]) { tokens.Add(new Token(Op.Same, b[y])); x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) tokens.Add(new Token(Op.Removed, a[x++]));
            else tokens.Add(new Token(Op.Added, b[y++]));
        }
        while (x < n) tokens.Add(new Token(Op.Removed, a[x++]));
        while (y < m) tokens.Add(new Token(Op.Added, b[y++]));
        return tokens;
    }

    /// <summary>
    /// One side as Markdown: the live line strikes the words the final pass
    /// dropped, the final line bolds the words it added.
    /// </summary>
    public static string Render(IEnumerable<Token> tokens, bool liveSide)
    {
        var words = new List<string>();
        foreach (var token in tokens)
        {
            switch (token.Op)
            {
                case Op.Same: words.Add(token.Word); break;
                case Op.Removed when liveSide: words.Add("~~" + token.Word + "~~"); break;
                case Op.Added when !liveSide: words.Add("**" + token.Word + "**"); break;
            }
        }
        return words.Count == 0 ? "_(nothing)_" : string.Join(" ", words);
    }

    /// <summary>The whole <c>{base}_compare.md</c>.</summary>
    public static string BuildCompare(string title, IReadOnlyList<Chunk> chunks, int liveLines, int finalLines)
    {
        var changedChunks = chunks.Count(c => c.Changed > 0);
        var edits = chunks.Sum(c => c.Changed);
        var liveWords = chunks.Sum(c => c.LiveWords);
        var rate = liveWords == 0 ? 0 : edits / (double)liveWords;

        var sb = new StringBuilder();
        sb.Append("# Live vs final transcript — ").Append(title).Append('\n').Append('\n');
        sb.Append("- Chunks changed: ").Append(changedChunks).Append(" / ").Append(chunks.Count).Append('\n');
        sb.Append("- Word difference: ").Append(edits).Append(" of ").Append(liveWords).Append(" live words (")
          .Append((rate * 100).ToString("0.0", CultureInfo.InvariantCulture)).Append(" %)").Append('\n');
        sb.Append("- Lines: live ").Append(liveLines).Append(", final ").Append(finalLines).Append('\n');

        foreach (var chunk in chunks)
        {
            var tokens = Diff(chunk.Live, chunk.Final);
            sb.Append('\n').Append("### ").Append(Clock(chunk.Start)).Append(" → ").Append(Clock(chunk.End))
              .Append(" · ").Append(chunk.Speaker).Append(" · ").Append(chunk.Changed)
              .Append(chunk.Changed == 1 ? " word changed" : " words changed").Append('\n').Append('\n');
            sb.Append("live: ").Append(Render(tokens, liveSide: true)).Append("  \n");
            sb.Append("final: ").Append(Render(tokens, liveSide: false)).Append('\n');
        }
        return sb.ToString();
    }

    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ((int)t.TotalHours).ToString("00") + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
    }
}
