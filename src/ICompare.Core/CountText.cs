namespace ICompare.Core;

public static class CountText
{
    /// <summary>A number of things, for example "1 file" or "2,000 files".</summary>
    /// <param name="noun">The word for one of them.</param>
    public static string Format(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
}
