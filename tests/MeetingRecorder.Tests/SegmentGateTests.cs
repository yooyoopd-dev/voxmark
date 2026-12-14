using MeetingRecorder.Services;
using Xunit;

namespace MeetingRecorder.Tests;

public class SegmentGateTests
{
    private static string? Text(SegmentGate gate, string text, double start, double end = -1,
                                double noSpeech = 0, double probability = 0.9, double chunkStart = 0, double duration = 20) =>
        gate.Admit(text, start, end < 0 ? start + 1 : end, noSpeech, probability, chunkStart, duration)?.Text;

    [Theory]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("(music)")]
    [InlineData(" ♪♪ ")]
    [InlineData("(웃음) ...")]
    public void Annotation_only_lines_are_suppressed(string line)
    {
        var gate = new SegmentGate();
        Assert.Null(Text(gate, line, 0));
        Assert.Equal(1, gate.Suppressed);
    }

    [Fact]
    public void Annotation_with_words_is_kept_whole() =>
        Assert.Equal("(laughs) right, okay", Text(new SegmentGate(), "  (laughs) right, okay ", 0));

    [Fact]
    public void Hallucination_needs_both_thresholds()
    {
        var gate = new SegmentGate();
        Assert.Null(Text(gate, "Thank you for watching", 0, noSpeech: 0.8, probability: 0.3));
        Assert.NotNull(Text(gate, "Yes", 5, noSpeech: 0.8, probability: 0.9));
        Assert.NotNull(Text(gate, "No", 10, noSpeech: 0.5, probability: 0.3));
        Assert.Equal(1, gate.Suppressed);
    }

    [Fact]
    public void Padding_is_suppressed_and_end_is_clipped()
    {
        var gate = new SegmentGate();
        Assert.Null(Text(gate, "from the padding", 6, duration: 6));
        var segment = gate.Admit("tail", 5, 9, 0, 0.9, 100, 6)!;
        Assert.Equal(105, segment.StartSeconds);
        Assert.Equal(106, segment.EndSeconds);
    }

    [Fact]
    public void Long_repeat_is_dropped_at_once()
    {
        var gate = new SegmentGate();
        Assert.NotNull(Text(gate, "We will ship on Friday.", 0, 2));
        Assert.Null(Text(gate, "we will ship on friday", 3, 5));
        Assert.Equal(1, gate.Repeated);
        Assert.Null(Text(gate, "We will ship on Friday.", 14, 16)); // inside the 30 s wide window (#50)
        Assert.NotNull(Text(gate, "We will ship on Friday.", 0, 2, chunkStart: 50)); // outside it
    }

    [Fact]
    public void Short_repeat_is_let_through_once()
    {
        var gate = new SegmentGate();
        Assert.NotNull(Text(gate, "Yeah.", 0));
        Assert.NotNull(Text(gate, "Yeah.", 2));
        Assert.Null(Text(gate, "Yeah.", 4));
        Assert.Equal(1, gate.Repeated);
    }

    [Fact]
    public void Rewrite_runs_last_and_is_counted()
    {
        var gate = new SegmentGate(t => (t.Replace("엔비디아", "NVIDIA"), t.Contains("엔비디아") ? 1 : 0));
        Assert.Equal("NVIDIA가 좋다", Text(gate, "엔비디아가 좋다", 0));
        Assert.Equal(1, gate.DictionaryFixes);
    }
}
