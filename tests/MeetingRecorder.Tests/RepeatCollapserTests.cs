using MeetingRecorder.Services;
using Xunit;

namespace MeetingRecorder.Tests;

/// <summary>#50, against the loops seen in a distil-large-v3.5 English meeting.</summary>
public class RepeatCollapserTests
{
    [Theory]
    [InlineData("So, in fact, you know, like, our Korea, Korea, Korea, Korea, Korea, Korea, Korea, Korea, Korea, Korea",
                "So, in fact, you know, like, our Korea")]
    [InlineData("the the the the the meeting.", "the meeting.")]
    [InlineData("Please please please please join the Webinar.", "Please join the Webinar.")]
    [InlineData("I'm down in my own I'm down in my own I'm down in my own.", "I'm down in my own.")]
    [InlineData("let's just start off, let's just start off, let's just start off.", "let's just start off.")]
    [InlineData("I don't know, I don't know, I don't know.", "I don't know.")]
    public void Loops_shrink_to_one(string line, string expected) =>
        Assert.Equal(expected, RepeatCollapser.Collapse(line).Text);

    [Theory]
    [InlineData("No, no, no, that's wrong.")]
    [InlineData("it's great it's great")]
    [InlineData("We should ship it on Friday.")]
    public void Real_speech_is_kept(string line) =>
        Assert.Equal(line, RepeatCollapser.Collapse(line).Text);

    [Fact]
    public void Gate_drops_a_b_a_repeat_within_30_seconds()
    {
        var gate = new SegmentGate();
        Assert.NotNull(gate.Admit("We need to ship the release on Friday.", 0, 3, 0, 0.9, 0, 20));
        Assert.NotNull(gate.Admit("Okay.", 4, 5, 0, 0.9, 0, 20));
        Assert.Null(gate.Admit("We need to ship the release on Friday.", 6, 9, 0, 0.9, 0, 20));
    }

    [Fact]
    public void Gate_counts_collapsed_loops()
    {
        var gate = new SegmentGate();
        var s = gate.Admit("our Korea, Korea, Korea, Korea, Korea.", 0, 3, 0, 0.9, 0, 20);
        Assert.Equal("our Korea.", s?.Text);
        Assert.Equal(1, gate.Collapsed);
    }
}
