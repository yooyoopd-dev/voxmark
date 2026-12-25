using System.IO;

namespace MeetingRecorder.Services;

/// <summary>What the speed test and real meetings found out about this PC. Saved by <see cref="SpeedStore"/>.</summary>
public sealed class SpeedProfile
{
    /// <summary>One model on one engine. An RTF is compute time ÷ audio time, so above 1 is slower than speech.</summary>
    public sealed class Entry
    {
        public string Model { get; set; } = "";

        /// <summary>The file's length: a different file under the same name is measured again.</summary>
        public long Size { get; set; }

        /// <summary>"CPU", "Vulkan" or "CUDA".</summary>
        public string Engine { get; set; } = "";

        /// <summary>Live, encoder over the full 30 s window. Null on a CPU that is too slow even with the short one.</summary>
        public double? FullRtf { get; set; }

        /// <summary>Live, encoder over the chunk only. CPU only.</summary>
        public double? ShortRtf { get; set; }

        /// <summary>The last final pass with this model.</summary>
        public double? FinalRtf { get; set; }

        /// <summary>Why this combination is not used: it crashed, hung or returned the wrong words.</summary>
        public string? Failed { get; set; }

        /// <summary>The engine itself would not load, so this says nothing about the model.</summary>
        public bool EngineMissing { get; set; }
    }

    public List<Entry> Entries { get; set; } = new();

    /// <summary>The thread count that measured fastest on the CPU, or 0 for the rule in <see cref="CpuTuning"/>.</summary>
    public int Threads { get; set; }

    /// <summary>The files looked complete, but the engine did not load when it was tried.</summary>
    public bool CannotLoad(string engine) => Entries.Any(e => e.EngineMissing && e.Engine == engine);

    public Entry? Find(ModelChoice.ModelFile model, string engine) =>
        Entries.FirstOrDefault(e => Same(e, model, engine));

    public Entry FindOrAdd(ModelChoice.ModelFile model, string engine)
    {
        if (Find(model, engine) is { } known) return known;

        // The same name with another size is a file that has been replaced.
        Entries.RemoveAll(e => string.Equals(e.Model, model.Name, StringComparison.OrdinalIgnoreCase) &&
                               e.Size != model.Size);
        var entry = new Entry { Model = model.Name, Size = model.Size, Engine = engine };
        Entries.Add(entry);
        return entry;
    }

    /// <summary>
    /// Take a real meeting's speed into account: it had a video call running
    /// beside it, which the speed test did not. Half the old value stays, so
    /// one meeting on battery does not decide everything after it.
    /// </summary>
    public static double Blend(double? known, double measured) => known is { } k ? (k + measured) / 2 : measured;

    private static bool Same(Entry e, ModelChoice.ModelFile model, string engine) =>
        e.Size == model.Size &&
        string.Equals(e.Model, model.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(e.Engine, engine, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Which model and engine to use when the operator has not named one (#75).
/// Pure rules over file names and measured speeds; the ranking comes from
/// docs/cpu-accuracy-plan.md. A model the operator named is never replaced.
/// </summary>
public static class ModelChoice
{
    public readonly record struct ModelFile(string Path, string Name, long Size, DateTime Modified);

    /// <summary>
    /// How accurate a model is by its file name, higher is better; 0 for a
    /// name this list does not know. Quantisation did not matter in the tests.
    /// </summary>
    public static int Rank(string fileName, bool english)
    {
        var name = fileName.ToLowerInvariant();
        bool Has(string part) => name.Contains(part, StringComparison.Ordinal);

        if (Has("distil"))
        {
            // Trained for English only, so nothing in any other language.
            if (!english) return 0;
            return Has("large-v3.5") ? 9 : Has("large") ? 7 : Has("medium") ? 4 : 3;
        }
        if (!english && Has(".en")) return 0;
        if (Has("turbo")) return 8;
        if (Has("large")) return 6;
        if (Has("medium")) return 5;
        // small.en scored level with medium in English, at a third of the time.
        if (Has("small")) return Has(".en") ? 5 : 4;
        if (Has("base")) return 2;
        if (Has("tiny")) return 1;
        return 0;
    }

    public static bool IsEnglishOnly(string fileName) =>
        fileName.Contains(".en", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains("distil", StringComparison.OrdinalIgnoreCase);

    public static bool IsEnglish(string? language) =>
        string.IsNullOrWhiteSpace(language) || string.Equals(language.Trim(), "en", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the CPU encoder should run over the chunk from the start:
    /// where that costs nothing, or where the full window is measured too slow.
    /// </summary>
    public static bool UseShortWindow(SpeedProfile.Entry? speed, string model, string? language) =>
        CpuTuning.ShortWindowIsFree(language, model) ||
        (speed?.ShortRtf is not null && !(speed.FullRtf <= CpuTuning.KeepsUpRtf));

    /// <summary>The speed a live meeting would run at, or null when it was never measured.</summary>
    public static double? LiveRtf(SpeedProfile.Entry? speed, string model, string? language) =>
        speed is null || speed.Failed is not null ? null
        : UseShortWindow(speed, model, language) ? speed.ShortRtf ?? speed.FullRtf
        : speed.FullRtf ?? speed.ShortRtf;

    /// <summary>
    /// The live model: the most accurate one measured to keep up on this
    /// engine. Before anything is measured, a GPU gets the best model and a
    /// CPU the best small one; when nothing keeps up, the fastest.
    /// Null when no file here suits the language.
    /// </summary>
    public static ModelFile? PickLive(IReadOnlyList<ModelFile> models, SpeedProfile profile, string engine,
                                      string? language)
    {
        var english = IsEnglish(language);
        var known = models
            .Select(m => (Model: m, Rank: Rank(m.Name, english), Speed: profile.Find(m, engine)))
            .Where(c => c.Rank > 0 && c.Speed?.Failed is null)
            .Select(c => (c.Model, c.Rank, Rtf: LiveRtf(c.Speed, c.Model.Name, language)))
            .ToList();

        // An unmeasured small model counts as keeping up, so a meeting that
        // starts halfway through the speed test does not get a worse one.
        var onCpu = engine == "CPU";
        var best = known.Where(c => c.Rtf is { } rtf ? rtf <= CpuTuning.KeepsUpRtf : !onCpu || IsLight(c.Model.Name))
            .OrderByDescending(c => c.Rank).ThenBy(c => c.Rtf ?? double.MaxValue)
            .ThenBy(c => QuantisationOrder(c.Model.Name))
            .Select(c => (ModelFile?)c.Model).FirstOrDefault();
        if (best is not null) return best;

        return known.OrderBy(c => c.Rtf ?? double.MaxValue).ThenBy(c => c.Model.Size)
            .Select(c => (ModelFile?)c.Model).FirstOrDefault();
    }

    /// <summary>
    /// The final pass model: the most accurate file here, when it beats the
    /// one the meeting used. Null keeps the meeting's own model, which is
    /// also the answer for a live model this list does not know.
    /// </summary>
    public static ModelFile? PickFinal(IReadOnlyList<ModelFile> models, SpeedProfile profile, string engine,
                                       string? language, string liveModel)
    {
        var english = IsEnglish(language);
        var live = Rank(liveModel, english);
        if (live == 0) return null;

        return models.Select(m => (Model: m, Rank: Rank(m.Name, english), Speed: profile.Find(m, engine)))
            .Where(c => c.Rank > live && c.Speed?.Failed is null)
            .OrderByDescending(c => c.Rank)
            .ThenBy(c => c.Speed?.ShortRtf ?? c.Speed?.FullRtf ?? double.MaxValue)
            .ThenBy(c => QuantisationOrder(c.Model.Name))
            .Select(c => (ModelFile?)c.Model).FirstOrDefault();
    }

    /// <summary>
    /// True when the CPU serves live meetings better than Vulkan on this PC:
    /// integrated graphics can be slower than the CPU beside them. False while
    /// either side is unmeasured. <paramref name="models"/> holds the one
    /// model the operator named, or every file there is to choose from.
    /// </summary>
    public static bool CpuBeatsVulkan(IReadOnlyList<ModelFile> models, SpeedProfile profile, string? language)
    {
        // Only models tried on both engines: one side alone proves nothing.
        var both = models.Where(m => profile.Find(m, "CPU") is not null && profile.Find(m, "Vulkan") is not null).ToList();
        if (both.Count == 0) return false;

        var cpu = Best("CPU");
        var vulkan = Best("Vulkan");
        if (cpu.Rtf is null) return false;
        if (vulkan.Rtf is null) return true;
        var cpuKeepsUp = cpu.Rtf <= CpuTuning.KeepsUpRtf;
        var vulkanKeepsUp = vulkan.Rtf <= CpuTuning.KeepsUpRtf;
        if (cpuKeepsUp != vulkanKeepsUp) return cpuKeepsUp;
        if (cpuKeepsUp && cpu.Rank != vulkan.Rank) return cpu.Rank > vulkan.Rank;
        return cpu.Rtf < vulkan.Rtf;

        (int Rank, double? Rtf) Best(string engine)
        {
            var pick = both.Count == 1 ? both[0] : PickLive(both, profile, engine, language);
            if (pick is not { } model) return (0, null);
            return (Rank(model.Name, IsEnglish(language)), LiveRtf(profile.Find(model, engine), model.Name, language));
        }
    }

    /// <summary>
    /// A GPU this slow runs live like the CPU does: longer chunks, no beam
    /// search. Beam search costs about twice the decode, so the limit is half
    /// of <see cref="CpuTuning.KeepsUpRtf"/>. A GPU nobody measured counts as fast.
    /// </summary>
    public static bool IsSlowGpu(SpeedProfile.Entry? speed) => speed?.FullRtf > CpuTuning.KeepsUpRtf / 2;

    /// <summary>
    /// Minutes of live text an hour-long meeting loses at this speed: what is
    /// left undecoded once the two minutes the queue holds are used up.
    /// </summary>
    public static double LostMinutesPerHour(double rtf) => rtf <= 1 ? 0 : Math.Max(0, 60 - 60 / rtf - 2);

    private static bool IsLight(string name) => Rank(name, english: true) is > 0 and <= 4 ||
                                                name.Contains("small", StringComparison.OrdinalIgnoreCase);

    /// <summary>Between files of the same model: q8 was the fastest measured at the same accuracy.</summary>
    private static int QuantisationOrder(string name) =>
        name.Contains("q8", StringComparison.OrdinalIgnoreCase) ? 0
        : name.Contains("q5", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
}
