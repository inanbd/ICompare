using System.Text;
using ICompare.Core.Diff;
using ICompare.Core.Text;

namespace ICompare.Core.Checking;

/// <summary>
/// Reads a document from start to end, without keeping much of it in memory. Every line ends with "\n", whatever it
/// ends with in the file.
/// </summary>
internal sealed class DocumentReader : TextReader
{
    private const int BatchSize = 1024;
    private const int BlockSize = 32 * 1024;

    private readonly LineReaders _readers = new(CompareOptions.Default);
    private readonly IEnumerator<bool> _blocks;
    private readonly CancellationToken _cancellationToken;
    private char[] _chars = new char[BlockSize + 1];
    private int _position;
    private int _length;

    public DocumentReader(TextDocument document, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _blocks = Load(document).GetEnumerator();
    }

    /// <summary>What comes next. Empty at the end.</summary>
    public ReadOnlySpan<char> Available => _position < _length || Fill() ? _chars.AsSpan(_position, _length - _position) : [];

    /// <summary>Goes on after some of the <see cref="Available"/> characters.</summary>
    public void Skip(int count) => _position += count;

    public override int Peek() => _position < _length || Fill() ? _chars[_position] : -1;

    public override int Read() => _position < _length || Fill() ? _chars[_position++] : -1;

    public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

    public override int Read(Span<char> buffer)
    {
        if (buffer.IsEmpty || (_position == _length && !Fill())) return 0;
        int count = Math.Min(buffer.Length, _length - _position);
        _chars.AsSpan(_position, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _blocks.Dispose();
            _readers.Dispose();
        }

        base.Dispose(disposing);
    }

    private bool Fill()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        (_position, _length) = (0, 0);
        return _blocks.MoveNext();
    }

    /// <summary>Fills the block again and again. Each time it returns, there is at least one character.</summary>
    private IEnumerable<bool> Load(TextDocument document)
    {
        var bounds = new LineBounds[BatchSize];
        foreach (var chunk in LineChunk.Split(document))
        {
            var source = chunk.Piece.Source;
            var reader = _readers.Get(source, chunk.FirstLine, chunk.Count);
            var encoding = source.Format.Encoding;
            for (int start = 0; start < chunk.Count; start += BatchSize)
            {
                int count = Math.Min(BatchSize, chunk.Count - start);
                source.Lines.GetBounds(chunk.FirstLine + start, bounds.AsSpan(0, count));
                for (int i = 0; i < count; i++)
                {
                    int needed = bounds[i].Length > BlockSize ? BlockSize : encoding.GetMaxCharCount((int)bounds[i].Length) + 1;
                    if (_length > 0 && _length + needed > _chars.Length) yield return true;
                    if (needed > _chars.Length) _chars = new char[needed];
                    if (bounds[i].Length <= BlockSize)
                    {
                        _length += encoding.GetChars(reader.GetBytes(bounds[i]), _chars.AsSpan(_length));
                    }
                    else
                    {
                        // A long line comes in parts, and a character can be divided between two of them.
                        var decoder = encoding.GetDecoder();
                        if (_length > 0) yield return true;
                        for (long position = bounds[i].Start; position < bounds[i].End;)
                        {
                            int size = (int)Math.Min(BlockSize / 4, bounds[i].End - position);
                            _length = decoder.GetChars(reader.GetBytes(position, size), _chars, position + size == bounds[i].End);
                            position += size;
                            if (_length > 0) yield return true;
                        }
                    }

                    if (chunk.DocumentLine + start + i < document.LineCount - 1) _chars[_length++] = '\n';
                }
            }
        }

        if (_length > 0) yield return true;
    }
}
