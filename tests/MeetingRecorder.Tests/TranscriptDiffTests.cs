using MeetingRecorder.Services;
using Xunit;

namespace MeetingRecorder.Tests;

public class TranscriptDiffTests
{
    [Fact]
    public void Same_text_has_no_changes()
    {
        var tokens = TranscriptDiff.Diff("We ship on Friday.", "we ship on friday");
        Assert.All(tokens, t => Assert.Equal(TranscriptDiff.Op.Same, t.Op));
        Assert.Equal(0, TranscriptDiff.Edits("We ship on Friday.", "we ship on friday"));
    }

    [Fact]
    public void Substitution_shows_removed_and_added()
    {
        var tokens = TranscriptDiff.Diff("the in video card", "the NVIDIA card");
        Assert.Equal("the ~~in~~ ~~video~~ card", TranscriptDiff.Render(tokens, liveSide: true));
        Assert.Equal("the **NVIDIA** card", TranscriptDiff.Render(tokens, liveSide: false));
    }

    [Fact]
    public void Empty_side_renders_placeholder()
    {
        var tokens = TranscriptDiff.Diff("", "hello there");
        Assert.Equal("_(nothing)_", TranscriptDiff.Render(tokens, liveSide: true));
        Assert.Equal("**hello** **there**", TranscriptDiff.Render(tokens, liveSide: false));
    }

    [Fact]
    public void Compare_markdown_has_summary_and_chunks()
    {
        var chunks = new List<TranscriptDiff.Chunk>
        {
            new(0, 24, "S1 · Ana", "Korea Korea Korea is next", "Korea is next"),
            new(24, 50, "S2 · Ben", "same words", "same words"),
        };
        var md = TranscriptDiff.BuildCompare("Weekly", chunks, 3, 2);
        Assert.Contains("# Live vs final transcript — Weekly", md);
        Assert.Contains("- Chunks changed: 1 / 2", md);
        Assert.Contains("### 00:00:00 → 00:00:24 · S1 · Ana · 2 words changed", md);
        Assert.Contains("final: Korea is next", md);
        Assert.Contains("### 00:00:24 → 00:00:50 · S2 · Ben · 0 words changed", md);
    }
}
