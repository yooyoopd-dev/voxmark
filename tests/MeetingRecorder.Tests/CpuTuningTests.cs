using MeetingRecorder.Services;
using Xunit;

namespace MeetingRecorder.Tests;

public class CpuTuningTests
{
    [Theory]
    [InlineData(2.5, 384)]
    [InlineData(10, 768)]
    [InlineData(22, 1408)]
    [InlineData(25, 1500)]
    [InlineData(30, 1500)]
    public void Window_covers_the_chunk_with_room_to_spare(double seconds, int expected)
    {
        Assert.Equal(expected, CpuTuning.AudioContext(seconds));
        Assert.True(CpuTuning.AudioContext(seconds) >= Math.Min(1500, seconds * 50 + 255));
    }

    [Theory]
    [InlineData("ko", "ggml-small-q8_0.bin", true)]
    [InlineData("en", "ggml-small.en.bin", true)]
    [InlineData("en", "ggml-small-q8_0.bin", false)]
    [InlineData("auto", "ggml-large-v3-turbo-q8_0.bin", false)]
    [InlineData(null, "ggml-small.bin", false)]
    public void Short_window_is_free_only_where_it_was_measured(string? language, string model, bool expected) =>
        Assert.Equal(expected, CpuTuning.ShortWindowIsFree(language, model));

    [Theory]
    [InlineData(2, 4, 2)]
    [InlineData(4, 8, 4)]
    [InlineData(6, 12, 5)]
    [InlineData(14, 20, 13)]
    [InlineData(8, 4, 4)]   // the process may only use some of the cores
    [InlineData(0, 8, 6)]   // unknown: as before
    [InlineData(0, 1, 1)]
    public void Threads_follow_physical_cores(int physical, int logical, int expected) =>
        Assert.Equal(expected, CpuTuning.Threads(physical, logical));

    [Fact]
    public void Window_stays_full_while_recognition_keeps_up()
    {
        var window = new EncoderWindow(always: false);
        for (var i = 0; i < 50; i++) window.NoteFullChunk(15, 15 * 0.6);
        Assert.False(window.IsShort);
    }

    [Fact]
    public void Window_turns_short_once_recognition_falls_behind()
    {
        var window = new EncoderWindow(always: false);
        window.NoteFullChunk(3, 9);         // one short chunk says little
        Assert.False(window.IsShort);
        window.NoteFullChunk(18, 40);
        Assert.True(window.IsShort);
    }

    [Fact]
    public void Slowing_down_late_in_a_meeting_is_noticed_within_minutes()
    {
        var window = new EncoderWindow(always: false);
        for (var i = 0; i < 200; i++) window.NoteFullChunk(15, 3);
        var chunks = 0;
        while (!window.IsShort && chunks < 10) { window.NoteFullChunk(15, 15); chunks++; }
        Assert.True(chunks <= 4, "took " + chunks + " chunks");
    }

    [Fact]
    public void A_failed_short_window_is_not_tried_again()
    {
        var window = new EncoderWindow(always: true);
        window.GiveUp();
        for (var i = 0; i < 10; i++) window.NoteFullChunk(15, 60);
        Assert.False(window.IsShort);
    }
}
