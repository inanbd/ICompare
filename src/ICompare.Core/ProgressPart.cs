namespace ICompare.Core;

/// <summary>Lets one step of a longer operation report its own progress from 0 to 1.</summary>
internal sealed class ProgressPart(IProgress<double> target, double from, double to) : IProgress<double>
{
    public void Report(double value) => target.Report(from + value * (to - from));
}

internal static class ProgressExtensions
{
    public static IProgress<double>? Part(this IProgress<double>? progress, double from, double to) =>
        progress is null ? null : new ProgressPart(progress, from, to);
}
