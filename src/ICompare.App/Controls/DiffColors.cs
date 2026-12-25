using System.Collections.Frozen;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using ICompare.Core.Diff;
using ICompare.Core.Merge;
using ICompare.Core.Syntax;

namespace ICompare.App.Controls;

/// <summary>The colours of the diff view for a light or a dark theme.</summary>
public sealed class DiffColors
{
    /// <summary>The name that Windows 11 themes have for the colour of text.</summary>
    private const string TextBrush = "TextFillColorPrimaryBrush";

    private static readonly DiffColors Light = new()
    {
        Background = Brush(0xFF, 0xFF, 0xFF),
        Gutter = Brush(0xF5, 0xF5, 0xF5),
        Text = Brush(0x1B, 0x1B, 0x1B),
        LineNumber = Brush(0x6E, 0x6E, 0x6E),
        Gap = Brush(0xEE, 0xEE, 0xEE),
        Stripe = Brush(0x00, 0x00, 0x00, 0x09),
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
        Problem = Brush(0xD1, 0x1A, 0x2A),
        Unimportant = Brush(0xE1, 0xEE, 0xFB),
        UnimportantText = Brush(0xBC, 0xDA, 0xF5),
        UnimportantMark = Brush(0x5B, 0x8D, 0xBE),
        Tokens = CreateTokens(comment: 0x2F6130, keyword: 0x0033B8, text: 0x941B1B, number: 0x0A5546, name: 0x7A1F6B, attribute: 0x734600, directive: 0x56467F),
    };

    private static readonly DiffColors Dark = new()
    {
        Background = Brush(0x1E, 0x1E, 0x1E),
        Gutter = Brush(0x27, 0x27, 0x27),
        Text = Brush(0xE6, 0xE6, 0xE6),
        LineNumber = Brush(0x9A, 0x9A, 0x9A),
        Gap = Brush(0x2D, 0x2D, 0x2D),
        Stripe = Brush(0xFF, 0xFF, 0xFF, 0x09),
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
        Problem = Brush(0xFF, 0x7A, 0x7A),
        Unimportant = Brush(0x1F, 0x2F, 0x40),
        UnimportantText = Brush(0x2F, 0x4F, 0x6E),
        UnimportantMark = Brush(0x6F, 0x9C, 0xC8),
        Tokens = CreateTokens(comment: 0x97D197, keyword: 0x9CCBFF, text: 0xF5BDA0, number: 0xCBE5C0, name: 0xF0B6E8, attribute: 0xEDD59A, directive: 0xCFC1F8),
    };

    public required Brush Background { get; init; }
    public required Brush Gutter { get; init; }
    public required Brush Text { get; init; }
    public required Brush LineNumber { get; init; }
    public required Brush Gap { get; init; }

    /// <summary>Goes over every second row of a list, so that the eye stays in the row. Other colours can be seen through it.</summary>
    public required Brush Stripe { get; init; }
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

    /// <summary>Under a mistake, and for the number of its line.</summary>
    public required Brush Problem { get; init; }

    /// <summary>Behind lines that differ in nothing that counts.</summary>
    public required Brush Unimportant { get; init; }

    /// <summary>Behind characters that differ, but do not count.</summary>
    public required Brush UnimportantText { get; init; }
    public required Brush UnimportantMark { get; init; }

    /// <summary>The colours of code. All of them can be read on every background that text can have.</summary>
    private FrozenDictionary<TokenKind, Brush> Tokens { get; init; } = null!;

    /// <summary>Picks the set that suits the element's current theme, judged by its text colour.</summary>
    public static DiffColors For(FrameworkElement element)
    {
        var text = (element.TryFindResource(TextBrush) as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor;
        return text.R + text.G + text.B > 3 * 128 ? Dark : Light;
    }

    /// <summary>Draws an element again when the theme changes.</summary>
    public static void RedrawOnChange(FrameworkElement element)
    {
        // WPF draws an element again when its text colour changes, and every theme has another one.
        element.SetResourceReference(TextElement.ForegroundProperty, TextBrush);
    }

    public Brush GetText(TokenKind kind) => Tokens[kind];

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

    private static FrozenDictionary<TokenKind, Brush> CreateTokens(int comment, int keyword, int text, int number, int name, int attribute, int directive) =>
        new Dictionary<TokenKind, int>
        {
            [TokenKind.Comment] = comment,
            [TokenKind.Keyword] = keyword,
            [TokenKind.Text] = text,
            [TokenKind.Number] = number,
            [TokenKind.Name] = name,
            [TokenKind.Attribute] = attribute,
            [TokenKind.Directive] = directive,
        }.ToFrozenDictionary(pair => pair.Key, Brush (pair) => Brush((byte)(pair.Value >> 16), (byte)(pair.Value >> 8), (byte)pair.Value));

    private static SolidColorBrush Brush(byte red, byte green, byte blue, byte alpha = 0xFF)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }
}
