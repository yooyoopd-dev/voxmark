using System.IO;
using System.Text.Json;

namespace MeetingRecorder.Services;

/// <summary>
/// <c>%LocalAppData%\VoxMark\speed.json</c>. Not in Documents, which OneDrive
/// may share between PCs: another machine's speed is worse than none.
/// </summary>
public static class SpeedStore
{
    private static readonly object Lock = new();

    private static string Path => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoxMark", "speed.json");

    public static SpeedProfile Load()
    {
        lock (Lock)
        {
            try
            {
                if (File.Exists(Path))
                    return JsonSerializer.Deserialize<SpeedProfile>(File.ReadAllText(Path)) ?? new SpeedProfile();
            }
            catch (Exception)
            {
                // Unreadable means unmeasured, which every rule can handle.
            }
            return new SpeedProfile();
        }
    }

    /// <summary>Read, change, write. Never throws: a lost measurement is taken again.</summary>
    public static void Update(Action<SpeedProfile> change)
    {
        lock (Lock)
        {
            try
            {
                var profile = Load();
                change(profile);
                AppPaths.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.WriteAllText(Path, JsonSerializer.Serialize(profile,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                AppPaths.Note("The speed measurements could not be saved: " + ex.Message);
            }
        }
    }
}
