using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Exceptions;

namespace ICompare.Core.Documents;

/// <summary>Reads the text of PDF files.</summary>
internal static class PdfFile
{
    /// <summary>Files up to this size are held in memory while they are read, so that several threads can do it.</summary>
    private const long MaxLoadedSize = 512 * 1024 * 1024;

    private const int PagesPerBlock = 16;

    /// <summary>For text that is not from the file, so that it is never joined with something else.</summary>
    private const int NoDirection = -1;

    /// <exception cref="PasswordException">The file needs a password.</exception>
    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    public static DocumentText Read(FileStream file, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        try
        {
            // The library can take forever for a file that was made to do that, so nobody waits for it after cancelling.
            return DeepThread.Run(() => ReadAll(file, progress, cancellationToken)).WaitAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (PdfDocumentEncryptedException)
        {
            throw new PasswordException();
        }
        catch (Exception e) when (IsDamage(e))
        {
            throw new InvalidDataException(e.Message, e);
        }
    }

    /// <summary>Damaged files surprise the library in many ways, so this only leaves out what is certainly something else.</summary>
    private static bool IsDamage(Exception e) => e is not (IOException or OperationCanceledException or OutOfMemoryException or PdfDocumentEncryptedException) || e is EndOfStreamException;

    private static DocumentText ReadAll(FileStream file, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        byte[]? content = null;
        if (file.Length <= MaxLoadedSize)
        {
            content = new byte[file.Length];
            file.ReadExactly(content);
        }

        using var first = Open();
        var pages = new PdfPage[first.NumberOfPages];
        int finished = 0, damaged = 0;
        if (content is null || pages.Length <= PagesPerBlock)
        {
            for (int i = 0; i < pages.Length; i++) ReadPage(first, i);
        }
        else
        {
            // The library reads one page of a document at a time, so every thread gets its own.
            int blocks = (pages.Length + PagesPerBlock - 1) / PagesPerBlock, next = -1;
            var threads = Enumerable.Range(0, Math.Min(Environment.ProcessorCount, blocks)).Select(_ => DeepThread.Run(() =>
            {
                using var document = Open();
                while (Interlocked.Increment(ref next) is var block && block < blocks)
                {
                    for (int i = block * PagesPerBlock; i < Math.Min(pages.Length, (block + 1) * PagesPerBlock); i++) ReadPage(document, i);
                }

                return true;
            }));
            Task.WhenAll(threads).GetAwaiter().GetResult();
        }

        if (damaged == pages.Length) throw new InvalidDataException("No page can be read.");
        var output = PdfParagraphs.Join(pages);
        output.AddForm(ReadForm(first));
        return new DocumentText(DocumentFormat.Pdf, output.ToUtf8(), pages.Length, pages.Count(page => page.Lines.Count == 0));

        PdfDocument Open()
        {
            var options = new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
            return content is null ? PdfDocument.Open(file, options) : PdfDocument.Open(content, options);
        }

        void ReadPage(PdfDocument document, int index)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                pages[index] = Convert(document.GetPage(index + 1));
            }
            catch (Exception e) when (IsDamage(e))
            {
                // The other pages can still be compared, but nobody must think that this one was.
                Interlocked.Increment(ref damaged);
                pages[index] = new PdfPage([new PdfLine($"[Page {index + 1} is damaged]", 0, 0, 0, 1, 0, false, NoDirection, [])], 1, 0);
            }

            progress?.Report((double)Interlocked.Increment(ref finished) / pages.Length);
        }
    }

    private static PdfPage Convert(Page page) => PdfLineBuilder.Build(
        page.Letters.Select(letter => new PdfGlyph(
            Replace(letter.Value), letter.StartBaseLine.X, letter.StartBaseLine.Y, letter.EndBaseLine.X, letter.EndBaseLine.Y, letter.PointSize, letter.FontDetails.IsBold)),
        page.Width, page.Height);

    /// <summary>Some files do not tell which character a sign is. It must not disappear, or a difference would.</summary>
    private static string Replace(string? text) =>
        string.IsNullOrEmpty(text) || (char.IsControl(text[0]) && !char.IsWhiteSpace(text[0])) ? "\uFFFD"
        : text is "\uF0B7" or "\uF0A7" or "\u25CF" or "\u25AA" or "\u2023" or "\u2219" ? "•"
        : text;

    /// <summary>What was filled in, as pairs of a name and a value. It is not part of the text on the pages.</summary>
    private static List<string> ReadForm(PdfDocument document)
    {
        var lines = new List<string>();
        if (!document.TryGetForm(out AcroForm form)) return lines;
        foreach (var field in form.Fields) Add(field, "", 0);
        return lines;

        void Add(AcroFieldBase field, string parent, int depth)
        {
            string? part = field.Information.PartialName;
            string name = string.IsNullOrEmpty(part) ? parent : parent.Length == 0 ? part : $"{parent}.{part}";
            if (field is AcroNonTerminalField group && depth < 50)
            {
                foreach (var child in group.Children) Add(child, name, depth + 1);
            }

            string? value = field switch
            {
                AcroTextField text => text.Value,
                AcroCheckboxField { IsChecked: true } => "☒",
                AcroRadioButtonField { IsSelected: true } button => button.CurrentValue?.Data,
                AcroComboBoxField box => string.Join(", ", box.SelectedOptions),
                AcroListBoxField box => string.Join(", ", box.SelectedOptions),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(value)) lines.Add($"{field.Information.AlternateName ?? name}: {value}");
        }
    }
}
