using System.Globalization;
using System.Text;
using ExcelDataReader;
using ExcelDataReader.Exceptions;

namespace ICompare.Core.Tables;

/// <summary>Reads Excel files. Only values count, and not how they look or the formulas behind them.</summary>
internal static class Workbook
{
    // CSV files can be larger, but not what is held in memory.
    private const long MaxSize = 1L << 30;

    /// <summary>The separator that <see cref="Read"/> uses.</summary>
    public const char Separator = '\t';

    /// <summary>Recognises Excel files by their first bytes, and the old format also by its name.</summary>
    public static bool Is(ReadOnlySpan<byte> start, string path)
    {
        // Word and others use the same old format. Files with a password are in it too, whatever is inside.
        if (start.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0])) return Path.GetExtension(path).ToLowerInvariant() is ".xls" or ".xlt" or ".xlsx" or ".xlsm" or ".xlsb";
        if (!start.StartsWith("PK\x03\x04"u8)) return false;
        try
        {
            using var file = Open(path);
            using var archive = new System.IO.Compression.ZipArchive(file);
            return archive.Entries.Any(entry => entry.FullName is "xl/workbook.xml" or "xl/workbook.bin");
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Reads a sheet as a table with <see cref="Separator"/>, which keeps large sheets small in memory.</summary>
    /// <param name="sheet">The name of the sheet. The first one is read if there is none with this name.</param>
    /// <returns>The names of all sheets, the one that was read, and its text in UTF-8.</returns>
    public static (IReadOnlyList<string> Sheets, string Sheet, ReadOnlyMemory<byte> Text) Read(
        string path, string? sheet, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // Old files name the code page of their text.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            using var file = Open(path);
            using var reader = ExcelReaderFactory.CreateReader(file);
            var sheets = new List<string>();
            do sheets.Add(reader.Name);
            while (reader.NextResult());

            int index = Math.Max(0, sheets.FindIndex(name => name.Equals(sheet, StringComparison.OrdinalIgnoreCase)));
            reader.Reset();
            for (int i = 0; i < index; i++) reader.NextResult();
            return (sheets, sheets[index], ReadSheet(reader, progress, cancellationToken));
        }
        catch (InvalidPasswordException e)
        {
            throw new NotSupportedException($"{Path.GetFileName(path)} is protected with a password.", e);
        }
        catch (Exception e) when (e is ExcelReaderException or InvalidDataException or System.Xml.XmlException or FormatException or ArgumentException
            or InvalidOperationException or IndexOutOfRangeException or NullReferenceException or KeyNotFoundException or InvalidCastException)
        {
            // Damaged files surprise the library in many ways.
            throw new NotSupportedException($"{Path.GetFileName(path)} is damaged or not an Excel file.", e);
        }
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static ReadOnlyMemory<byte> ReadSheet(IExcelDataReader reader, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var output = new MemoryStream();
        using (var writer = new StreamWriter(output, new UTF8Encoding(false), 64 * 1024, leaveOpen: true))
        {
            for (int row = 1; reader.Read(); row++)
            {
                for (int column = 0; column < reader.FieldCount; column++)
                {
                    if (column > 0) writer.Write(Separator);
                    Write(writer, Format(reader, column));
                }

                writer.Write('\n');
                if (row % 1024 != 0) continue;
                cancellationToken.ThrowIfCancellationRequested();
                if (output.Length > MaxSize) throw new NotSupportedException("The sheet is too large.");
                if (reader.RowCount > 0) progress?.Report(Math.Min(1, (double)row / reader.RowCount));
            }
        }

        return output.GetBuffer().AsMemory(0, (int)output.Length);
    }

    private static void Write(StreamWriter writer, string cell)
    {
        if (cell.AsSpan().IndexOfAny("\"\t\r\n") < 0)
        {
            writer.Write(cell);
            return;
        }

        writer.Write('"');
        writer.Write(cell.Replace("\"", "\"\""));
        writer.Write('"');
    }

    private static string Format(IExcelDataReader reader, int column)
    {
        if (reader.GetCellError(column) is { } error)
        {
            return error switch
            {
                CellError.NULL => "#NULL!",
                CellError.DIV0 => "#DIV/0!",
                CellError.VALUE => "#VALUE!",
                CellError.REF => "#REF!",
                CellError.NAME => "#NAME?",
                CellError.NUM => "#NUM!",
                CellError.NA => "#N/A",
                _ => "#ERROR",
            };
        }

        return reader.GetValue(column) switch
        {
            null => "",
            string text => text,

            double number => Format(number),
            bool isTrue => isTrue ? "TRUE" : "FALSE",

            // A time without a date belongs to the day before the calendar of Excel starts.
            DateTime { Year: < 1900 } time => time.ToString("HH:mm:ss.FFF", CultureInfo.InvariantCulture),
            DateTime date => date.ToString(date.TimeOfDay == default ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFF", CultureInfo.InvariantCulture),
            TimeSpan duration => Format(duration),
            var other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? "",
        };
    }
    /// <summary>
    /// Writes a number with the 15 digits that Excel calculates with. More would show differences that Excel does
    /// not show itself.
    /// </summary>
    /// <remarks>
    /// Excel stores 17 digits, but many other programs 16. Rounding to 16 first gives the same text for both, even
    /// if the last of them is a 5.
    /// </remarks>
    internal static string Format(double number)
    {
        const int digits = 15;
        string text = number.ToString("E15", CultureInfo.InvariantCulture);
        int decimals = digits - 1 - (double.IsFinite(number) ? int.Parse(text.AsSpan(text.IndexOf('E') + 1), CultureInfo.InvariantCulture) : digits);

        // Outside of what a decimal number can hold exactly, being off by one digit is acceptable.
        if (decimals is < 0 or > 27) return number.ToString("G15", CultureInfo.InvariantCulture);
        decimal rounded = Math.Round(decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture), decimals, MidpointRounding.AwayFromZero);
        return ((double)rounded).ToString("G15", CultureInfo.InvariantCulture);
    }

    /// <summary>Writes a duration like 31:05:00, as Excel does. It is stored as a part of a day, so it is never exact.</summary>
    private static string Format(TimeSpan duration)
    {
        duration = TimeSpan.FromMilliseconds(Math.Round(duration.TotalMilliseconds));
        string sign = duration < TimeSpan.Zero ? "-" : "";
        duration = duration.Duration();
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{(long)duration.TotalHours:00}:{duration.ToString(@"mm\:ss\.FFF", CultureInfo.InvariantCulture).TrimEnd('.')}");
    }
}
