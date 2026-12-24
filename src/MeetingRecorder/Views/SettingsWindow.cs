using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MeetingRecorder.Controls;
using MeetingRecorder.Services;
using MeetingRecorder.Theme;

namespace MeetingRecorder.Views;

/// <summary>
/// The settings that belong to this PC rather than to one meeting: where
/// recordings are saved, the defaults a new setup starts from, which speech
/// model to use, and the diagnostics log.
///
/// They used to sit on the setup screen, which put a folder picker and a
/// diagnostics pane in front of an operator whose actual job at that moment
/// is to check the mic and start recording — and made the left pane taller
/// than the window. Setup keeps a read-only echo of each value with a link
/// back here, so nothing is hidden; it is just not in the way.
///
/// Changes apply as they are made. There is no OK/Cancel: every control here
/// is a single value with a visible effect, and a half-applied settings
/// screen is a worse failure than an immediate one.
/// </summary>
public sealed class SettingsWindow : ShellWindow
{
    private readonly TextBlock _sessionsRoot;
    private readonly TextBlock _disk;
    private readonly TextBlock _status;
    private readonly Dropdown _offset;
    private readonly Dropdown _bitrate;
    private readonly Dropdown _hotkeyScheme;
    private readonly TextBlock _hotkeyTable;
    private readonly TextBox _log;

#if !VOXMARK_LITE
    private readonly TextBlock _modelName;
    private readonly TextBlock _modelStatus;
    private readonly TextBlock _gpuStatus;
    private readonly TextBlock _speedStatus;
    private readonly TextBlock _cudaPath;
    private readonly Dropdown _language;
    private readonly Dropdown _engine;
    private readonly Dropdown _accuracy;
    private readonly TextBlock _englishModelName;
    private readonly TextBlock _finalModelName = Ui.Mono("—", 12.5, Palette.TextBodyBrush);
    private readonly Dropdown _englishMode;
    private readonly Dropdown _finalPass;
    private readonly TextBox _vocabulary;
    private readonly TextBox _corrections;
    private readonly Dropdown _dictionaryLanguage;
    private readonly TextBlock _dictionaryStatus;

    /// <summary>Which language's lists the two dictionary boxes are showing: "en" or "ko".</summary>
    private string _dictionaryList = "en";
#endif

    public SettingsWindow() : base("VoxMark — settings", 820, 760)
    {
        MinWidth = 640;
        MinHeight = 520;

        var settings = AppSettingsStore.Load();

        _sessionsRoot = Ui.Mono("—", 12.5, Palette.TextBodyBrush);
        _sessionsRoot.TextTrimming = TextTrimming.CharacterEllipsis;

        _disk = Ui.Mono("—", 12, Palette.TextMutedBrush);
        _status = Ui.Wrap("", 12, Palette.TextMutedBrush);

        _offset = new Dropdown("ChipButton") { MinHeight = 26 };
        _offset.SetItems(new (string, object)[]
        {
            ("−0.0 s", 0.0), ("−0.4 s", 0.4), ("−0.8 s", 0.8), ("−1.2 s", 1.2), ("−1.6 s", 1.6),
        });
        _offset.SelectionChanged += value =>
        {
            if (value is double seconds) Store(s => s.MarkStartOffsetSeconds = seconds);
        };

        _bitrate = new Dropdown("ChipButton") { MinHeight = 26 };
        _bitrate.SetItems(new (string, object)[]
        {
            ("96 kbps", 96), ("128 kbps", 128), ("192 kbps", 192),
        });
        _bitrate.SelectionChanged += value =>
        {
            if (value is int kbps)
            {
                Store(s => s.Mp3BitrateKbps = kbps);
                RefreshDisk();
            }
        };

        _log = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontFamily = Ui.MonoFont,
            FontSize = 11.5,
            Foreground = Palette.TextMutedBrush,
            MinHeight = 110,
        };

#if !VOXMARK_LITE
        WhisperRuntime.EnsureModelsFolder();
        var speech = TranscriptionSettingsStore.Load();

        _modelName = Ui.Mono("—", 12.5, Palette.TextBodyBrush);
        _modelName.TextTrimming = TextTrimming.CharacterEllipsis;
        _modelStatus = Ui.Wrap("", 11.5, Palette.TextMutedBrush);
        _gpuStatus = Ui.Wrap("", 11.5, Palette.TextMutedBrush);
        _speedStatus = Ui.Wrap("", 11.5, Palette.TextMutedBrush);
        SpeedTester.Changed += OnSpeedChanged;
        Closed += (_, _) =>
        {
            SpeedTester.Changed -= OnSpeedChanged;
            // A model, language or engine chosen here may be one nobody measured.
            SpeedTester.StartIfNeeded();
        };
        _cudaPath = Ui.Mono("—", 12.5, Palette.TextBodyBrush);
        _cudaPath.TextTrimming = TextTrimming.CharacterEllipsis;

        _language = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 160 };
        _language.SetItems(new (string, object)[]
        {
            ("Auto-detect", "auto"), ("English", "en"), ("Korean", "ko"), ("Japanese", "ja"),
            ("Chinese", "zh"), ("Spanish", "es"), ("French", "fr"), ("German", "de"),
        });
        _language.SelectionChanged += value =>
        {
            if (value is not string code) return;
            Speech(s => s.Language = code);
            // The automatic model depends on the language.
            RefreshModel();
        };
        _language.Select(speech.Language);
        _language.DisplayText = TranscriptionSettingsStore.LanguageName(speech.Language);

        _engine = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 220 };
        _engine.SetItems(new (string, object)[]
        {
            ("Auto — CUDA, then Vulkan, then CPU", "auto"),
            ("NVIDIA CUDA", "cuda"),
            ("Vulkan (any GPU)", "vulkan"),
            ("CPU only", "cpu"),
        });
        _engine.SelectionChanged += value =>
        {
            if (value is not string engine) return;
            Speech(s => s.Engine = engine);
            // The loader hears the order on the next Probe; the status line
            // below says whether that is now or at the next launch.
            WhisperRuntime.UseEngine(engine);
            RefreshModel();
        };
        _engine.Select(WhisperRuntime.EnginePreference);

        _accuracy = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 220 };
        _accuracy.SetItems(new (string, object)[]
        {
            ("Auto — best on a GPU, fast on a CPU", "auto"),
            ("Best — beam search, ~2× the work", "best"),
            ("Fast — greedy decoding", "fast"),
        });
        _accuracy.SelectionChanged += value =>
        {
            if (value is string accuracy) Speech(s => s.Accuracy = accuracy);
        };
        _accuracy.Select(string.IsNullOrWhiteSpace(speech.Accuracy) ? "auto" : speech.Accuracy.Trim().ToLowerInvariant());

        _englishModelName = Ui.Mono("—", 12.5, Palette.TextBodyBrush);
        _englishModelName.TextTrimming = TextTrimming.CharacterEllipsis;

        _englishMode = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 200 };
        _englishMode.SetItems(new (string, object)[] { ("Standard", "standard"), ("English accuracy", "english") });
        _englishMode.SelectionChanged += value =>
        {
            if (value is string mode) Speech(s => s.EnglishMode = mode);
        };
        _englishMode.Select(speech.EnglishMode == "english" ? "english" : "standard");

        _finalPass = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 200 };
        _finalPass.SetItems(new (string, object)[] { ("Off", "off"), ("Ask after the meeting", "ask"), ("Always", "auto") });
        _finalPass.SelectionChanged += value =>
        {
            if (value is string pass) Speech(s => s.FinalPass = pass);
        };
        _finalPass.Select(speech.FinalPass is "ask" or "auto" ? speech.FinalPass : "off");

        // The dictionary is kept per language, and the boxes show one
        // language at a time — the one this PC recognises by default first.
        _dictionaryList = TranscriptDictionary.ListFor(speech.Language) == "ko" ? "ko" : "en";

        _vocabulary = DictionaryBox();
        _corrections = DictionaryBox();
        _dictionaryStatus = Ui.Wrap("", 11.5, Palette.TextMutedBrush);

        _dictionaryLanguage = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 160 };
        _dictionaryLanguage.SetItems(new (string, object)[] { ("English", "en"), ("Korean", "ko") });
        _dictionaryLanguage.Select(_dictionaryList);
        _dictionaryLanguage.DisplayText = TranscriptDictionary.LanguageName(_dictionaryList);
        _dictionaryLanguage.SelectionChanged += value =>
        {
            if (value is not string list || list == _dictionaryList) return;
            // What was typed for the language being left is kept first.
            SaveDictionary();
            _dictionaryList = list;
            ShowDictionary();
        };
        ShowDictionary();

        // Saved when a field is left rather than per keystroke: a settings
        // write per character is wasteful, and leaving the box is the moment
        // the operator is done with it. Closing the window counts as leaving.
        _vocabulary.LostFocus += (_, _) => SaveDictionary();
        _corrections.LostFocus += (_, _) => SaveDictionary();
        Closing += (_, _) => SaveDictionary();
#endif

        _hotkeyScheme = new Dropdown("ChipButton") { MinHeight = 26, PopupMinWidth = 200 };
        _hotkeyScheme.SetItems(new (string, object)[]
        {
            ("Ctrl+Alt+digit", "ctrl-alt"), ("Alt+digit (older)", "alt"),
        });
        _hotkeyScheme.SelectionChanged += value =>
        {
            if (value is string scheme)
            {
                Store(s => s.HotkeyModifier = scheme);
                RefreshHotkeyTable();
            }
        };
        _hotkeyScheme.Select(settings.HotkeyModifier == "alt" ? "alt" : "ctrl-alt");
        _hotkeyScheme.DisplayText = settings.HotkeyModifier == "alt" ? "Alt+digit (older)" : "Ctrl+Alt+digit";
        _hotkeyTable = Ui.Mono("", 12, Palette.TextBodyBrush);
        RefreshHotkeyTable();

        _offset.Select(settings.MarkStartOffsetSeconds);
        _offset.DisplayText = "−" + settings.MarkStartOffsetSeconds.ToString("0.0") + " s";
        _bitrate.Select(settings.Mp3BitrateKbps);
        _bitrate.DisplayText = settings.Mp3BitrateKbps + " kbps";

        SetBody(BuildBody());

        RefreshSaveLocation(probe: true);
        RefreshLog();
#if !VOXMARK_LITE
        RefreshModel();
#endif

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            Close();
            e.Handled = true;
        };
    }

    // ----------------------------------------------------------------- layout

    private UIElement BuildBody()
    {
        // The padding lives on a Border inside the ScrollViewer rather than on
        // the ScrollViewer itself: ScrollViewer.Padding is not part of the
        // scroll extent, so the bottom of it is unreachable once the content
        // overflows — which is exactly how the Log ended up clipped on Setup.
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Padding = new Thickness(22), Child = BuildSections() },
        };

        var close = Ui.MakeButton("Close", "Esc", "AccentButton", (_, _) => Close());
        close.MinHeight = 40;

        // Which build is running, where a support question can find it.
        var version = Ui.Text(BuildProfile.VersionLine, 11.5, Palette.TextMutedBrush);
        version.VerticalAlignment = VerticalAlignment.Center;
        version.Margin = new Thickness(0, 0, 16, 0);

        var footerRow = Ui.Columns(0, _status, version, close);
        footerRow.Margin = new Thickness(22, 14, 22, 14);

        var footer = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0xE9, 0xE9, 0xED)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = Palette.ChromeBrush,
            Child = footerRow,
        };

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(scroller);
        return root;
    }

    private UIElement BuildSections()
    {
        var sections = new List<UIElement>
        {
            Heading("Save recordings to"),
            SaveLocationCard(),
            Heading("Recording defaults"),
            DefaultsCard(),
            Heading("Global shortcuts"),
            HotkeysCard(),
        };

#if !VOXMARK_LITE
        sections.Add(Heading("Speech recognition"));
        sections.Add(SpeechCard());
#endif

        sections.Add(Heading("Log"));
        sections.Add(LogCard());
        sections.Add(ResetCard());

        return Ui.Vertical(0, sections.ToArray());
    }

    private UIElement SaveLocationCard()
    {
        var browse = Ui.MakeButton("Browse…", null, "ChipButton", (_, _) => BrowseForSaveFolder());
        browse.Margin = new Thickness(10, 0, 0, 0);
        browse.VerticalAlignment = VerticalAlignment.Center;

        var reset = Ui.MakeButton("Reset", null, "LinkButton", (_, _) => ResetSaveFolder());
        reset.Margin = new Thickness(8, 0, 0, 0);
        reset.VerticalAlignment = VerticalAlignment.Center;

        var pathRow = Ui.Columns(0, _sessionsRoot, browse, reset);

        var note = Ui.Wrap(
            "Sessions already saved under a previous location won't move or show up in the " +
            "Library after switching — this redirects new meetings, it doesn't migrate old ones. " +
            "Reset goes back to Documents\\VoxMark\\Sessions.",
            11.5, Palette.TextMutedBrush);

        return Card(Ui.Vertical(8, pathRow, _disk, note));
    }

    private UIElement DefaultsCard()
    {
        var offsetRow = Ui.Columns(1,
            Ui.Text("Mark start offset", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _offset);

        var bitrateRow = Ui.Columns(1,
            Ui.Text("MP3 bitrate", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _bitrate);

        var note = Ui.Wrap(
            "A human presses the key after the speaker has already begun, so every mark start is " +
            "shifted back by the offset automatically. Both values seed a new meeting — a setup you " +
            "saved earlier keeps the values it was saved with, and a recording in progress is never " +
            "affected.",
            11.5, Palette.TextMutedBrush);
        note.Margin = new Thickness(0, 10, 0, 0);

        return Card(Ui.Vertical(0, Pad(offsetRow), Ui.Rule(), Pad(bitrateRow), note));
    }

    private UIElement HotkeysCard()
    {
        var schemeRow = Ui.Columns(1,
            Ui.Text("Marking keys", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _hotkeyScheme);

        var note = Ui.Wrap(
            "These work while another app has focus, during a recording. Alt+digit is often taken " +
            "by other apps and Alt+Shift switches the Windows input language, so Ctrl+Alt is the " +
            "default. A change applies from the next recording.",
            11.5, Palette.TextMutedBrush);
        note.Margin = new Thickness(0, 10, 0, 0);

        return Card(Ui.Vertical(0, Pad(schemeRow), Ui.Rule(), Pad(_hotkeyTable), note));
    }

    private void RefreshHotkeyTable()
    {
        var prefix = GlobalHotkeyService.Prefix;
        var refused = AppSettingsStore.Load().RefusedHotkeys;
        _hotkeyTable.Text =
            "Speakers 1–10      " + prefix + "1 … " + prefix + "0\n" +
            "Speakers 11–16     " + prefix + "Shift+1 … 6\n" +
            "Space (close) and Ctrl+Z (undo) work only while VoxMark has focus.\n\n" +
            (refused.Count == 0
                ? "Refused at the last recording: none"
                : "Refused at the last recording: " + string.Join(", ", refused));
    }

#if !VOXMARK_LITE
    private UIElement SpeechCard()
    {
        var browse = Ui.MakeButton("Browse…", null, "ChipButton", (_, _) => BrowseForModel());
        browse.Margin = new Thickness(10, 0, 0, 0);
        var automatic = Ui.MakeButton("Automatic", null, "LinkButton", (_, _) =>
        {
            Speech(s => s.ModelPath = "");
            RefreshModel();
        });
        automatic.Margin = new Thickness(8, 0, 0, 0);
        automatic.VerticalAlignment = VerticalAlignment.Center;
        automatic.ToolTip = "Let VoxMark use the best model in the Models folder that keeps up on this PC";

        var modelRow = Ui.Columns(0,
            Ui.Vertical(2, Ui.Text("Speech model", 13.5, Palette.TextBrush), _modelName),
            browse,
            automatic);

        var again = Ui.MakeButton("Measure again", null, "ChipButton", (_, _) => SpeedTester.StartOver());
        again.Margin = new Thickness(10, 0, 0, 0);
        again.VerticalAlignment = VerticalAlignment.Top;
        var speedRow = Ui.Columns(0,
            Ui.Vertical(4, Ui.Text("Speed on this PC", 13.5, Palette.TextBrush), _speedStatus),
            again);

        var englishBrowse = Ui.MakeButton("Browse…", null, "ChipButton", (_, _) => BrowseForModel(english: true));
        englishBrowse.Margin = new Thickness(10, 0, 0, 0);
        var englishClear = Ui.MakeButton("Clear", null, "LinkButton", (_, _) =>
        {
            Speech(s => s.EnglishModelPath = "");
            RefreshModel();
        });
        englishClear.Margin = new Thickness(8, 0, 0, 0);
        englishClear.VerticalAlignment = VerticalAlignment.Center;

        var englishModelRow = Ui.Columns(0,
            Ui.Vertical(2, Ui.Text("English accuracy model", 13.5, Palette.TextBrush), _englishModelName),
            englishBrowse,
            englishClear);

        var englishModeRow = Ui.Columns(1,
            Ui.Text("English meetings start in", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _englishMode);

        var finalBrowse = Ui.MakeButton("Browse…", null, "ChipButton", (_, _) => BrowseForModel(final: true));
        finalBrowse.Margin = new Thickness(10, 0, 0, 0);
        var finalClear = Ui.MakeButton("Clear", null, "LinkButton", (_, _) =>
        {
            Speech(s => s.FinalModelPath = "");
            RefreshModel();
        });
        finalClear.Margin = new Thickness(8, 0, 0, 0);
        finalClear.VerticalAlignment = VerticalAlignment.Center;
        _finalModelName.TextTrimming = TextTrimming.CharacterEllipsis;

        var finalModelRow = Ui.Columns(0,
            Ui.Vertical(2, Ui.Text("Final pass model", 13.5, Palette.TextBrush), _finalModelName),
            finalBrowse,
            finalClear);

        var finalPassRow = Ui.Columns(1,
            Ui.Text("Re-transcribe after recording", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _finalPass);

        var modeNote = Ui.Wrap(
            "Standard is the model above, for every language. English accuracy uses its own file " +
            "(for example ggml-distil-large-v3.5.bin) with longer live chunks, only for meetings in English — " +
            "a Korean or auto-detect meeting always runs Standard, and so does an English one when no English " +
            "model is set. Setup can change the mode per meeting.",
            11.5, Palette.TextMutedBrush);

        var languageRow = Ui.Columns(1,
            Ui.Text("Language", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _language);

        var engineRow = Ui.Columns(1,
            Ui.Text("Engine", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _engine);

        var accuracyRow = Ui.Columns(1,
            Ui.Text("Accuracy", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _accuracy);

        var dictionaryHeader = Ui.Columns(1,
            Ui.Text("Dictionary", 13.5, Palette.TextBrush),
            Ui.Filler(),
            _dictionaryLanguage);

        var vocabularyHint = Ui.Wrap(
            "Vocabulary — names, products and abbreviations to expect, one per line or comma-separated, " +
            "about a hundred words at most. Whisper is told it has already heard them, which makes those " +
            "spellings more likely; it is a nudge, not a guarantee. List only words you expect to hear in your " +
            "meetings: unrelated ones can make the text worse.",
            11.5, Palette.TextMutedBrush);

        var correctionsHint = Ui.Wrap(
            "Corrections — one per line, written  heard => correct  (for example  in video => NVIDIA). " +
            "Every time the recogniser produces the left side it is rewritten to the right side, and the " +
            "strip counts the fixes, so you can see the rule working. Use these for a word that keeps " +
            "coming back wrong. The export screen lists the corrections you typed during a meeting and " +
            "adds them here in one click.",
            11.5, Palette.TextMutedBrush);

        var vocabularyRow = Ui.Vertical(6,
            dictionaryHeader,
            vocabularyHint,
            _vocabulary,
            correctionsHint,
            _corrections,
            _dictionaryStatus);

        var cudaBrowse = Ui.MakeButton("Browse…", null, "ChipButton", (_, _) => BrowseForCudaFolder());
        cudaBrowse.Margin = new Thickness(10, 0, 0, 0);
        cudaBrowse.VerticalAlignment = VerticalAlignment.Center;

        var cudaReset = Ui.MakeButton("Reset", null, "LinkButton", (_, _) => ResetCudaFolder());
        cudaReset.Margin = new Thickness(8, 0, 0, 0);
        cudaReset.VerticalAlignment = VerticalAlignment.Center;

        var cudaRow = Ui.Columns(0,
            Ui.Vertical(2, Ui.Text("CUDA libraries", 13.5, Palette.TextBrush), _cudaPath),
            cudaBrowse,
            cudaReset);

        var note = Ui.Wrap(
            "The model is a file you supply — VoxMark never downloads one and makes no network calls. " +
            "Put two ggml .bin files into " + WhisperRuntime.ModelsFolder + " and leave both models on automatic: " +
            "for Korean and other languages ggml-large-v3-turbo-q8_0 and ggml-small-q8_0, for English " +
            "ggml-distil-large-v3.5 and ggml-small.en. VoxMark times them on this PC, uses the most accurate one " +
            "that keeps up during the meeting and the most accurate one of all when it transcribes the MP3 again. " +
            "A model you choose yourself is never replaced. " +
            "Whether a given meeting transcribes is still the toggle on the setup screen. " +
            "Engine: CUDA is the fastest and needs NVIDIA's CUDA 12 runtime; Vulkan runs on any current " +
            "NVIDIA, Intel or AMD GPU with just its display driver; the CPU always works. An engine chosen " +
            "after a meeting has transcribed in this session applies from the next launch. " +
            "The CUDA folder is only needed when NVIDIA's runtime is not installed on this PC: put " +
            "cudart64_12.dll, cublas64_12.dll and cublasLt64_12.dll in it and speech runs on the GPU. " +
            "They come to about 700 MB, so any drive will do — VoxMark only adds the folder to its " +
            "own search path and writes nothing there.",
            11.5, Palette.TextMutedBrush);
        note.Margin = new Thickness(0, 10, 0, 0);

        // Grouped: which files, how a meeting is recognised, what it is told, where it runs.
        return Card(Ui.Vertical(0,
            Sub("Models"), Pad(modelRow), Pad(_modelStatus, 4), Ui.Rule(), Pad(englishModelRow),
            Ui.Rule(), Pad(speedRow),
            Sub("Recognition"), Pad(languageRow), Ui.Rule(), Pad(englishModeRow), Pad(modeNote, 2), Ui.Rule(),
            Pad(accuracyRow), Ui.Rule(), Pad(finalPassRow), Ui.Rule(), Pad(finalModelRow),
            Sub("Dictionary"), Pad(vocabularyRow, 10),
            Sub("Engine"), Pad(engineRow), Pad(_gpuStatus, 4), Ui.Rule(), Pad(cudaRow), note));
    }
#endif

    private UIElement LogCard()
    {
        var copy = Ui.MakeButton("Copy", null, "GhostButton", (_, _) =>
        {
            if (_log.Text.Length > 0) Clipboard.SetText(_log.Text);
        });
        copy.VerticalAlignment = VerticalAlignment.Center;

        var header = Ui.Columns(0,
            Ui.Wrap("Diagnostics from a failed folder creation appear here, copyable.",
                    11.5, Palette.TextMutedBrush),
            copy);

        return Card(Ui.Vertical(8, header, Ui.Well(_log, new Thickness(8), 6)));
    }

    private UIElement ResetCard()
    {
        var reset = Ui.MakeButton("Reset app settings", null, "DangerButton", (_, _) => ResetEverything());
        reset.MinHeight = 36;
        reset.HorizontalAlignment = HorizontalAlignment.Left;

        var note = Ui.Wrap(
            "Puts the save location, the offset and the bitrate back to their defaults. Your presets, " +
            "saved setups, recordings and Markdown files are not touched.",
            11.5, Palette.TextMutedBrush);

        var card = Card(Ui.Vertical(10, note, reset));
        card.Margin = new Thickness(0, 20, 0, 0);
        return card;
    }

    private static Border Card(UIElement child)
    {
        var card = Ui.Card(child, new Thickness(14));
        card.Margin = new Thickness(0, 0, 0, 20);
        return card;
    }

    private static FrameworkElement Heading(string text)
    {
        var label = Ui.Section(text);
        label.Margin = new Thickness(0, 0, 0, 10);
        return label;
    }

    private static FrameworkElement Sub(string text)
    {
        var label = Ui.Text(text.ToUpperInvariant(), 10.5, Palette.TextMutedBrush);
        label.Margin = new Thickness(0, 14, 0, 2);
        return label;
    }

    private static FrameworkElement Pad(FrameworkElement element, double vertical = 9)
    {
        element.Margin = new Thickness(0, vertical, 0, vertical);
        return element;
    }

    // ------------------------------------------------------------ save location

    /// <summary>
    /// Point new sessions at a folder the operator picks. Write-probed through
    /// the same retrying create an actual session folder would get, so a folder
    /// that turns out to be just as broken as the default is reported here —
    /// with the full diagnostic in the Log — rather than silently accepted and
    /// only discovered at Start.
    /// </summary>
    private void BrowseForSaveFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where VoxMark saves recordings",
        };

        try
        {
            if (Directory.Exists(AppPaths.SessionsRoot)) dialog.InitialDirectory = AppPaths.SessionsRoot;
        }
        catch (Exception)
        {
            // An unreadable current folder is not worth failing the dialog over.
        }

        if (dialog.ShowDialog(this) != true) return;

        var chosen = dialog.FolderName;
        try
        {
            AppPaths.CreateDirectory(chosen);
        }
        catch (Exception ex)
        {
            var hint = AppPaths.OneDriveHint(chosen);
            AppPaths.Note("Could not use \"" + chosen + "\" as the save location.\n" +
                          ex.GetType().Name + ": " + ex.Message +
                          (hint.Length > 0 ? "\n" + hint : ""));
            RefreshLog();
            Say("That folder could not be used — see the Log below.", Palette.RecBrush);
            return;
        }

        Store(s => s.SessionsRoot = chosen);
        RefreshSaveLocation();
        Say("New recordings will be saved to " + chosen, Palette.GoodBrush);
    }

    private void ResetSaveFolder()
    {
        Store(s => s.SessionsRoot = "");
        RefreshSaveLocation(probe: true);
        Say("Back to the default save location.", Palette.GoodBrush);
    }

    /// <summary>
    /// Show the current location and what fits in it. <paramref name="probe"/>
    /// also tries to create it, which is what makes the readout honest about a
    /// path that no longer works — but it is the retrying create, so it is
    /// asked for only where the location may actually have changed, never on
    /// an unrelated redraw.
    /// </summary>
    private void RefreshSaveLocation(bool probe = false)
    {
        var path = AppPaths.SessionsRoot;
        _sessionsRoot.Text = path;
        _sessionsRoot.ToolTip = path;

        if (probe)
        {
            try
            {
                AppPaths.CreateDirectory(path);
            }
            catch (Exception ex)
            {
                AppPaths.Note("The save location \"" + path + "\" could not be created.\n" +
                              ex.GetType().Name + ": " + ex.Message + "\n" + AppPaths.OneDriveHint(path));
                RefreshLog();
                Say("That save location cannot be used — see the Log below.", Palette.RecBrush);
            }
        }

        RefreshDisk();
    }

    private void RefreshDisk() =>
        _disk.Text = DiskInfo.Describe(AppPaths.SessionsRoot, AppSettingsStore.Load().Mp3BitrateKbps);

    // ------------------------------------------------------------------ speech

#if !VOXMARK_LITE
    /// <summary>Pick a model file by hand, for anyone not using the Models folder.</summary>
    private void BrowseForModel(bool english = false, bool final = false)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a whisper speech model",
            Filter = "Whisper ggml model (*.bin)|*.bin|All files (*.*)|*.*",
            CheckFileExists = true,
        };

        try
        {
            if (Directory.Exists(WhisperRuntime.ModelsFolder))
            {
                dialog.InitialDirectory = WhisperRuntime.ModelsFolder;
            }
        }
        catch (Exception)
        {
            // An unreadable folder is not worth failing the dialog over.
        }

        if (dialog.ShowDialog(this) != true) return;

        if (final) Speech(s => s.FinalModelPath = dialog.FileName);
        else if (english) Speech(s => s.EnglishModelPath = dialog.FileName);
        else Speech(s => s.ModelPath = dialog.FileName);
        RefreshModel();
    }

    /// <summary>A measurement started or ended, on a thread-pool thread.</summary>
    private void OnSpeedChanged() => Dispatcher.InvokeAsync(RefreshModel);

    /// <summary>One line per model: how it does live here, in minutes of text rather than ratios.</summary>
    private void RefreshSpeed(TranscriptionSettingsStore.Settings settings)
    {
        var profile = SpeedStore.Load();
        var lines = new List<string>();
        foreach (var model in WhisperRuntime.KnownModels(settings).OrderBy(m => m.Size))
        foreach (var engine in new[] { "CUDA", "Vulkan", "CPU" })
        {
            if (profile.Find(model, engine) is not { } speed) continue;
            var rtf = ModelChoice.LiveRtf(speed, model.Name, settings.Language);
            if (speed.Failed is null && rtf is null) continue;
            var lost = rtf is { } value ? ModelChoice.LostMinutesPerHour(value) : 0;
            lines.Add(WhisperRuntime.ShortModelName(model.Name) + " · " + engine + " · " + (speed.Failed is { } why
                ? "not used: " + why
                : rtf <= CpuTuning.KeepsUpRtf ? "keeps up live (" + (rtf!.Value * 60).ToString("0") + " s per minute)"
                : lost < 1 ? "barely keeps up live"
                : "too slow live, loses about " + lost.ToString("0") + " min of an hour"));
        }

        if (SpeedTester.Current is { } current) lines.Add("Measuring " + current + "…");
        _speedStatus.Text = lines.Count > 0
            ? string.Join("\n", lines)
            : "Not measured yet. VoxMark times each model in the background while nothing is recording.";
    }

    private void RefreshModel()
    {
        var settings = TranscriptionSettingsStore.Load();
        RefreshSpeed(settings);
        var model = WhisperRuntime.ResolveModel(settings.ModelPath, settings.Language);
        if (string.IsNullOrWhiteSpace(settings.EnglishModelPath))
        {
            _englishModelName.Text = "Not set — English meetings run Standard";
            _englishModelName.Foreground = Palette.TextMutedBrush;
        }
        else
        {
            var english = WhisperRuntime.ResolveModel(settings.EnglishModelPath, "en");
            _englishModelName.Text = english.IsUsable ? english.Name : english.Name + " — " + english.Problem;
            _englishModelName.Foreground = english.IsUsable ? Palette.AccentTextBrush : Palette.WarnBrush;
        }

        if (string.IsNullOrWhiteSpace(settings.FinalModelPath))
        {
            _finalModelName.Text = "Automatic — the most accurate model in the Models folder";
            _finalModelName.Foreground = Palette.TextMutedBrush;
        }
        else
        {
            var final = WhisperRuntime.ResolveModel(settings.FinalModelPath, settings.Language);
            _finalModelName.Text = final.IsUsable ? final.Name : final.Name + " — " + final.Problem;
            _finalModelName.Foreground = final.IsUsable ? Palette.AccentTextBrush : Palette.WarnBrush;
        }

        _modelName.Text = model.Path.Length == 0 ? "None found"
            : model.Name + (string.IsNullOrWhiteSpace(settings.ModelPath) ? "  (automatic)" : "");
        _modelName.Foreground = model.IsUsable ? Palette.AccentTextBrush : Palette.TextMutedBrush;

        // LoadedRuntimeLabel is deliberately not shown here: nothing has built
        // a factory yet on this screen, so it would read "not loaded" beside a
        // model that is in fact ready.
        var trouble = model.Problem ?? model.Warning ?? WhisperRuntime.SpeedWarning(model.Path, settings.Language);
        _modelStatus.Text = trouble ??
            "Ready — turn Live transcription on for a meeting and the words are recognised on this PC.";
        _modelStatus.Foreground = trouble is null ? Palette.TextMutedBrush : Palette.WarnBrush;

        // Which engine this PC will use, on the other hand, *is* knowable
        // without a factory: it is a question about files on disk. It belongs
        // here because it is a property of the machine, and because a CPU
        // fallback costs about a five-fold slowdown that the operator can
        // often fix once and never think about again.
        var gpu = WhisperRuntime.InspectGpu();
        if (gpu.CudaFixable) WhisperRuntime.EnsureCudaFolder();

        // Amber only when this PC is about to run slower than it could:
        // a CPU forecast with a GPU engine available, or Vulkan standing in
        // for a CUDA the operator could install. A CPU chosen on purpose is
        // the operator's business and is not nagged about.
        var predicted = WhisperRuntime.PredictEngine(gpu);
        var slower = predicted == "CPU"
            ? WhisperRuntime.EnginePreference != "cpu" && (gpu.CudaFixable || gpu.VulkanReady)
            : predicted == "Vulkan" && gpu.CudaFixable;

        _gpuStatus.Text = WhisperRuntime.GpuSummary(gpu);
        _gpuStatus.Foreground = slower ? Palette.WarnBrush : Palette.TextMutedBrush;

        _cudaPath.Text = WhisperRuntime.CudaFolder + (WhisperRuntime.CudaFolderIsCustom ? "" : "  (default)");
        _cudaPath.Foreground = Directory.Exists(WhisperRuntime.CudaFolder)
            ? Palette.TextBodyBrush
            : Palette.TextMutedBrush;
    }

    /// <summary>
    /// Point the CUDA libraries somewhere else. Those three files are about
    /// 700 MB, and a machine whose C: drive is tight has every reason to keep
    /// them on another one — the same argument that made the save location
    /// settable, and the same shape of control.
    /// </summary>
    private void BrowseForCudaFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the folder holding the CUDA 12 libraries",
        };

        try
        {
            if (Directory.Exists(WhisperRuntime.CudaFolder)) dialog.InitialDirectory = WhisperRuntime.CudaFolder;
        }
        catch (Exception)
        {
            // An unreadable current folder is not worth failing the dialog over.
        }

        if (dialog.ShowDialog(this) != true) return;

        Speech(s => s.CudaPath = dialog.FolderName);
        ForgetCudaSpeed();

        // On the search path immediately, so the status line below reports
        // what the next recording will actually find rather than what the
        // folder held when this window opened.
        WhisperRuntime.UseCudaFolder();
        RefreshModel();

        var ready = WhisperRuntime.InspectGpu().CudaReady;
        Say(ready
            ? "Found the CUDA libraries — speech recognition will use the GPU."
            : "Saved. That folder does not hold the three CUDA libraries yet — see the line above.",
            ready ? Palette.GoodBrush : Palette.WarnBrush);
    }

    /// <summary>Other libraries may load where the last ones did not.</summary>
    private static void ForgetCudaSpeed() => SpeedStore.Update(p => p.Entries.RemoveAll(e => e.Engine == "CUDA"));

    private void ResetCudaFolder()
    {
        Speech(s => s.CudaPath = "");
        ForgetCudaSpeed();
        WhisperRuntime.UseCudaFolder();
        RefreshModel();
        Say("Back to " + WhisperRuntime.DefaultCudaFolder + ".", Palette.GoodBrush);
    }

    private static TextBox DictionaryBox() => new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontSize = 12.5,
        MinHeight = 64,
        MaxHeight = 140,
    };

    /// <summary>Put the selected language's lists in the boxes, read fresh — the export screen adds to them too.</summary>
    private void ShowDictionary()
    {
        var speech = TranscriptionSettingsStore.Load();
        _vocabulary.Text = TranscriptDictionary.VocabularyFor(speech, _dictionaryList);
        _corrections.Text = TranscriptDictionary.CorrectionsFor(speech, _dictionaryList);
        RefreshDictionaryStatus();
    }

    private void SaveDictionary()
    {
        var vocabulary = _vocabulary.Text ?? "";
        var corrections = _corrections.Text ?? "";

        var saved = TranscriptionSettingsStore.Load();
        if (vocabulary != TranscriptDictionary.VocabularyFor(saved, _dictionaryList) ||
            corrections != TranscriptDictionary.CorrectionsFor(saved, _dictionaryList))
        {
            var list = _dictionaryList;
            Speech(s => TranscriptDictionary.Set(s, list, vocabulary, corrections));
        }

        RefreshDictionaryStatus();
    }

    /// <summary>
    /// Read the boxes back as the recogniser will: how many terms and how
    /// many rules were understood. A correction typed without its "=>" is
    /// otherwise silently not a correction.
    /// </summary>
    private void RefreshDictionaryStatus()
    {
        var (terms, rules) = TranscriptDictionary.Measure(_vocabulary.Text, _corrections.Text);
        var name = TranscriptDictionary.LanguageName(_dictionaryList);
        _dictionaryStatus.Text =
            name + ": " + terms + (terms == 1 ? " term, " : " terms, ") +
            rules + (rules == 1 ? " correction" : " corrections") + " understood. Used when the meeting's " +
            "language is " + name + "; a meeting set to Auto-detect or another language gets both lists. " +
            "Changes apply from the next meeting.";
    }

    /// <summary>Read-modify-write, so one field never clears the others.</summary>
    private void Speech(Action<TranscriptionSettingsStore.Settings> change)
    {
        var settings = TranscriptionSettingsStore.Load();
        change(settings);
        if (TranscriptionSettingsStore.Save(settings) is { } why) Say(why, Palette.RecBrush);
    }
#endif

    // ------------------------------------------------------------------ shared

    private void ResetEverything()
    {
        var answer = MessageBox.Show(
            "Put the save location, mark offset and MP3 bitrate back to their defaults?\n\n" +
            "Your presets, saved setups and recordings are not touched.",
            "VoxMark", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        AppSettingsStore.Save(new AppSettingsStore.Settings());

        var defaults = new AppSettingsStore.Settings();
        _offset.Select(defaults.MarkStartOffsetSeconds);
        _offset.DisplayText = "−" + defaults.MarkStartOffsetSeconds.ToString("0.0") + " s";
        _bitrate.Select(defaults.Mp3BitrateKbps);
        _bitrate.DisplayText = defaults.Mp3BitrateKbps + " kbps";

        RefreshSaveLocation(probe: true);
        Say("App settings reset.", Palette.GoodBrush);
    }

    /// <summary>Read-modify-write, so one field never clears the others.</summary>
    private void Store(Action<AppSettingsStore.Settings> change)
    {
        var settings = AppSettingsStore.Load();
        change(settings);
        AppSettingsStore.Save(settings);
    }

    private void RefreshLog()
    {
        _log.Text = AppPaths.Diagnostics.Count == 0
            ? "No issues yet"
            : string.Join("\n\n", AppPaths.Diagnostics);
        _log.CaretIndex = _log.Text.Length;
        _log.ScrollToEnd();
    }

    private void Say(string message, Brush colour)
    {
        _status.Text = message;
        _status.Foreground = colour;
    }
}
