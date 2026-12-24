// accuracy <model.bin> <language> <audio.wav> <marks.json> <out.json> [limit seconds]
//
// Decodes a 16 kHz mono 16-bit WAV as a live meeting on a slow PC would be:
// the CPU chunk lengths, a cut at every mark, greedy sampling, the short
// encoder window. That is the least accurate thing the app does on purpose,
// and it does not depend on how fast the machine running this is.
using System.Diagnostics;
using System.Text.Json;
using MeetingRecorder.Services;
using Whisper.net;

const int rate = 16000;
var (model, language, wav, marksPath, output) = (args[0], args[1], args[2], args[3], args[4]);

var raw = File.ReadAllBytes(wav);
var audio = new float[(raw.Length - 44) / 2];
for (var i = 0; i < audio.Length; i++) audio[i] = BitConverter.ToInt16(raw, 44 + i * 2) / 32768f;
if (args.Length > 5) audio = audio[..Math.Min(audio.Length, int.Parse(args[5]) * rate)];
var marks = JsonSerializer.Deserialize<double[]>(File.ReadAllText(marksPath))!;

using var factory = WhisperFactory.FromPath(model, new WhisperFactoryOptions { UseGpu = false });
var gate = new SegmentGate();
var lines = new List<object>();
double start = 0, length = 0;
var window = new EncoderWindow(always: true);
using var decoder = new ChunkDecoder(factory,
    new ChunkDecoder.Settings(language, Prompt: "", Beam: false, Threads: Environment.ProcessorCount),
    data =>
    {
        if (gate.Admit(data.Text, data.Start.TotalSeconds, data.End.TotalSeconds, data.NoSpeechProbability,
                       data.Probability, start, length) is { } s)
            lines.Add(new { start = s.StartSeconds, text = s.Text });
    },
    window, Console.Error.WriteLine);

var watch = Stopwatch.StartNew();
foreach (var (at, count) in ChunkPlanner.Plan(audio, rate, marks, CpuTuning.MinChunkSeconds, CpuTuning.MaxChunkSeconds))
{
    start = at / (double)rate;
    length = count / (double)rate;
    var chunk = audio.AsSpan(at, count);
    if (!ChunkPlanner.IsSilent(chunk)) decoder.Process(chunk.ToArray());
}

// The whole point is to measure the short window: a silent fallback would score something else.
if (!window.IsShort) { Console.Error.WriteLine("The short encoder window was not used."); return 1; }

var seconds = audio.Length / (double)rate;
var rtf = watch.Elapsed.TotalSeconds / seconds;
File.WriteAllText(output, JsonSerializer.Serialize(new { language, model = Path.GetFileName(model), seconds, rtf, lines }));
Console.WriteLine($"{Path.GetFileName(model)} {language}: {seconds:0} s of audio, RTF {rtf:0.00}, {lines.Count} lines, " +
                  $"peak {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MB");
return 0;
