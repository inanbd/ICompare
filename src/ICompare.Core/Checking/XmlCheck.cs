using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Resolvers;
using ICompare.Core.Editing;
using ICompare.Core.Text;

namespace ICompare.Core.Checking;

/// <summary>Finds the first mistake in XML files of any size.</summary>
internal static partial class XmlCheck
{
    public static void Run(TextDocument document, ProblemList problems, CancellationToken cancellationToken)
    {
        var resolver = new Resolver();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = resolver, MaxCharactersFromEntities = 10_000_000, CloseInput = true };
        try
        {
            using var reader = XmlReader.Create(new DocumentReader(document, cancellationToken), settings);
            while (reader.Read())
            {
            }
        }
        catch (XmlException e)
        {
            // Entities can be defined in a file that is not looked at.
            if (resolver.IsIncomplete && e.Message.Contains("entity", StringComparison.OrdinalIgnoreCase)) return;
            var position = new TextPosition(Math.Clamp(e.LineNumber - 1, 0, document.LineCount - 1), Math.Max(0, e.LinePosition - 1));
            problems.Add(position, PositionText().Replace(e.Message, ""));
        }
    }

    [GeneratedRegex(@" Line \d+, position \d+\.$")]
    private static partial Regex PositionText();

    /// <summary>Knows the definitions of XHTML. Nothing is ever loaded from the network or from other files.</summary>
    private sealed class Resolver : XmlResolver
    {
        private readonly XmlPreloadedResolver _known = new();

        /// <summary>True if there are definitions somewhere else.</summary>
        public bool IsIncomplete { get; private set; }

        public override Uri ResolveUri(Uri? baseUri, string? relativeUri) => _known.ResolveUri(baseUri, relativeUri);

        public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
        {
            if (_known.PreloadedUris.Contains(absoluteUri)) return _known.GetEntity(absoluteUri, role, ofObjectToReturn);
            IsIncomplete = true;
            return new MemoryStream();
        }
    }
}
