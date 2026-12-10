using System.IO;

namespace MeetingRecorder.Services;

/// <summary>
/// Where everything lives. Offline only — one local folder tree, no accounts,
/// no sync (design guide, "Offline only").
/// </summary>
public static class AppPaths
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VoxMark");

    /// <summary>
    /// Where session folders are created. Defaults to Documents\VoxMark\
    /// Sessions; settable from Settings ("Save recordings to") when that
    /// default can't be used — most often a OneDrive-redirected Documents
    /// folder that intermittently fails to create directories — or simply
    /// preferred elsewhere. Read fresh from <see cref="AppSettingsStore"/>
    /// every time rather than cached, so a change made in Settings is visible
    /// to the very next caller with no extra wiring.
    /// </summary>
    public static string SessionsRoot
    {
        get
        {
            var custom = AppSettingsStore.Load().SessionsRoot;
            return string.IsNullOrWhiteSpace(custom) ? Path.Combine(Root, "Sessions") : custom;
        }
    }

    public static string PresetsFile => Path.Combine(Root, "presets.json");

    /// <summary>
    /// Create Documents\VoxMark\ itself. Every app-level file —
    /// <c>presets.json</c>, <c>plans.json</c>, <c>transcription.json</c> —
    /// lives here rather than under <see cref="SessionsRoot"/>, and once the
    /// save location can be redirected the two are no longer the same
    /// folder: creating only the sessions folder used to leave this one
    /// missing, and the very next <c>plans.json</c> write threw
    /// FileNotFoundException. Anything writing into <see cref="Root"/> calls
    /// this, not <see cref="EnsureCreated"/>.
    /// </summary>
    public static void EnsureRoot() => CreateDirectory(Root);

    /// <summary>Both folders — the app folder and the (possibly redirected) sessions folder.</summary>
    public static void EnsureCreated()
    {
        EnsureRoot();
        CreateDirectory(SessionsRoot);
    }

    /// <summary>
    /// Directory.CreateDirectory, retried past a real Windows/OneDrive
    /// quirk: when an ancestor folder is a not-yet-hydrated cloud
    /// placeholder, the Win32 call can throw FileNotFoundException
    /// ("Could not find file '&lt;path&gt;'") instead of succeeding or
    /// throwing DirectoryNotFoundException — even though a directory, not a
    /// file, was being created. A few hundred ms almost always lets OneDrive
    /// finish materializing the folder, so retrying past that instant
    /// resolves it; if it still fails after four attempts, throw with the
    /// full path and the last exception attached so the caller can show a
    /// real diagnostic rather than a bare, misleading "file not found".
    /// </summary>
    public static void CreateDirectory(string path)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                Directory.CreateDirectory(path);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                Thread.Sleep(150 * (attempt + 1));
            }
        }

        throw new IOException(
            "Could not create \"" + path + "\" after 4 attempts. " +
            last!.GetType().Name + ": " + last.Message, last);
    }

    /// <summary>A one-line hint when the path is inside OneDrive; "" otherwise.</summary>
    public static string OneDriveHint(string path) =>
        path.Contains("OneDrive", StringComparison.OrdinalIgnoreCase)
            ? "This folder is inside OneDrive. If OneDrive is paused, signed out, or offline, " +
              "folder creation can fail like this — open OneDrive and let it finish syncing, " +
              "or pick a different save location under \"Save recordings to\" above."
            : "";

    /// <summary>
    /// Diagnostics from a failed folder creation, kept in memory for the
    /// Settings screen's copyable Log. It lives here rather than on a window
    /// because the failures worth reading happen at startup and on Setup,
    /// but are read on Settings — a buffer that outlives all three is the
    /// only place all of them can reach.
    /// </summary>
    private static readonly List<string> Notes = new();

    public static IReadOnlyList<string> Diagnostics => Notes;

    public static void Note(string message)
    {
        // Also called from the recognition worker thread now.
        lock (Notes) Notes.Add("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message);
    }

    /// <summary>
    /// Why a write into the app folder failed, in words the operator can act
    /// on. Access denied on a folder the user owns is almost always Windows
    /// Security's Controlled folder access, which protects Documents and
    /// blocks any exe not on its allow list — and a newly downloaded
    /// VoxMark.x.y.z.exe never is, since the list goes by full path.
    /// </summary>
    public static string WriteFailure(string path, Exception ex) =>
        ex is UnauthorizedAccessException
            ? "Windows refused to let VoxMark write " + path + ", so the change was not saved. " +
              "If Controlled folder access is on, allow this exe in Windows Security → Virus & threat " +
              "protection → Ransomware protection → Allow an app through Controlled folder access."
            : "Could not save " + path + ": " + ex.Message;

    /// <summary>Documents\VoxMark\voxmark-crash.log — beside the exe is not always writable.</summary>
    public static string CrashLogPath => Path.Combine(Root, "voxmark-crash.log");

    /// <summary>
    /// A Note that also reaches the crash log on disk. For the Stop path: the
    /// in-memory Log dies with the process, and the last line written before
    /// a crash is the one that says which step it was in.
    /// </summary>
    public static void Trace(string message)
    {
        Note(message);
        try
        {
            EnsureRoot();
            File.AppendAllText(CrashLogPath, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + "\n");
        }
        catch (Exception)
        {
            // A breadcrumb is never worth a failure of its own.
        }
    }

    /// <summary>"Weekly Product Review" → "weekly-product-review".</summary>
    public static string Slugify(string title)
    {
        var slug = new string(title.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        slug = slug.Trim('-');
        return slug.Length > 0 ? slug : "meeting";
    }
}
