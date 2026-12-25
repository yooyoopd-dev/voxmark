using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Whisper.net.LibraryLoader;

namespace MeetingRecorder.Services;

/// <summary>
/// Finds the two things speech recognition needs before it can start: the
/// whisper.cpp native libraries, and a model file. Full edition only — this
/// is one of the few files that name a Whisper.net type, and the Lite build
/// removes it from compilation entirely.
///
/// Both lookups report failure as a message rather than an exception, because
/// of the rule the whole feature lives under (design guide section 11):
/// recording never stops for any reason. A missing model is a sentence in the
/// UI, never a dialog and never a throw on the capture path.
///
/// Nothing here reaches the network. There is no download, no cache fetch and
/// no "first run" step — the operator supplies the model file, which is what
/// keeps the app's offline-only promise literally true on a machine behind a
/// filtering proxy.
/// </summary>
public static class WhisperRuntime
{
    /// <summary>Where an operator can drop model files for the app to find on its own.</summary>
    public static string ModelsFolder => Path.Combine(AppPaths.Root, "Models");

    /// <summary>
    /// An escape hatch: unpack the native runtime here and it wins over
    /// whatever the exe carries. Exists because single-file extraction is the
    /// one part of this that depends on host behaviour rather than on code.
    /// </summary>
    public static string RuntimeOverrideFolder => Path.Combine(AppPaths.Root, "whisper-runtime");

    /// <summary>
    /// Create the models folder if it is missing, so the "put a .bin here"
    /// message names somewhere the operator can actually open. Full edition
    /// only — a Lite install has no use for the folder and should not grow
    /// one.
    /// </summary>
    public static void EnsureModelsFolder()
    {
        try
        {
            Directory.CreateDirectory(ModelsFolder);
        }
        catch (Exception)
        {
            // The message still names the path; it just may not exist yet.
        }
    }

    private static bool _probed;
    private static string? _probeFailure;

    /// <summary>Where the natives were found, once <see cref="Probe"/> has run.</summary>
    public static string? RuntimeRoot { get; private set; }

    /// <summary>
    /// Point Whisper.net's loader at the native libraries.
    ///
    /// The loader does not P/Invoke by name — it walks candidate directories
    /// looking for "&lt;root&gt;/runtimes/win-x64/whisper.dll" and loads it by
    /// path. In a single-file exe those files live wherever the host
    /// extracted them, which is not the directory the exe sits in, so the
    /// search has to be done here and the result handed over through
    /// <see cref="RuntimeOptions.LibraryPath"/>.
    ///
    /// Returns null on success, or a sentence explaining what is missing.
    /// Safe to call repeatedly; only the first call does any work.
    /// </summary>
    public static string? Probe()
    {
        // Ahead of the once-only work, and on every call: a machine with no
        // CUDA toolkit can still run on the GPU if the operator keeps the
        // libraries in a folder of their own, that folder has to be on the
        // search path before whisper.cpp tries its CUDA backend, and it can
        // be chosen in Settings long after the first probe. The engine order
        // is the same kind of thing: a Settings choice the loader has to
        // hear before it runs.
        UseCudaFolder();
        UseEngine(EnginePreference);

        if (_probed) return _probeFailure;
        _probed = true;

        try
        {
            foreach (var root in CandidateRoots())
            {
                // Any one layout is enough to run: the CPU package lays its
                // libraries out under runtimes/win-x64, the CUDA one under
                // runtimes/cuda/win-x64, the Vulkan one under
                // runtimes/vulkan/win-x64. A Full build ships all three, but
                // an override folder may hold only one.
                if (!File.Exists(Path.Combine(root, "runtimes", "win-x64", "whisper.dll")) &&
                    !File.Exists(Path.Combine(root, "runtimes", "cuda", "win-x64", "whisper.dll")) &&
                    !File.Exists(Path.Combine(root, "runtimes", "vulkan", "win-x64", "whisper.dll")))
                {
                    continue;
                }

                RuntimeRoot = root;
                // The loader takes the *directory* of this path and searches
                // "<that>/runtimes/..." under it, so the file name is a
                // placeholder and only the folder matters.
                RuntimeOptions.LibraryPath = Path.Combine(root, "whisper.dll");
                return _probeFailure = null;
            }

            _probeFailure =
                "The speech recognition engine could not be found inside this build. " +
                "Unpack the whisper runtime into " + RuntimeOverrideFolder + " to fix it, " +
                "or use a build of VoxMark that includes it.";
        }
        catch (Exception ex)
        {
            _probeFailure = "The speech recognition engine could not be loaded: " + ex.Message;
        }

        return _probeFailure;
    }

    /// <summary>
    /// Directories that might hold a "runtimes" tree, best guess first.
    ///
    /// NATIVE_DLL_SEARCH_DIRECTORIES is the one that actually matters for a
    /// published exe: the single-file host sets it to the directory it
    /// extracted the bundle into, which is the only place those DLLs exist at
    /// run time. The rest cover an ordinary framework-dependent build, a
    /// side-by-side layout, and the manual override.
    /// </summary>
    private static IEnumerable<string> CandidateRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in Enumerate())
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            if (seen.Add(candidate)) yield return candidate;
        }

        static IEnumerable<string?> Enumerate()
        {
            yield return SafeOverrideFolder();
            yield return AppContext.BaseDirectory;

            if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string directories)
            {
                foreach (var directory in directories.Split(Path.PathSeparator,
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    yield return directory;
                }
            }

            yield return SafeDirectory(Environment.ProcessPath);
            yield return SafeDirectory(typeof(WhisperRuntime).Assembly.Location);
        }
    }

    private static string? SafeOverrideFolder()
    {
        try
        {
            return Directory.Exists(RuntimeOverrideFolder) ? RuntimeOverrideFolder : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Assembly.Location is an empty string in a single-file app, which Path rejects.</summary>
    private static string? SafeDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            return Path.GetDirectoryName(path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// What <see cref="ResolveModel"/> came back with. A <c>Problem</c> means
    /// the model cannot be used; a <c>Warning</c> means it looks odd but is
    /// worth trying anyway.
    /// </summary>
    public readonly record struct ModelResult(string Path, string Name, string? Problem, string? Warning = null)
    {
        public bool IsUsable => Problem is null && Path.Length > 0;
    }

    /// <summary>
    /// Settle on a model file. An explicit path wins; otherwise the best
    /// model in <see cref="ModelsFolder"/> that keeps up on this PC in this
    /// language (<see cref="ModelChoice.PickLive"/>), so dropping files in
    /// that folder is all the setup there is. A folder holding nothing the
    /// ranking knows gives its newest file.
    /// </summary>
    public static ModelResult ResolveModel(string? preferredPath, string? language)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath)) return Inspect(preferredPath.Trim());

        var models = FolderModels();
        if (models.Count > 0)
        {
            var pick = ModelChoice.PickLive(models, SpeedStore.Load(), PredictEngine(InspectGpu()), language)
                       ?? models.MaxBy(m => m.Modified);
            return Inspect(pick.Path);
        }

        return new ModelResult("", "", 
            "No speech model found. Put a whisper ggml model (a .bin file, e.g. ggml-small.en.bin) " +
            "in " + ModelsFolder + ", or pick one with Browse. VoxMark never downloads it for you.");
    }

    /// <summary>The model files in <see cref="ModelsFolder"/>, leaving out downloads that never finished.</summary>
    public static List<ModelChoice.ModelFile> FolderModels()
    {
        try
        {
            if (Directory.Exists(ModelsFolder))
            {
                return new DirectoryInfo(ModelsFolder).EnumerateFiles("*.bin")
                    .Where(f => f.Length >= SmallestModel)
                    .Select(f => new ModelChoice.ModelFile(f.FullName, f.Name, f.Length, f.LastWriteTimeUtc))
                    .ToList();
            }
        }
        catch (Exception)
        {
            // The same as an empty folder: the "no model" message names it.
        }
        return new List<ModelChoice.ModelFile>();
    }

    /// <summary>Everything a meeting on this PC could use: the folder, and the files Settings names.</summary>
    public static List<ModelChoice.ModelFile> KnownModels(TranscriptionSettingsStore.Settings settings)
    {
        var models = FolderModels();
        foreach (var path in new[] { settings.ModelPath, settings.EnglishModelPath, settings.FinalModelPath })
        {
            if (FileOf(path) is { } file && models.All(m => m.Name != file.Name || m.Size != file.Size)) models.Add(file);
        }
        return models;
    }

    /// <summary>The file behind a path, or null when it is not a usable model.</summary>
    public static ModelChoice.ModelFile? FileOf(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var info = new FileInfo(path.Trim());
            return info.Exists && info.Length >= SmallestModel
                ? new ModelChoice.ModelFile(info.FullName, info.Name, info.Length, info.LastWriteTimeUtc)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>What was measured for this file on this engine, or null.</summary>
    public static SpeedProfile.Entry? SpeedOf(string? path, string engine) =>
        FileOf(path) is { } file ? SpeedStore.Load().Find(file, engine) : null;

    /// <summary>
    /// The smallest real whisper model is ~75 MB; anything under this is a
    /// stub, a download that stopped, or the wrong file.
    /// </summary>
    private const long SmallestModel = 1024 * 1024;

    private static ModelResult Inspect(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new ModelResult(path, Path.GetFileName(path), "That model file no longer exists.");

            if (info.Length < SmallestModel)
            {
                return new ModelResult(path, info.Name,
                    "That file is only " + (info.Length / 1024) + " KB — too small to be a whisper model. " +
                    "It may be an incomplete download.");
            }

            // A warning, not a refusal: the magic identifies today's ggml
            // container, and refusing on it would lock out a future one that
            // whisper.cpp itself would happily load. If it really is the
            // wrong file, the load below fails with whisper's own message.
            var warning = HasGgmlMagic(path)
                ? null
                : "This does not look like a ggml model file — VoxMark will try it anyway.";

            return new ModelResult(path, info.Name, null, warning);
        }
        catch (Exception ex)
        {
            return new ModelResult(path, Path.GetFileName(path), "That model file could not be read: " + ex.Message);
        }
    }

    /// <summary>True when the file starts with the ggml container magic.</summary>
    public static bool HasGgmlMagic(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            if (stream.Read(magic) < 4) return false;
            // "ggml" either way round — the container has been written with
            // both byte orders over its life.
            return (magic[0] == 'g' && magic[1] == 'g' && magic[2] == 'm' && magic[3] == 'l')
                || (magic[0] == 'l' && magic[1] == 'm' && magic[2] == 'g' && magic[3] == 'g');
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------------------------------------------------- the engine

    /// <summary>The engine names a settings file may hold, in the order Auto tries them.</summary>
    public static readonly string[] Engines = { "auto", "cuda", "vulkan", "cpu" };

    /// <summary>
    /// Tell Whisper.net's loader which native engine to try first.
    ///
    /// The loader walks <see cref="RuntimeOptions.RuntimeLibraryOrder"/> and
    /// keeps the first library that loads, so the order <em>is</em> the
    /// policy. Auto is CUDA → Vulkan → CPU: CUDA is the fastest and needs
    /// NVIDIA's 700 MB runtime; Vulkan runs on the same NVIDIA card with only
    /// its display driver, and on Intel Arc / Xe graphics too; the CPU always
    /// works. A forced engine still falls back to the CPU, never to nothing —
    /// recording does not care, but the operator asked for a transcript.
    ///
    /// Only effective before the first model load: the loader runs once per
    /// process and remembers its answer, so a change made in Settings after a
    /// meeting has transcribed takes effect on the next launch. Settings
    /// says so. Called on every <see cref="Probe"/>, like the CUDA folder.
    /// </summary>
    public static void UseEngine(string? preference)
    {
        try
        {
            if (RuntimeOptions.LoadedLibrary is not null) return;

            RuntimeOptions.RuntimeLibraryOrder = (preference ?? "auto").Trim().ToLowerInvariant() switch
            {
                // The speed test found Vulkan slower than the CPU here, or broken.
                "auto" when CpuBeatsVulkan() => new List<RuntimeLibrary>
                {
                    RuntimeLibrary.Cuda, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx,
                },
                "cuda" => new List<RuntimeLibrary> { RuntimeLibrary.Cuda, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx },
                "vulkan" => new List<RuntimeLibrary> { RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx },
                "cpu" => new List<RuntimeLibrary> { RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx },
                _ => new List<RuntimeLibrary>
                {
                    RuntimeLibrary.Cuda, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx,
                },
            };
        }
        catch (Exception)
        {
            // The loader's own default order is CUDA first and the CPU last,
            // which is the Auto policy anyway.
        }
    }

    /// <summary>The engine preference as the settings file holds it, normalised to one of <see cref="Engines"/>.</summary>
    public static string EnginePreference
    {
        get
        {
            var engine = (EngineOverride ?? TranscriptionSettingsStore.Load().Engine ?? "auto").Trim().ToLowerInvariant();
            return Engines.Contains(engine) ? engine : "auto";
        }
    }

    /// <summary>The engine a speed-test process was told to measure, in place of the setting.</summary>
    internal static string? EngineOverride { get; set; }

    /// <summary>
    /// Whether the speed test chose the CPU over Vulkan on this PC. Judged on
    /// the model the operator named, or on every file in the folder.
    /// </summary>
    public static bool CpuBeatsVulkan()
    {
        var settings = TranscriptionSettingsStore.Load();
        var english = TranscriptionSettingsStore.UsesEnglishMode(settings.EnglishMode, settings.Language,
                                                                 settings.EnglishModelPath);
        var named = FileOf(english ? settings.EnglishModelPath : settings.ModelPath);
        return ModelChoice.CpuBeatsVulkan(named is { } file ? new[] { file } : FolderModels(),
                                          SpeedStore.Load(), settings.Language);
    }

    /// <summary>The engines worth measuring here: CUDA alone where it works, otherwise Vulkan against the CPU.</summary>
    public static IReadOnlyList<string> EnginesToMeasure()
    {
        var gpu = InspectGpu();
        return EnginePreference switch
        {
            "cpu" => new[] { "CPU" },
            "vulkan" when gpu.VulkanReady => new[] { "Vulkan" },
            "auto" or "cuda" when gpu.CudaReady && !SpeedStore.Load().CannotLoad("CUDA") => new[] { "CUDA" },
            "auto" when gpu.VulkanReady => new[] { "CPU", "Vulkan" },
            _ => new[] { "CPU" },
        };
    }

    /// <summary>True once a model has loaded in this process, after which the engine cannot change until relaunch.</summary>
    public static bool EngineIsFixed => RuntimeOptions.LoadedLibrary is not null;

    /// <summary>
    /// The engine a load is expected to end up on, from what is on disk and
    /// the preference — the best guess available before a factory exists.
    /// "CUDA", "Vulkan" or "CPU". <see cref="LoadedRuntimeLabel"/> is the
    /// real answer once a model has loaded.
    /// </summary>
    public static string PredictEngine(GpuStatus status)
    {
        var preference = EnginePreference;
        if ((preference is "auto" or "cuda") && status.CudaReady && !SpeedStore.Load().CannotLoad("CUDA")) return "CUDA";
        if (preference == "vulkan" && status.VulkanReady) return "Vulkan";
        if (preference == "auto" && status.VulkanReady && !CpuBeatsVulkan()) return "Vulkan";
        return "CPU";
    }

    // ------------------------------------------------------------- the GPU

    /// <summary>
    /// Where the three CUDA libraries live when they did not come from an
    /// installer — for a machine where running NVIDIA's installer is not an
    /// option, which is the target machine here, behind a filtering proxy.
    /// The folder's contents are put on the process's DLL search path before
    /// whisper is loaded.
    ///
    /// Settable in Settings, and read fresh every time rather than cached, so
    /// a change takes effect on the next probe with no extra wiring — the
    /// same arrangement as <see cref="AppPaths.SessionsRoot"/>. The default is
    /// under Documents, but those files are about 700 MB together, so a PC
    /// with a tight C: drive can put them on another drive entirely.
    /// </summary>
    public static string CudaFolder
    {
        get
        {
            var custom = TranscriptionSettingsStore.Load().CudaPath;
            return string.IsNullOrWhiteSpace(custom) ? DefaultCudaFolder : custom.Trim();
        }
    }

    /// <summary>Where the libraries are looked for when Settings names nowhere else.</summary>
    public static string DefaultCudaFolder => Path.Combine(AppPaths.Root, "cuda");

    /// <summary>True when the folder in use is the operator's own choice, not the default.</summary>
    public static bool CudaFolderIsCustom =>
        !string.Equals(CudaFolder, DefaultCudaFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What ggml's CUDA backend imports and what this build deliberately does
    /// not carry. Together they are roughly 700 MB — bundling them would
    /// quadruple an exe whose whole point is being one small file — so they
    /// come from the machine, and when they are absent the backend cannot
    /// load and whisper.cpp runs on the CPU instead.
    /// </summary>
    private static readonly string[] CudaLibraries =
    {
        "cudart64_12.dll", "cublas64_12.dll", "cublasLt64_12.dll",
    };

    /// <summary>Whether this machine will actually decode on the GPU, and if not, why not.</summary>
    public readonly record struct GpuStatus(bool HasNvidiaDriver, bool HasCudaBackend,
                                            IReadOnlyList<string> Missing, string? LibrariesFoundIn,
                                            bool HasVulkanBackend = false, bool HasVulkanLoader = false)
    {
        /// <summary>Everything is in place; the CUDA backend should load.</summary>
        public bool CudaReady => HasNvidiaDriver && HasCudaBackend && Missing.Count == 0;

        /// <summary>An NVIDIA card and a CUDA build, held back only by the missing libraries.</summary>
        public bool CudaFixable => HasNvidiaDriver && HasCudaBackend && Missing.Count > 0;

        /// <summary>
        /// This build carries the Vulkan engine and Windows has a Vulkan
        /// loader, which every current NVIDIA, Intel and AMD display driver
        /// installs. Not a promise the device is any good — a driver can
        /// expose Vulkan and still run whisper badly — but the engine will
        /// load and run on the GPU, which is what the status line predicts.
        /// </summary>
        public bool VulkanReady => HasVulkanBackend && HasVulkanLoader;
    }

    /// <summary>
    /// Work out where speech recognition is going to run, without loading
    /// anything. This is what lets the setup screen say "this PC will
    /// transcribe on the CPU" *before* the meeting, which is the only point
    /// at which the operator can still do something about it — by the time a
    /// factory has been built and could be asked directly, the recording has
    /// started.
    /// </summary>
    public static GpuStatus InspectGpu()
    {
        try
        {
            Probe();

            // nvcuda.dll is the driver's own CUDA library; it is there iff an
            // NVIDIA display driver is installed. It is not one of the three
            // below — the driver never installs those.
            var driver = File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));

            // vulkan-1.dll is the Khronos loader every Vulkan-capable display
            // driver installs into System32 — NVIDIA, Intel and AMD alike.
            var vulkanLoader = File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"));
            var vulkanBackend = VulkanBackendFolder() is not null;

            var backend = CudaBackendFolder();
            if (backend is null)
            {
                return new GpuStatus(driver, false, Array.Empty<string>(), null, vulkanBackend, vulkanLoader);
            }

            string? foundIn = null;
            var missing = new List<string>();
            foreach (var library in CudaLibraries)
            {
                var found = LocateLibrary(library, backend);
                if (found is null) missing.Add(library);
                else foundIn ??= found;
            }

            return new GpuStatus(driver, true, missing, foundIn, vulkanBackend, vulkanLoader);
        }
        catch (Exception)
        {
            // A diagnosis that throws is worth less than no diagnosis: this
            // only ever decides what a status line says.
            return new GpuStatus(false, false, Array.Empty<string>(), null);
        }
    }

    /// <summary>
    /// What to tell an operator whose recognition has ended up on the CPU
    /// although this machine has a GPU it could have used. Null when there is
    /// nothing to fix: the CPU was the only option, or it was asked for.
    /// Written for the moment after the engine has actually loaded, so it
    /// speaks of what <em>is</em> running; <see cref="GpuHint"/> is the
    /// forecast for the setup screen.
    /// </summary>
    public static string? GpuAdvice(GpuStatus status)
    {
        if (status.CudaFixable)
        {
            return "Speech recognition is running on the CPU on this PC — roughly five times slower than " +
                   "the GPU, so the live transcript lags further behind the room. The NVIDIA card is " +
                   "there and this build carries the CUDA engine, but the CUDA 12 libraries it needs " +
                   "are not on this machine (" + string.Join(", ", status.Missing) + "). Install the " +
                   "NVIDIA CUDA 12 runtime, or put those files in " + CudaFolder +
                   " — Settings can point that somewhere else if this drive is short of room." +
                   (status.VulkanReady
                       ? " Until then, Settings ▸ Speech recognition ▸ Engine ▸ Vulkan runs on the same " +
                         "card with no extra files."
                       : "");
        }

        if (status.VulkanReady && EnginePreference != "cpu" && !CpuBeatsVulkan())
        {
            return "Speech recognition is running on the CPU, although this PC has a GPU the Vulkan engine " +
                   "could use. With the GPU driver up to date, Settings ▸ Speech recognition ▸ Engine can " +
                   "force Vulkan; the change takes effect at the next launch.";
        }

        return null;
    }

    /// <summary>
    /// One sentence for the setup screen about where recognition is about to
    /// run, or null when it is a GPU engine with nothing to improve. Only the slower
    /// cases are named — an engine about to do its job properly does not
    /// need announcing.
    /// </summary>
    public static string? GpuHint(GpuStatus status)
    {
        return PredictEngine(status) switch
        {
            "CUDA" => null,
            "Vulkan" when status.CudaFixable =>
                "This PC will transcribe on its GPU through Vulkan. The NVIDIA CUDA engine is faster " +
                "still — Settings ▸ Speech recognition says how to enable it.",
            "Vulkan" => null,
            _ when status.VulkanReady && EnginePreference == "auto" && !status.CudaFixable => null,
            _ when status.CudaFixable || status.VulkanReady =>
                "This PC will transcribe on the CPU — several times slower than its GPU, so the live " +
                "transcript falls further behind. Settings ▸ Speech recognition says how to change that.",
            _ => "This PC will transcribe on the CPU. A large model may not keep up there, and the live text " +
                 "then skips parts — a small model is safer live, and the export screen can transcribe the " +
                 "MP3 again afterwards.",
        };
    }

    /// <summary>The Settings screen's engine paragraph: what will run, and why.</summary>
    public static string GpuSummary(GpuStatus status)
    {
        var preference = EnginePreference;
        var predicted = PredictEngine(status);
        var fixedNote = EngineIsFixed &&
                        !string.Equals(LoadedRuntimeLabel, predicted, StringComparison.OrdinalIgnoreCase)
            ? " A meeting in this session already loaded the " + LoadedRuntimeLabel +
              " engine; the change applies from the next launch."
            : "";

        if (predicted == "CUDA")
        {
            return "GPU ready — the CUDA libraries were found in " + (status.LibrariesFoundIn ?? "the search path") +
                   ", so speech is recognised on the NVIDIA GPU with CUDA, the fastest engine this build has." +
                   fixedNote;
        }

        if (predicted == "Vulkan")
        {
            return (status.CudaFixable
                       ? "Speech is recognised on the GPU through Vulkan. The NVIDIA card could run the faster " +
                         "CUDA engine, but the CUDA 12 libraries are not on this machine (" +
                         string.Join(", ", status.Missing) + "): install the NVIDIA CUDA 12 runtime, or put " +
                         "those files in " + CudaFolder + "."
                       : status.HasNvidiaDriver
                           ? "Speech is recognised on the NVIDIA GPU through Vulkan, as the engine setting asks."
                           : "Speech is recognised on this PC's GPU through Vulkan — the engine for Intel Arc / Xe " +
                             "and AMD graphics, which needs only the display driver already installed.")
                   + fixedNote;
        }

        if (preference == "cpu")
        {
            return "Speech is recognised on the CPU because the engine setting says so. That works on every PC " +
                   "and is simply slower, so the live transcript runs further behind the room." + fixedNote;
        }

        if (preference == "auto" && status.VulkanReady)
        {
            return "Speech is recognised on the CPU: the speed test found it the better choice than this PC's GPU " +
                   "through Vulkan. Engine ▸ Vulkan uses the GPU anyway." + fixedNote;
        }

        if (!status.HasCudaBackend && !status.HasVulkanBackend)
        {
            return "This build has no GPU engine, so speech is recognised on the CPU.";
        }

        if (!status.HasNvidiaDriver && !status.VulkanReady)
        {
            return "No usable GPU on this PC, so speech is recognised on the CPU. That works — it is " +
                   "slower, and a large model may not keep up live. Use a small model for the meeting and a larger " +
                   "Final pass model afterwards.";
        }

        return "Speech is recognised on the CPU: no GPU engine matches this PC and the engine setting." +
               fixedNote;
    }

    /// <summary>
    /// Create the drop-in folder, so a message telling the operator to put
    /// files in it names somewhere that exists. Called only when there is
    /// something to put there — an empty folder on a machine that needs
    /// nothing is just clutter in Documents.
    /// </summary>
    public static void EnsureCudaFolder()
    {
        try
        {
            // Only ever the default. A folder the operator picked already
            // exists — they picked it — and creating a path from a settings
            // file on a drive that may not be plugged in is not this
            // method's business.
            if (CudaFolderIsCustom) return;

            AppPaths.EnsureRoot();
            Directory.CreateDirectory(DefaultCudaFolder);
        }
        catch (Exception)
        {
            // The message still names the path; it just may not exist yet.
        }
    }

    /// <summary>The CUDA runtime folder inside whichever root <see cref="Probe"/> settled on.</summary>
    private static string? CudaBackendFolder()
    {
        if (RuntimeRoot is null) return null;
        var folder = Path.Combine(RuntimeRoot, "runtimes", "cuda", "win-x64");
        return File.Exists(Path.Combine(folder, "whisper.dll")) ? folder : null;
    }

    /// <summary>The Vulkan runtime folder inside that root, or null when this build has no Vulkan engine.</summary>
    private static string? VulkanBackendFolder()
    {
        if (RuntimeRoot is null) return null;
        var folder = Path.Combine(RuntimeRoot, "runtimes", "vulkan", "win-x64");
        return File.Exists(Path.Combine(folder, "ggml-vulkan-whisper.dll")) ? folder : null;
    }

    /// <summary>
    /// Where Windows would find one of the CUDA libraries: beside the backend
    /// itself, in the drop-in folder, in a toolkit install, or on PATH. Same
    /// order the loader uses once <see cref="UseCudaFolder"/> has
    /// run, so a "found" here means the load will find it too.
    /// </summary>
    private static string? LocateLibrary(string fileName, string backendFolder)
    {
        foreach (var folder in SearchFolders(backendFolder))
        {
            try
            {
                if (folder.Length > 0 && File.Exists(Path.Combine(folder, fileName))) return folder;
            }
            catch (Exception)
            {
                // A malformed PATH entry is not worth failing a diagnosis over.
            }
        }

        return null;
    }

    private static IEnumerable<string> SearchFolders(string backendFolder)
    {
        yield return backendFolder;
        yield return CudaFolder;

        var toolkit = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrEmpty(toolkit)) yield return Path.Combine(toolkit, "bin");

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            yield return entry.Trim().Trim('"');
        }
    }

    /// <summary>
    /// Put <see cref="CudaFolder"/> on the process's DLL search path, so
    /// libraries kept there are found when ggml's CUDA backend is loaded.
    /// Prepending to PATH rather than calling AddDllDirectory: whisper.cpp's
    /// backend is loaded by absolute path, and mixing the two Win32 search
    /// mechanisms is exactly the kind of subtlety that works on one machine
    /// and not the next. This is process-local — nothing outside VoxMark sees
    /// it, and nothing is written to the machine.
    ///
    /// Safe to call as often as you like, and worth calling whenever the
    /// folder might have changed: it does nothing when the folder is already
    /// on the path, and a folder chosen in Settings after the first probe
    /// would otherwise never be searched.
    /// </summary>
    public static void UseCudaFolder()
    {
        try
        {
            var folder = CudaFolder;
            if (!Directory.Exists(folder)) return;

            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (path.Contains(folder, StringComparison.OrdinalIgnoreCase)) return;

            Environment.SetEnvironmentVariable("PATH", folder + Path.PathSeparator + path);
        }
        catch (Exception)
        {
            // Without this the CUDA backend simply does not load and the CPU
            // one does — which is the behaviour we already have.
        }
    }

    /// <summary>
    /// Which native runtime actually got loaded, for the status lines and the
    /// Markdown. Only meaningful once a factory has been built — before that
    /// the loader has not run and there is nothing to report.
    /// </summary>
    public static string LoadedRuntimeLabel => RuntimeOptions.LoadedLibrary switch
    {
        null => "Not loaded",
        RuntimeLibrary.Cuda => "CUDA",
        RuntimeLibrary.Vulkan => "Vulkan",
        RuntimeLibrary.OpenVino => "OpenVINO",
        RuntimeLibrary.CoreML => "CoreML",
        RuntimeLibrary.Cpu or RuntimeLibrary.CpuNoAvx => "CPU",
        // A backend a later Whisper.net added — name it rather than claiming
        // nothing loaded, which would be the wrong thing to tell an operator
        // whose transcription is in fact running.
        // .Value is safe: the null arm above already matched. Without it the
        // compiler sees object.ToString()'s nullable return and warns.
        var other => other.Value.ToString(),
    };

    /// <summary>
    /// Threads for the engine that loaded: on the CPU the count the speed
    /// test found fastest, or the rule. On a GPU they only feed the card, so
    /// they stay clear of the recorder and the UI.
    /// </summary>
    public static int Threads => ThreadsFor(LoadedRuntimeLabel);

    public static int ThreadsFor(string engine) => engine != "CPU"
        ? Math.Max(1, Environment.ProcessorCount - 2)
        : SpeedStore.Load().Threads is > 0 and var measured
            ? measured
            : CpuTuning.Threads(CpuTuning.PhysicalCores(), Environment.ProcessorCount);

    /// <summary>
    /// The model path in a form whisper.cpp can open, or null when there is
    /// none.
    ///
    /// whisper.cpp decodes the path it is given as UTF-8 and throws a C++
    /// exception on anything that is not — which reaches .NET only as
    /// "External component has thrown an exception". Whisper.net 1.8.1
    /// marshals that path as ANSI, which on Korean Windows is CP949, so any
    /// path with Hangul in it (a Korean user name, or a Documents folder that
    /// OneDrive has moved to "OneDrive\문서") crashed the load. The app
    /// manifest makes the process's ANSI code page UTF-8, which fixes it at
    /// the root; this covers a Windows that ignored that setting, by falling
    /// back to the 8.3 short name, which is plain ASCII where the volume
    /// keeps one.
    /// </summary>
    public static string? NativeSafePath(string path)
    {
        if (GetACP() == Utf8CodePage || path.All(c => c < 128)) return path;

        var shortPath = new StringBuilder(1024);
        var length = GetShortPathName(path, shortPath, (uint)shortPath.Capacity);
        if (length == 0 || length >= shortPath.Capacity) return null;

        var candidate = shortPath.ToString();
        return candidate.All(c => c < 128) ? candidate : null;
    }

    private const uint Utf8CodePage = 65001;

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint bufferLength);

    /// <summary>
    /// What a live meeting with this model will be like here, from the speed
    /// test: null before it has run, or when the model simply keeps up.
    /// </summary>
    public static string? SpeedWarning(string modelPath, string? language)
    {
        var engine = PredictEngine(InspectGpu());
        if (FileOf(modelPath) is not { } file || SpeedOf(modelPath, engine) is not { } speed) return null;
        if (speed.Failed is { } failed)
            return "The speed test could not use " + file.Name + " on this PC: " + failed + ".";
        if (ModelChoice.LiveRtf(speed, file.Name, language) is not { } rtf || rtf <= CpuTuning.KeepsUpRtf) return null;

        var lost = ModelChoice.LostMinutesPerHour(rtf);
        var advice = ModelChoice.PickLive(FolderModels(), SpeedStore.Load(), engine, language) is { } better &&
                     better.Name != file.Name &&
                     ModelChoice.LiveRtf(SpeedOf(better.Path, engine), better.Name, language) <= CpuTuning.KeepsUpRtf
            ? " " + better.Name + " keeps up here: use it live, and " + file.Name + " as the Final pass model."
            : " A smaller model live and this one as the Final pass model avoids that.";
        return (lost >= 1
                   ? file.Name + " is too slow for live text on this PC: an hour-long meeting would lose about " +
                     lost.ToString("0") + " minutes of it. The MP3 is not affected."
                   : file.Name + " barely keeps up on this PC, so live text can lag or skip parts when other apps are busy.")
               + advice;
    }

    /// <summary>"ggml-small.en.bin" reads better in a header as "small.en".</summary>
    public static string ShortModelName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return name.StartsWith("ggml-", StringComparison.OrdinalIgnoreCase) ? name[5..] : name;
    }
}
