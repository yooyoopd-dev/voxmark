using System.Diagnostics;
using Whisper.net;
using Whisper.net.SamplingStrategy;

namespace MeetingRecorder.Services;

/// <summary>
/// Decodes one chunk at a time with the settings every pass shares. The live
/// pipeline, the final pass and tests/accuracy all go through here, so what
/// CI scores is what the app runs. Full edition only.
/// </summary>
internal sealed class ChunkDecoder : IDisposable
{
    /// <summary>What the decoder is told, the same for every chunk of a pass.</summary>
    internal sealed record Settings(string? Language, string Prompt, bool Beam, int Threads,
                                    bool NoContext = true, float? Temperature = null);

    private readonly WhisperFactory _factory;
    private readonly Settings _settings;
    private readonly Action<SegmentData> _onSegment;
    private readonly EncoderWindow? _window;
    private readonly Action<string>? _log;
    private readonly WhisperProcessor _full;
    private int _emitted;

    /// <param name="window">Null on a GPU, where the encoder is cheap and always runs over the full window.</param>
    /// <param name="onSegment">Called inside whisper.cpp's native callback: it must not throw.</param>
    internal ChunkDecoder(WhisperFactory factory, Settings settings, Action<SegmentData> onSegment,
                          EncoderWindow? window, Action<string>? log = null)
    {
        _factory = factory;
        _settings = settings;
        _onSegment = onSegment;
        _window = window;
        _log = log;
        _full = Build(CpuTuning.FullAudioContext);
    }

    /// <summary>Decode 16 kHz mono samples. Segments arrive through the callback before this returns.</summary>
    internal void Process(float[] samples)
    {
        var seconds = samples.Length / 16000.0;

        if (_window is { IsShort: true } && CpuTuning.AudioContext(seconds) is var context &&
            context < CpuTuning.FullAudioContext)
        {
            _emitted = 0;
            try
            {
                // The window is fixed when a processor is built, so each chunk
                // gets its own. Building one is cheap beside a decode.
                using var processor = Build(context);
                processor.Process(samples);
                return;
            }
            catch (Exception ex)
            {
                _window.GiveUp();
                _log?.Invoke("The short encoder window failed (" + ex.Message + ") — using the full one.");
                // Lines already handed over would come out twice.
                if (_emitted > 0) return;
            }
        }

        var watch = Stopwatch.StartNew();
        _full.Process(samples);
        if (_window is null) return;

        var wasShort = _window.IsShort;
        _window.NoteFullChunk(seconds, watch.Elapsed.TotalSeconds);
        if (_window.IsShort && !wasShort)
        {
            _log?.Invoke("Recognition is not keeping up with the full encoder window — " +
                         "using the short one from here on.");
        }
    }

    public void Dispose() => _full.Dispose();

    private WhisperProcessor Build(int audioContext)
    {
        var builder = _factory.CreateBuilder()
            .WithThreads(_settings.Threads)
            // The pool hands back rented strings that must be returned,
            // and these strings outlive the callback — they go into the
            // journal and the UI.
            .WithoutStringPool()
            // Per-token probabilities, so a segment carries whisper's own
            // confidence into the journal and the hallucination filter
            // has something to read. Cheap: a softmax the decoder has
            // already computed.
            .WithProbabilities();

        // Each chunk is decoded on its own, without the text of the one
        // before it as context. Carrying context is what lets a repeated or
        // invented sentence feed itself into the next chunk and the one
        // after; the vocabulary prompt is still applied to every chunk, so
        // what is given up is only the previous chunk's wording, which a
        // chunk cut at a pause or a handover seldom needs.
        if (_settings.NoContext) builder = builder.WithNoContext();
        if (_settings.Temperature is { } t) builder = builder.WithTemperature(t);
        if (audioContext < CpuTuning.FullAudioContext) builder = builder.WithAudioContextSize(audioContext);

        builder = string.Equals(_settings.Language, "auto", StringComparison.OrdinalIgnoreCase)
            ? builder.WithLanguageDetection()
            : builder.WithLanguage(string.IsNullOrWhiteSpace(_settings.Language) ? "en" : _settings.Language);

        if (_settings.Prompt.Length > 0) builder = builder.WithPrompt(_settings.Prompt);

        // The strategy builders come back typed as the interface in 1.8.1;
        // the beam size lives on the concrete class.
        builder = _settings.Beam
            ? ((BeamSearchSamplingStrategyBuilder)builder.WithBeamSearchSamplingStrategy()).WithBeamSize(5).ParentBuilder
            : builder.WithGreedySamplingStrategy().ParentBuilder;

        return builder
            .WithSegmentEventHandler(data =>
            {
                _emitted++;
                _onSegment(data);
            })
            .Build();
    }
}
