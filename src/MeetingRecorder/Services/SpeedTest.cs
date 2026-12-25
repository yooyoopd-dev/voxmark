using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Whisper.net;

namespace MeetingRecorder.Services;

/// <summary>
/// <c>VoxMark.exe --speed-test</c>: decode one embedded sentence with one
/// model on one engine, write what happened to a file, and exit (#75). A
/// process of its own because an engine can only be chosen once per process,
/// and because a graphics driver that crashes must not take the app with it.
/// <see cref="SpeedTester"/> is the side that starts it. Full edition only.
/// </summary>
public static class SpeedTest
{
    public const string Switch = "--speed-test";

    /// <summary>What the child hands back. <c>Error</c> set means there is no measurement.</summary>
    public sealed class Result
    {
        public string Engine { get; set; } = "";
        public double? FullRtf { get; set; }
        public double? ShortRtf { get; set; }

        /// <summary>The fastest of the thread counts asked for.</summary>
        public int Threads { get; set; }

        public double CharacterErrorRate { get; set; }
        public string Text { get; set; } = "";
        public string? Error { get; set; }
    }

    /// <summary>
    /// Over this the engine is not mishearing, it is broken. The least
    /// accurate model there is scored well under half of it on both sentences.
    /// </summary>
    public const double WrongTextRate = 0.6;

    // Google FLEURS, CC BY 4.0. See SpeedTest/README.md.
    private const string EnglishText =
        "Examples of on-site activities include hunting, fishing, photography, bird watching, and visiting parks " +
        "and studying information about the ecosystem.";

    private const string KoreanText =
        "겨울에 북발트해를 건널 경우에는 빙판을 통과하면서 꽤 끔찍한 소음이 발생하기 때문에, 객실의 위치를 확인하는 것이 좋다.";

    /// <summary>
    /// The child process: <c>--speed-test model language engine threads output parentId</c>,
    /// with threads as a comma-separated list. Returns the exit code.
    /// </summary>
    public static int RunChild(string[] args)
    {
        var result = new Result();
        var output = "";
        try
        {
            // A crash in a driver should end this process, not open a dialog
            // over the operator's screen.
            SetErrorMode(FailCriticalErrors | NoGpFaultErrorBox);
            RunAtFullClock();

            output = args[5];
            ExitWithParent(int.Parse(args[6]));

            WhisperRuntime.EngineOverride = args[3];
            if (WhisperRuntime.Probe() is { } problem) throw new InvalidOperationException(problem);
            var path = WhisperRuntime.NativeSafePath(args[1])
                       ?? throw new InvalidOperationException("The model's path cannot be opened by the engine.");
            var threads = args[4].Split(',').Select(int.Parse).ToArray();

            result = Measure(path, args[2], threads, () => WhisperRuntime.LoadedRuntimeLabel);
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        try
        {
            File.WriteAllText(output, JsonSerializer.Serialize(result));
            return result.Error is null ? 0 : 1;
        }
        catch (Exception)
        {
            return 2;
        }
    }

    /// <summary>Decode the sentence the way a live meeting would, and time it.</summary>
    internal static Result Measure(string modelPath, string language, int[] threads, Func<string> engine)
    {
        // An English-only model cannot be judged on Korean.
        var korean = language == "ko" && !ModelChoice.IsEnglishOnly(Path.GetFileName(modelPath));
        var samples = Sample(korean ? "ko" : "en");
        var seconds = samples.Length / 16000.0;

        using var factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = true });
        var result = new Result { Engine = engine(), Threads = threads[0] };
        var onCpu = result.Engine == "CPU";

        // The first pass also reads the model into memory and, on a GPU,
        // compiles its shaders. A meeting pays that once, so it is not timed.
        Decode(threads[0], shortWindow: onCpu);

        if (onCpu)
        {
            foreach (var count in threads)
            {
                var rtf = Decode(count, shortWindow: true);
                // The first count is the rule's, and only a clear win beats it.
                if (rtf > result.ShortRtf * 0.9) continue;
                result.ShortRtf = rtf;
                result.Threads = count;
            }

            // Too slow even with the short window: the full one takes about
            // twice as long and nobody would use it.
            if (result.ShortRtf <= CpuTuning.KeepsUpRtf) result.FullRtf = Decode(result.Threads, shortWindow: false);
        }
        else
        {
            result.FullRtf = Decode(threads[0], shortWindow: false);
        }

        result.CharacterErrorRate = WerScorer.Cer(korean ? KoreanText : EnglishText, result.Text).Rate;
        return result;

        double Decode(int count, bool shortWindow)
        {
            var text = "";
            var window = shortWindow ? new EncoderWindow(always: true) : null;
            using var decoder = new ChunkDecoder(factory,
                new ChunkDecoder.Settings(korean ? "ko" : "en", Prompt: "", Beam: false, count),
                data => text += data.Text, window);
            var watch = Stopwatch.StartNew();
            decoder.Process(samples);
            result.Text = text.Trim();
            return watch.Elapsed.TotalSeconds / seconds;
        }
    }

    /// <summary>The embedded WAV as samples: 16 kHz mono 16-bit behind a 44-byte header.</summary>
    private static float[] Sample(string language)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("speedtest." + language + ".wav")
                           ?? throw new InvalidOperationException("The speed test's sample is missing from this build.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var raw = memory.ToArray();
        var samples = new float[(raw.Length - 44) / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(raw, 44 + i * 2) / 32768f;
        return samples;
    }

    /// <summary>VoxMark closed or crashed: nobody is waiting for the answer any more.</summary>
    private static void ExitWithParent(int parentId)
    {
        if (parentId <= 0) return;
        new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentId);
                parent.WaitForExit();
            }
            catch (Exception)
            {
                // Already gone.
            }
            Environment.Exit(3);
        }) { IsBackground = true }.Start();
    }

    /// <summary>
    /// Windows 11 may run a process without a window at a reduced clock,
    /// which would measure the power plan instead of the PC.
    /// </summary>
    private static void RunAtFullClock()
    {
        try
        {
            var state = new PowerThrottling { Version = 1, ControlMask = 1, StateMask = 0 };
            SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, Marshal.SizeOf<PowerThrottling>());
        }
        catch (Exception)
        {
            // Windows 10 before 1709 has no such call and no such throttling.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling
    {
        public uint Version, ControlMask, StateMask;
    }

    private const uint FailCriticalErrors = 0x0001, NoGpFaultErrorBox = 0x0002;

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottling information,
                                                     int size);
}
