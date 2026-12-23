using System.Windows;
using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Diff;
using ICompare.Core.Merge;
using Microsoft.Win32;

namespace ICompare.App.Controls;

/// <summary>The colours of the diff view for a light or a dark theme.</summary>
internal sealed class DiffColors
{
    private static readonly DiffColors Light = new()
    {
        Background = Brush(0xFF, 0xFF, 0xFF),
        Gutter = Brush(0xF5, 0xF5, 0xF5),
        Text = Brush(0x1B, 0x1B, 0x1B),
        LineNumber = Brush(0x6E, 0x6E, 0x6E),
        Gap = Brush(0xEE, 0xEE, 0xEE),
        Changed = Brush(0xFF, 0xF5, 0xD6),
        ChangedText = Brush(0xFF, 0xD5, 0x66),
        LeftOnly = Brush(0xFD, 0xE4, 0xE4),
        LeftOnlyText = Brush(0xF6, 0xAE, 0xAE),
        RightOnly = Brush(0xDD, 0xF4, 0xDF),
        RightOnlyText = Brush(0x9C, 0xDB, 0xA5),
        ChangedMark = Brush(0xC7, 0x8A, 0x00),
        LeftOnlyMark = Brush(0xC9, 0x3B, 0x3B),
        RightOnlyMark = Brush(0x2E, 0x8B, 0x3D),
        Accent = Brush(0x00, 0x5F, 0xB8),
        Selection = Brush(0xAD, 0xD6, 0xFF),
        CurrentRow = Brush(0x00, 0x5F, 0xB8, 0x12),
        Match = Brush(0xD9, 0xC2, 0xFF),
    };

    private static readonly DiffColors Dark = new()
    {
        Background = Brush(0x1E, 0x1E, 0x1E),
        Gutter = Brush(0x27, 0x27, 0x27),
        Text = Brush(0xE6, 0xE6, 0xE6),
        LineNumber = Brush(0x9A, 0x9A, 0x9A),
        Gap = Brush(0x2D, 0x2D, 0x2D),
        Changed = Brush(0x3D, 0x35, 0x1C),
        ChangedText = Brush(0x7A, 0x5F, 0x0C),
        LeftOnly = Brush(0x4A, 0x25, 0x27),
        LeftOnlyText = Brush(0x8A, 0x3C, 0x40),
        RightOnly = Brush(0x1F, 0x40, 0x28),
        RightOnlyText = Brush(0x2F, 0x76, 0x40),
        ChangedMark = Brush(0xE3, 0xB3, 0x41),
        LeftOnlyMark = Brush(0xF0, 0x7B, 0x7B),
        RightOnlyMark = Brush(0x6C, 0xCB, 0x7B),
        Accent = Brush(0x60, 0xCD, 0xFF),
        Selection = Brush(0x26, 0x4F, 0x78),
        CurrentRow = Brush(0x60, 0xCD, 0xFF, 0x14),
        Match = Brush(0x5F, 0x45, 0x94),
    };

    public required Brush Background { get; init; }
    public required Brush Gutter { get; init; }
    public required Brush Text { get; init; }
    public required Brush LineNumber { get; init; }
    public required Brush Gap { get; init; }
    public required Brush Changed { get; init; }
    public required Brush ChangedText { get; init; }
    public required Brush LeftOnly { get; init; }
    public required Brush LeftOnlyText { get; init; }
    public required Brush RightOnly { get; init; }
    public required Brush RightOnlyText { get; init; }
    public required Brush ChangedMark { get; init; }
    public required Brush LeftOnlyMark { get; init; }
    public required Brush RightOnlyMark { get; init; }
    public required Brush Accent { get; init; }

    /// <summary>Opaque, because blue over the yellow of changed text would turn green.</summary>
    public required Brush Selection { get; init; }
    public required Brush CurrentRow { get; init; }

    /// <summary>Marks text that was searched for.</summary>
    public required Brush Match { get; init; }

    /// <summary>Picks the set that suits the element's current theme, judged by its text colour.</summary>
    public static DiffColors For(FrameworkElement element)
    {
        var text = (element.TryFindResource("TextFillColorPrimaryBrush") as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor;
        return text.R + text.G + text.B > 3 * 128 ? Dark : Light;
    }

    /// <summary>Draws an element again when the user switches between light and dark.</summary>
    public static void RedrawOnChange(FrameworkElement element)
    {
        // The event is static, so it would keep the element alive after its tab is closed.
        element.Loaded += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= Redraw;
            SystemEvents.UserPreferenceChanged += Redraw;
        };
        element.Unloaded += (_, _) => SystemEvents.UserPreferenceChanged -= Redraw;

        void Redraw(object sender, UserPreferenceChangedEventArgs e) => element.Dispatcher.BeginInvoke(element.InvalidateVisual);
    }

    public Brush GetMark(RowKind kind) => kind switch
    {
        RowKind.LeftOnly => LeftOnlyMark,
        RowKind.RightOnly => RightOnlyMark,
        _ => ChangedMark,
    };

    /// <summary>
    /// The colours of a merge: red for what still has to be decided, green for what was merged without asking,
    /// and yellow for what the user decided.
    /// </summary>
    public (Brush Line, Brush Text, Brush Mark) GetMergeColors(MergeState state) => state switch
    {
        MergeState.Open => (LeftOnly, LeftOnlyText, LeftOnlyMark),
        MergeState.Automatic => (RightOnly, RightOnlyText, RightOnlyMark),
        _ => (Changed, ChangedText, ChangedMark),
    };

    /// <summary>The colour that stands for a difference in the overview.</summary>
    public Brush GetMark(ITextSession session, int hunk) => session switch
    {
        MergeSession merge => GetMergeColors(merge.Hunks[hunk].State).Mark,
        TextCompareSession { Diff.Hunks: var hunks } => GetMark(
            hunks[hunk].RightCount == 0 ? RowKind.LeftOnly : hunks[hunk].LeftCount == 0 ? RowKind.RightOnly : RowKind.Changed),
        _ => ChangedMark,
    };

    private static SolidColorBrush Brush(byte red, byte green, byte blue, byte alpha = 0xFF)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }
}
