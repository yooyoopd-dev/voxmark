using MeetingRecorder.Services;
using Xunit;

namespace MeetingRecorder.Tests;

public class ChunkPlannerTests
{
    private const int Rate = 16000;

    /// <summary>TranscriptionService.QuietestCut as it was before the extraction (v1.4.6).</summary>
    private static int OldQuietestCut(float[] chunk, int minimum, int sourceSampleRate)
    {
        var probe = Math.Max(1, (int)(0.2 * sourceSampleRate));
        var from = Math.Max(minimum, (int)(chunk.Length * 0.6));
        if (chunk.Length - from <= probe) return chunk.Length;

        var bestEnergy = double.MaxValue;
        var bestEnd = chunk.Length;
        for (var start = from; start + probe <= chunk.Length; start += Math.Max(1, probe / 4))
        {
            double energy = 0;
            for (var i = start; i < start + probe; i++) energy += chunk[i] * (double)chunk[i];
            if (energy >= bestEnergy) continue;
            bestEnergy = energy;
            bestEnd = start + probe;
        }
        return bestEnd;
    }

    private static float[] Noise(int length, int seed)
    {
        var random = new Random(seed);
        var samples = new float[length];
        for (var i = 0; i < length; i++) samples[i] = (float)(random.NextDouble() * 2 - 1) * (float)random.NextDouble();
        return samples;
    }

    [Fact]
    public void QuietestCut_matches_the_old_code()
    {
        for (var seed = 0; seed < 50; seed++)
        {
            var random = new Random(seed);
            var chunk = Noise(random.Next(1, 20 * Rate), seed);
            var minimum = random.Next(0, chunk.Length);
            Assert.Equal(OldQuietestCut(chunk, minimum, Rate), ChunkPlanner.QuietestCut(chunk, minimum, Rate));
        }
    }

    [Fact]
    public void QuietestCut_finds_the_pause()
    {
        var chunk = Noise(10 * Rate, 1);
        Array.Clear(chunk, 8 * Rate, Rate / 2);
        var cut = ChunkPlanner.QuietestCut(chunk, 6 * Rate, Rate);
        Assert.InRange(cut, 8 * Rate, (int)(8.5 * Rate));
    }

    [Fact]
    public void NextBoundary_drops_boundaries_under_the_floor()
    {
        var boundaries = new List<double> { 10.0, 11.0, 15.0 };
        var at = ChunkPlanner.NextBoundary(boundaries, 9.0, 20 * Rate, Rate, 18);
        Assert.Equal(new List<double> { 15.0 }, boundaries);
        Assert.Equal(6 * Rate, at);
    }

    [Fact]
    public void NextBoundary_ignores_one_out_of_reach_but_keeps_it()
    {
        var boundaries = new List<double> { 30.0 };
        Assert.Null(ChunkPlanner.NextBoundary(boundaries, 0, 20 * Rate, Rate, 18));
        Assert.Single(boundaries);
    }

    [Fact]
    public void Plan_cuts_at_marks_and_covers_everything()
    {
        var audio = Noise(60 * Rate, 2);
        var plan = ChunkPlanner.Plan(audio, Rate, new[] { 20.0, 5.0, 21.0 }, 6, 18);

        Assert.Equal(0, plan[0].Start);
        for (var i = 1; i < plan.Count; i++) Assert.Equal(plan[i - 1].Start + plan[i - 1].Length, plan[i].Start);
        Assert.Equal(audio.Length, plan[^1].Start + plan[^1].Length);
        Assert.All(plan, c => Assert.InRange(c.Length, 1, 18 * Rate));

        var starts = plan.Select(c => c.Start).ToList();
        Assert.Contains(5 * Rate, starts);
        Assert.Contains(20 * Rate, starts);
        Assert.DoesNotContain(21 * Rate, starts); // 1 s after a cut: under the 2.5 s floor
    }

    [Fact]
    public void IsSilent_only_below_minus_60_dBFS()
    {
        Assert.True(ChunkPlanner.IsSilent(new float[Rate]));
        var quiet = new float[Rate];
        quiet[100] = 0.0009f;
        Assert.True(ChunkPlanner.IsSilent(quiet));
        quiet[200] = -0.002f;
        Assert.False(ChunkPlanner.IsSilent(quiet));
    }

    [Fact]
    public void Long_chunks_find_a_pause_well_before_the_ceiling()
    {
        // Speech with one pause at 19–19.5 s: 16–28 s chunks cut there,
        // 24–28 s ones could not reach it.
        var audio = Noise(40 * Rate, 3);
        for (var i = 19 * Rate; i < 19 * Rate + Rate / 2; i++) audio[i] = 0;

        var plan = ChunkPlanner.Plan(audio, Rate, Array.Empty<double>(), 16, 28);
        Assert.InRange(plan[0].Length, 19 * Rate, 19 * Rate + Rate / 2);
    }
}
