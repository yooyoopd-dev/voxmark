using MeetingRecorder.Models;
using MeetingRecorder.Services;
using Xunit;

public class MarkCorrectionTests
{
    private static MarkingEngine Engine() => new(new SessionOptions());

    [Fact]
    public void ReassignLatestMovesTheOpenMark()
    {
        var e = Engine();
        e.Toggle(0, 10);
        Assert.True(e.ReassignLatest(1));
        Assert.Equal(1, e.ActiveSlot);
        Assert.Equal(10, e.Open[0].StartSeconds);
    }

    [Fact]
    public void ReassignLatestMovesTheNewestClosedMark()
    {
        var e = Engine();
        e.Toggle(0, 0);
        e.Toggle(1, 5);
        e.CloseAll(9);
        Assert.True(e.ReassignLatest(2));
        Assert.Equal(new[] { 0, 2 }, e.Chronological().Select(m => m.SpeakerSlot));
    }

    [Fact]
    public void ReassignFromSplitsTheOpenMark()
    {
        var e = Engine();
        e.Toggle(0, 0);
        Assert.True(e.ReassignFrom(30, 1));
        var closed = Assert.Single(e.Marks);
        Assert.Equal((0, 0.0, 30.0), (closed.SpeakerSlot, closed.StartSeconds, closed.EndSeconds));
        Assert.Equal(1, e.ActiveSlot);
        Assert.Equal(30, e.Open[0].StartSeconds);

        Assert.True(e.Undo());
        Assert.Empty(e.Marks);
        Assert.Equal(0, e.ActiveSlot);
    }

    [Fact]
    public void ReassignFromSplitsAClosedMark()
    {
        var e = Engine();
        e.Toggle(0, 0);
        e.CloseAll(60);
        Assert.True(e.ReassignFrom(20, 3));
        var marks = e.Chronological();
        Assert.Equal(new[] { (0, 0.0, 20.0), (3, 20.0, 60.0) },
            marks.Select(m => (m.SpeakerSlot, m.StartSeconds, m.EndSeconds)));
    }

    [Fact]
    public void ReassignFromAGapIsRefused()
    {
        var e = Engine();
        e.Toggle(0, 0);
        e.CloseAll(10);
        Assert.False(e.ReassignFrom(15, 1));
    }
}
