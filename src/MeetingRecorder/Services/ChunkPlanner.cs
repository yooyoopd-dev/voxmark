namespace MeetingRecorder.Services;

/// <summary>
/// Where to end a chunk of audio before it goes to whisper: at a marked
/// speaker change when one is in reach, otherwise in the quietest moment of
/// the chunk's tail. Pure logic on samples and seconds, no Whisper.net type,
/// so it builds into both editions and serves the live chunker and a pass
/// over a finished recording alike.
/// </summary>
public static class ChunkPlanner
{
    /// <summary>
    /// The shortest chunk a marked handover is allowed to produce. Below this
    /// the decode degrades enough to lose the words the cut was made to place
    /// correctly, so a handover this close to the last one is left to fall
    /// inside the chunk and be resolved by overlap as before.
    /// </summary>
    public const double MinBoundaryChunkSeconds = 2.5;

    /// <summary>
    /// A chunk whose loudest sample is under this (−60 dBFS) is a muted input
    /// or digital silence, not a quiet room, and is not decoded: a silent
    /// window is exactly where whisper invents text.
    /// </summary>
    public const float SilencePeak = 0.001f;

    /// <summary>Is there nothing in this chunk at all? See <see cref="SilencePeak"/>.</summary>
    public static bool IsSilent(ReadOnlySpan<float> chunk)
    {
        foreach (var sample in chunk)
        {
            if (Math.Abs(sample) >= SilencePeak) return false;
        }
        return true;
    }

    /// <summary>
    /// The first marked handover that falls inside the pending audio, as a
    /// sample count from the chunk's start — or null when none is in reach.
    /// Boundaries already behind the head, or closer to it than
    /// <see cref="MinBoundaryChunkSeconds"/>, are removed from the list: they
    /// can never come back into range. A usable one is left in the list; only
    /// an actual cut consumes it.
    /// </summary>
    public static int? NextBoundary(List<double> boundaries, double chunkStartSeconds, int pendingSamples,
                                    int sampleRate, double maxChunkSeconds)
    {
        while (boundaries.Count > 0 && boundaries[0] < chunkStartSeconds + MinBoundaryChunkSeconds)
        {
            boundaries.RemoveAt(0);
        }

        if (boundaries.Count == 0) return null;

        var offset = (int)((boundaries[0] - chunkStartSeconds) * sampleRate);
        if (offset > pendingSamples || offset > (int)(maxChunkSeconds * sampleRate)) return null;

        return offset;
    }

    /// <summary>
    /// The end of the quietest 200 ms window in the last 40 % of the chunk —
    /// the most likely pause, and therefore the least damaging place to cut.
    /// Falls back to the whole chunk when nothing is quieter than anything
    /// else, which is what continuous speech looks like.
    /// </summary>
    public static int QuietestCut(ReadOnlySpan<float> chunk, int minimum, int sampleRate)
    {
        var probe = Math.Max(1, (int)(0.2 * sampleRate));
        var from = Math.Max(minimum, (int)(chunk.Length * 0.6));
        if (chunk.Length - from <= probe) return chunk.Length;

        var bestEnergy = double.MaxValue;
        var bestEnd = chunk.Length;

        // Step by a quarter of the probe rather than by sample: 4x resolution
        // on the cut point is far more than the decoder can tell apart, and
        // this runs on every chunk.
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

    /// <summary>
    /// Cut a whole recording into chunks, offline: every marked boundary that
    /// keeps the 2.5 s floor is a cut, and between them each chunk ends at the
    /// quietest point once it is at least <paramref name="minChunkSeconds"/>
    /// long and never runs past <paramref name="maxChunkSeconds"/>. Returns
    /// (start, length) pairs in samples, covering the audio without gaps.
    /// </summary>
    public static List<(int Start, int Length)> Plan(float[] audio, int sampleRate, IEnumerable<double> boundaries,
                                                    double minChunkSeconds, double maxChunkSeconds)
    {
        var pending = boundaries.OrderBy(b => b).ToList();
        var minimum = (int)(minChunkSeconds * sampleRate);
        var maximum = Math.Max(1, (int)(maxChunkSeconds * sampleRate));
        var plan = new List<(int, int)>();

        for (var position = 0; position < audio.Length;)
        {
            var remaining = audio.Length - position;
            var window = Math.Min(remaining, maximum);

            int take;
            if (NextBoundary(pending, position / (double)sampleRate, remaining, sampleRate, maxChunkSeconds) is { } at &&
                at <= window)
            {
                take = at;
                pending.RemoveAt(0);
            }
            else
            {
                take = remaining <= maximum ? remaining : QuietestCut(audio.AsSpan(position, window), minimum, sampleRate);
            }

            if (take <= 0) take = window;
            plan.Add((position, take));
            position += take;
        }

        return plan;
    }
}
