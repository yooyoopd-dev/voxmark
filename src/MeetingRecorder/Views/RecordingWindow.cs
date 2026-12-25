using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using MeetingRecorder.Controls;
using MeetingRecorder.Models;
using MeetingRecorder.Services;
using MeetingRecorder.Theme;

namespace MeetingRecorder.Views;

/// <summary>
/// S3 · Recording, with S4 growing from its own bottom edge — design guide
/// sections 04 to 06.
///
/// The first principle the whole screen is built around: the operator is
/// also a participant. They will look away, mis-click and forget to close a
/// mark, so recording never stops for any reason and every mistake is
/// repairable in under three seconds without leaving this screen. There is
/// no route out except Stop, and Stop always asks once.
/// </summary>
public sealed class RecordingWindow : ShellWindow
{
    /// <summary>
    /// The height budget. Adding the transcript strip does not steal from the
    /// timecode, the tiles' legibility or the Stop button — it is paid for
    /// out of the live waveform's slack and the collapsed dock's chrome, and
    /// the numbers live together here so that stays checkable.
    ///
    /// The three wave heights are the same 1.5x scale-up of one another
    /// throughout — compact and expanded stay proportionally smaller than
    /// tall — so the tile grid's own scroller is what absorbs the extra
    /// height rather than the timecode or the dock.
    /// </summary>
    // Waveform 10% shorter than it was, and the minimap half its old height:
    // both were sized before the transcript strip grew to five lines, and the
    // speaker grid is what has to stop scrolling at the default window size.
    private const double TallWaveHeight = 178;
    private const double CompactWaveHeight = 146;
    private const double ExpandedWaveHeight = 97;

    /// <summary>The minimap lane. Half its former 38px — it is a locator, not a display.</summary>
    private const double MinimapHeight = 19;
    private const double CollapsedDockHeight = 232;
    private const double CompactCollapsedDockHeight = 150;
    private const double ExpandedDockHeight = 380;

    private readonly RecordingSession _session;
    private readonly AudioCaptureService _capture;
    private readonly MarkingEngine _marking;
    private readonly MarkJournal _journal;
    private readonly GlobalHotkeyService _hotkeys = new();
    private readonly ToastWindow _toast = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly ConcurrentQueue<WaveSlice> _slices = new();

    /// <summary>
    /// Recognised lines handed over from the worker thread and drained on the
    /// UI timer — the same arrangement as <see cref="_slices"/>, and for the
    /// same reason: nothing in the UI gets to sit on a background thread.
    /// </summary>
    private readonly ConcurrentQueue<TranscriptSegment> _recognised = new();
    private readonly Dictionary<int, SpeakerTile> _tiles = new();

    private readonly Ellipse _recDot;
    private readonly TextBlock _clock;
    private readonly TextBlock _markCount;
    private readonly TextBlock _speakingNow;
    private readonly TextBlock _inputName;
    private readonly TextBlock _diskWritten;
    private readonly TextBlock _droppedLabel;
    private readonly TextBlock _partLabel;
    private readonly Button _pauseButton;
    private readonly WaveformView _waveform;
    private readonly Border _waveWell;
    private readonly BlockLaneView _minimap;
    private readonly TextBlock _minimapClock;
    private readonly UniformGrid _tileGrid = new();
    private readonly TextBlock _speakersHeading;
    private readonly TextBlock _rosterHint;
    private readonly Border _addStrip;
    private readonly TextBox _addName;
    private readonly TextBox _addRole;
    private readonly Border _confirmBanner;
    private readonly TextBlock _confirmText;
    private readonly Border _noticeBanner;
    private readonly TextBlock _noticeText;
    private readonly MarksDock _dock;
    private readonly Border _dockHost;

    /// <summary>
    /// The rename / remove card, shown over the tile it belongs to. A popup
    /// rather than a dialog for the same reason the dock has no modals
    /// (section 06): the recording UI never disappears, and nothing here can
    /// block the operator from marking the next speaker — Esc or a click
    /// elsewhere dismisses it, and the global hotkeys keep working while it
    /// is open.
    /// </summary>
    private readonly Popup _cardPopup = new()
    {
        Placement = PlacementMode.Center,
        StaysOpen = false,
        AllowsTransparency = true,
        PopupAnimation = PopupAnimation.Fade,
    };

    /// <summary>
    /// The live transcript strip and its header. Present only when speech
    /// recognition is actually running: an empty strip would cost the speaker
    /// grid height for nothing.
    ///
    /// The explicit nulls are for the Lite build, which never assigns any of
    /// these — without them the compiler warns four times on every Lite
    /// publish about fields that are deliberately absent there.
    /// </summary>
    private readonly TranscriptView? _transcriptView = null;
    private readonly TextBlock? _transcriptStatus = null;
    private readonly UIElement? _transcriptRow = null;
    private readonly TranscriptStore? _transcriptStore = null;
#if !VOXMARK_LITE
    private readonly TranscriptionService? _transcription;
#endif

    /// <summary>True when the transcript strip is on screen and the layout paid for it.</summary>
    private readonly bool _compactLayout;

#if !VOXMARK_LITE
    /// <summary>
    /// Holds a one-off transcription message on screen for a few seconds. The
    /// tick rewrites that status ten times a second, so without this a
    /// "couldn't recognise that chunk" would be gone before it was read.
    /// </summary>
    private DateTime _transcriptNoticeUntil = DateTime.MinValue;
#endif

    private bool _awaitingStopConfirm;
    private bool _stopping;

    // ------------------------------------------------------------ mini mode
    // The same window, folded down to a status line, a half-height transcript
    // and a row of key chips, so recording, marking, the hotkeys and the
    // strip carry on untouched. Everything else is hidden, not rebuilt.

    private const double MiniMinWidth = 420;
    private const double MiniDefaultWidth = 600;

    private readonly List<UIElement> _fullOnly = new();
    private readonly MiniKeyBar _miniKeys = new();
    private Border _miniStatus = null!;
    private Border _miniKeysHost = null!;
    private readonly Ellipse _miniDot = new() { Width = 9, Height = 9, Fill = Palette.RecBrush, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _miniClock = Ui.Mono("00:00:00", 14, Palette.TextBrush);
    private readonly TextBlock _miniSpeaking = Ui.Text("nobody", 12.5, Palette.TextMutedBrush);
    private Button _miniWarn = null!;
    private Button _miniPin = null!;
    private bool _isMini;
    private bool _noticeShown;
    private Rect _fullBounds = Rect.Empty;
    private WindowState _fullState;
    private DateTime? _pausedAt;
    private double _lastSavedAt;
    private double _blinkPhase;

    public RecordingWindow(RecordingSession session, int deviceNumber)
        : base("VoxMark — " + session.Title, 1360, 860)
    {
        _session = session;

        // Section 05: minimum window 1180 × 760. Below that the app refuses
        // to shrink further.
        MinWidth = 1180;
        MinHeight = 760;

        _capture = new AudioCaptureService(session.Options.Mp3BitrateKbps);
        _marking = new MarkingEngine(session.Options);
        _journal = new MarkJournal(session.JournalPath);
        _marking.Journal = _journal;
        _marking.SpeakerNameResolver = slot => session.SpeakerForSlot(slot)?.Name ?? ("Slot " + (slot + 1));

        _recDot = new Ellipse
        {
            Width = 11,
            Height = 11,
            Fill = Palette.RecBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
            Effect = new DropShadowEffect { Color = Palette.Rec, BlurRadius = 12, ShadowDepth = 0, Opacity = 1 },
        };

        _clock = new TextBlock
        {
            Text = "00:00:00",
            FontFamily = Ui.MonoFont,
            // 26, not the 38 it was. The clock was the tallest thing in the
            // header by a wide margin — 50 of its 78 pixels — so the strip
            // could not lose height without it. At 26 the header is set by
            // its 36px buttons instead, which is the right floor: Stop and
            // Pause are pressed mid-meeting and have to stay easy targets.
            FontSize = 26,
            Foreground = Palette.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _markCount = StatValue("0");
        _speakingNow = StatValue("nobody");
        _inputName = StatValue(session.InputDeviceName);
        _diskWritten = StatValue("0.0 MB");
        _droppedLabel = Ui.Text("", 12, Palette.WarnBrush);
        _partLabel = Ui.Text("", 12, Palette.AccentTextBrush);

        _pauseButton = Ui.MakeButton("⏸ Pause", "Ctrl+P", "GhostButton", (_, _) => TogglePause());

        _waveform = new WaveformView { Cursor = Cursors.Cross };
        _waveform.Clicked += ArmCorrectionPoint;
        _waveWell = Ui.Well(_waveform, new Thickness(0), 8);
        // Set for real in BuildBody, once it is known whether the transcript
        // strip is taking a slice of this screen's height.
        _waveWell.Height = TallWaveHeight;

        _minimap = new BlockLaneView { AllowTwoRows = session.Options.AllowOverlappingMarks, IsInteractive = true };
        _minimap.Scrubbed += ArmCorrectionPoint;
        _minimapClock = Ui.Mono("00:00:00 / whole session", 11, Palette.TextMutedBrush);

        _speakersHeading = Ui.Section("Speakers · " + session.Speakers.Count + " of " + Speaker.MaxSpeakers);
        _rosterHint = Ui.Text(
            "Keyboard is the primary control; clicking a tile is the same action. Opening a new speaker closes the previous one.",
            12, Palette.TextMutedBrush);

        _addName = InlineField("Title");
        _addRole = InlineField("Sub title");
        _addStrip = BuildAddStrip();

        _confirmText = Ui.Text("", 14, Palette.RecTextBrush);
        _confirmBanner = Ui.Card(_confirmText, new Thickness(14, 10, 14, 10), Palette.RecBrush);
        _confirmBanner.Visibility = Visibility.Collapsed;
        _confirmBanner.Margin = new Thickness(20, 12, 20, 0);

        _noticeText = Ui.Wrap("", 12.5, Palette.TextSecondaryBrush);
        _noticeBanner = Ui.Card(_noticeText, new Thickness(14, 10, 14, 10), Palette.WarnBrush);
        _noticeBanner.Visibility = Visibility.Collapsed;
        _noticeBanner.Margin = new Thickness(20, 12, 20, 0);

        _dock = new MarksDock(_marking, _session);
        _dockHost = new Border { Child = _dock };
        _dock.LayoutChanged += OnDockLayoutChanged;

#if !VOXMARK_LITE
        // Built before the body, because whether it starts at all decides how
        // much height the waveform, the dock and the tiles get.
        if (session.Options.TranscriptionEnabled)
        {
            _transcription = new TranscriptionService(session.Options);
            _transcriptView = new TranscriptView();
            _transcriptView.TextEdited += OnTranscriptEdited;
            _transcriptView.LineDeleted += OnTranscriptLineDeleted;
            _transcriptView.LinesMerged += OnTranscriptLinesMerged;
            // The size is this PC's habit, kept across meetings; applying it
            // here, before the body is built, means the grid is laid out for
            // it from the first frame rather than jumping after one.
            _transcriptView.SetExpanded(AppSettingsStore.Load().TranscriptStripExpanded, announce: false);
            _transcriptView.ExpandedChanged += expanded =>
            {
                try
                {
                    var settings = AppSettingsStore.Load();
                    settings.TranscriptStripExpanded = expanded;
                    AppSettingsStore.Save(settings);
                }
                catch (Exception ex)
                {
                    AppPaths.Note("Could not remember the transcript strip size: " + ex.Message);
                }
            };
            _transcriptStatus = Ui.Text("Starting…", 11, Palette.TextMutedBrush);
            // Anything long enough to need more room than this belongs in the
            // notice banner, which is where the real failures already go.
            _transcriptStatus.MaxWidth = 200;
            _transcriptStatus.TextWrapping = TextWrapping.Wrap;
            _transcriptRow = BuildTranscriptRow();
            try
            {
                _transcriptStore = new TranscriptStore(session.LiveTranscriptPath);
            }
            catch (Exception)
            {
                // Losing the journal costs the text after a crash, not the
                // text on screen and certainly not the recording.
            }
        }
#endif

        _compactLayout = _transcriptRow is not null;
        _dockHost.MaxHeight = _compactLayout ? CompactCollapsedDockHeight : CollapsedDockHeight;

        SetBody(BuildBody());
        BuildTiles();

        _marking.Changed += OnMarkingChanged;
        _marking.Notice += message => _dock.ShowNotice(message, true);

        _capture.SlicesAvailable += OnSlices;
        _capture.DeviceChanged += OnDeviceChanged;
        _capture.PartRolled += OnPartRolled;

        _timer.Tick += (_, _) => Tick();

        // The close button minimises instead of quitting: section 08 says the
        // window close is not an exit while recording.
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseLeftButtonDown += OnPreviewMouseDown;
        Activated += (_, _) => _toast.HideNow();

        // A popup lives in its own window, so it would otherwise stay on
        // screen after this one is minimised into the background — with the
        // tile it belongs to nowhere in sight.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) CloseCardPopup();
            // The mini window has a fixed height; Win+Up must not blow it up.
            if (_isMini && WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        };

        // Shrinking the window (restore from maximised) can leave the strip
        // taller than the space now left, squeezing the grid to 0px — and a
        // 0px grid fires no SizeChanged, so the strip never gives it back.
        // Drop to the minimum and refit once layout has settled.
        SizeChanged += (_, e) =>
        {
            if (_isMini)
            {
                // Chips wrap with the width, so the height follows it.
                if (e.WidthChanged) Dispatcher.InvokeAsync(FitMiniHeight, System.Windows.Threading.DispatcherPriority.Loaded);
                return;
            }
            if (_transcriptView is null) return;
            _transcriptView.SetFitHeight(TranscriptView.StripHeight);
            Dispatcher.InvokeAsync(FitTranscriptToGrid, System.Windows.Threading.DispatcherPriority.Loaded);
        };

        SourceInitialized += (_, _) => StartRecording(deviceNumber);
    }

    // ----------------------------------------------------------------- layout

    private UIElement BuildBody()
    {
        var stats = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stats.Children.Add(Stat("Marks", _markCount));
        stats.Children.Add(Stat("Speaking now", _speakingNow));
        stats.Children.Add(Stat("Input", _inputName));
        stats.Children.Add(Stat("Written to disk", _diskWritten));
        stats.Children.Add(_partLabel);
        stats.Children.Add(_droppedLabel);
        stats.Margin = new Thickness(24, 0, 0, 0);

        var undo = Ui.MakeButton("↺ Undo", "Ctrl+Z", "GhostButton", (_, _) =>
        {
            if (!_marking.Undo()) _dock.ShowNotice("Nothing left to undo", false);
        });
        undo.Margin = new Thickness(0, 0, 10, 0);
        _pauseButton.Margin = new Thickness(0, 0, 10, 0);

        var stop = Ui.MakeButton("■ Stop", "Esc", "DangerButton", (_, _) =>
        {
            if (_awaitingStopConfirm) ConfirmStop();
            else BeginStopConfirm();
        });

        // Before Undo and kept narrow: the header's stats column is the star
        // one and gives up whatever width this takes.
        var mini = Ui.MakeButton("▭", "Ctrl+M", "GhostButton", (_, _) => SetMiniMode(true));
        mini.Margin = new Thickness(0, 0, 10, 0);
        mini.Focusable = false;
        mini.ToolTip = "Mini mode — only the transcript and the speaker keys, in a small window";

        var clockGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        clockGroup.Children.Add(_recDot);
        clockGroup.Children.Add(_clock);

        var header = Ui.Columns(2, clockGroup, stats, Ui.Filler(), mini, undo, _pauseButton, stop);
        header.Margin = new Thickness(20, 10, 20, 8);

        var headerRule = new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromArgb(0x12, 0xE9, 0xE9, 0xED)),
        };

        var minimapRow = Ui.Columns(1,
            Fixed(Ui.Section("Minimap"), 64),
            Ui.Well(_minimap, new Thickness(0), 6),
            PadLeft(_minimapClock, 10));
        minimapRow.Margin = new Thickness(20, 4, 20, 0);
        if (minimapRow.Children[1] is FrameworkElement lane) lane.Height = MinimapHeight;

        var addSpeaker = Ui.MakeButton("＋ Add speaker", "Ctrl+N", "LinkButton", (_, _) => ShowAddStrip());

        var speakersHeader = Ui.Columns(2, PadRight(_speakersHeading, 12), _rosterHint, Ui.Filler(), addSpeaker);
        speakersHeader.Margin = new Thickness(20, 8, 20, 0);

        // The grid is what the default window height has to fit without a
        // scrollbar, so its own chrome gives up what it can spare first.
        _tileGrid.Margin = new Thickness(20, 6, 20, 6);

        var gridScroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _tileGrid,
        };
        _gridScroller = gridScroller;
        // The transcript strip takes whatever height the grid leaves empty:
        // one or two rows of tiles leave room the strip can use, three fill it.
        gridScroller.SizeChanged += (_, _) => FitTranscriptToGrid();

        _miniStatus = BuildMiniStatus();
        _miniStatus.Visibility = Visibility.Collapsed;

        _miniKeys.Tapped += slot => ToggleSpeaker(slot, viaHotkey: false);
        _miniKeys.ReassignRequested += CorrectSpeaker;
        _miniKeys.Margin = new Thickness(0, 0, -4, -4);
        _miniKeysHost = new Border { Child = _miniKeys, Margin = new Thickness(12, 8, 12, 10), Visibility = Visibility.Collapsed };

        _fullOnly.AddRange(new UIElement[] { header, headerRule, _waveWell, minimapRow, speakersHeader, _dockHost, gridScroller });

        var top = new StackPanel();
        top.Children.Add(_miniStatus);
        top.Children.Add(_confirmBanner);
        top.Children.Add(_noticeBanner);
        top.Children.Add(header);
        top.Children.Add(headerRule);
        top.Children.Add(WavePanel());
        top.Children.Add(minimapRow);
        if (_transcriptRow is not null) top.Children.Add(_transcriptRow);
        top.Children.Add(speakersHeader);
        top.Children.Add(_addStrip);

        var body = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_dockHost, Dock.Bottom);
        DockPanel.SetDock(_miniKeysHost, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(_dockHost);
        body.Children.Add(_miniKeysHost);
        body.Children.Add(gridScroller);
        return body;
    }

    private UIElement WavePanel()
    {
        _waveWell.Height = _compactLayout ? CompactWaveHeight : TallWaveHeight;
        _waveWell.Margin = new Thickness(20, _compactLayout ? 10 : 14, 20, 0);
        return _waveWell;
    }

    /// <summary>
    /// The transcript strip and its header. Recognition runs a few seconds
    /// behind the room by nature, so the header says so rather than letting
    /// the lag read as a fault.
    ///
    /// The "click a line to correct it" hint lives here, under the model
    /// name, rather than on a tooltip over the lines themselves. A tooltip
    /// that pops up wherever the pointer rests is noise on a screen the
    /// operator is watching, and it only ever appeared once the pointer was
    /// already on the thing it described — which is the moment it is least
    /// useful. Standing text says the same thing without waiting to be
    /// hovered, and costs no height: the column beside a 197px strip has
    /// room for a second line several times over.
    /// </summary>
    private UIElement BuildTranscriptRow()
    {
        var hint = Ui.Wrap("Click a line to correct it · Tab for the next · ✕ strikes it out · ⤒ joins it to the line above",
            10, Palette.TextFaintBrush);
        hint.MaxWidth = 200;
        hint.Margin = new Thickness(0, 3, 0, 0);

        // Which language whisper was told to hear — the first thing to check
        // when the strip fills with nonsense.
        var language = Ui.Wrap("Language: " + TranscriptionSettingsStore.LanguageName(_session.Options.TranscriptionLanguage),
            11, Palette.AccentTextBrush);
        language.MaxWidth = 200;
        language.Margin = new Thickness(0, 0, 0, 2);

        var side = Ui.Vertical(0, language, _transcriptStatus!, hint);
        side.VerticalAlignment = VerticalAlignment.Top;

        var row = Ui.Columns(1,
            Fixed(Ui.Section("Transcript"), 64),
            _transcriptView!,
            PadLeft(side, 10));
        row.Margin = new Thickness(20, 6, 20, 0);
        return row;
    }

    private static FrameworkElement Fixed(FrameworkElement element, double width)
    {
        element.Width = width;
        return element;
    }

    private static FrameworkElement PadLeft(FrameworkElement element, double left)
    {
        element.Margin = new Thickness(left, 0, 0, 0);
        return element;
    }

    private static FrameworkElement PadRight(FrameworkElement element, double right)
    {
        element.Margin = new Thickness(0, 0, right, 0);
        return element;
    }

    private static TextBlock StatValue(string text) => new()
    {
        Text = text,
        FontSize = 15,
        FontFamily = Ui.UiFont,
        Foreground = Palette.TextBrush,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = 220,
    };

    private static UIElement Stat(string label, TextBlock value)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 0, 26, 0) };
        stack.Children.Add(Ui.Text(label, 11, Palette.TextMutedBrush));
        stack.Children.Add(value);
        return stack;
    }

    private static TextBox InlineField(string placeholder) => new()
    {
        FontSize = 14,
        MinWidth = 160,
        Foreground = Palette.TextBrush,
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(0),
        Tag = placeholder,
    };

    private Border BuildAddStrip()
    {
        var confirm = Ui.MakeButton("Add", "Enter", "ChipButtonAccent", (_, _) => CommitAddSpeaker());
        var cancel = Ui.MakeButton("Cancel", "Esc", "ChipButton", (_, _) => HideAddStrip());
        cancel.Margin = new Thickness(8, 0, 0, 0);

        var row = Ui.Columns(2,
            Ui.Text("New speaker", 12.5, Palette.AccentTextBrush),
            PadLeft(FieldCard("Title", _addName), 14),
            PadLeft(FieldCard("Sub title", _addRole), 10),
            confirm,
            cancel);

        var strip = Ui.Card(row, new Thickness(14, 10, 14, 10), Palette.AccentEdgeBrush);
        strip.Margin = new Thickness(20, 10, 20, 0);
        strip.Visibility = Visibility.Collapsed;
        return strip;
    }

    private static FrameworkElement FieldCard(string label, TextBox field)
    {
        return Ui.Well(Ui.Vertical(0,
            Ui.Text(label, 10, Palette.TextMutedBrush),
            field), new Thickness(10, 6, 10, 6), 6);
    }

    private ScrollViewer? _gridScroller;

    /// <summary>
    /// Give the transcript strip the grid area's empty space. The sum of the
    /// grid area and the strip's growth over its minimum is fixed by the rest
    /// of the screen, so solving against that sum cannot oscillate: growing
    /// the strip shrinks the grid area by exactly the same amount.
    /// </summary>
    private void FitTranscriptToGrid()
    {
        if (_isMini || _transcriptView is null || _gridScroller is null || _gridScroller.ActualHeight <= 0) return;

        var count = _session.Speakers.Count;
        var columns = SpeakerTile.ColumnsFor(count);
        var rows = Math.Max(1, (count + columns - 1) / columns);
        var tile = SpeakerTile.HeightFor(SpeakerTile.DensityFor(count), _compactLayout);
        var gridNeeds = rows * (tile + 8) + 12;

        var pool = _gridScroller.ActualHeight + (_transcriptView.ActualHeight - TranscriptView.StripHeight);
        _transcriptView.SetFitHeight(TranscriptView.StripHeight + Math.Max(0, pool - gridNeeds));
    }

    private void BuildTiles()
    {
        var count = _session.Speakers.Count;
        var density = SpeakerTile.DensityFor(count);

        _tileGrid.Columns = SpeakerTile.ColumnsFor(count);
        _tileGrid.Children.Clear();
        _tiles.Clear();

        foreach (var speaker in _session.Speakers)
        {
            var tile = new SpeakerTile(speaker, density, _compactLayout) { Margin = new Thickness(4) };
            tile.Tapped += slot => ToggleSpeaker(slot, viaHotkey: false);
            tile.ReassignRequested += CorrectSpeaker;
            tile.EditRequested += ShowRenameCard;
            tile.DeleteRequested += ShowRemoveCard;
            _tileGrid.Children.Add(tile);
            _tiles[speaker.SlotIndex] = tile;
        }

        // There is deliberately no "＋ Add" cell in the grid. It occupied a
        // whole tile slot, which pushed 4, 6 and 9 speakers onto an extra row
        // — the difference between the grid fitting the default window and
        // scrolling. The header's "＋ Add speaker" and Ctrl+N are the same
        // action and cost no height at all.

        _speakersHeading.Text = ("Speakers · " + count + " of " + Speaker.MaxSpeakers).ToUpperInvariant();
        _rosterHint.Text = count >= Speaker.MaxSpeakers
            ? "Roster is full — mark absent participants instead of adding another"
            : "Keyboard is the primary control; clicking a tile is the same action. Opening a new speaker closes the previous one.";

        _toast.SetRoster(_session.Speakers);
        _miniKeys.SetRoster(_session.Speakers);

        // A roster change can add or drop a row of tiles.
        Dispatcher.InvokeAsync(FitTranscriptToGrid, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ------------------------------------------------------------- recording

    private void StartRecording(int deviceNumber)
    {
#if !VOXMARK_LITE
        SpeedTester.Stop();
#endif
        try
        {
            _capture.Start(deviceNumber, _session.SessionFolder, _session.AudioBaseName,
                _session.Options.SplitMinutes);
            _session.AudioParts = _capture.Parts.ToList();
            if (_session.AudioParts.Count > 0) _session.AudioFileName = _session.AudioParts[0].FileName;
        }
        catch (Exception ex)
        {
            ShowNotice("Could not open the input device: " + ex.Message +
                       " — nothing is being recorded. Stop and try another device.");
        }

        _session.AudioFormatDescription = _capture.FormatDescription;
        if (!string.IsNullOrEmpty(_capture.DeviceName)) _session.InputDeviceName = _capture.DeviceName;
        _inputName.Text = _session.InputDeviceName;
        StartTranscription();
        SessionStore.Save(_session);

        // Sleep and display-off are inhibited for the session duration.
        PowerKeepAwake.Begin();

        _hotkeys.Attach(this);
        _hotkeys.Pressed += OnGlobalHotkey;
        _hotkeys.Register(_session.Speakers.Select(s => s.Key));
        RememberRefusedHotkeys();
        if (_hotkeys.Failed.Count > 0)
        {
            // A silently unregistered hotkey looks identical to a missed
            // press, so it is named rather than swallowed (section 11).
            ShowNotice("Windows refused these global hotkeys — another app already holds them: " +
                       string.Join(", ", _hotkeys.FailedLabels) +
                       ". The plain keys still work while this window has focus.");
        }

        _timer.Start();
        Tick();
    }

    /// <summary>
    /// Bring speech recognition up beside the recorder. Everything here is
    /// allowed to fail: recognition is a passive tap, and a meeting that
    /// records without a transcript is a far better outcome than one that
    /// does not record at all (section 11).
    /// </summary>
    private void StartTranscription()
    {
#if !VOXMARK_LITE
        if (_transcription is null || _transcriptView is null || _transcriptStatus is null) return;

        _transcription.SegmentRecognised += OnSegmentRecognised;
        _transcription.StatusChanged += OnTranscriptionStatus;

        // Two halves, and the tap goes on between them. Loading a model takes
        // seconds — weights off disk plus a first CUDA context — and until
        // v1.2.7 the tap was attached after all of it, so the opening of the
        // meeting was never transcribed and, worse, the pipeline treated its
        // own first sample as time zero and reported every timestamp early by
        // that gap for the rest of the session. Now the audio queues from the
        // first buffer and carries the recorder's own file time with it.
        var problem = _transcription.Prepare(_capture.CurrentFormat);
        if (problem is null)
        {
            _capture.PcmAvailable += _transcription.Push;
            problem = _transcription.Begin();
            if (problem is not null) _capture.PcmAvailable -= _transcription.Push;
        }

        if (problem is not null)
        {
            // Named in the banner where the operator will see it, exactly as
            // a refused global hotkey is, rather than failing quietly — and
            // the strip says it too, so the empty space is explained rather
            // than looking like recognition that never got going.
            ShowNotice(problem + " The meeting is still recording.");
            _transcriptView.ShowUnavailable("No transcript for this meeting — see the notice above.");
            _transcriptStatus.Text = "Unavailable";
            _transcriptNoticeUntil = DateTime.MaxValue;
            return;
        }

        _session.TranscriptionDescription = _transcription.Description;

        // Recognition is running, so this is not the failure path — but an
        // NVIDIA machine that fell back to the CPU is about five times slower
        // than it should be, and the operator would otherwise only see that
        // as a transcript drifting further behind the room.
        // Never over the top of a notice that is already up: a device that
        // failed to open is worse news than an engine that is merely slow.
        if (_transcription.RuntimeWarning is { } warning && !_noticeShown)
        {
            ShowNotice(warning);
        }
#endif
    }

#if !VOXMARK_LITE
    /// <summary>
    /// A recognised line, arriving on the worker thread. The speaker colour
    /// is resolved here from the marks as they stand right now, which is what
    /// makes the strip show the same attribution the Markdown will make.
    /// </summary>
    private void OnSegmentRecognised(TranscriptSegment segment)
    {
        // Journalled on this thread so a crash cannot lose it, then queued
        // for the UI. The journal is the durable record; the queue is a view.
        // A failed write keeps the line: it still reaches the session, and so
        // the Markdown, through the queue.
        try
        {
            _transcriptStore?.Append(segment);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not journal a transcript line: " + ex.Message);
        }
        _recognised.Enqueue(segment);
    }

    /// <summary>
    /// The operator corrected a recognised line. The segment object is the
    /// one the session holds, so the words are already right everywhere they
    /// are read from — the export included. All that is left is telling the
    /// journal, so a crash cannot undo the correction.
    /// </summary>
    private void OnTranscriptEdited(TranscriptSegment segment)
    {
        try
        {
            _transcriptStore?.AppendEdit(segment);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not journal a transcript correction: " + ex.Message);
        }
    }

    /// <summary>
    /// The operator struck a line out. Gone from the session so the export
    /// never sees it, and journalled so a crash or a reopen never brings it
    /// back. Attribution is untouched — the marks are the operator's, the
    /// words were the recogniser's.
    /// </summary>
    private void OnTranscriptLineDeleted(TranscriptSegment segment)
    {
        _session.Transcript.Remove(segment);
        try
        {
            _transcriptStore?.AppendDelete(segment);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not journal a transcript deletion: " + ex.Message);
        }
    }

    /// <summary>
    /// Two lines became one. The survivor is journalled as an edit — its new
    /// words and its new end — and the absorbed line as a deletion, which is
    /// exactly what Replay needs to rebuild the join.
    /// </summary>
    private void OnTranscriptLinesMerged(TranscriptSegment kept, TranscriptSegment removed)
    {
        _session.Transcript.Remove(removed);
        try
        {
            _transcriptStore?.AppendEdit(kept);
            _transcriptStore?.AppendDelete(removed);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not journal a transcript merge: " + ex.Message);
        }
    }

    private void OnTranscriptionStatus(string status)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_transcriptStatus is null) return;
            _transcriptStatus.Text = status;
            _transcriptStatus.Foreground = Palette.TextMutedBrush;
            _transcriptNoticeUntil = DateTime.UtcNow.AddSeconds(6);
        });
    }
#endif

    private void OnSlices(WaveSlice[] slices)
    {
        // Handed over on the capture thread and drained on the UI timer, so
        // nothing in the UI can stall the encoder.
        foreach (var slice in slices) _slices.Enqueue(slice);
    }

    /// <summary>The recorder rolled to the next MP3; say so and keep the session file honest.</summary>
    private void OnPartRolled(AudioPart part)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _session.AudioParts = _capture.Parts.ToList();
            _dock.ShowNotice("Started " + _session.AudioParts[^1].FileName + " — recording never stopped", false);
            UpdatePartLabel();
            PersistSession(_capture.ElapsedSeconds);
        });
    }

    private void OnDeviceChanged(string message)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _session.Notes.Add(message);
            _session.InputDeviceName = _capture.DeviceName;
            _inputName.Text = _capture.DeviceName;

            // A replacement device can be a different sample rate, which the
            // recorder handles by rolling into a new file — so audio_format
            // is no longer what it was when the meeting started.
            _session.AudioFormatDescription = _capture.FormatDescription;
            _session.AudioParts = _capture.Parts.ToList();
            UpdatePartLabel();

            ShowNotice(message);
            PersistSession(_capture.ElapsedSeconds);
        });
    }

    private void ShowNotice(string message)
    {
        _noticeText.Text = message;
        _noticeShown = true;
        _noticeBanner.Visibility = _isMini ? Visibility.Collapsed : Visibility.Visible;
        UpdateMiniWarning();
    }

    private void Tick()
    {
        var elapsed = _capture.ElapsedSeconds;
        _marking.CurrentFileSeconds = elapsed;

        while (_slices.TryDequeue(out var slice))
        {
            _waveform.Push(slice);
        }

        _clock.Text = Ui.Clock(elapsed);
        _markCount.Text = _marking.Marks.Count.ToString();
        _diskWritten.Text = _capture.WrittenMegabytes.ToString("0.0") + " MB";
        _droppedLabel.Text = _capture.DroppedBuffers > 0
            ? "⚠ " + _capture.DroppedBuffers + " dropped buffers"
            : "";
        UpdatePartLabel();

        UpdateSpeakingNow();

        _waveform.CurrentSeconds = elapsed;
        _waveform.IsPaused = _capture.IsPaused;
        _waveform.SetBoundaries(BuildBoundaries(elapsed));
        _waveform.InvalidateVisual();

        _minimap.TotalSeconds = Math.Max(1, elapsed);
        _minimap.ViewportStart = Math.Max(0, elapsed - _waveform.WindowSeconds);
        _minimap.ViewportEnd = elapsed;
        _minimap.SetMarks(_marking.Chronological());

        // The turn in progress, drawn as a block that grows with the meeting.
        // Without it the minimap shows every speaker except the one talking
        // right now, which is the one the operator is checking.
        _minimap.SetLive(OpenMarksAsBlocks(elapsed));
        _minimapClock.Text = Ui.Clock(elapsed) + " / whole session";
        _dock.UpdateLive(elapsed);

        UpdateTiles(elapsed);
        DrainRecognised();
        UpdateTranscriptStatus();

        // The rec dot pulses while recording and holds steady while paused,
        // so a glance at the corner is enough to tell the two apart.
        _blinkPhase += 0.1;
        _recDot.Fill = _capture.IsPaused ? Palette.TextMutedBrush : Palette.RecBrush;
        _recDot.Opacity = _capture.IsPaused ? 0.5 : 0.75 + 0.25 * Math.Sin(_blinkPhase * 2.2);
        if (_isMini) UpdateMiniStatus(elapsed);

        if (elapsed - _lastSavedAt > 10)
        {
            _lastSavedAt = elapsed;
            PersistSession(elapsed);
        }
    }

    /// <summary>The header's "Speaking now", which is also what a reassign changes.</summary>
    private void UpdateSpeakingNow()
    {
        if (_marking.ActiveSlot is int slot)
        {
            var speaker = _session.SpeakerForSlot(slot);
            _speakingNow.Text = speaker?.Name ?? "unknown";
            _speakingNow.Foreground = Palette.BrushForSlot(slot);
        }
        else
        {
            _speakingNow.Text = _capture.IsPaused ? "paused" : "nobody";
            _speakingNow.Foreground = Palette.TextMutedBrush;
        }
    }

    /// <summary>
    /// Move recognised lines onto the session and into the strip. The speaker
    /// colour is resolved against the marks as they stand right now, so the
    /// strip shows the attribution the Markdown will actually make.
    /// </summary>
    private void DrainRecognised()
    {
        while (_recognised.TryDequeue(out var segment))
        {
            _session.Transcript.Add(segment);

            var mark = TranscriptMapper.MarkFor(segment, AttributionMarks());
            _transcriptView?.Append(segment, mark is not null ? Palette.ForSlot(mark.SpeakerSlot) : (Color?)null);
        }
    }

    /// <summary>
    /// The marks a transcript line is coloured against: the closed ones, plus
    /// whatever is open right now standing in for the mark it will become.
    ///
    /// Without the open ones a line recognised during the current turn has
    /// nobody to belong to and is drawn grey until the operator closes the
    /// mark — which is exactly the stretch they are watching, and exactly when
    /// a reassign has to be visible. The stand-ins are throwaway: negative ids
    /// so they can never be confused with a journalled mark, and rebuilt on
    /// every call rather than stored.
    /// </summary>
    private IReadOnlyList<Mark> AttributionMarks()
    {
        if (_marking.Open.Count == 0) return _marking.Marks;

        var now = _capture.ElapsedSeconds;
        var marks = _marking.Marks.ToList();
        marks.AddRange(OpenMarksAsBlocks(now));
        return marks;
    }

    /// <summary>
    /// The open marks as drawable blocks, ending at <paramref name="now"/>.
    /// Throwaway stand-ins with negative ids, so they can never be confused
    /// with a journalled mark, and rebuilt on every call rather than stored.
    /// </summary>
    private List<Mark> OpenMarksAsBlocks(double now)
    {
        var blocks = new List<Mark>();
        var id = 0L;
        foreach (var open in _marking.Open)
        {
            blocks.Add(new Mark
            {
                Id = --id,
                SpeakerSlot = open.SpeakerSlot,
                StartSeconds = open.StartSeconds,
                EndSeconds = Math.Max(open.StartSeconds, now),
            });
        }
        return blocks;
    }

    /// <summary>
    /// How far recognition is running behind the room. Whisper decodes in
    /// chunks, so a handful of seconds is normal and is labelled as such;
    /// only a backlog that keeps growing is worth an operator's attention.
    /// </summary>
    private void UpdateTranscriptStatus()
    {
#if !VOXMARK_LITE
        if (_transcription is null || _transcriptStatus is null || !_transcription.IsRunning) return;
        if (DateTime.UtcNow < _transcriptNoticeUntil) return;

        var backlog = _transcription.BacklogSeconds;
        var dropped = _transcription.DroppedSeconds;
        var suppressed = _transcription.SuppressedSegments;
        var repeated = _transcription.RepeatedSegments + _transcription.CollapsedRepeats;
        var fixes = _transcription.DictionaryFixes;

        _transcriptStatus.Text = dropped >= 1
            ? "⚠ " + dropped.ToString("0") + " s not transcribed"
            : backlog > 25
                ? backlog.ToString("0") + " s behind"
                : _transcription.Description +
                  (suppressed > 0 ? " · " + suppressed + " non-speech dropped" : "") +
                  (repeated > 0 ? " · " + repeated + " repeats dropped" : "") +
                  (fixes > 0 ? " · " + fixes + " dictionary fixes" : "");

        _transcriptStatus.Foreground = dropped >= 1 ? Palette.WarnBrush : Palette.TextMutedBrush;
#endif
    }

    private IReadOnlyList<WaveformBoundary> BuildBoundaries(double elapsed)
    {
        var from = elapsed - _waveform.WindowSeconds;
        var boundaries = new List<WaveformBoundary>();

        foreach (var mark in _marking.Marks)
        {
            if (mark.StartSeconds < from || mark.StartSeconds > elapsed) continue;
            var speaker = _session.SpeakerForSlot(mark.SpeakerSlot);
            boundaries.Add(new WaveformBoundary(mark.StartSeconds, Palette.ForSlot(mark.SpeakerSlot),
                speaker?.Initial ?? "?", false));
        }

        foreach (var open in _marking.Open)
        {
            if (open.StartSeconds < from) continue;
            var speaker = _session.SpeakerForSlot(open.SpeakerSlot);
            boundaries.Add(new WaveformBoundary(open.StartSeconds, Palette.ForSlot(open.SpeakerSlot),
                speaker?.Initial ?? "?", true));
        }

        return boundaries;
    }

    private void UpdateTiles(double elapsed)
    {
        var marked = _session.Speakers.Sum(s => _marking.TalkTimeFor(s.SlotIndex, elapsed));
        foreach (var (slot, tile) in _tiles)
        {
            var isOpen = _marking.IsOpen(slot);
            var talk = _marking.TalkTimeFor(slot, elapsed);
            var markStart = _marking.OpenStartFor(slot);
            var openFor = isOpen ? elapsed - markStart : 0;
            tile.Update(isOpen, openFor, talk, marked > 0 ? talk / marked : 0, markStart);
        }
        if (_isMini) _miniKeys.Update(_marking.IsOpen);
    }

    /// <summary>Which MP3 is being written, when the operator asked for a split.</summary>
    private void UpdatePartLabel()
    {
        var count = Math.Max(1, _capture.Parts.Count);

        if (_session.Options.SplitMinutes <= 0)
        {
            // Normally nothing to say — but an input device that changed
            // format mid-meeting rolls a new file whether a split was asked
            // for or not, and the operator should not have to discover that
            // in the folder afterwards.
            _partLabel.Text = count > 1 ? "File " + count + " · rolled after an input change" : "";
            if (count > 1) _partLabel.Margin = new Thickness(0, 0, 20, 0);
            return;
        }

        _partLabel.Text = "File " + count + " · splits every " + _session.Options.SplitMinutes + " min";
        _partLabel.Margin = new Thickness(0, 0, 20, 0);
    }

    private void PersistSession(double elapsed)
    {
        try
        {
            _session.AudioDurationSeconds = elapsed;
            _session.Marks = _marking.Marks.Select(m => m.Clone()).ToList();
            _session.DroppedBufferCount = _capture.DroppedBuffers;
            SessionStore.Save(_session);
        }
        catch (Exception)
        {
            // The journal is the durable record; session.json is a summary.
        }

        if (elapsed - _lastAutosaveAt >= 60)
        {
            _lastAutosaveAt = elapsed;
            WriteAutosave(elapsed);
        }
    }

    private double _lastAutosaveAt;

    /// <summary>
    /// The Markdown as it would read if the meeting stopped now, open marks
    /// closed at <paramref name="elapsed"/>. A crash that also loses the
    /// journal replay still leaves this. Temp file then rename, so a crash
    /// mid-write leaves the previous minute's copy whole. Deleted by the
    /// export once the real Markdown is written.
    /// </summary>
    private void WriteAutosave(double elapsed)
    {
        var marks = _session.Marks;
        var gaps = _session.Gaps;
        try
        {
            var snapshot = _marking.Marks.Select(m => m.Clone()).ToList();
            snapshot.AddRange(OpenMarksAsBlocks(elapsed));
            _session.Marks = snapshot.OrderBy(m => m.StartSeconds).ToList();
            _session.Gaps = _marking.ComputeGaps(elapsed).ToList();
            _session.AudioDurationSeconds = elapsed;

            var temp = _session.AutosavePath + ".tmp";
            File.WriteAllText(temp, MarkdownExporter.Build(_session), new System.Text.UTF8Encoding(false));
            File.Move(temp, _session.AutosavePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not write the autosave: " + ex.Message);
        }
        finally
        {
            _session.Marks = marks;
            _session.Gaps = gaps;
        }
    }

    private void OnMarkingChanged()
    {
        _dock.Refresh();
        _markCount.Text = _marking.Marks.Count.ToString();

        // Reassigning the live mark from the dock has to land everywhere at
        // once, not on the next tick: the header, the tile that is lit, and
        // the flag over the waveform all name the speaker the operator just
        // corrected. A tenth of a second late reads as "did that work?", and
        // the operator asks again.
        var elapsed = _capture.ElapsedSeconds;
        UpdateSpeakingNow();
        UpdateTiles(elapsed);
        _waveform.SetBoundaries(BuildBoundaries(elapsed));
        _waveform.InvalidateVisual();

        // A live-repair edit (reassign, nudge, merge, split, delete,
        // undo/redo) can change which mark a transcript line was resolved
        // against; already-drawn lines otherwise keep the colour they were
        // given the moment they first appeared. Re-resolving all of them
        // here is cheap — only the timecode labels repaint — and this fires
        // on every marking change regardless of edition, so it's a no-op
        // (null strip) whenever transcription isn't running.
        var attribution = AttributionMarks();
        _transcriptView?.RecolorAll(s => TranscriptMapper.MarkFor(s, attribution) is { } m
            ? Palette.ForSlot(m.SpeakerSlot)
            : (Color?)null);
    }

    private void OnDockLayoutChanged()
    {
        // Expanding takes space from the grid's spare height and from the
        // live waveform, never from the timecode, the tiles or the Stop
        // button. The heights themselves are the budget at the top of this
        // file, which the transcript strip also draws on.
        _waveWell.Height = _dock.IsExpanded
            ? ExpandedWaveHeight
            : _compactLayout ? CompactWaveHeight : TallWaveHeight;
        _dockHost.MaxHeight = _dock.IsExpanded
            ? ExpandedDockHeight
            : _compactLayout ? CompactCollapsedDockHeight : CollapsedDockHeight;
    }

    // -------------------------------------------------------------- marking

    private void ToggleSpeaker(int slot, bool viaHotkey)
    {
        if (_awaitingStopConfirm || _stopping) return;

        var elapsed = _capture.ElapsedSeconds;
        var result = _marking.Toggle(slot, elapsed);

        // The boundary is the new turn's own start when one opened — which is
        // the press time less the mark offset — and the press itself when the
        // tap only closed something.
        NoteBoundary(_marking.Open.FirstOrDefault(o => o.SpeakerSlot == slot)?.StartSeconds ?? elapsed);

        // A visible mini window already shows the chip lighting up; the toast
        // would only cover the app the operator is working in.
        var miniOnScreen = _isMini && WindowState != WindowState.Minimized;
        if (viaHotkey && !IsActive && !miniOnScreen)
        {
            _toast.ShowMark(_session, result, elapsed);
        }
    }

    /// <summary>
    /// Tell speech recognition where a turn changed hands, so it can end a
    /// chunk there.
    ///
    /// Whisper picks its own segment boundaries and knows nothing about the
    /// roster, so a chunk holding the end of one speaker and the start of the
    /// next can come back as a single segment — which attribution then has to
    /// award whole, putting a sentence under the wrong name. A chunk that
    /// ends on the handover cannot produce that segment in the first place.
    ///
    /// A no-op in Lite, and while transcription is off or has failed.
    /// </summary>
    private void NoteBoundary(double fileSeconds)
    {
#if !VOXMARK_LITE
        _transcription?.NoteSpeakerChange(fileSeconds);
#endif
    }

    /// <summary>
    /// The arrows trim the mark that is open right now, 0.1 s a press — the
    /// repair for a key pressed a beat late, made without leaving the grid.
    /// The waveform flag and the speaker tile both read from the same start,
    /// so they move with it.
    ///
    /// Once a row is selected in the expanded dock, the arrows belong to that
    /// row instead; that is the deliberate editing mode, and taking it over
    /// would make the dock's own start/end fields unreachable.
    /// </summary>
    private void NudgeMark(int direction, bool coarse)
    {
        if (_dock.IsExpanded && _dock.SelectedMarkId is not null)
        {
            _dock.Nudge(direction * (coarse
                ? MarkingEngine.NudgeStepSeconds
                : MarkingEngine.FineNudgeStepSeconds));
            return;
        }

        var step = direction * (coarse
            ? MarkingEngine.NudgeStepSeconds
            : MarkingEngine.FineNudgeStepSeconds);

        if (_marking.NudgeOpenStart(step)) return;

        _dock.ShowNotice(_marking.ActiveSlot is null
            ? "Nothing is open — press a speaker's key first, then ← → to trim its start"
            : "That start cannot move any further", false);
    }

    /// <summary>Where the operator clicked the waveform or minimap: the next right-click corrects from there.</summary>
    private double? _correctionPoint;

    /// <summary>#35-A step one for a missed handover: pick the point it happened.</summary>
    private void ArmCorrectionPoint(double seconds)
    {
        if (_stopping) return;
        _correctionPoint = seconds;
        _minimap.PlayheadSeconds = seconds;
        _minimap.InvalidateVisual();
        _dock.ShowNotice("Point set at " + Ui.Clock(seconds) +
                         " — right-click the speaker who was talking from there", false);
    }

    /// <summary>
    /// #35-A step two, a right-click on a tile. With a point set, the turn from
    /// that point goes to this speaker (split + reassign as one undo step);
    /// without one, the current turn does. Ctrl+Z or the dock's undo reverts it.
    /// </summary>
    private void CorrectSpeaker(int slot)
    {
        if (_awaitingStopConfirm || _stopping) return;

        var at = _correctionPoint;
        _correctionPoint = null;
        _minimap.PlayheadSeconds = null;
        _minimap.InvalidateVisual();

        var done = at is { } point ? _marking.ReassignFrom(point, slot) : _marking.ReassignLatest(slot);
        if (!done) return;

        if (at is { } boundary) NoteBoundary(boundary);
        var name = _session.SpeakerForSlot(slot)?.Name ?? "?";
        _dock.ShowNotice(at is { } start
            ? "From " + Ui.Clock(start) + " the turn is " + name
            : "The turn is now " + name, true);
    }

    private void OnGlobalHotkey(MarkKey key)
    {
        var speaker = _session.Speakers.FirstOrDefault(s => s.Key == key);
        if (speaker is null) return;
        ToggleSpeaker(speaker.SlotIndex, viaHotkey: true);
    }

    /// <summary>Keep the refused keys for Settings' Global shortcuts list.</summary>
    private void RememberRefusedHotkeys()
    {
        try
        {
            var settings = AppSettingsStore.Load();
            settings.RefusedHotkeys = _hotkeys.FailedLabels.ToList();
            AppSettingsStore.Save(settings);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not remember refused hotkeys: " + ex.Message);
        }
    }

    // ------------------------------------------------------------- keyboard

    /// <summary>
    /// A click anywhere outside the transcript strip closes whatever line is
    /// open for editing.
    ///
    /// The field commits on losing keyboard focus, which covers a click on
    /// another field or button — but most of this screen is not focusable.
    /// Clicking the waveform, the minimap or a speaker tile moves no focus at
    /// all, so the editor stayed open, the strip stayed frozen on that row,
    /// and recognised lines piled up unseen behind it.
    /// </summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
#if !VOXMARK_LITE
        if (_transcriptView is null || !_transcriptView.IsEditing) return;
        if (e.OriginalSource is DependencyObject source && IsInside(source, _transcriptView)) return;

        _transcriptView.CommitEdit();
#endif
    }

#if !VOXMARK_LITE
    /// <summary>Is this element the given ancestor, or inside it?</summary>
    private static bool IsInside(DependencyObject source, DependencyObject ancestor)
    {
        for (var node = source; node is not null; node = VisualOrLogicalParent(node))
        {
            if (ReferenceEquals(node, ancestor)) return true;
        }
        return false;
    }

    /// <summary>
    /// Walk up. Visual first, then logical — a click can originate inside a
    /// control template whose visual parent chain reaches the window, and a
    /// popup or content presenter is only connected logically.
    /// </summary>
    private static DependencyObject? VisualOrLogicalParent(DependencyObject node)
    {
        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            if (VisualTreeHelper.GetParent(node) is { } visual) return visual;
        }
        return LogicalTreeHelper.GetParent(node);
    }
#endif

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // While a tile's rename card is open the digits belong to the name
        // being typed, not to the roster. Esc closes it; everything else is
        // left to the card's own field and buttons. The Alt+n global hotkeys
        // are registered with Windows and never come through here, so marking
        // by hotkey still works with the card open.
        if (_cardPopup.IsOpen)
        {
            if (e.Key == Key.Escape)
            {
                CloseCardPopup();
                e.Handled = true;
            }
            return;
        }

#if !VOXMARK_LITE
        // Same rule while a transcript line is being corrected: the digits
        // are part of what is being typed, and the field handles its own
        // Enter and Esc. Alt+n still marks — those never come through here.
        if (_transcriptView?.IsEditing == true) return;
#endif

        if (_addStrip.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Enter) { CommitAddSpeaker(); e.Handled = true; }
            else if (e.Key == Key.Escape) { HideAddStrip(); e.Handled = true; }
            return;
        }

        if (_awaitingStopConfirm)
        {
            if (e.Key == Key.Enter) { ConfirmStop(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CancelStopConfirm(); e.Handled = true; }
            return;
        }

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        if (ctrl && !alt && e.Key == Key.M)
        {
            SetMiniMode(!_isMini);
            e.Handled = true;
            return;
        }

        if (_isMini && !ctrl)
        {
            // Esc goes back to the full screen and asks there: stopping is
            // never done from the small window. The dock's own keys act on
            // rows nobody can see here, so they do nothing in mini mode.
            switch (e.Key)
            {
                case Key.Escape:
                    SetMiniMode(false);
                    BeginStopConfirm();
                    e.Handled = true;
                    return;
                case Key.Up or Key.Down or Key.Enter or Key.Tab or Key.Delete or Key.Left or Key.Right:
                    e.Handled = true;
                    return;
            }
        }

        // Ctrl+Alt+digit is a global hotkey (#54); one Windows refused falls
        // through to the digit handling below so it still marks here.
        if (ctrl && !alt)
        {
            switch (e.Key)
            {
                case Key.Z:
                    if (!_marking.Undo()) _dock.ShowNotice("Nothing left to undo", false);
                    e.Handled = true;
                    return;
                case Key.Y:
                    if (!_marking.Redo()) _dock.ShowNotice("Nothing to redo", false);
                    e.Handled = true;
                    return;
                case Key.P:
                    TogglePause();
                    e.Handled = true;
                    return;
                case Key.E:
                    if (_isMini) SetMiniMode(false);
                    _dock.Toggle();
                    e.Handled = true;
                    return;
                case Key.N:
                    if (_isMini) SetMiniMode(false);
                    ShowAddStrip();
                    e.Handled = true;
                    return;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                BeginStopConfirm();
                e.Handled = true;
                return;
            case Key.Space:
                // Only a turn that actually ended is a handover; Space on an
                // idle grid should not cost the chunker a cut.
                if (_marking.CloseAll(_capture.ElapsedSeconds).ClosedSlot is not null)
                {
                    NoteBoundary(_capture.ElapsedSeconds);
                }
                e.Handled = true;
                return;
            case Key.Up:
                _dock.MoveSelection(-1);
                e.Handled = true;
                return;
            case Key.Down:
                _dock.MoveSelection(1);
                e.Handled = true;
                return;
            case Key.Enter:
                _dock.OpenSelected();
                e.Handled = true;
                return;
            case Key.Tab:
                _dock.ToggleBoundary();
                e.Handled = true;
                return;
            case Key.Delete:
                _dock.DeleteSelected();
                e.Handled = true;
                return;
            case Key.Left:
                NudgeMark(-1, shift);
                e.Handled = true;
                return;
            case Key.Right:
                NudgeMark(1, shift);
                e.Handled = true;
                return;
        }

        // A global hotkey Windows refused never reaches the message loop as a
        // plain digit — Alt+1 arrives as Key.System with the digit in
        // SystemKey — so unwrap it here and let the press mark anyway.
        var digitKey = e.Key == Key.System ? e.SystemKey : e.Key;

        if (KeyMap.ToMarkKey(digitKey, shift) is { } markKey)
        {
            var speaker = _session.Speakers.FirstOrDefault(s => s.Key == markKey);
            if (speaker is not null)
            {
                ToggleSpeaker(speaker.SlotIndex, viaHotkey: false);
                e.Handled = true;
            }
        }
    }

    // ------------------------------------------------------------ mini mode

    private Border BuildMiniStatus()
    {
        _miniDot.Margin = new Thickness(0, 0, 8, 0);
        _miniClock.VerticalAlignment = VerticalAlignment.Center;
        _miniClock.Margin = new Thickness(0, 0, 12, 0);
        _miniSpeaking.VerticalAlignment = VerticalAlignment.Center;
        _miniSpeaking.TextTrimming = TextTrimming.CharacterEllipsis;

        _miniWarn = Ui.MakeButton("", null, "ChipButton", (_, _) => SetMiniMode(false));
        _miniWarn.Content = new TextBlock
        {
            Foreground = Palette.WarnBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 160,
        };
        _miniWarn.Visibility = Visibility.Collapsed;

        _miniPin = Ui.MakeButton("📌", null, "ChipButton", (_, _) => SetMiniPinned(!Topmost));
        var full = Ui.MakeButton("⤢", "Ctrl+M", "ChipButton", (_, _) => SetMiniMode(false));
        full.ToolTip = "Back to the full recording screen";

        foreach (var button in new[] { _miniWarn, _miniPin, full })
        {
            // Never takes the keyboard: Space and the digits stay marking keys.
            button.Focusable = false;
            button.MinHeight = 24;
            button.Padding = new Thickness(8, 0, 8, 0);
            button.Margin = new Thickness(6, 0, 0, 0);
            button.VerticalAlignment = VerticalAlignment.Center;
        }

        var row = Ui.Columns(2, _miniDot, _miniClock, _miniSpeaking, _miniWarn, _miniPin, full);

        // There is no title bar in mini mode, so this line is what moves it.
        var bar = new Border
        {
            Background = Palette.ChromeBrush,
            Padding = new Thickness(12, 5, 8, 5),
            Child = row,
        };
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); } catch (InvalidOperationException) { }
        };
        return bar;
    }

    /// <summary>
    /// Fold the screen into the mini window or back. Only visibility and the
    /// window's bounds change: nothing is rebuilt, so the capture, the marks,
    /// the hotkeys and the transcript strip are the same objects throughout.
    /// </summary>
    private void SetMiniMode(bool mini)
    {
        if (mini == _isMini || _stopping) return;

        if (mini)
        {
            // Nothing that needs the full screen may stay open behind it.
            CloseCardPopup();
            if (_addStrip.Visibility == Visibility.Visible) HideAddStrip();
            if (_awaitingStopConfirm) CancelStopConfirm();

            _fullState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            _fullBounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;

            _isMini = true;
            ApplyMiniLayout(true);

            var settings = LoadSettingsQuietly();
            MinHeight = 0;
            MinWidth = MiniMinWidth;
            Width = settings.MiniWidth >= MiniMinWidth ? settings.MiniWidth : MiniDefaultWidth;
            var left = settings.MiniLeft ?? _fullBounds.Right - Width - 24;
            var top = settings.MiniTop ?? _fullBounds.Top + 24;
            Left = Math.Clamp(left, SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width);
            Top = Math.Clamp(top, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120);
            SetMiniPinned(settings.MiniAlwaysOnTop, remember: false);

            _miniKeys.SetRoster(_session.Speakers);
            _miniKeys.Update(_marking.IsOpen);
            UpdateMiniStatus(_capture.ElapsedSeconds);
            Dispatcher.InvokeAsync(FitMiniHeight, DispatcherPriority.Loaded);
        }
        else
        {
            RememberMiniBounds();
            _isMini = false;
            Topmost = false;
            ApplyMiniLayout(false);

            MaxHeight = double.PositiveInfinity;
            MinWidth = 1180;
            MinHeight = 760;
            if (!_fullBounds.IsEmpty)
            {
                Left = _fullBounds.Left;
                Top = _fullBounds.Top;
                Width = _fullBounds.Width;
                Height = _fullBounds.Height;
            }
            WindowState = _fullState;

            _transcriptView?.SetFitHeight(TranscriptView.StripHeight);
            Dispatcher.InvokeAsync(FitTranscriptToGrid, DispatcherPriority.Loaded);
        }
    }

    private void ApplyMiniLayout(bool mini)
    {
        var full = mini ? Visibility.Collapsed : Visibility.Visible;
        var small = mini ? Visibility.Visible : Visibility.Collapsed;

        // No title bar at all in mini mode: the status line is the caption.
        Bar.Visibility = full;
        // Without a title bar the small window needs an edge of its own, or it
        // dissolves into whatever dark app it is sitting on.
        BorderBrush = Palette.HairlineBrush;
        BorderThickness = new Thickness(mini ? 1 : 0);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = mini ? 0 : 40,
            ResizeBorderThickness = new Thickness(6),
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
        });

        foreach (var element in _fullOnly) element.Visibility = full;
        _miniStatus.Visibility = small;
        _miniKeysHost.Visibility = small;
        _noticeBanner.Visibility = !mini && _noticeShown ? Visibility.Visible : Visibility.Collapsed;

        // The strip keeps its place; only its label and side column go.
        if (_transcriptRow is Grid row && row.Children.Count == 3)
        {
            row.Children[0].Visibility = full;
            row.Children[2].Visibility = full;
            row.Margin = mini ? new Thickness(12, 8, 12, 0) : new Thickness(20, 6, 20, 0);
        }
        _transcriptView?.SetMini(mini);
        UpdateMiniWarning();
    }

    /// <summary>
    /// The mini window is exactly as tall as what it shows. Fixed rather than
    /// resizable in height: there is nothing to grow into, and the chips wrap
    /// onto a second row on their own when the width is narrowed.
    /// </summary>
    private void FitMiniHeight()
    {
        if (!_isMini || Content is not FrameworkElement root || ActualWidth <= 0) return;

        var edge = BorderThickness;
        root.Measure(new Size(Math.Max(0, ActualWidth - edge.Left - edge.Right), double.PositiveInfinity));
        var height = Math.Ceiling(root.DesiredSize.Height + edge.Top + edge.Bottom);
        if (height <= 0) return;

        MaxHeight = double.PositiveInfinity;
        MinHeight = 0;
        Height = height;
        MinHeight = height;
        MaxHeight = height;
    }

    private void UpdateMiniStatus(double elapsed)
    {
        _miniClock.Text = Ui.Clock(elapsed);
        _miniDot.Fill = _recDot.Fill;
        _miniDot.Opacity = _recDot.Opacity;

        if (_capture.IsPaused)
        {
            _miniSpeaking.Text = "PAUSED · Ctrl+P resumes";
            _miniSpeaking.Foreground = Palette.WarnBrush;
        }
        else if (_marking.ActiveSlot is int slot)
        {
            var name = _session.SpeakerForSlot(slot)?.Name ?? "unknown";
            _miniSpeaking.Text = name + " · " + Ui.Short(Math.Max(0, elapsed - _marking.OpenStartFor(slot)));
            _miniSpeaking.Foreground = Palette.BrushForSlot(slot);
        }
        else
        {
            _miniSpeaking.Text = "nobody speaking";
            _miniSpeaking.Foreground = Palette.TextMutedBrush;
        }

        UpdateMiniWarning();
    }

    /// <summary>
    /// What the notice banner or the dropped-buffer count would say on the
    /// full screen, as one line here: a device lost while the window is small
    /// must not go unseen. Clicking it opens the full screen.
    /// </summary>
    private void UpdateMiniWarning()
    {
        if (_miniWarn is null) return;

        string? warning = null;
        if (_noticeShown) warning = _noticeText.Text;
        else if (_capture.DroppedBuffers > 0) warning = _capture.DroppedBuffers + " dropped buffers";

        var show = _isMini && !string.IsNullOrWhiteSpace(warning);
        _miniWarn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        var text = "⚠ " + warning;
        if (_miniWarn.Content is TextBlock label && label.Text != text)
        {
            label.Text = text;
            _miniWarn.ToolTip = warning + " — click for the full screen";
        }
    }

    private void SetMiniPinned(bool pinned, bool remember = true)
    {
        Topmost = _isMini && pinned;
        _miniPin.Opacity = pinned ? 1 : 0.45;
        _miniPin.ToolTip = pinned
            ? "Always on top — click to let other windows cover it"
            : "Keep this window above other apps";

        if (!remember) return;
        try
        {
            var settings = AppSettingsStore.Load();
            settings.MiniAlwaysOnTop = pinned;
            AppSettingsStore.Save(settings);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not remember the mini window's pin: " + ex.Message);
        }
    }

    private void RememberMiniBounds()
    {
        if (WindowState != WindowState.Normal) return;
        try
        {
            var settings = AppSettingsStore.Load();
            settings.MiniLeft = Left;
            settings.MiniTop = Top;
            settings.MiniWidth = Width;
            AppSettingsStore.Save(settings);
        }
        catch (Exception ex)
        {
            AppPaths.Note("Could not remember the mini window's place: " + ex.Message);
        }
    }

    private static AppSettingsStore.Settings LoadSettingsQuietly()
    {
        try { return AppSettingsStore.Load(); }
        catch (Exception) { return new AppSettingsStore.Settings(); }
    }

    // ---------------------------------------------------------- add speaker

    private void ShowAddStrip()
    {
        if (_session.Speakers.Count >= Speaker.MaxSpeakers)
        {
            _dock.ShowNotice("All " + Speaker.MaxSpeakers + " slots are taken — mark an absent participant instead", false);
            return;
        }

        _addName.Text = "";
        _addRole.Text = "";
        _addStrip.Visibility = Visibility.Visible;
        _addName.Focus();
    }

    private void HideAddStrip()
    {
        _addStrip.Visibility = Visibility.Collapsed;
        Focus();
    }

    /// <summary>
    /// Section 09: the roster grows and hotkeys renumber only by appending,
    /// and the new speaker takes the lowest free key automatically so marking
    /// continues without a dialog.
    /// </summary>
    private void CommitAddSpeaker()
    {
        var name = _addName.Text.Trim();
        if (name.Length == 0)
        {
            HideAddStrip();
            return;
        }

        var slot = _session.Speakers.Count;
        var key = MarkKey.ForSlot(slot);
        for (var candidate = 0; candidate < Speaker.MaxSpeakers; candidate++)
        {
            var option = MarkKey.ForSlot(candidate);
            if (_session.Speakers.All(s => s.Key != option))
            {
                key = option;
                break;
            }
        }

        _session.Speakers.Add(new Speaker
        {
            SlotIndex = slot,
            Name = name,
            Role = _addRole.Text.Trim(),
            Key = key,
        });

        _hotkeys.UnregisterAll();
        _hotkeys.Register(_session.Speakers.Select(s => s.Key));

        HideAddStrip();
        BuildTiles();
        SessionStore.Save(_session);
    }

    // --------------------------------------------------- rename / remove card

    /// <summary>
    /// Rename the speaker on one tile. The roster slot, the key, the colour
    /// and every mark already made against it are untouched — only the label
    /// changes, which is what makes this safe to do mid-meeting: the operator
    /// misheard a name, not who was talking.
    /// </summary>
    private void ShowRenameCard(int slot)
    {
        if (_stopping) return;
        if (_session.SpeakerForSlot(slot) is not { } speaker) return;
        if (!_tiles.TryGetValue(slot, out var tile)) return;

        TextBox Field(string text) => new()
        {
            Text = text,
            FontSize = 15,
            MinWidth = 200,
            Foreground = Palette.TextBrush,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
        };
        var field = Field(speaker.Name);
        var subtitle = Field(speaker.Role ?? "");

        void Commit()
        {
            var name = field.Text.Trim();
            var role = subtitle.Text.Trim();
            CloseCardPopup();
            if (name.Length == 0) name = speaker.Name;
            if (name == speaker.Name && role == (speaker.Role ?? "")) return;

            speaker.Name = name;
            speaker.Role = role;
            if (_tiles.TryGetValue(slot, out var renamed))
            {
                renamed.SetName(name);
                renamed.SetRole(role);
            }

            // Everything that prints a name reads it from the roster, so the
            // dock, the toast and the waveform flags only need telling that
            // it changed. The export reads the subtitle from the same place.
            _toast.SetRoster(_session.Speakers);
            _miniKeys.SetRoster(_session.Speakers);
            _dock.Refresh();
            _dock.ShowNotice("Updated " + name, false);
            PersistSession(_capture.ElapsedSeconds);
        }

        // Enter saves from either field, Esc cancels; Tab moves between them
        // as it does anywhere.
        KeyEventHandler keys = (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseCardPopup(); e.Handled = true; }
        };
        field.KeyDown += keys;
        subtitle.KeyDown += keys;

        var save = Ui.MakeButton("Save", "Enter", "ChipButtonAccent", (_, _) => Commit());
        var cancel = Ui.MakeButton("Cancel", "Esc", "ChipButton", (_, _) => CloseCardPopup());
        cancel.Margin = new Thickness(8, 0, 0, 0);

        var body = Ui.Vertical(10,
            Ui.Section("Edit speaker"),
            Ui.Well(Ui.Vertical(0, Ui.Text("Title", 10, Palette.TextMutedBrush), field),
                new Thickness(10, 6, 10, 6), 6),
            Ui.Well(Ui.Vertical(0, Ui.Text("Subtitle", 10, Palette.TextMutedBrush), subtitle),
                new Thickness(10, 6, 10, 6), 6),
            Ui.Columns(0, Ui.Filler(), save, cancel));

        OpenCardPopup(tile, body);

        // The popup builds its own window when it opens, so the field is not
        // focusable until that has happened — hence the queued focus rather
        // than one on the line after.
        Dispatcher.InvokeAsync(() =>
        {
            field.Focus();
            field.SelectAll();
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// Remove a speaker from the roster, behind two confirmations.
    ///
    /// A speaker who has already been marked is not removable, and the second
    /// step says so rather than asking again: their marks address this slot,
    /// and a roster without it would export rows attributed to "Unknown". The
    /// repair for a wrong name is the ✎ beside this, which keeps the marks.
    /// </summary>
    private void ShowRemoveCard(int slot)
    {
        if (_stopping) return;
        if (_session.SpeakerForSlot(slot) is not { } speaker) return;
        if (!_tiles.TryGetValue(slot, out var tile)) return;

        var marked = _marking.Marks.Count(m => m.SpeakerSlot == slot) + (_marking.IsOpen(slot) ? 1 : 0);
        if (marked > 0)
        {
            var rename = Ui.MakeButton("✎ Rename instead", null, "ChipButtonAccent", (_, _) =>
            {
                CloseCardPopup();
                ShowRenameCard(slot);
            });
            var close = Ui.MakeButton("Close", "Esc", "ChipButton", (_, _) => CloseCardPopup());
            close.Margin = new Thickness(8, 0, 0, 0);

            OpenCardPopup(tile, Ui.Vertical(10,
                Ui.Section("Cannot remove " + speaker.Name, Palette.WarnBrush),
                Wrapped(marked + (marked == 1 ? " mark is" : " marks are") + " already attributed to " +
                        speaker.Name + " in this recording. Removing the card would leave those rows " +
                        "with nobody to name in the export, so the card stays."),
                Ui.Columns(0, Ui.Filler(), rename, close)));
            return;
        }

        ShowRemoveConfirm(tile, speaker, second: false);
    }

    private void ShowRemoveConfirm(SpeakerTile tile, Speaker speaker, bool second)
    {
        var confirm = Ui.MakeButton(second ? "Yes, remove" : "Remove", null, "DangerButton", (_, _) =>
        {
            if (second) RemoveSpeaker(speaker);
            else ShowRemoveConfirm(tile, speaker, second: true);
        });
        var cancel = Ui.MakeButton("Cancel", "Esc", "ChipButton", (_, _) => CloseCardPopup());
        cancel.Margin = new Thickness(8, 0, 0, 0);

        OpenCardPopup(tile, Ui.Vertical(10,
            Ui.Section(second ? "Remove " + speaker.Name + "?" : "Remove speaker", Palette.RecTextBrush),
            Wrapped(second
                ? "This is the second ask. " + speaker.Name + " (" + speaker.KeyLabel +
                  ") leaves the grid and the key stops marking. Nothing already recorded changes."
                : speaker.Name + " has not been marked yet, so the card can go. Their slot " +
                  "number is never reused, so the other speakers keep their colours and keys."),
            Ui.Columns(0, Ui.Filler(), confirm, cancel)));
    }

    private void RemoveSpeaker(Speaker speaker)
    {
        CloseCardPopup();
        _session.Speakers.Remove(speaker);

        // The key is free again the moment the card is gone, so the global
        // registrations are rebuilt rather than left holding it.
        _hotkeys.UnregisterAll();
        _hotkeys.Register(_session.Speakers.Select(s => s.Key));

        BuildTiles();
        _dock.Refresh();
        _dock.ShowNotice("Removed " + speaker.Name + " from the roster", false);
        PersistSession(_capture.ElapsedSeconds);
    }

    private void OpenCardPopup(SpeakerTile tile, UIElement body)
    {
        _cardPopup.IsOpen = false;
        _cardPopup.PlacementTarget = tile;

        var card = Ui.Card(body, new Thickness(14), Palette.AccentBrush);
        card.BorderThickness = new Thickness(1.5);
        card.MinWidth = 260;
        card.Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 4, Opacity = 0.55 };
        _cardPopup.Child = card;
        _cardPopup.IsOpen = true;
    }

    private void CloseCardPopup()
    {
        if (!_cardPopup.IsOpen && _cardPopup.Child is null) return;

        _cardPopup.IsOpen = false;
        _cardPopup.Child = null;

        // The keys go back to marking the moment the card is gone — the same
        // handover the add-speaker strip makes when it closes.
        Focus();
    }

    private static FrameworkElement Wrapped(string text)
    {
        var block = Ui.Wrap(text, 12.5, Palette.TextBodyBrush);
        block.MaxWidth = 300;
        return block;
    }

    // -------------------------------------------------------------- pause

    private void TogglePause()
    {
        if (_capture.IsPaused)
        {
            _capture.Resume();
            if (_pausedAt is DateTime pausedAt)
            {
                _session.PausedTotalSeconds += (DateTime.Now - pausedAt).TotalSeconds;
            }
            _pausedAt = null;
            _pauseButton.Content = PauseContent("⏸ Pause");
        }
        else
        {
            // Pause closes the open mark the same way Stop does and drops the
            // paused span out of the file entirely, so the timeline the
            // operator sees after resuming is continuous — because the file is.
            _marking.AutoCloseAt(_capture.ElapsedSeconds);
            _capture.Pause();
            _pausedAt = DateTime.Now;
            _session.PauseCount++;
            _pauseButton.Content = PauseContent("▶ Resume");
        }
        PersistSession(_capture.ElapsedSeconds);
    }

    private static UIElement PauseContent(string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Ui.Text(label, 13.5, Palette.TextBodyBrush));
        row.Children.Add(Ui.Mono("Ctrl+P", 11, Palette.TextMutedBrush));
        ((FrameworkElement)row.Children[1]).Margin = new Thickness(7, 0, 0, 0);
        return row;
    }

    // --------------------------------------------------------------- stop

    private void BeginStopConfirm()
    {
        _awaitingStopConfirm = true;
        _confirmText.Text = "Stop recording? " + Ui.Clock(_capture.ElapsedSeconds) +
                            " captured · Enter to confirm, Esc to keep going";
        _confirmBanner.Visibility = Visibility.Visible;
    }

    private void CancelStopConfirm()
    {
        _awaitingStopConfirm = false;
        _confirmBanner.Visibility = Visibility.Collapsed;
    }

    private void ConfirmStop()
    {
        if (_stopping) return;
        _stopping = true;

        CloseCardPopup();
#if !VOXMARK_LITE
        // A correction still open in the strip has to land before the export
        // reads the segment it is editing.
        _transcriptView?.CommitEdit();
#endif
        _timer.Stop();
        _capture.SlicesAvailable -= OnSlices;
        _capture.DeviceChanged -= OnDeviceChanged;
        _capture.PartRolled -= OnPartRolled;
        _marking.Changed -= OnMarkingChanged;

        // Any mark still open at Stop is closed at the stop timestamp and
        // flagged in the Markdown with auto-closed (section 08).
        _marking.AutoCloseAt(_capture.ElapsedSeconds);

        _session.AudioDurationSeconds = _capture.ElapsedSeconds;
        _session.AudioParts = _capture.Parts.ToList();
        if (_session.AudioParts.Count > 0) _session.AudioFileName = _session.AudioParts[0].FileName;
        _session.Marks = _marking.Marks.Select(m => m.Clone()).OrderBy(m => m.StartSeconds).ToList();
        _session.Gaps = _marking.ComputeGaps(_session.AudioDurationSeconds).ToList();
        _session.DroppedBufferCount = _capture.DroppedBuffers;
        _session.EndedAt = DateTimeOffset.Now;

        // The cheap, durable steps first: if a slow step below takes the
        // process down, the summary and an up-to-date Markdown are on disk.
        AppPaths.Trace("Stop: session save");
        try { SessionStore.Save(_session); }
        catch (Exception ex) { AppPaths.Trace("Stop: session save failed: " + ex.Message); }
        WriteAutosave(_session.AudioDurationSeconds);

        AppPaths.Trace("Stop: transcript flush");
        StopTranscription();

        AppPaths.Trace("Stop: MP3 finalise");
        _capture.Stop();
        PowerKeepAwake.End();
        _hotkeys.Dispose();
        _journal.Dispose();
        _toast.HideNow();

        AppPaths.Trace("Stop: session save (final)");
        SessionStore.Save(_session);

        AppPaths.Trace("Stop: Markdown write");

        var export = new ExportWindow(_session, alreadyWritten: false);
        export.Show();

        Closing -= OnClosing;
        try { _toast.Close(); } catch (Exception) { }
        Close();
    }

    /// <summary>
    /// Let recognition finish what it has queued, then let it go. The wait is
    /// bounded because this is the Stop path: the operator pressing Stop must
    /// never be left watching a spinner while a GPU catches up, and anything
    /// unfinished is still complete in the MP3.
    /// </summary>
    private void StopTranscription()
    {
#if !VOXMARK_LITE
        if (_transcription is not null)
        {
            _capture.PcmAvailable -= _transcription.Push;
            _transcription.StopAndFlush(TimeSpan.FromSeconds(8));
            _transcription.SegmentRecognised -= OnSegmentRecognised;
            _transcription.StatusChanged -= OnTranscriptionStatus;

            // The timer is already stopped by now, so the last chunks the
            // flush produced are still sitting in the queue.
            DrainRecognised();

            _session.TranscriptionDroppedSeconds = _transcription.DroppedSeconds;
            _session.Transcript = _session.Transcript.OrderBy(t => t.StartSeconds).ToList();

            _transcription.Dispose();
        }
#endif
        _transcriptStore?.Dispose();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_stopping) return;

        // Stop is the only exit, and it is guarded. Closing the window
        // minimises instead; global hotkeys and the toast keep working.
        e.Cancel = true;
        WindowState = WindowState.Minimized;
        if (!_awaitingStopConfirm) ShowNotice("Still recording in the background — " + GlobalHotkeyService.Prefix + "1…0 keep marking. Press Esc here to stop.");
    }
}
