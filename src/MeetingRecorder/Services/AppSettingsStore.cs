using System.IO;
using System.Text.Json;

namespace MeetingRecorder.Services;

/// <summary>
/// App-level preferences: the things an operator sets once on this PC
/// rather than before every meeting — where session folders are created,
/// and the recording defaults a new setup starts from. Deliberately stored under
/// <c>%LocalAppData%\VoxMark\</c> rather than beside <c>presets.json</c> and
/// the other <c>Documents\VoxMark\</c> files: LocalAppData is never
/// cloud-redirected the way Documents can be, so the one setting that exists
/// to work around a broken Documents\VoxMark\ can't itself depend on it.
/// </summary>
public static class AppSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public sealed class Settings
    {
        /// <summary>
        /// Absolute path to create session folders under, overriding
        /// Documents\VoxMark\Sessions. Empty means "use the default".
        /// </summary>
        public string SessionsRoot { get; set; } = "";

        /// <summary>
        /// The mark-start offset a new setup begins with. It calibrates how
        /// long this operator takes to react, not what kind of meeting this
        /// is, so it belongs to the PC. Defaults match
        /// <see cref="MeetingRecorder.Models.SessionOptions"/> so a settings.json written
        /// before these keys existed round-trips unchanged.
        ///
        /// 0 since v1.2.7 — see
        /// <see cref="MeetingRecorder.Models.SessionOptions.MarkStartOffsetSeconds"/> for
        /// why. A settings file that already names a value keeps it: this is
        /// a preference, and a new default does not get to overwrite one an
        /// operator chose. Changing it back is Settings ▸ Mark start offset.
        /// </summary>
        public double MarkStartOffsetSeconds { get; set; }

        /// <summary>The MP3 bitrate a new setup begins with.</summary>
        public int Mp3BitrateKbps { get; set; } = 128;

        /// <summary>
        /// Whether the live transcript strip opens at its taller size. An
        /// operator who reads the transcript as much as they mark wants the
        /// room every meeting, not a click into every meeting; one who only
        /// glances at it wants the tiles. Remembered here because it is a
        /// habit of the person at this PC, not a property of a meeting.
        /// </summary>
        public bool TranscriptStripExpanded { get; set; }

        /// <summary>The recording screen's mini window: kept above other apps.</summary>
        public bool MiniAlwaysOnTop { get; set; }

        /// <summary>Where the mini window was last left on this PC; null = beside the full window.</summary>
        public double? MiniLeft { get; set; }
        public double? MiniTop { get; set; }

        /// <summary>The mini window's last width; 0 = the default.</summary>
        public double MiniWidth { get; set; }

        /// <summary>
        /// Global marking hotkeys (#54): <c>ctrl-alt</c> (Ctrl+Alt+digit, the
        /// default) or <c>alt</c> (Alt+digit, the pre-v1.5.4 scheme).
        /// </summary>
        public string HotkeyModifier { get; set; } = "ctrl-alt";

        /// <summary>Global hotkeys Windows refused at the last recording, for Settings.</summary>
        public List<string> RefusedHotkeys { get; set; } = new();
    }

    private static string Path => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxMark", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path)) ?? new Settings();
            }
        }
        catch (Exception)
        {
            // A corrupt or unreadable settings file just means the default applies.
        }

        return new Settings();
    }

    public static void Save(Settings settings)
    {
        try
        {
            AppPaths.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, JsonSerializer.Serialize(settings, Json));
        }
        catch (Exception)
        {
            // Failing to remember the choice must not block starting a meeting.
        }
    }
}
