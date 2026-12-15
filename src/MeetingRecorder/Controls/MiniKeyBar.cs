using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MeetingRecorder.Models;
using MeetingRecorder.Theme;

namespace MeetingRecorder.Controls;

/// <summary>
/// The recording screen's mini mode stands in for the tile grid with one row
/// of small chips: each carries only its speaker's key, in the speaker's
/// colour. Left click marks, right click gives the current turn to that
/// speaker — the same two actions a tile has — and the tooltip names who it is.
/// The speaker talking now is filled; an absent one is faded, as on the tiles.
/// </summary>
public sealed class MiniKeyBar : WrapPanel
{
    public const double ChipWidth = 34;
    public const double ChipHeight = 24;

    private readonly Dictionary<int, (Border Chip, TextBlock Label, Speaker Speaker)> _chips = new();
    private readonly Dictionary<int, (bool Open, bool Absent)> _painted = new();

    public event Action<int>? Tapped;
    public event Action<int>? ReassignRequested;

    public MiniKeyBar()
    {
        Orientation = Orientation.Horizontal;
    }

    public void SetRoster(IEnumerable<Speaker> speakers)
    {
        Children.Clear();
        _chips.Clear();
        _painted.Clear();

        foreach (var speaker in speakers)
        {
            var slot = speaker.SlotIndex;
            var label = new TextBlock
            {
                Text = speaker.KeyLabel,
                FontFamily = Views.Ui.MonoFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var chip = new Border
            {
                Width = ChipWidth,
                Height = ChipHeight,
                Margin = new Thickness(0, 0, 4, 4),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                BorderBrush = Palette.BrushForSlot(slot),
                Child = label,
                Cursor = Cursors.Hand,
                ToolTip = speaker.ToString() + " · " + speaker.KeyLabel,
                SnapsToDevicePixels = true,
            };
            chip.MouseLeftButtonUp += (_, e) => { Tapped?.Invoke(slot); e.Handled = true; };
            chip.MouseRightButtonUp += (_, e) => { ReassignRequested?.Invoke(slot); e.Handled = true; };

            _chips[slot] = (chip, label, speaker);
            Children.Add(chip);
            Paint(slot, isOpen: false);
        }
    }

    /// <summary>Repaint every chip for who is speaking now; cheap enough for the 100 ms tick.</summary>
    public void Update(Func<int, bool> isOpen)
    {
        foreach (var slot in _chips.Keys) Paint(slot, isOpen(slot));
    }

    private void Paint(int slot, bool isOpen)
    {
        var (chip, label, speaker) = _chips[slot];
        var state = (isOpen, speaker.IsAbsent);
        if (_painted.TryGetValue(slot, out var last) && last == state) return;
        _painted[slot] = state;

        var color = Palette.ForSlot(slot);
        chip.Background = isOpen ? Palette.BrushForSlot(slot) : Palette.TintBrush(color, 0.16);
        chip.BorderThickness = new Thickness(isOpen ? 2 : 1);
        chip.BorderBrush = isOpen ? Palette.TextBrush : Palette.BrushForSlot(slot);
        label.Foreground = isOpen ? Palette.VoidBrush : Palette.BrushForSlot(slot);
        chip.Opacity = speaker.IsAbsent && !isOpen ? 0.4 : 1;
    }
}
