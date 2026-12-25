using System.Windows.Media;
using ICompare.Core.Reports;

namespace ICompare.App.Reports;

/// <summary>The colours of a report on paper. They are the ones of the light theme.</summary>
internal static class ReportColors
{
    public static Color Text { get; } = Create(0x1B1B1B);
    public static Color Quiet { get; } = Create(0x6E6E6E);
    public static Color Accent { get; } = Create(0x005FB8);
    public static Color Line { get; } = Create(0xD0D0D0);
    public static Color Note { get; } = Create(0xF5F5F5);

    private static readonly Color Gap = Create(0xEEEEEE), Changed = Create(0xFFF5D6), LeftOnly = Create(0xFDE4E4), RightOnly = Create(0xDDF4DF), Unimportant = Create(0xE1EEFB);

    private static readonly Color ChangedMark = Create(0xFFD566), LeftOnlyMark = Create(0xF6AEAE), RightOnlyMark = Create(0x9CDBA5), UnimportantMark = Create(0xBCDAF5);

    /// <summary>What is behind a cell. Null for nothing.</summary>
    public static Color? GetBackground(ReportTone tone) => tone switch
    {
        ReportTone.Gap => Gap,
        ReportTone.Changed => Changed,
        ReportTone.LeftOnly => LeftOnly,
        ReportTone.RightOnly => RightOnly,
        ReportTone.Unimportant => Unimportant,
        _ => null,
    };

    /// <summary>What is behind a part of a text that stands out.</summary>
    public static Color GetMark(ReportTone tone) => tone switch
    {
        ReportTone.LeftOnly => LeftOnlyMark,
        ReportTone.RightOnly => RightOnlyMark,
        ReportTone.Unimportant => UnimportantMark,
        _ => ChangedMark,
    };

    public static Color GetText(ReportTone tone) => tone is ReportTone.Quiet or ReportTone.Note ? Quiet : Text;

    private static Color Create(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
