namespace ICompare.Core.Reports;

public static class ReportFile
{
    /// <summary>Writes a file that is either complete or not there at all.</summary>
    /// <param name="write">Gets a stream that can be read and written anywhere.</param>
    public static void Write(string path, Action<Stream> write)
    {
        string temporary = Path.Join(Path.GetDirectoryName(Path.GetFullPath(path)), $".icompare-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 256 * 1024)) write(file);
            if (File.Exists(path)) FileReplacer.Replace(temporary, path);
            else File.Move(temporary, path);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
