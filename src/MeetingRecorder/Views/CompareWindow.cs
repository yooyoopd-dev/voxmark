using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using MeetingRecorder.Models;
using MeetingRecorder.Services;
using MeetingRecorder.Theme;

namespace MeetingRecorder.Views;

/// <summary>
/// Live transcript beside the final pass's, one final-pass chunk per row
/// (#55): words the final pass dropped struck through in red on the left,
/// words it added in green on the right. Read-only, and it names no
/// Whisper.net type, so Lite opens it too.
/// </summary>
public sealed class CompareWindow : ShellWindow
{
    private readonly List<TranscriptDiff.Chunk> _chunks;
    private readonly StackPanel _rows = new();
    private readonly CheckBox _changedOnly;

    public CompareWindow(RecordingSession session)
        : base("Live vs final — " + session.Title, 1100, 760)
    {
        MinWidth = 720;
        MinHeight = 480;
        Bar.CanMaximise = true;

        _chunks = MarkdownExporter.CompareChunks(session);
        _changedOnly = new CheckBox
        {
            Content = "Changed chunks only",
            Foreground = Palette.TextBodyBrush,
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _changedOnly.Click += (_, _) => BuildRows();

        var changed = _chunks.Count(c => c.Changed > 0);
        var edits = _chunks.Sum(c => c.Changed);
        var words = Math.Max(1, _chunks.Sum(c => c.LiveWords));

        var heading = Ui.Text("Live vs final transcript", 22);
        var summary = Ui.Wrap(
            changed + " of " + _chunks.Count + " chunks changed · " + edits + " of " + _chunks.Sum(c => c.LiveWords) +
            " live words differ (" + (edits * 100.0 / words).ToString("0.0") + " %). Struck red: only live had it. " +
            "Green: only the final pass has it.",
            13, Palette.TextDimBrush);
        summary.Margin = new Thickness(0, 6, 0, 12);

        var tools = Ui.Columns(1, _changedOnly, Ui.Filler());
        tools.Margin = new Thickness(0, 0, 0, 10);

        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rows,
            Padding = new Thickness(0, 4, 8, 4),
        };

        var done = Ui.MakeButton("Done", null, "AccentButton", (_, _) => Close());
        done.HorizontalAlignment = HorizontalAlignment.Right;
        done.Margin = new Thickness(0, 14, 0, 0);

        var body = new DockPanel { LastChildFill = true, Margin = new Thickness(24) };
        var top = Ui.Vertical(0, heading, summary, tools);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(done, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(done);
        body.Children.Add(Ui.Well(scroller, new Thickness(12, 4, 4, 4)));
        SetBody(body);

        BuildRows();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };
    }

    private void BuildRows()
    {
        _rows.Children.Clear();
        var only = _changedOnly.IsChecked == true;
        foreach (var chunk in _chunks)
        {
            if (only && chunk.Changed == 0) continue;
            var tokens = TranscriptDiff.Diff(chunk.Live, chunk.Final);

            var title = Ui.Mono(
                TranscriptDiff.Clock(chunk.Start) + " → " + TranscriptDiff.Clock(chunk.End) + " · " + chunk.Speaker +
                " · " + chunk.Changed + (chunk.Changed == 1 ? " word changed" : " words changed"),
                12, Palette.TextMutedBrush);
            title.Margin = new Thickness(0, 10, 0, 4);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var live = Side(tokens, liveSide: true);
            var final = Side(tokens, liveSide: false);
            Grid.SetColumn(live, 0);
            Grid.SetColumn(final, 2);
            grid.Children.Add(live);
            grid.Children.Add(final);

            _rows.Children.Add(title);
            _rows.Children.Add(grid);
            _rows.Children.Add(Ui.Rule(8, 0));
        }

        if (_rows.Children.Count == 0)
        {
            _rows.Children.Add(Ui.Text(only ? "No chunk changed." : "No final transcript to compare.", 13,
                Palette.TextMutedBrush));
        }
    }

    private static TextBlock Side(IEnumerable<TranscriptDiff.Token> tokens, bool liveSide)
    {
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13.5,
            Foreground = Palette.TextBodyBrush,
        };
        block.Inlines.Add(new Run(liveSide ? "live  " : "final  ") { Foreground = Palette.TextMutedBrush, FontSize = 11.5 });
        foreach (var token in tokens)
        {
            switch (token.Op)
            {
                case TranscriptDiff.Op.Same:
                    block.Inlines.Add(new Run(token.Word + " "));
                    break;
                case TranscriptDiff.Op.Removed when liveSide:
                    block.Inlines.Add(new Run(token.Word) { Foreground = Palette.RecTextBrush, TextDecorations = TextDecorations.Strikethrough });
                    block.Inlines.Add(new Run(" "));
                    break;
                case TranscriptDiff.Op.Added when !liveSide:
                    block.Inlines.Add(new Run(token.Word) { Foreground = Palette.GoodBrush });
                    block.Inlines.Add(new Run(" "));
                    break;
            }
        }
        return block;
    }
}
