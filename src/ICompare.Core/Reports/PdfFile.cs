using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace ICompare.Core.Reports;

/// <summary>
/// Writes the objects of a PDF file one after the other, so that a report with a thousand pages does not have to be in
/// memory. What is on the pages is up to the caller.
/// </summary>
/// <param name="file">Must be at its start. It stays open.</param>
public sealed class PdfFile
{
    private readonly Stream _file;
    private readonly List<long> _positions = [];

    public PdfFile(Stream file)
    {
        _file = file;

        // The second line tells programs that send files around that this is not text.
        Write("%PDF-1.7\n%"u8);
        Write([0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
    }

    /// <summary>Gives a number to an object that is written later.</summary>
    public int Reserve()
    {
        _positions.Add(-1);
        return _positions.Count;
    }

    /// <summary>Writes an object with a number from <see cref="Reserve"/>.</summary>
    /// <param name="content">What the format says, such as a dictionary.</param>
    public void Add(int number, string content)
    {
        Start(number);
        Write(content);
        Write("\nendobj\n"u8);
    }

    public int Add(string content)
    {
        int number = Reserve();
        Add(number, content);
        return number;
    }

    /// <summary>Writes data, such as what is on a page.</summary>
    /// <param name="entries">What else belongs into its dictionary.</param>
    /// <param name="isCompressed">True if there is no point in making it smaller.</param>
    public void AddData(int number, ReadOnlySpan<byte> data, string entries = "", bool isCompressed = false)
    {
        if (!isCompressed)
        {
            using var output = new MemoryStream();
            using (var compressor = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) compressor.Write(data);
            data = output.GetBuffer().AsSpan(0, (int)output.Length);
            entries += " /Filter /FlateDecode";
        }

        Start(number);
        Write(string.Create(CultureInfo.InvariantCulture, $"<< /Length {data.Length} {entries} >>\nstream\n"));
        Write(data);
        Write("\nendstream\nendobj\n"u8);
    }

    public int AddData(ReadOnlySpan<byte> data, string entries = "", bool isCompressed = false)
    {
        int number = Reserve();
        AddData(number, data, entries, isCompressed);
        return number;
    }

    /// <summary>Writes the end. Every number must have an object by now.</summary>
    /// <param name="root">The number of the catalogue.</param>
    /// <param name="info">The number of the object with the title and the like.</param>
    public void Finish(int root, int info)
    {
        long start = _file.Position;
        var table = new StringBuilder();
        table.Append(CultureInfo.InvariantCulture, $"xref\n0 {_positions.Count + 1}\n0000000000 65535 f \n");
        foreach (long position in _positions)
        {
            if (position < 0) throw new InvalidOperationException("An object is missing.");
            table.Append(CultureInfo.InvariantCulture, $"{position:D10} 00000 n \n");
        }

        table.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {_positions.Count + 1} /Root {root} 0 R /Info {info} 0 R >>\nstartxref\n{start}\n%%EOF\n");
        Write(table.ToString());
    }

    /// <summary>Text for a title and the like, but not for a page.</summary>
    public static string Encode(string text) => $"<FEFF{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}>";

    /// <summary>A number with as many digits as anybody can see.</summary>
    public static string Format(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private void Start(int number)
    {
        _positions[number - 1] = _file.Position;
        Write(string.Create(CultureInfo.InvariantCulture, $"{number} 0 obj\n"));
    }

    private void Write(string text) => Write(Encoding.Latin1.GetBytes(text));

    private void Write(ReadOnlySpan<byte> data) => _file.Write(data);
}
