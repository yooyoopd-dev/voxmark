using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MeetingRecorder.Services;

/// <summary>
/// Measures, in the background, every model and engine this PC has not tried
/// yet (#75), one child process at a time — see <see cref="SpeedTest"/>.
/// Never while a meeting records or a final pass runs: both call
/// <see cref="Stop"/> first. Full edition only.
/// </summary>
public static class SpeedTester
{
    /// <summary>One model on one engine. Longer than this is an engine that hangs.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    private static readonly object Lock = new();
    private static CancellationTokenSource? _cancel;

    /// <summary>Raised on a thread-pool thread when a measurement starts or ends.</summary>
    public static event Action? Changed;

    /// <summary>What is being measured right now, or null.</summary>
    public static string? Current { get; private set; }

    /// <summary>Measure whatever is not measured yet. Returns at once; does nothing when it is already running.</summary>
    public static void StartIfNeeded()
    {
        CancellationTokenSource cancel;
        lock (Lock)
        {
            if (_cancel is not null) return;
            _cancel = cancel = new CancellationTokenSource();
        }

        Task.Run(() =>
        {
            try
            {
                // Left alone long enough to click New meeting without a
                // test starting underneath it.
                if (!cancel.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(2))) Run(cancel.Token);
            }
            catch (Exception ex)
            {
                AppPaths.Note("The speed test stopped: " + ex.Message);
            }
            finally
            {
                lock (Lock)
                {
                    if (_cancel == cancel) _cancel = null;
                }
                Current = null;
                Raise();
            }
        });
    }

    /// <summary>Stop and kill the child. Safe to call at any time and never waits for it.</summary>
    public static void Stop()
    {
        lock (Lock)
        {
            try { _cancel?.Cancel(); } catch (Exception) { }
            _cancel = null;
        }
    }

    /// <summary>Forget every measurement and take them again, for a new driver or a wrong-looking result.</summary>
    public static void StartOver()
    {
        Stop();
        SpeedStore.Update(p =>
        {
            p.Entries.Clear();
            p.Threads = 0;
        });
        StartIfNeeded();
    }

    private static void Run(CancellationToken cancel)
    {
        var settings = TranscriptionSettingsStore.Load();
        var language = settings.Language.Trim().ToLowerInvariant();

        // Smallest first: it answers soonest, and it settles the thread count for the rest.
        var models = WhisperRuntime.KnownModels(settings).OrderBy(m => m.Size).ToList();
        if (models.Count == 0) return;

        // Read again for each model: an engine that turns out not to load is
        // replaced by the ones that would run instead.
        foreach (var model in models)
        foreach (var engine in WhisperRuntime.EnginesToMeasure())
        {
            if (cancel.IsCancellationRequested) return;
            var profile = SpeedStore.Load();
            if (profile.Find(model, engine) is { } known &&
                (known.Failed is not null || known.FullRtf is not null || known.ShortRtf is not null)) continue;

            Current = WhisperRuntime.ShortModelName(model.Name) + " on " + (engine == "CPU" ? "the CPU" : engine);
            Raise();

            var threads = profile.Threads > 0 || engine != "CPU"
                ? new[] { WhisperRuntime.ThreadsFor(engine) }
                : ThreadChoices();
            var result = RunChild(model.Path, language, engine, threads, cancel);
            if (cancel.IsCancellationRequested || result is null) return;
            Save(model, engine, result, threads.Length > 1);
            Raise();
        }
    }

    /// <summary>The rule's own count, and on a mixed CPU also the performance cores alone.</summary>
    private static int[] ThreadChoices()
    {
        var (_, fastest) = CpuTuning.Cores();
        return new[] { WhisperRuntime.ThreadsFor("CPU"), CpuTuning.Threads(fastest, Environment.ProcessorCount) }
            .Distinct().ToArray();
    }

    /// <summary>Null when it was cancelled. A crash or a hang comes back as an <c>Error</c>.</summary>
    private static SpeedTest.Result? RunChild(string model, string language, string engine, int[] threads,
                                              CancellationToken cancel)
    {
        var output = Path.Combine(Path.GetTempPath(), "voxmark-speed-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[]
                     {
                         SpeedTest.Switch, model, language, engine.ToLowerInvariant(), string.Join(",", threads), output,
                         Environment.ProcessId.ToString(),
                     }) start.ArgumentList.Add(argument);

            using var child = Process.Start(start)!;
            using var kill = cancel.Register(() => Kill(child));
            try { child.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }

            if (!child.WaitForExit((int)Limit.TotalMilliseconds))
            {
                Kill(child);
                return new SpeedTest.Result { Error = "no answer within " + Limit.TotalMinutes + " minutes" };
            }
            if (cancel.IsCancellationRequested) return null;
            return File.Exists(output)
                ? JsonSerializer.Deserialize<SpeedTest.Result>(File.ReadAllText(output))
                : new SpeedTest.Result { Error = "crashed (exit code 0x" + child.ExitCode.ToString("X8") + ")" };
        }
        finally
        {
            try { File.Delete(output); } catch (Exception) { }
        }
    }

    private static void Save(ModelChoice.ModelFile model, string engine, SpeedTest.Result result, bool threadsCompared)
    {
        // The loader falls back to the CPU without a word, and that is not a
        // measurement of a GPU.
        var missing = result.Error is null && result.Engine != engine;
        var failed = result.Error
                     ?? (missing ? "the engine did not load; " + result.Engine + " ran instead" : null)
                     ?? (result.CharacterErrorRate > SpeedTest.WrongTextRate
                         ? "it returned the wrong words: \"" + result.Text + "\"" : null);

        SpeedStore.Update(p =>
        {
            var entry = p.FindOrAdd(model, engine);
            entry.Failed = failed;
            entry.EngineMissing = missing;
            entry.FullRtf = failed is null ? result.FullRtf : null;
            entry.ShortRtf = failed is null ? result.ShortRtf : null;
            if (failed is null && threadsCompared) p.Threads = result.Threads;
        });

        AppPaths.Note("Speed test: " + model.Name + " on " + engine + " — " + (failed ??
            "full window " + Number(result.FullRtf) + ", short window " + Number(result.ShortRtf) +
            " of real time, " + result.Threads + " threads, " +
            (result.CharacterErrorRate * 100).ToString("0") + " % character errors") + ".");
    }

    private static string Number(double? rtf) => rtf?.ToString("0.00") ?? "not measured";

    private static void Kill(Process child)
    {
        try { child.Kill(); } catch (Exception) { }
    }

    private static void Raise()
    {
        try { Changed?.Invoke(); } catch (Exception) { }
    }
}
