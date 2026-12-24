namespace ICompare.Core.Updates;

/// <summary>Replaces a program that is only one file, while it is running.</summary>
public static class ProgramFile
{
    private const string NewEnding = ".new";
    private const string OldEnding = ".old";

    /// <summary>A path for the next version, next to the program, so that it only has to be renamed later.</summary>
    /// <exception cref="UnauthorizedAccessException">Nothing can be written there.</exception>
    public static string CreateReplacement(string program)
    {
        string path = GetPath(program, NewEnding);
        File.Create(path).Dispose();
        return path;
    }

    /// <summary>Puts another file in the place of a program. If that fails, the program stays as it was.</summary>
    public static void Replace(string program, string replacement)
    {
        // Windows does not delete a program that is running, but it can be renamed.
        string old = GetPath(program, OldEnding);
        File.Move(program, old);
        try
        {
            File.Move(replacement, program);
        }
        catch
        {
            File.Move(old, program);
            throw;
        }
    }

    /// <summary>Deletes what earlier updates have left. Returns false if some of it is still running.</summary>
    public static bool CleanUp(string program)
    {
        bool isClean = true;
        try
        {
            foreach (string path in Directory.EnumerateFiles(Path.GetDirectoryName(program)!, Path.GetFileName(program) + ".*"))
            {
                if (!IsLeftover(path[program.Length..])) continue;
                try
                {
                    File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    isClean = false;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then there is nothing to delete either.
        }

        return isClean;

        // Only names that come from here, and not what the user may have put next to the program.
        static bool IsLeftover(string ending) => ending.Length > OldEnding.Length && ending.EndsWith(OldEnding, StringComparison.Ordinal)
            && Guid.TryParseExact(ending[1..^OldEnding.Length], "N", out _);
    }

    private static string GetPath(string program, string ending) => $"{program}.{Guid.NewGuid():N}{ending}";
}
