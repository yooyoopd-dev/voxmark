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
    /// The default chunk lengths. The quietest cut is searched from 60 % of the
    /// window, so with 16–28 s it looks over roughly 17–28 s for a pause —
    /// at 24–28 s it only had four seconds to find one and often cut through
    /// a word, which costs it on both sides of the cut.
    /// </summary>
    public const double DefaultMinChunk = 16, DefaultMaxChunk = 28;

    /// <summary>
    /// What a pass would use: model, language and a notice when the Settings
    /// choice was set aside. <c>Automatic</c> means VoxMark picked a better
    /// model than the live one from the folder.
    /// </summary>
    public sealed record Plan(WhisperRuntime.ModelResult Model, string Language, bool SeparateModel, string? Notice,
                              bool Automatic = false);

    /// <summary>
    /// Seconds the pass should take here, or null when this model was never
    /// measured. The last pass is the best guide; the speed test's live
    /// figure is close, since longer chunks make up for the beam search.
    /// </summary>
    public static double? EstimateSeconds(RecordingSession session, Plan plan)
    {
        var speed = WhisperRuntime.SpeedOf(plan.Model.Path, WhisperRuntime.PredictEngine(WhisperRuntime.InspectGpu()));
        return (speed?.FinalRtf ?? speed?.ShortRtf ?? speed?.FullRtf) * session.AudioDurationSeconds;
    }

    /// <summary>
    /// Model order: retranscribe.json, then Settings' final pass model, then
    /// the most accurate file in the Models folder if it beats the live one, then
    /// the model this meeting was transcribed with (the session's own options,
    /// not today's Settings). An English-only final model is not used for a
    /// meeting in another language.
    /// </summary>
    public static Plan PlanFor(RecordingSession session)
    {
        var settings = TranscriptionSettingsStore.Load();
        var o = LoadOverrides();
        var options = session.Options;
        var english = TranscriptionSettingsStore.UsesEnglishMode(options.EnglishMode, options.TranscriptionLanguage,
                                                                 options.EnglishModelPath);
        var language = english ? "en" : options.TranscriptionLanguage;
        var liveModel = WhisperRuntime.ResolveModel(english ? options.EnglishModelPath : options.WhisperModelPath, language);

        if (!string.IsNullOrWhiteSpace(o.Model))
            return new Plan(WhisperRuntime.ResolveModel(o.Model, language), language, true, null);

        if (!string.IsNullOrWhiteSpace(settings.FinalModelPath))
        {
            var final = WhisperRuntime.ResolveModel(settings.FinalModelPath, language);
            var englishOnly = ModelChoice.IsEnglishOnly(final.Name);
            if (englishOnly && !string.Equals(language, "en", StringComparison.OrdinalIgnoreCase))
                return new Plan(liveModel, language, false,
                    final.Name + " is English-only and this meeting is not English — using the meeting's own model.");
            if (!final.IsUsable)
                return new Plan(liveModel, language, false,
                    "The final pass model cannot be used (" + (final.Problem ?? "unknown") + ") — using the meeting's own model.");
            return new Plan(final, language, true, null);
        }

        var engine = WhisperRuntime.PredictEngine(WhisperRuntime.InspectGpu());
        if (ModelChoice.PickFinal(WhisperRuntime.FolderModels(), SpeedStore.Load(), engine, language, liveModel.Name)
                is { } better && WhisperRuntime.ResolveModel(better.Path, language) is { IsUsable: true } best)
            return new Plan(best, language, true, null, Automatic: true);

        return new Plan(liveModel, language, false, null);
    }

    /// <summary>The result of a run: an error sentence, or the summary line for the operator.</summary>
    public sealed record Result(string? Error, string? Summary);

    /// <summary>
    /// Run (or resume) the pass. Never throws; cancellation leaves a resumable journal.
    /// </summary>
    public static Result Run(RecordingSession session, Action<string> progress, CancellationToken cancel)
    {
        // It would take the same cores and be measured wrong.
        SpeedTester.Stop();

        try
        {
            if (WhisperRuntime.Probe() is { } runtimeProblem) return new Result(runtimeProblem, null);

            var settings = TranscriptionSettingsStore.Load();
            var o = LoadOverrides();
            var plan = PlanFor(session);
            var model = plan.Model;
            if (plan.Notice is not null) AppPaths.Note("Final pass: " + plan.Notice);
            if (!model.IsUsable) return new Result(model.Problem ?? "No speech model is available.", null);
            if (WhisperRuntime.NativeSafePath(model.Path) is not { } nativePath)
                return new Result("The speech model's path contains characters the engine cannot open.", null);

            var min = Math.Clamp(o.MinChunk ?? DefaultMinChunk, 2.5, 30);
            var max = Math.Clamp(o.MaxChunk ?? DefaultMaxChunk, min, 30);
            var language = plan.Language;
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

            using var factory = WhisperFactory.FromPath(nativePath, new WhisperFactoryOptions
            {
                UseGpu = true,
                UseFlashAttention = WhisperRuntime.PredictEngine(WhisperRuntime.InspectGpu()) == "CUDA",
            });
            // No real-time limit here, so beam search unless the operator
            // asked for speed — on the CPU too.
            var beam = o.Beam ?? !string.Equals((settings.Accuracy ?? "auto").Trim(), "fast",
                                                StringComparison.OrdinalIgnoreCase);
            int chunks = 0;
            double silentSkipped = 0;

            double chunkStart = 0, chunkLength = 0;
            var pending = new List<TranscriptSegment>();
            // On the CPU the encoder runs over the chunk instead of the full
            // 30 s window, which halves an hours-long wait. Where that costs
            // words, Accuracy "best" buys them back with the time.
            var best = string.Equals((settings.Accuracy ?? "auto").Trim(), "best", StringComparison.OrdinalIgnoreCase);
            var onCpu = string.Equals(WhisperRuntime.LoadedRuntimeLabel, "CPU", StringComparison.OrdinalIgnoreCase);
            var window = onCpu && (!best || CpuTuning.ShortWindowIsFree(language, model.Name))
                ? new EncoderWindow(always: true)
                : null;
            using var decoder = new ChunkDecoder(factory,
                new ChunkDecoder.Settings(language, prompt, beam, WhisperRuntime.Threads,
                                          NoContext: o.Context != true, Temperature: o.Temperature),
                data =>
                {
                    try
                    {
                        if (gate.Admit(data.Text, data.Start.TotalSeconds, data.End.TotalSeconds,
                                       data.NoSpeechProbability, data.Probability, chunkStart, chunkLength) is { } s)
                            pending.Add(s);
                    }
                    catch (Exception) { }
                },
                window, AppPaths.Note);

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

                    progress("Final pass · " + WhisperRuntime.ShortModelName(model.Name) + " · " +
                             Ui.Clock(chunkStart) + " of " + Ui.Clock(total));
                    pending.Clear();
                    if (ChunkPlanner.IsSilent(audio.AsSpan(start, length)))
                        silentSkipped += chunkLength;
                    else
                    {
                        decoder.Process(audio.AsSpan(start, length).ToArray());
                        chunks++;
                    }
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
                ["resumedFrom"] = resumeFrom, ["chunks"] = chunks, ["silentSkippedSeconds"] = silentSkipped,
                ["suppressed"] = gate.Suppressed, ["repeated"] = gate.Repeated, ["collapsed"] = gate.Collapsed,
                ["dictionaryFixes"] = gate.DictionaryFixes, ["separateModel"] = plan.SeparateModel,
                ["shortWindow"] = window?.IsShort == true, ["threads"] = WhisperRuntime.Threads,
            };
            // How far the two passes disagree. A jump from one meeting to the
            // next says something changed; the number itself is no error rate.
            if (session.Transcript.Count > 0)
            {
                var difference = WerScorer.Difference(
                    TranscriptStore.Replay(session.FinalTranscriptPath).Select(s => (s.StartSeconds, s.Text)),
                    session.Transcript.Select(s => (s.StartSeconds, s.Text)));
                run["liveDifference"] = difference;
                AppPaths.Note("Final pass: " + (difference * 100).ToString("0") + " % of the words differ from the live text.");
            }
            if (decoded >= 60 && WhisperRuntime.FileOf(model.Path) is { } measured)
            {
                SpeedStore.Update(p =>
                {
                    var entry = p.FindOrAdd(measured, WhisperRuntime.LoadedRuntimeLabel);
                    entry.FinalRtf = SpeedProfile.Blend(entry.FinalRtf, rtf);
                });
            }
            File.WriteAllText(Path.Combine(session.SessionFolder, "final-run.json"),
                JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true }));
            var summary = WhisperRuntime.ShortModelName(model.Name) + " / " + (language.Length > 0 ? language : "en") +
                          " / " + WhisperRuntime.LoadedRuntimeLabel + (beam ? " / beam 5" : " / greedy") +
                          " · " + chunks + " chunks" +
                          (chunks > 0 ? ", avg " + ((decoded - silentSkipped) / chunks).ToString("0.0") + " s" : "") +
                          (silentSkipped > 0 ? " · " + silentSkipped.ToString("0") + " s silent skipped" : "") +
                          " · " + gate.Suppressed + " filtered, " + gate.Repeated + " repeats" +
                          " · " + Ui.Clock(decoded) + " in " + Ui.Clock(elapsed) + " (RTF " + rtf.ToString("0.00") + ")";
            AppPaths.Note("Final pass: " + summary + (resumeFrom > 0 ? ", resumed from " + Ui.Clock(resumeFrom) : "") + ".");

            WriteTestScore(session, label, run, settings, language);
            return new Result(null, summary);
        }
        catch (OperationCanceledException)
        {
            return new Result("Final pass stopped — run it again to resume where it left off.", null);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Final pass failed: " + ex);
            return new Result("The final pass failed: " + ex.Message, null);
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
