using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.Core.Reports;

namespace ICompare.App.Reports;

/// <summary>Writes a report as a PDF file. The fonts are in the file, and the text can be selected and searched for.</summary>
internal static class PdfReport
{
    /// <summary>A PDF file counts in points.</summary>
    private const double Scale = 72.0 / 96;

    private const double LayoutShare = 0.4;

    /// <param name="size">The paper, in units of 1/96 inch.</param>
    public static void Save(Report report, string path, Size size, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
        ReportFile.Write(path, file => Write(report, file, size, progress, cancellationToken));

    private static void Write(Report report, Stream file, Size size, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var layout = new ReportLayout(report, size, new PartProgress(progress, 0, LayoutShare), cancellationToken);
        var pdf = new PdfFile(file);
        var (fonts, pictures) = (new Dictionary<GlyphTypeface, PdfFont>(), new Dictionary<ReportPicture, int>());
        int pages = pdf.Reserve();
        var numbers = new List<int>();
        for (int i = 0; i < layout.PageCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(LayoutShare + (1 - LayoutShare) * i / layout.PageCount);
            var canvas = new PdfCanvas(pdf, fonts, pictures);
            layout.Draw(i, canvas);

            // All lengths count from the top left corner, as on the screen.
            string start = $"{PdfFile.Format(Scale)} 0 0 {PdfFile.Format(-Scale)} 0 {PdfFile.Format(size.Height * Scale)} cm\n";
            int content = pdf.AddData(Encoding.ASCII.GetBytes(start + canvas.Content));
            numbers.Add(pdf.Add(
                $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {PdfFile.Format(size.Width * Scale)} {PdfFile.Format(size.Height * Scale)}] /Contents {content} 0 R "
                + $"/Resources << /Font << {canvas.Fonts} >> /XObject << {canvas.Pictures} >> >> >>"));
        }

        foreach (var font in fonts.Values) font.Finish(pdf);
        pdf.Add(pages, $"<< /Type /Pages /Count {numbers.Count} /Kids [{string.Join(' ', numbers.Select(number => $"{number} 0 R"))}] >>");
        int root = pdf.Add($"<< /Type /Catalog /Pages {pages} 0 R /Lang (en) /ViewerPreferences << /DisplayDocTitle true >> >>");
        string date = report.Created.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        pdf.Finish(root, pdf.Add($"<< /Title {PdfFile.Encode(report.Title)} /Subject {PdfFile.Encode(report.Kind)} /Creator (ICompare) /Producer (ICompare) /CreationDate (D:{date}Z) >>"));
    }

    /// <summary>One page. Collects what is drawn on it.</summary>
    private sealed class PdfCanvas(PdfFile pdf, Dictionary<GlyphTypeface, PdfFont> fonts, Dictionary<ReportPicture, int> pictures) : IReportCanvas
    {
        private readonly HashSet<PdfFont> _fonts = [];
        private readonly HashSet<int> _pictures = [];
        private Color? _color;

        public StringBuilder Content { get; } = new();

        /// <summary>The names of everything the page uses, as the format wants them.</summary>
        public string Fonts => string.Join(' ', _fonts.Select(font => $"/F{font.Number} {font.Number} 0 R"));

        public string Pictures => string.Join(' ', _pictures.Select(number => $"/P{number} {number} 0 R"));

        public void FillRectangle(Color color, Rect area)
        {
            Use(color);
            Content.Append($"{PdfFile.Format(area.X)} {PdfFile.Format(area.Y)} {PdfFile.Format(area.Width)} {PdfFile.Format(area.Height)} re f\n");
        }

        public void DrawText(Color color, GlyphRun text)
        {
            Use(color);
            if (!fonts.TryGetValue(text.GlyphTypeface, out var font)) fonts[text.GlyphTypeface] = font = new PdfFont(text.GlyphTypeface, pdf.Reserve());
            if (!font.CanBeEmbedded)
            {
                DrawShape(text.BuildGeometry());
                return;
            }

            _fonts.Add(font);
            font.Use(text);
            Content.Append($"BT /F{font.Number} {PdfFile.Format(text.FontRenderingEmSize)} Tf ");
            if (text.BidiLevel % 2 == 0 && text.GlyphOffsets is null) DrawLine(text);
            else DrawGlyphs(text);
            Content.Append("ET\n");
        }

        /// <summary>Everything in one go. Only glyphs that are not followed at the usual distance need a number.</summary>
        private void DrawLine(GlyphRun text)
        {
            Content.Append($"1 0 0 -1 {PdfFile.Format(text.BaselineOrigin.X)} {PdfFile.Format(text.BaselineOrigin.Y)} Tm [<");
            for (int i = 0; i < text.GlyphIndices.Count; i++)
            {
                ushort glyph = text.GlyphIndices[i];
                Content.Append(glyph.ToString("X4", CultureInfo.InvariantCulture));
                double distance = (text.GlyphTypeface.AdvanceWidths[glyph] - text.AdvanceWidths[i] / text.FontRenderingEmSize) * 1000;
                if (Math.Abs(distance) > 1) Content.Append($"> {PdfFile.Format(distance)} <");
            }

            Content.Append(">] TJ ");
        }

        /// <summary>Each glyph at its own place, for scripts that go from right to left or put signs above others.</summary>
        private void DrawGlyphs(GlyphRun text)
        {
            bool isReversed = text.BidiLevel % 2 != 0;
            double x = text.BaselineOrigin.X;
            for (int i = 0; i < text.GlyphIndices.Count; i++)
            {
                if (isReversed) x -= text.AdvanceWidths[i];
                var offset = text.GlyphOffsets?[i] ?? default;
                Content.Append($"1 0 0 -1 {PdfFile.Format(x + (isReversed ? -offset.X : offset.X))} {PdfFile.Format(text.BaselineOrigin.Y - offset.Y)} Tm <{text.GlyphIndices[i]:X4}> Tj ");
                if (!isReversed) x += text.AdvanceWidths[i];
            }
        }

        private void DrawShape(Geometry shape)
        {
            foreach (var figure in shape.GetFlattenedPathGeometry(0.02, ToleranceType.Absolute).Figures)
            {
                Content.Append($"{Format(figure.StartPoint)} m ");
                foreach (var segment in figure.Segments)
                {
                    var points = segment switch { PolyLineSegment line => line.Points, LineSegment line => [line.Point], _ => (IEnumerable<Point>)[] };
                    foreach (var point in points) Content.Append($"{Format(point)} l ");
                }

                Content.Append("h ");
            }

            Content.Append("f\n");

            static string Format(Point point) => $"{PdfFile.Format(point.X)} {PdfFile.Format(point.Y)}";
        }

        public void DrawPicture(ReportPicture picture, Rect area)
        {
            if (!pictures.TryGetValue(picture, out int number)) pictures[picture] = number = AddPicture(picture);
            _pictures.Add(number);

            // Pictures begin at the bottom in a PDF file.
            Content.Append($"q {PdfFile.Format(area.Width)} 0 0 {PdfFile.Format(-area.Height)} {PdfFile.Format(area.X)} {PdfFile.Format(area.Bottom)} cm /P{number} Do Q\n");
        }

        private int AddPicture(ReportPicture picture)
        {
            var bitmap = DrawingCanvas.Decode(picture);
            string entries = $"/Type /XObject /Subtype /Image /Width {bitmap.PixelWidth} /Height {bitmap.PixelHeight} /BitsPerComponent 8 /ColorSpace /DeviceRGB";
            if (picture.MediaType == "image/jpeg") return pdf.AddData(picture.Data, $"{entries} /Filter /DCTDecode", isCompressed: true);

            var pixels = new uint[bitmap.PixelWidth * bitmap.PixelHeight];
            new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, bitmap.PixelWidth * sizeof(uint), 0);
            byte[] colors = new byte[pixels.Length * 3], opacity = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                uint pixel = pixels[i];
                (colors[i * 3], colors[i * 3 + 1], colors[i * 3 + 2], opacity[i]) = ((byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel, (byte)(pixel >> 24));
            }

            if (opacity.AsSpan().ContainsAnyExcept((byte)255))
                entries += $" /SMask {pdf.AddData(opacity, entries.Replace("DeviceRGB", "DeviceGray", StringComparison.Ordinal))} 0 R";
            return pdf.AddData(colors, entries);
        }

        private void Use(Color color)
        {
            if (color == _color) return;
            _color = color;
            Content.Append($"{Format(color.R)} {Format(color.G)} {Format(color.B)} rg\n");

            static string Format(byte part) => PdfFile.Format(part / 255.0);
        }
    }

    /// <summary>A font, of which the file only has the glyphs that are needed.</summary>
    private sealed class PdfFont
    {
        private const int EntriesPerBlock = 100;

        private readonly GlyphTypeface _typeface;

        // Which text a glyph stands for. The first character that uses it is as good as any other.
        private readonly SortedDictionary<ushort, string> _glyphs = [];

        public PdfFont(GlyphTypeface typeface, int number)
        {
            (_typeface, Number) = (typeface, number);
            CanBeEmbedded = CreateSubset([0]) is not null;
        }

        /// <summary>The number of the object in the file, and part of its name on the pages.</summary>
        public int Number { get; }

        /// <summary>False if the glyphs have to be drawn as shapes.</summary>
        public bool CanBeEmbedded { get; }

        public void Use(GlyphRun text)
        {
            var characters = text.Characters;
            if (text.ClusterMap is not { Count: > 0 } clusters)
            {
                for (int i = 0; i < text.GlyphIndices.Count; i++) _glyphs.TryAdd(text.GlyphIndices[i], i < characters?.Count ? characters[i].ToString() : "");
                return;
            }

            // Some characters share a glyph, and some glyphs a character. Those that follow the first one stand for nothing.
            var texts = new StringBuilder?[text.GlyphIndices.Count];
            for (int i = 0; i < clusters.Count; i++) (texts[clusters[i]] ??= new StringBuilder()).Append(characters[i]);
            for (int i = 0; i < texts.Length; i++) _glyphs.TryAdd(text.GlyphIndices[i], texts[i]?.ToString() ?? "");
        }

        public void Finish(PdfFile pdf)
        {
            if (_glyphs.Count == 0)
            {
                pdf.Add(Number, "null");
                return;
            }

            string family = new([.. (_typeface.Win32FamilyNames.Values.FirstOrDefault() ?? "Font").Where(char.IsAsciiLetterOrDigit)]);
            string name = $"{(char)('A' + Number / 676 % 26)}{(char)('A' + Number / 26 % 26)}{(char)('A' + Number % 26)}ICM+{(family.Length > 0 ? family : "Font")}";
            byte[] data = CreateSubset([.. _glyphs.Keys]) ?? throw new NotSupportedException($"The font {family} cannot be part of a PDF file.");
            int file = pdf.AddData(data, $"/Length1 {data.Length}");
            int descriptor = pdf.Add(
                $"<< /Type /FontDescriptor /FontName /{name} /Flags 4 /FontBBox [-1000 {Measure(-_typeface.Height + _typeface.Baseline)} 3000 {Measure(_typeface.Baseline)}] /ItalicAngle 0 "
                + $"/Ascent {Measure(_typeface.Baseline)} /Descent {Measure(_typeface.Baseline - _typeface.Height)} /CapHeight {Measure(_typeface.CapsHeight)} /StemV 80 /FontFile2 {file} 0 R >>");
            string widths = string.Join(' ', _glyphs.Keys.Select(glyph => $"{glyph} [{Measure(_typeface.AdvanceWidths[glyph])}]"));
            int descendant = pdf.Add(
                $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> "
                + $"/FontDescriptor {descriptor} 0 R /DW 1000 /W [{widths}] /CIDToGIDMap /Identity >>");
            int texts = pdf.AddData(Encoding.ASCII.GetBytes(CreateTextMap()));
            pdf.Add(Number, $"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H /DescendantFonts [{descendant} 0 R] /ToUnicode {texts} 0 R >>");

            static string Measure(double value) => PdfFile.Format(value * 1000);
        }

        /// <summary>Tells programs which text the glyphs stand for, so that it can be copied and searched.</summary>
        private string CreateTextMap()
        {
            var map = new StringBuilder(
                "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n"
                + "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
            foreach (var entries in _glyphs.Where(entry => entry.Value.Length > 0).Chunk(EntriesPerBlock))
            {
                map.Append(CultureInfo.InvariantCulture, $"{entries.Length} beginbfchar\n");
                foreach (var (glyph, text) in entries) map.Append(CultureInfo.InvariantCulture, $"<{glyph:X4}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}>\n");
                map.Append("endbfchar\n");
            }

            return map.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend").ToString();
        }

        /// <summary>The font with only some of its glyphs. Null if it is of another kind, or if its maker does not allow it.</summary>
        private byte[]? CreateSubset(ushort[] glyphs)
        {
            if (_typeface.EmbeddingRights is FontEmbeddingRight.RestrictedLicense or FontEmbeddingRight.EditableButWithBitmapsOnly or FontEmbeddingRight.EditableButNoSubsettingAndWithBitmapsOnly
                or FontEmbeddingRight.InstallableButWithBitmapsOnly or FontEmbeddingRight.InstallableButNoSubsettingAndWithBitmapsOnly
                or FontEmbeddingRight.PreviewAndPrintButWithBitmapsOnly or FontEmbeddingRight.PreviewAndPrintButNoSubsettingAndWithBitmapsOnly) return null;
            try
            {
                byte[] data = _typeface.ComputeSubset(glyphs);
                return data is [0, 1, 0, 0, ..] or [(byte)'t', (byte)'r', (byte)'u', (byte)'e', ..] ? data : null;
            }
            catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or COMException or ArgumentException)
            {
                return null;
            }
        }
    }
}

/// <summary>Reports the progress of a part of the work. Unlike <see cref="Progress{T}"/>, at once and on the same thread.</summary>
internal sealed class PartProgress(IProgress<double>? progress, double start, double end) : IProgress<double>
{
    public void Report(double value) => progress?.Report(start + (end - start) * value);
}
