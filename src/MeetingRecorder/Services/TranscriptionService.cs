using System.Text.RegularExpressions;
using MeetingRecorder.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;
using Whisper.net.SamplingStrategy;

namespace MeetingRecorder.Services;

/// <summary>
/// Live speech recognition, running beside the recorder rather than in front
/// of it. Full edition only.
///
/// The rule this whole class is shaped by is design guide section 11:
/// <b>recording never stops for any reason</b>. So the capture thread's only
/// job here is to copy samples into a queue and leave; every expensive or
/// fallible thing — resampling, whisper, the GPU — happens on a worker thread
/// that cannot reach the encoder. If that worker dies, throws, or falls
/// behind, the meeting still records and the operator is told in a sentence.
///
/// Timestamps line up with the marks because the recorder's own file time is
/// <b>carried with</b> every buffer rather than re-derived here. Each queued
/// block remembers where it sits in the recording, so a chunk's start is that
/// block's file time plus however far into it the chunk begins — the marks'
/// clock and this one are then literally the same clock.
///
/// This used to be <c>framesConsumed / sourceSampleRate</c>, which measured
/// the pipeline's own subscription rather than the recording: the tap is
/// attached only after the whisper model has loaded, so every segment came
/// out early by exactly that load time, for the whole meeting.
/// </summary>
public sealed class TranscriptionService : IDisposable
{
    /// <summary>Whisper's own input rate. Everything is resampled to this.</summary>
    private const int WhisperSampleRate = 16000;

    /// <summary>
    /// Below this there is not enough context for a decent decode; above it,
    /// the operator is watching a blank strip for too long. Six seconds is
    /// the compromise the live view is tuned around — on a GPU.
    /// </summary>
    private const double GpuMinChunkSeconds = 6.0;

    /// <summary>Whisper's window is 30 s; staying well under it keeps latency honest.</summary>
    private const double GpuMaxChunkSeconds = 18.0;

    /// <summary>
    /// The CPU's chunk lengths. whisper.cpp pads every chunk to its 30 s
    /// window before the encoder sees it, so the encoder — the expensive
    /// half on a CPU — costs the same for six seconds of speech as for
    /// twenty. Longer chunks therefore mean fewer encoder passes per minute
    /// of meeting, which is the difference between a CPU that keeps up and
    /// one that drops audio. The price is latency, which the CPU strip was
    /// already paying; a marked handover still cuts early, so attribution
    /// does not get coarser with it.
    /// </summary>
    private const double CpuMinChunkSeconds = 10.0;

    private const double CpuMaxChunkSeconds = 22.0;

    /// <summary>Set by <see cref="Begin"/> once the engine is known; the GPU values until then.</summary>
    private double _minChunkSeconds = GpuMinChunkSeconds;

    private double _maxChunkSeconds = GpuMaxChunkSeconds;

    /// <summary>
    /// A chunk whose loudest sample is under this (−60 dBFS) is a muted
    /// input or digital silence, not a quiet room — a room microphone's
    /// noise floor alone sits well above it. Decoding it would cost a full
    /// encoder pass and, worse, is exactly where whisper invents text: a
    /// silent window comes back as "Thank you for watching" or a repeated
    /// phrase from the prompt. It is skipped, and the skip is counted.
    /// </summary>
    private const float SilencePeak = 0.001f;

    /// <summary>
    /// A segment whose window whisper itself rated this likely to hold no
    /// speech, and whose words it was this unsure of, is a hallucination far
    /// more often than a quiet remark. Both thresholds have to agree before a
    /// segment is dropped: confident words in a window rated as silence are
    /// usually real — a short interjection after a pause.
    /// </summary>
    private const double NoSpeechProbabilityFloor = 0.75;

    private const double HallucinationProbabilityCeiling = 0.5;

    /// <summary>
    /// The non-speech annotations whisper emits for silence and noise —
    /// <c>[BLANK_AUDIO]</c>, <c>(music)</c>, <c>(웃음)</c>, <c>♪</c> and the
    /// like. A line that is nothing but these carries no words for the
    /// Markdown and is dropped; one with words around them is kept whole,
    /// annotation included, because stripping it would be editing speech.
    /// </summary>
    private static readonly Regex NonSpeechOnly = new(
        @"^(\s*(\[[^\]]*\]|\([^\)]*\)|（[^）]*）|\*[^\*]*\*|♪+|[\.\-–—…·,!?]+))*\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// A line identical to the one before it, starting within this many
    /// seconds of it, is whisper stuck in a loop rather than somebody
    /// repeating themselves. The loop is a known failure of the decoder —
    /// worse on the turbo models and on short chunks — and what it looks like
    /// to the operator is one sentence stamped out again every second or two.
    /// </summary>
    private const double RepeatWindowSeconds = 8.0;

    /// <summary>
    /// Letters in a line (punctuation and case aside) from which an immediate
    /// repeat is dropped outright. Below it the line is an interjection —
    /// "Yeah.", "Okay." — which people really do say twice, so one repeat is
    /// let through and only the third in a row is treated as a loop.
    /// </summary>
    private const int SubstantialRepeatLength = 12;

    /// <summary>
    /// The shortest chunk a marked handover is allowed to produce. Below this
    /// the decode degrades enough to lose the words the cut was made to place
    /// correctly, so a handover this close to the last one is left to fall
    /// inside the chunk and be resolved by overlap as before.
    /// </summary>
    private const double MinBoundaryChunkSeconds = 2.5;

    /// <summary>
    /// How far behind the transcriber may fall before it starts dropping
    /// audio. Two minutes at 44.1 kHz mono float is about 21 MB — cheap
    /// enough to absorb a slow patch, small enough that it cannot grow into
    /// the recording's memory.
    /// </summary>
    private const double MaxBacklogSeconds = 120.0;

    private readonly SessionOptions _options;
    private readonly object _lock = new();

    /// <summary>
    /// Captured audio waiting to be recognised, each block tagged with the
    /// file time of its first sample. The tag is what keeps this pipeline on
    /// the recorder's clock instead of its own.
    /// </summary>
    private readonly Queue<PendingAudio> _pending = new();

    private readonly ManualResetEventSlim _work = new(false);

    private Thread? _worker;
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;

    /// <summary>Resolved by <see cref="Prepare"/>, loaded by <see cref="Begin"/>.</summary>
    private WhisperRuntime.ModelResult? _model;

    private int _sourceSampleRate = AudioCaptureService.SampleRate;
    private int _pendingSamples;
    private int _headOffset;

    /// <summary>
    /// Speaker-change instants the operator has marked, in file time and in
    /// order, not yet passed by the chunker. See <see cref="NoteSpeakerChange"/>.
    /// </summary>
    private readonly List<double> _boundaries = new();

    /// <summary>
    /// Where the audio consumed so far ends, in file time. Only consulted
    /// when the queue is empty — with blocks in it, the head's own tag is the
    /// better answer.
    /// </summary>
    private double _lastChunkEndSeconds;

    /// <summary>Where the chunk being decoded starts, so the segment callback can offset into it.</summary>
    private double _chunkStartSeconds;

    /// <summary>How much audio the chunk being decoded really holds; whisper pads the rest of its window.</summary>
    private double _chunkDurationSeconds;

    /// <summary>The last line let through, reduced to its letters, for the repeat guard. Worker thread only.</summary>
    private string _lastLineKey = "";

    private double _lastLineEndSeconds;
    private int _repeatRun;

    /// <summary>The operator's corrections for this meeting's language, compiled once in <see cref="Begin"/>.</summary>
    private TranscriptDictionary.Rules? _corrections;
    private volatile bool _stopping;
    private volatile bool _faulted;

    /// <summary>
    /// True between <see cref="Prepare"/> and <see cref="StopAndFlush"/>:
    /// audio is welcome even before the worker exists, because the model load
    /// sits between those two moments.
    /// </summary>
    private volatile bool _accepting;

    public TranscriptionService(SessionOptions options) => _options = options;

    /// <summary>A recognised span, on the recording's own timebase. Raised on the worker thread.</summary>
    public event Action<TranscriptSegment>? SegmentRecognised;

    /// <summary>A line for the transcript strip's header. Raised on the worker thread.</summary>
    public event Action<string>? StatusChanged;

    /// <summary>Model name, language and runtime, verbatim for the Markdown.</summary>
    public string Description { get; private set; } = "";

    /// <summary>
    /// Set when recognition started but not on the engine this machine could
    /// have used — in practice an NVIDIA machine that fell back to the CPU
    /// because the CUDA libraries are not installed. Not a failure: the
    /// meeting transcribes either way, it just runs about five times slower,
    /// and the operator is owed the reason rather than being left to wonder
    /// why the live text is a long way behind the room.
    /// </summary>
    public string? RuntimeWarning { get; private set; }

    /// <summary>Seconds of audio dropped because recognition could not keep up. Never hidden.</summary>
    public double DroppedSeconds { get; private set; }

    /// <summary>Seconds of chunks not decoded because they held no signal at all — a muted input, not a quiet room.</summary>
    public double SkippedSilentSeconds { get; private set; }

    /// <summary>Recognised lines withheld as non-speech annotations or likely hallucinations.</summary>
    public int SuppressedSegments { get; private set; }

    /// <summary>Recognised lines withheld because they repeated the line before them. See <see cref="RepeatWindowSeconds"/>.</summary>
    public int RepeatedSegments { get; private set; }

    /// <summary>Places a dictionary correction rewrote recognised text. Proof on the strip that the rules are firing.</summary>
    public int DictionaryFixes { get; private set; }

    /// <summary>True once the worker is running and accepting audio.</summary>
    public bool IsRunning => _worker is not null && !_faulted;

    /// <summary>Seconds of captured audio not yet recognised.</summary>
    public double BacklogSeconds
    {
        get
        {
            lock (_lock) return _pendingSamples / (double)_sourceSampleRate;
        }
    }

    /// <summary>
    /// The cheap half of starting: check the runtime and the model file, and
    /// learn the rate the audio will arrive at. Returns null when it is safe
    /// to attach the PCM tap, or a sentence to show the operator.
    ///
    /// Split from <see cref="Begin"/> so the caller can attach the tap
    /// <em>before</em> the model is loaded. Loading takes seconds — a large
    /// model plus a first CUDA context — and everything said in the room
    /// during those seconds used to be thrown away, because there was nothing
    /// listening yet. Now it queues, and the worker catches up on it;
    /// <see cref="MaxBacklogSeconds"/> bounds what that can cost.
    /// </summary>
    public string? Prepare(WaveFormat sourceFormat)
    {
        try
        {
            if (WhisperRuntime.Probe() is { } runtimeProblem) return Fault(runtimeProblem);

            var model = WhisperRuntime.ResolveModel(_options.WhisperModelPath);
            if (!model.IsUsable) return Fault(model.Problem ?? "No speech model is available.");
            _model = model;

            // Set before any audio can arrive: Push uses it to decide whether
            // a buffer needs re-stretching, and a wrong rate here would
            // corrupt the very first blocks.
            _sourceSampleRate = Math.Max(8000, sourceFormat.SampleRate);
            _accepting = true;
            return null;
        }
        catch (Exception ex)
        {
            return Fault("Speech recognition could not start: " + ex.Message);
        }
    }

    /// <summary>
    /// The expensive half: load the model, build the processor and start the
    /// worker. Returns null on success or a sentence to show the operator; it
    /// never throws, because the caller is on the path that starts a
    /// recording.
    ///
    /// Call <see cref="Prepare"/> first.
    /// </summary>
    public string? Begin()
    {
        try
        {
            if (!_accepting || _model is not { } model) return Fault("Speech recognition was not prepared.");

            if (WhisperRuntime.NativeSafePath(model.Path) is not { } nativePath)
            {
                return Fault("The speech engine cannot open a model whose path contains non-English " +
                             "characters on this PC. Move " + model.Name + " to a folder such as " +
                             @"C:\VoxMark\Models and choose it again in Settings.");
            }

            var tuning = TranscriptionSettingsStore.Load();
            var forecast = WhisperRuntime.InspectGpu();

            // Building the factory is what actually loads the native library,
            // so the runtime label is only meaningful after this line.
            //
            // Flash attention is a free 10–30 % on CUDA with identical output.
            // It is switched on only when CUDA is what is about to load: the
            // Vulkan engine in this build may hand the fused attention op back
            // to the CPU, which would make the GPU path slower than no flash
            // attention at all, and on the CPU the gain is too small to be
            // worth a second code path. Predicted from what is on disk — the
            // option has to be decided before the load that would confirm it.
            _factory = WhisperFactory.FromPath(nativePath, new WhisperFactoryOptions
            {
                UseGpu = true,
                UseFlashAttention = WhisperRuntime.PredictEngine(forecast) == "CUDA",
            });

            var onGpu = !string.Equals(WhisperRuntime.LoadedRuntimeLabel, "CPU", StringComparison.OrdinalIgnoreCase);
            _minChunkSeconds = onGpu ? GpuMinChunkSeconds : CpuMinChunkSeconds;
            _maxChunkSeconds = onGpu ? GpuMaxChunkSeconds : CpuMaxChunkSeconds;

            var builder = _factory.CreateBuilder()
                // Leave one core for the recorder and the UI; whisper will
                // happily saturate everything otherwise.
                .WithThreads(Math.Max(1, Environment.ProcessorCount - 2))
                // The pool hands back rented strings that must be returned,
                // and these strings outlive the callback — they go into the
                // journal and the UI.
                .WithoutStringPool()
                // Per-token probabilities, so a segment carries whisper's own
                // confidence into the journal and the hallucination filter
                // has something to read. Cheap: a softmax the decoder has
                // already computed.
                .WithProbabilities()
                // Each chunk is decoded on its own, without the text of the
                // one before it as context. Carrying context is what lets a
                // repeated or invented sentence feed itself into the next
                // chunk and the one after; the vocabulary prompt below is
                // still applied to every chunk, so what is given up is only
                // the previous chunk's wording, which a chunk cut at a pause
                // or a handover seldom needs.
                .WithNoContext()
                .WithSegmentEventHandler(OnSegment);

            builder = string.Equals(_options.TranscriptionLanguage, "auto", StringComparison.OrdinalIgnoreCase)
                ? builder.WithLanguageDetection()
                : builder.WithLanguage(string.IsNullOrWhiteSpace(_options.TranscriptionLanguage)
                    ? "en"
                    : _options.TranscriptionLanguage);

            // The vocabulary becomes whisper's initial prompt: text the
            // decoder is told it has "already heard", which biases every
            // chunk towards those spellings. It is the one lever that fixes a
            // name or an abbreviation the model keeps mangling without a
            // different model, and it costs nothing per chunk.
            //
            // Which list depends on the meeting's language; and the right-hand
            // side of every correction joins it, so a rule in Settings both
            // nudges the decoder towards the right word and rewrites the
            // wrong one if it comes out anyway.
            var language = _options.TranscriptionLanguage;
            var corrections = TranscriptDictionary.Parse(TranscriptDictionary.CorrectionsFor(tuning, language));
            _corrections = TranscriptDictionary.Compile(corrections);

            var prompt = BuildPrompt(TranscriptDictionary.VocabularyFor(tuning, language) + "\n" +
                                     string.Join("\n", corrections.Select(c => c.Correct)));
            if (prompt.Length > 0) builder = builder.WithPrompt(prompt);

            // Beam search finds the better transcript — OpenAI's own default
            // is a beam of five — at about twice the decode cost. Auto spends
            // that on a GPU, where the decode is a fraction of the chunk's
            // length anyway, and saves it on a CPU that is already behind.
            var beam = (tuning.Accuracy ?? "auto").Trim().ToLowerInvariant() switch
            {
                "best" => true,
                "fast" => false,
                _ => onGpu,
            };
            // The strategy builders come back typed as the interface in
            // 1.8.1; the beam size lives on the concrete class.
            builder = beam
                ? ((BeamSearchSamplingStrategyBuilder)builder.WithBeamSearchSamplingStrategy()).WithBeamSize(5).ParentBuilder
                : builder.WithGreedySamplingStrategy().ParentBuilder;

            _processor = builder.Build();

            Description = WhisperRuntime.ShortModelName(model.Name) + " / " +
                          (_options.TranscriptionLanguage.Length > 0 ? _options.TranscriptionLanguage : "en") + " / " +
                          WhisperRuntime.LoadedRuntimeLabel +
                          (beam ? " / beam 5" : "") +
                          (prompt.Length > 0 ? " / vocabulary" : "") +
                          (_corrections.Count > 0 ? " / " + _corrections.Count + " corrections" : "");

            // The factory is built, so the loader has run and the answer is
            // real rather than predicted — the one moment this can be known
            // for certain.
            DiagnoseRuntime();

            _worker = new Thread(Run)
            {
                IsBackground = true,
                Name = "VoxMark transcription",
                // Below normal on purpose: the encoder and the UI must win
                // every contest for the CPU with this thread.
                Priority = ThreadPriority.BelowNormal,
            };
            _worker.Start();

            StatusChanged?.Invoke(model.Warning ?? "Listening");
            return null;
        }
        catch (Exception ex)
        {
            return Fault("Speech recognition could not start: " + ex.Message);
        }
    }

    /// <summary>
    /// Record which engine actually loaded, and say so when it is the slow
    /// one on a machine that could have done better. Whisper.net falls back
    /// from CUDA to the CPU silently, and that fallback costs roughly a
    /// five-fold slowdown — the difference between a transcript a few seconds
    /// behind the room and one twenty seconds behind it.
    /// </summary>
    private void DiagnoseRuntime()
    {
        try
        {
            var gpu = WhisperRuntime.InspectGpu();
            AppPaths.Note("Speech recognition loaded the " + WhisperRuntime.LoadedRuntimeLabel +
                          " engine from " + (WhisperRuntime.RuntimeRoot ?? "an unknown location") + ".\n" +
                          "NVIDIA driver: " + (gpu.HasNvidiaDriver ? "yes" : "no") +
                          " · CUDA engine in this build: " + (gpu.HasCudaBackend ? "yes" : "no") +
                          " · CUDA libraries: " + (gpu.Missing.Count == 0
                              ? "found in " + (gpu.LibrariesFoundIn ?? "the search path")
                              : "missing " + string.Join(", ", gpu.Missing)) +
                          " · Vulkan engine: " + (gpu.HasVulkanBackend ? "yes" : "no") +
                          " · Vulkan loader: " + (gpu.HasVulkanLoader ? "yes" : "no") +
                          " · engine setting: " + WhisperRuntime.EnginePreference + "\n" +
                          "Decode: " + Description + " · chunks " + _minChunkSeconds.ToString("0") + "–" +
                          _maxChunkSeconds.ToString("0") + " s");

            if (!string.Equals(WhisperRuntime.LoadedRuntimeLabel, "CPU", StringComparison.OrdinalIgnoreCase)) return;

            RuntimeWarning = WhisperRuntime.GpuAdvice(gpu);
        }
        catch (Exception)
        {
            // Diagnostics never get to affect whether recognition runs.
        }
    }

    private string Fault(string message)
    {
        _faulted = true;

        // Push checks _faulted before anything else, so nothing more arrives
        // — but whatever queued during the model load is now audio nobody
        // will ever decode, and it is holding megabytes.
        lock (_lock)
        {
            _pending.Clear();
            _pendingSamples = 0;
            _headOffset = 0;
            _boundaries.Clear();
        }

        StatusChanged?.Invoke(message);
        return message;
    }

    /// <summary>
    /// Hand over one capture buffer, with the file time its first sample sits
    /// at. Called on NAudio's capture thread, so this does the least work that
    /// is possible: downmix to mono and copy. No resampling, no allocation
    /// beyond the one array, no lock held across anything that could block.
    ///
    /// <paramref name="fileTimeSeconds"/> is not a convenience — it is the
    /// only thing keeping this pipeline's timestamps on the recording's
    /// timeline rather than on its own.
    /// </summary>
    public void Push(byte[] buffer, int bytesRecorded, WaveFormat format, double fileTimeSeconds)
    {
        // Deliberately not "_worker is null": audio arriving while the model
        // is still loading is queued, not discarded. That window is seconds
        // long and is usually the start of the meeting.
        if (_stopping || _faulted || !_accepting) return;

        try
        {
            var mono = ToMono(buffer, bytesRecorded, format);
            if (mono.Length == 0) return;

            // A replacement input device after an unplug can deliver a
            // different sample rate. The block is re-stretched to the rate
            // this pipeline started at so one sample count means one thing
            // throughout; its file time is the recorder's and needs no
            // adjustment at all.
            if (format.SampleRate != _sourceSampleRate) mono = Restretch(mono, format.SampleRate);

            lock (_lock)
            {
                // Falling behind is a real possibility on a CPU-only machine
                // with a large model. Dropping the oldest audio keeps the
                // live view current — which is what it is for — and the
                // dropped total is reported rather than swallowed. Nothing
                // has to be added up to keep the clock right: the block that
                // becomes the new head carries its own time.
                var limit = (int)(MaxBacklogSeconds * _sourceSampleRate);
                while (_pendingSamples + mono.Length > limit && _pending.Count > 0)
                {
                    var head = _pending.Dequeue();
                    var dropped = head.Samples.Length - _headOffset;
                    _pendingSamples -= dropped;
                    _headOffset = 0;
                    DroppedSeconds += dropped / (double)_sourceSampleRate;
                }

                _pending.Enqueue(new PendingAudio(mono, fileTimeSeconds));
                _pendingSamples += mono.Length;
            }

            _work.Set();
        }
        catch (Exception)
        {
            // Whatever went wrong here, it does not get to reach the encoder.
        }
    }

    /// <summary>
    /// Linearly resample a mono buffer from <paramref name="sourceRate"/> to
    /// the rate this pipeline was started at. Only ever reached after the
    /// input device changed mid-meeting.
    /// </summary>
    private float[] Restretch(float[] mono, int sourceRate)
    {
        if (sourceRate <= 0 || mono.Length == 0) return mono;

        var ratio = _sourceSampleRate / (double)sourceRate;
        var length = (int)(mono.Length * ratio);
        if (length <= 0) return Array.Empty<float>();

        var stretched = new float[length];
        for (var i = 0; i < length; i++)
        {
            var at = i / ratio;
            var low = (int)at;
            var high = Math.Min(mono.Length - 1, low + 1);
            var fraction = (float)(at - low);
            stretched[i] = mono[low] + (mono[high] - mono[low]) * fraction;
        }

        return stretched;
    }

    /// <summary>
    /// Average the channels into mono float. Handles the two formats a
    /// Windows input device actually produces — 16-bit PCM and 32-bit float.
    /// </summary>
    private static float[] ToMono(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        var channels = Math.Max(1, format.Channels);
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        var bytesPerSample = isFloat ? 4 : Math.Max(1, format.BitsPerSample / 8);
        if (!isFloat && bytesPerSample != 2) return Array.Empty<float>();

        var frames = bytesRecorded / (bytesPerSample * channels);
        if (frames <= 0) return Array.Empty<float>();

        var mono = new float[frames];
        var floats = isFloat ? new WaveBuffer(buffer).FloatBuffer : null;

        for (var frame = 0; frame < frames; frame++)
        {
            double sum = 0;
            for (var channel = 0; channel < channels; channel++)
            {
                var index = frame * channels + channel;
                if (isFloat)
                {
                    sum += floats![index];
                }
                else
                {
                    var offset = index * 2;
                    sum += (short)(buffer[offset] | (buffer[offset + 1] << 8)) / 32768.0;
                }
            }
            mono[frame] = (float)(sum / channels);
        }

        return mono;
    }

    // ---------------------------------------------------------------- worker

    private void Run()
    {
        try
        {
            while (true)
            {
                var chunk = ChooseChunk(out var chunkStartSeconds);
                if (chunk is null)
                {
                    // Nothing left and nothing coming: the flush is done.
                    if (_stopping) break;
                    _work.Reset();
                    _work.Wait(250);
                    continue;
                }

                Transcribe(chunk, chunkStartSeconds);
            }
        }
        catch (Exception ex)
        {
            Fault("Speech recognition stopped: " + ex.Message + " — the recording is unaffected.");
        }
    }

    /// <summary>
    /// Tell the chunker that the operator marked a speaker change at this
    /// point in the recording.
    ///
    /// Whisper decides its own segment boundaries from the audio, and they do
    /// not know where a turn ended — so a chunk holding the tail of one
    /// speaker and the opening of the next can come back as a single segment,
    /// which attribution then has to give away whole. The app knows exactly
    /// where the handover was, and a chunk that <em>ends</em> there cannot
    /// produce a segment straddling it. That costs a shorter chunk around
    /// fast exchanges and buys attribution that matches what the operator
    /// actually marked, which is the entire point of the feature.
    ///
    /// Called from the UI thread on every mark; cheap and non-blocking.
    /// </summary>
    public void NoteSpeakerChange(double fileTimeSeconds)
    {
        if (_stopping || _faulted || !_accepting) return;

        lock (_lock)
        {
            // Ordered, and de-duplicated against the common case of two marks
            // landing on the same instant (one turn closing as another opens).
            if (_boundaries.Count > 0 && Math.Abs(_boundaries[^1] - fileTimeSeconds) < 0.05) return;
            _boundaries.Add(fileTimeSeconds);
            _boundaries.Sort();
        }

        _work.Set();
    }

    /// <summary>
    /// Pull the next chunk out of the pending queue, or null when there is
    /// not enough audio yet. While stopping, whatever is left counts as
    /// enough — a final half-sentence is better than losing it.
    /// </summary>
    private float[]? ChooseChunk(out double chunkStartSeconds)
    {
        // The copy and the cut search both run under the lock — a couple of
        // milliseconds every several seconds, against NAudio's 100 ms
        // buffers. Releasing between them would let a backlog drop shift the
        // queue underneath the offsets, which is a correctness problem, and
        // this is not a latency one.
        lock (_lock)
        {
            chunkStartSeconds = PendingStartSeconds();
            if (_pendingSamples == 0) return null;

            var minimum = (int)(_minChunkSeconds * _sourceSampleRate);

            // A marked handover is a better place to end a chunk than any
            // amount of extra audio, so it also decides when there is
            // "enough": waiting out the full six seconds would sail straight
            // past a boundary sitting three seconds in.
            var boundary = NextBoundary(chunkStartSeconds);
            if (!_stopping && boundary is null && _pendingSamples < minimum) return null;

            var window = Math.Min(_pendingSamples, (int)(_maxChunkSeconds * _sourceSampleRate));
            var chunk = new float[window];
            CopyPending(chunk, window);

            int take;
            if (_stopping && _pendingSamples <= window)
            {
                take = window;
            }
            else if (boundary is { } at && at <= window)
            {
                take = at;
                _boundaries.RemoveAt(0);
            }
            else
            {
                // No handover in reach: cut in a pause rather than mid-word.
                // A chunk boundary through a word costs both halves.
                take = QuietestCut(chunk, minimum);
            }

            if (take <= 0) return null;
            if (take < window) Array.Resize(ref chunk, take);
            DiscardPending(take);
            return chunk;
        }
    }

    /// <summary>
    /// Where the audio at the head of the queue sits in the recording. This
    /// is the recorder's own file time, carried in with the buffer, plus
    /// however far into that block the queue has already been consumed.
    /// </summary>
    private double PendingStartSeconds()
    {
        if (_pending.Count == 0) return _lastChunkEndSeconds;
        var head = _pending.Peek();
        return head.FileTimeSeconds + _headOffset / (double)_sourceSampleRate;
    }

    /// <summary>
    /// The first marked handover that falls inside the pending audio, as a
    /// sample count from the chunk's start — or null when none is in reach.
    /// Boundaries already behind the head are dropped: a mark made while the
    /// backlog was being trimmed has nothing left to cut.
    ///
    /// A boundary closer to the head than <see cref="MinBoundaryChunkSeconds"/>
    /// is dropped rather than obeyed — a chunk of a few hundred milliseconds
    /// decodes badly enough to lose the very words the cut was made to place
    /// correctly, and it can never come back into range. A usable one is left
    /// in the list: only an actual cut consumes it.
    /// </summary>
    private int? NextBoundary(double chunkStartSeconds)
    {
        while (_boundaries.Count > 0 && _boundaries[0] < chunkStartSeconds + MinBoundaryChunkSeconds)
        {
            _boundaries.RemoveAt(0);
        }

        if (_boundaries.Count == 0) return null;

        var offset = (int)((_boundaries[0] - chunkStartSeconds) * _sourceSampleRate);
        if (offset > _pendingSamples || offset > (int)(_maxChunkSeconds * _sourceSampleRate)) return null;

        return offset;
    }

    /// <summary>Copy the first <paramref name="count"/> pending samples without consuming them.</summary>
    private void CopyPending(float[] destination, int count)
    {
        var written = 0;
        var offset = _headOffset;

        foreach (var block in _pending)
        {
            if (written >= count) break;
            var available = block.Samples.Length - offset;
            var take = Math.Min(available, count - written);
            Array.Copy(block.Samples, offset, destination, written, take);
            written += take;
            offset = 0;
        }
    }

    private void DiscardPending(int count)
    {
        var startedAt = PendingStartSeconds();
        var remaining = count;
        while (remaining > 0 && _pending.Count > 0)
        {
            var head = _pending.Peek();
            var available = head.Samples.Length - _headOffset;
            if (available > remaining)
            {
                _headOffset += remaining;
                remaining = 0;
            }
            else
            {
                _pending.Dequeue();
                _headOffset = 0;
                remaining -= available;
            }
        }

        var consumed = count - remaining;
        _pendingSamples -= consumed;

        // Remembered so an empty queue still knows where the recording had
        // reached. With blocks left, the new head's own tag is the better
        // answer — it survives a backlog drop, which arithmetic would not.
        _lastChunkEndSeconds = _pending.Count > 0
            ? PendingStartSeconds()
            : startedAt + consumed / (double)_sourceSampleRate;
    }

    /// <summary>
    /// The end of the quietest 200 ms window in the last 40 % of the chunk —
    /// the most likely pause, and therefore the least damaging place to cut.
    /// Falls back to the whole chunk when nothing is quieter than anything
    /// else, which is what continuous speech looks like.
    /// </summary>
    private int QuietestCut(float[] chunk, int minimum)
    {
        var probe = Math.Max(1, (int)(0.2 * _sourceSampleRate));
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

    private void Transcribe(float[] chunk, double chunkStartSeconds)
    {
        if (_processor is null) return;

        if (IsSilent(chunk))
        {
            SkippedSilentSeconds += chunk.Length / (double)_sourceSampleRate;
            return;
        }

        _chunkStartSeconds = chunkStartSeconds;
        _chunkDurationSeconds = chunk.Length / (double)_sourceSampleRate;
        try
        {
            _processor.Process(Resample(chunk));
        }
        catch (Exception ex)
        {
            // One bad chunk is not a reason to give up on the rest of the
            // meeting; say so once and carry on with the next.
            StatusChanged?.Invoke("A chunk could not be recognised (" + ex.Message + ") — still listening");
        }
    }

    /// <summary>Is there nothing in this chunk at all? See <see cref="SilencePeak"/>.</summary>
    private static bool IsSilent(float[] chunk)
    {
        var peak = 0f;
        foreach (var sample in chunk)
        {
            var magnitude = Math.Abs(sample);
            if (magnitude > peak) peak = magnitude;
            if (peak >= SilencePeak) return false;
        }
        return true;
    }

    /// <summary>
    /// The operator's vocabulary as one prompt line. Terms may be separated
    /// by newlines, commas or semicolons; they come out comma-joined, which
    /// is the shape whisper's prompt handles best. Capped well inside the
    /// decoder's prompt budget (half its 448-token context): whisper keeps
    /// the <em>tail</em> of an over-long prompt, so the cap keeps the first
    /// terms — the ones the operator typed first — in play rather than the
    /// last.
    /// </summary>
    internal static string BuildPrompt(string? vocabulary)
    {
        if (string.IsNullOrWhiteSpace(vocabulary)) return "";

        var terms = vocabulary
            .Split(new[] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (terms.Count == 0) return "";

        const int maxChars = 600;
        var prompt = new System.Text.StringBuilder();
        foreach (var term in terms)
        {
            if (prompt.Length + term.Length + 2 > maxChars) break;
            if (prompt.Length > 0) prompt.Append(", ");
            prompt.Append(term);
        }
        return prompt.ToString();
    }

    /// <summary>
    /// Resample one chunk to whisper's 16 kHz. Per-chunk rather than as one
    /// continuous stream: it costs a few milliseconds of filter warm-up at
    /// each boundary, which no decoder can perceive, and buys timestamps that
    /// are exactly the recorder's own — which is the property the mark
    /// mapping depends on.
    /// </summary>
    private float[] Resample(float[] chunk)
    {
        if (_sourceSampleRate == WhisperSampleRate) return chunk;

        var source = new ArraySampleProvider(chunk, _sourceSampleRate);
        var resampler = new WdlResamplingSampleProvider(source, WhisperSampleRate);

        var estimate = (int)(chunk.Length * (WhisperSampleRate / (double)_sourceSampleRate)) + 256;
        var output = new float[estimate];
        var total = 0;

        while (total < output.Length)
        {
            var read = resampler.Read(output, total, output.Length - total);
            if (read == 0) break;
            total += read;
        }

        if (total != output.Length) Array.Resize(ref output, total);
        return output;
    }

    /// <summary>
    /// Runs inside whisper.cpp's native callback, where an exception is not
    /// catchable further up — it kills the process with no log. So nothing
    /// leaves here.
    /// </summary>
    private void OnSegment(SegmentData data)
    {
        try
        {
            HandleSegment(data);
        }
        catch (Exception ex)
        {
            try { AppPaths.Trace("Transcript segment dropped: " + ex.GetType().Name + ": " + ex.Message); }
            catch (Exception) { }
        }
    }

    private void HandleSegment(SegmentData data)
    {
        var text = data.Text is { } raw ? raw.Trim() : "";
        if (text.Length == 0) return;

        var start = data.Start.TotalSeconds;
        var end = data.End.TotalSeconds;

        // Three kinds of line the recogniser produces that nobody said. The
        // annotation-only line is certain; the low-confidence line in a
        // window whisper itself rated as probably silent is the shape its
        // hallucinations take; and a line that starts after the chunk's audio
        // has ended was decoded from the silence whisper pads its 30 s window
        // with — there is no sound there for it to be a transcript of.
        // None is hidden: the count is on the strip, like dropped audio is.
        if (NonSpeechOnly.IsMatch(text) ||
            start >= _chunkDurationSeconds ||
            (data.NoSpeechProbability >= NoSpeechProbabilityFloor &&
             data.Probability < HallucinationProbabilityCeiling))
        {
            SuppressedSegments++;
            return;
        }

        end = Math.Min(end, _chunkDurationSeconds);

        var startSeconds = _chunkStartSeconds + start;
        var endSeconds = _chunkStartSeconds + end;

        // The decoder's loop: the same sentence again, a second or two on.
        var key = LineKey(text);
        if (key.Length > 0 && key == _lastLineKey && startSeconds - _lastLineEndSeconds < RepeatWindowSeconds)
        {
            _repeatRun++;
            _lastLineEndSeconds = Math.Max(_lastLineEndSeconds, endSeconds);
            if (key.Length >= SubstantialRepeatLength || _repeatRun >= 2)
            {
                RepeatedSegments++;
                return;
            }
        }
        else
        {
            _lastLineKey = key;
            _lastLineEndSeconds = endSeconds;
            _repeatRun = 0;
        }

        // The operator's corrections, last: the rules are written against
        // what whisper produces, and the journal and the strip should both
        // show the corrected line.
        text = TranscriptDictionary.Apply(text, _corrections, out var fixes);
        DictionaryFixes += fixes;

        SegmentRecognised?.Invoke(new TranscriptSegment
        {
            StartSeconds = startSeconds,
            EndSeconds = endSeconds,
            Text = text,
            Probability = data.Probability,
        });
    }

    /// <summary>A line reduced to lower-case letters and digits, so punctuation and capitals do not hide a repeat.</summary>
    private static string LineKey(string text)
    {
        var key = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) key.Append(char.ToLowerInvariant(c));
        }
        return key.ToString();
    }

    /// <summary>
    /// Stop accepting audio and give the worker a bounded window to finish
    /// what is queued. Bounded because this runs on the Stop path, and the
    /// operator pressing Stop must never be left waiting on the GPU.
    /// </summary>
    public void StopAndFlush(TimeSpan timeout)
    {
        if (_worker is null) return;

        _stopping = true;
        _work.Set();

        try
        {
            if (!_worker.Join(timeout))
            {
                StatusChanged?.Invoke("Stopped with " + BacklogSeconds.ToString("0") +
                                      " s still unrecognised — the audio is complete in the MP3");
            }
        }
        catch (Exception)
        {
            // Nothing useful to do; the session is already being finalised.
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _work.Set();

        // Only free the native context once the worker is genuinely out of
        // it. Disposing a WhisperProcessor while a decode is still inside is
        // an access violation, not a catchable exception, and it would take
        // the process — and therefore the finalise pass — down with it. A
        // worker that outlived its flush window keeps its objects instead and
        // dies with the process; a leaked native handle at exit costs
        // nothing.
        if (_worker is not null && _worker.IsAlive) return;

        try { _processor?.Dispose(); } catch (Exception) { }
        try { _factory?.Dispose(); } catch (Exception) { }
        _processor = null;
        _factory = null;

        // _work is deliberately not disposed: it never allocates a kernel
        // handle for the Wait/Set/Reset use here, and disposing it could
        // throw inside a worker that is still waiting on it.
    }

    /// <summary>
    /// One capture buffer waiting to be recognised, and where it sits in the
    /// recording. The time is the recorder's own, carried rather than
    /// recomputed — see the class summary.
    /// </summary>
    private readonly record struct PendingAudio(float[] Samples, double FileTimeSeconds);

    /// <summary>
    /// The float array as an <see cref="ISampleProvider"/>, which is what the
    /// resampler pulls from. NAudio has no built-in one over a plain array.
    /// </summary>
    private sealed class ArraySampleProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public ArraySampleProvider(float[] samples, int sampleRate)
        {
            _samples = samples;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var take = Math.Min(count, _samples.Length - _position);
            if (take <= 0) return 0;
            Array.Copy(_samples, _position, buffer, offset, take);
            _position += take;
            return take;
        }
    }
}
