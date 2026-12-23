using ICompare.Core.Text;

namespace ICompare.Core.Diff;

/// <summary>A run of a document's lines that one worker reads in one go.</summary>
/// <param name="FirstLine">Line number in the source.</param>
/// <param name="DocumentLine">Number of the same line in the document.</param>
internal readonly record struct LineChunk(LinePiece Piece, int FirstLine, int Count, int DocumentLine)
{
    /// <summary>Cuts a document into chunks of about one index block (4 MB) each.</summary>
    public static List<LineChunk> Split(TextDocument document)
    {
        var chunks = new List<LineChunk>();
        for (int i = 0; i < document.Pieces.Length; i++)
        {
            var piece = document.Pieces[i];
            int documentOffset = document.GetPieceFirstLine(i) - piece.FirstLine;
            int line = piece.FirstLine, end = piece.FirstLine + piece.Count;
            for (int block = piece.Source.Lines.FindBlockOfLine(line); line < end; block++)
            {
                int chunkEnd = Math.Min(end, piece.Source.Lines.GetBlockLines(block).End);
                if (chunkEnd > line) chunks.Add(new LineChunk(piece, line, chunkEnd - line, line + documentOffset));
                line = Math.Max(line, chunkEnd);
            }
        }

        return chunks;
    }
}

/// <summary>One worker's readers, one for each source it has met.</summary>
internal sealed class LineReaders(CompareOptions options) : IDisposable
{
    private readonly Dictionary<TextSource, LineReader> _readers = [];

    /// <summary>Returns a reader that is about to read the given lines and nothing after them.</summary>
    public LineReader Get(TextSource source, int firstLine, int count)
    {
        if (!_readers.TryGetValue(source, out var reader)) _readers[source] = reader = new LineReader(source, options);
        reader.ReadLimit = source.Lines.GetBounds(firstLine + count - 1).End;
        return reader;
    }

    public void Dispose()
    {
        foreach (var reader in _readers.Values) reader.Dispose();
    }
}
