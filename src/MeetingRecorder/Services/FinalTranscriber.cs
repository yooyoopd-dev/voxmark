using System.Diagnostics;
using System.IO;
using System.Text.Json;
using MeetingRecorder.Models;
using MeetingRecorder.Views;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;

namespace MeetingRecorder.Services;

/// <summary>
/// The post-recording final pass (#30): decode the session's MP3s again with
/// long chunks cut at every mark boundary, into <c>transcript.final.jsonl</c>.
/// The live journal is never touched; once the final one carries its
/// <c>complete</c> line, <see cref="RecordingSession.TranscriptPath"/> prefers it.
///
/// Full edition only — it names Whisper.net types. Runs off the UI thread,
/// after the live processor has been disposed by Stop.
/// </summary>
public static class FinalTranscriber
{
    /// <summary>
    /// <c>Documents\VoxMark\retranscribe.json</c>: test overrides. Every field
    /// is optional; a missing one keeps the Settings value.
    /// </summary>
    public sealed class Overrides
    {
        public string? Model { get; set; }
        public double? MinChunk { get; set; }
        public double? MaxChunk { get; set; }
        public bool? Beam { get; set; }
        public string? Prompt { get; set; }
        public bool? Context { get; set; }
        public float? Temperature { get; set; }
        /// <summary>suppress_nst — Whisper.net 1.8.1 has no option for it; read and ignored.</summary>
        public bool? Nst { get; set; }
        public string? Label { get; set; }
    }

    public static string OverridesPath => Path.Combine(AppPaths.Root, "retranscribe.json");

    public static Overrides LoadOverrides()
    {
        try
        {
            if (File.Exists(OverridesPath))
            {
                return JsonSerializer.Deserialize<Overrides>(File.ReadAllText(OverridesPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Overrides();
            }
        }
        catch (Exception ex)
        {
            AppPaths.Note("retranscribe.json could not be read and was ignored: " + ex.Message);
        }
        return new Overrides();
    }

    private const int Rate = 16000;

    /// <summary>
    /// Run (or resume) the pass. Returns null on success or a sentence for the
    /// operator. Never throws; cancellation leaves a resumable journal.
    /// </summary>
    public static string? Run(RecordingSession session, Action<string> progress, CancellationToken cancel)
    {
        try
        {
            if (WhisperRuntime.Probe() is { } runtimeProblem) return runtimeProblem;

            var settings = TranscriptionSettingsStore.Load();
            var o = LoadOverrides();
            var options = session.Options;
            var english = TranscriptionSettingsStore.UsesEnglishMode(options.EnglishMode, options.TranscriptionLanguage,
                                                                     settings.EnglishModelPath);
            var model = WhisperRuntime.ResolveModel(o.Model ?? (english ? settings.EnglishModelPath : settings.ModelPath));
            if (!model.IsUsable) return model.Problem ?? "No speech model is available.";
            if (WhisperRuntime.NativeSafePath(model.Path) is not { } nativePath)
                return "The speech model's path contains characters the engine cannot open.";

            var min = Math.Clamp(o.MinChunk ?? 24, 2.5, 30);
            var max = Math.Clamp(o.MaxChunk ?? 28, min, 30);
            var language = english ? "en" : options.TranscriptionLanguage;
            var label = string.IsNullOrWhiteSpace(o.Label) ? "final" : o.Label.Trim();

            var corrections = TranscriptDictionary.Parse(TranscriptDictionary.CorrectionsFor(settings, language));
            var rules = TranscriptDictionary.Compile(corrections);
            var gate = new SegmentGate(text => (TranscriptDictionary.Apply(text, rules, out var fixes), fixes));
            var prompt = o.Prompt ?? TranscriptionService.BuildPrompt(
                TranscriptDictionary.VocabularyFor(settings, language) + "\n" +
                string.Join("\n", corrections.Select(c => c.Correct)));

            var resumeFrom = TranscriptStore.TrimToLastChunk(session.FinalTranscriptPath);
            var watch = Stopwatch.StartNew();
            double decoded = 0;

            using var factory = WhisperFactory.FromPath(nativePath, new WhisperFactoryOptions { UseGpu = true });
            var onGpu = !string.Equals(WhisperRuntime.LoadedRuntimeLabel, "CPU", StringComparison.OrdinalIgnoreCase);
            var beam = o.Beam ?? (settings.Accuracy ?? "auto").Trim().ToLowerInvariant() switch
            {
                "best" => true,
                "fast" => false,
                _ => onGpu,
            };

            double chunkStart = 0, chunkLength = 0;
            var pending = new List<TranscriptSegment>();
            using var processor = TranscriptionService.ConfigureBuilder(factory.CreateBuilder(), language, prompt, beam,
                    noContext: o.Context != true, temperature: o.Temperature)
                .WithSegmentEventHandler(data =>
                {
                    try
                    {
                        if (gate.Admit(data.Text, data.Start.TotalSeconds, data.End.TotalSeconds,
                                       data.NoSpeechProbability, data.Probability, chunkStart, chunkLength) is { } s)
                            pending.Add(s);
                    }
                    catch (Exception) { }
                })
                .Build();

            using var store = new TranscriptStore(session.FinalTranscriptPath);
            var parts = session.EffectiveParts();
            var total = Math.Max(1, parts.Sum(p => p.DurationSeconds));
            foreach (var part in parts)
            {
                if (part.EndSeconds <= resumeFrom) continue;
                var audio = Decode(session.PathOf(part));
                var boundaries = session.Marks.SelectMany(m => new[] { m.StartSeconds, m.EndSeconds })
                    .Where(t => t > part.StartSeconds && t < part.EndSeconds)
                    .Select(t => t - part.StartSeconds);

                foreach (var (start, length) in ChunkPlanner.Plan(audio, Rate, boundaries, min, max))
                {
                    cancel.ThrowIfCancellationRequested();
                    chunkStart = part.StartSeconds + start / (double)Rate;
                    chunkLength = length / (double)Rate;
                    if (chunkStart + chunkLength <= resumeFrom + 0.001) continue;

                    progress("Final pass · " + Ui.Clock(chunkStart) + " of " + Ui.Clock(total));
                    pending.Clear();
                    processor.Process(audio.AsSpan(start, length).ToArray());
                    foreach (var s in pending) store.Append(s);
                    store.AppendChunkDone(chunkStart, chunkStart + chunkLength);
                    decoded += chunkLength;
                }
            }
            store.AppendComplete();

            var elapsed = watch.Elapsed.TotalSeconds;
            var rtf = decoded > 0 ? elapsed / decoded : 0;
            var description = WhisperRuntime.ShortModelName(model.Name) + " / " + (language.Length > 0 ? language : "en") +
                              " / " + WhisperRuntime.LoadedRuntimeLabel + (beam ? " / beam 5" : "") +
                              " / final pass, " + min.ToString("0") + "–" + max.ToString("0") + " s chunks";
            session.FinalTranscriptionDescription = description;

            var run = new Dictionary<string, object?>
            {
                ["label"] = label, ["model"] = model.Name, ["engine"] = WhisperRuntime.LoadedRuntimeLabel,
                ["language"] = language, ["beam"] = beam, ["minChunk"] = min, ["maxChunk"] = max,
                ["context"] = o.Context == true, ["temperature"] = o.Temperature, ["nstIgnored"] = o.Nst,
                ["decodedSeconds"] = decoded, ["elapsedSeconds"] = elapsed, ["rtf"] = rtf,
                ["resumedFrom"] = resumeFrom,
            };
            File.WriteAllText(Path.Combine(session.SessionFolder, "final-run.json"),
                JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true }));
            AppPaths.Note("Final pass: " + description + ", " + decoded.ToString("0") + " s in " +
                          elapsed.ToString("0") + " s (RTF " + rtf.ToString("0.00") + ").");

            WriteTestScore(session, label, run, settings, language);
            return null;
        }
        catch (OperationCanceledException)
        {
            return "Final pass stopped — run it again to resume where it left off.";
        }
        catch (Exception ex)
        {
            AppPaths.Note("Final pass failed: " + ex);
            return "The final pass failed: " + ex.Message;
        }
    }

    /// <summary>MP3 to 16 kHz mono floats. ponytail: one part held in memory (~230 MB per hour); stream it if parts get longer.</summary>
    private static float[] Decode(string path)
    {
        using var reader = new Mp3FileReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels == 2) source = new StereoToMonoSampleProvider(source);
        var resampled = new WdlResamplingSampleProvider(source, Rate);
        var samples = new List<float>((int)(reader.TotalTime.TotalSeconds * Rate) + Rate);
        var buffer = new float[Rate];
        int read;
        while ((read = resampled.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.AsSpan(0, read).ToArray());
        return samples.ToArray();
    }

    /// <summary>#31: a session folder holding reference.txt gets test-&lt;label&gt;.txt and .json.</summary>
    private static void WriteTestScore(RecordingSession session, string label, Dictionary<string, object?> run,
                                       TranscriptionSettingsStore.Settings settings, string language)
    {
        var referencePath = Path.Combine(session.SessionFolder, "reference.txt");
        if (!File.Exists(referencePath)) return;

        var reference = File.ReadAllText(referencePath);
        var hypothesis = string.Join("\n", TranscriptStore.Replay(session.FinalTranscriptPath).Select(s => s.Text));
        var wer = WerScorer.Wer(reference, hypothesis);
        var cer = WerScorer.Cer(reference, hypothesis);
        var terms = TranscriptDictionary.VocabularyFor(settings, language)
            .Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        run["wer"] = wer.Rate;
        run["werSubstitutions"] = wer.Substitutions;
        run["werDeletions"] = wer.Deletions;
        run["werInsertions"] = wer.Insertions;
        run["referenceWords"] = wer.Reference;
        run["cer"] = cer.Rate;
        run["termAccuracy"] = WerScorer.TermAccuracy(reference, hypothesis, terms);

        var safe = string.Concat(label.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        File.WriteAllText(Path.Combine(session.SessionFolder, "test-" + safe + ".txt"), hypothesis);
        File.WriteAllText(Path.Combine(session.SessionFolder, "test-" + safe + ".json"),
            JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true }));
    }
}
