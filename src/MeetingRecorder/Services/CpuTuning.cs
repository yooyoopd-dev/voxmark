using System.Runtime.InteropServices;

namespace MeetingRecorder.Services;

/// <summary>
/// What makes recognition fast enough on a PC without a usable GPU (#74),
/// measured in docs/cpu-accuracy-plan.md. Pure rules, no Whisper.net type.
/// </summary>
public static class CpuTuning
{
    /// <summary>
    /// The CPU's live chunk lengths. The encoder costs the same for six
    /// seconds of speech as for twenty when it runs over the full 30 s
    /// window, so longer chunks mean fewer passes per minute of meeting. The
    /// price is latency; a marked handover still cuts early.
    /// </summary>
    public const double MinChunkSeconds = 10.0, MaxChunkSeconds = 22.0;

    /// <summary>whisper's own encoder window: 30 s at 50 positions a second.</summary>
    public const int FullAudioContext = 1500;

    /// <summary>
    /// Above this share of real time the live transcript is treated as not
    /// keeping up. A margin for a video call or a virus scan running beside
    /// it, not a measured limit.
    /// </summary>
    public const double KeepsUpRtf = 0.65;

    /// <summary>
    /// The encoder window for a chunk of this length: its own length plus 256
    /// positions, in steps of 64. With 128 to spare English measurably lost
    /// words; don't lower it without running tests/accuracy.
    /// </summary>
    public static int AudioContext(double chunkSeconds)
    {
        var needed = (int)(Math.Max(0, chunkSeconds) * 50) + 256;
        return Math.Min(FullAudioContext, (needed + 63) / 64 * 64);
    }

    /// <summary>
    /// Where the short window cost nothing measurable: Korean, and small.en.
    /// Other English runs lost up to about two points, and other languages
    /// and auto-detect were never measured, so those only use it when needed.
    /// </summary>
    public static bool ShortWindowIsFree(string? language, string modelName) =>
        string.Equals(language?.Trim(), "ko", StringComparison.OrdinalIgnoreCase) ||
        modelName.Contains("small.en", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Threads for the CPU engine. More threads than physical cores ran
    /// 13–21 % slower, so it starts there and leaves one core for the
    /// recorder and the UI from six cores up. Zero physical cores means the
    /// count could not be read.
    /// </summary>
    public static int Threads(int physicalCores, int logicalCores)
    {
        if (physicalCores <= 0) return Math.Max(1, logicalCores - 2);
        var cores = Math.Min(physicalCores, Math.Max(1, logicalCores));
        return cores >= 6 ? cores - 1 : cores;
    }

    /// <summary>Physical cores on this PC, or 0 when Windows will not say.</summary>
    public static int PhysicalCores() => Cores().All;

    /// <summary>
    /// Every physical core, and how many are of the fastest kind — fewer on a
    /// CPU that mixes performance and efficiency cores, where only a
    /// measurement tells which count is faster. Zeros when unknown.
    /// </summary>
    public static (int All, int Fastest) Cores()
    {
        try
        {
            const int relationProcessorCore = 0;
            uint length = 0;
            GetLogicalProcessorInformationEx(relationProcessorCore, IntPtr.Zero, ref length);
            if (length == 0) return (0, 0);

            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref length)) return (0, 0);

                // One variable-length record per core: the relationship, the
                // record's size, flags, then the efficiency class (higher is faster).
                var classes = new List<byte>();
                for (var at = 0; at < (int)length;)
                {
                    var size = Marshal.ReadInt32(buffer, at + 4);
                    if (size <= 0) return (0, 0);
                    classes.Add(Marshal.ReadByte(buffer, at + 9));
                    at += size;
                }
                return (classes.Count, classes.Count(c => c == classes.Max()));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);
}

/// <summary>
/// Decides, chunk by chunk, whether the CPU encoder runs over the full 30 s
/// window or only over the chunk. Used from the one thread that decodes.
/// </summary>
public sealed class EncoderWindow
{
    /// <summary>How much recent audio the speed is judged on, and how much is needed before judging.</summary>
    private const double JudgeOverSeconds = 60, JudgeFromSeconds = 20;

    private readonly Queue<(double Audio, double Compute)> _recent = new();
    private double _audio, _compute;
    private bool _broken;

    /// <param name="always">Short from the first chunk, rather than once the full window proves too slow.</param>
    public EncoderWindow(bool always) => IsShort = always;

    /// <summary>True while chunks are decoded with the short window.</summary>
    public bool IsShort { get; private set; }

    /// <summary>
    /// Report a chunk decoded with the full window. Once the last minute ran
    /// slower than <see cref="CpuTuning.KeepsUpRtf"/> the window turns short
    /// and stays short: turning it back would only fall behind again.
    /// </summary>
    public void NoteFullChunk(double audioSeconds, double computeSeconds)
    {
        if (IsShort || _broken || audioSeconds <= 0) return;

        _recent.Enqueue((audioSeconds, computeSeconds));
        _audio += audioSeconds;
        _compute += computeSeconds;
        while (_recent.Count > 1 && _audio - _recent.Peek().Audio >= JudgeOverSeconds)
        {
            var (audio, compute) = _recent.Dequeue();
            _audio -= audio;
            _compute -= compute;
        }

        if (_audio >= JudgeFromSeconds && _compute / _audio > CpuTuning.KeepsUpRtf) IsShort = true;
    }

    /// <summary>The short window failed on this PC: use the full one from here on.</summary>
    public void GiveUp()
    {
        _broken = true;
        IsShort = false;
    }
}
