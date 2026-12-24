using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Agentstration.Asc.Xml;

/// <summary>Bounded XML input and local schema validation without external resources.</summary>
public static class XmlInput
{
    public static XDocument Parse(string value, int maximumDocumentBytes, int maximumDepth, int maximumNodes, int maximumAttributesPerElement,
        Action<long, int, string, string> check, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(check);
        ct.ThrowIfCancellationRequested();
        check(Encoding.UTF8.GetByteCount(value), maximumDocumentBytes, "utf8Bytes", "MaximumDocumentBytes");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maximumDocumentBytes,
            MaxCharactersFromEntities = 1024
        };
        using var reader = XmlReader.Create(new StringReader(value), settings);
        var nodes = 0;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            check(reader.Depth, maximumDepth, "xmlDepth", "MaximumDepth");
            check(++nodes, maximumNodes, "xmlNodes", "MaximumNodes");
            check(reader.AttributeCount, maximumAttributesPerElement, "xmlAttributes", "MaximumAttributesPerElement");
        }
        using var content = XmlReader.Create(new StringReader(value), settings);
        return XDocument.Load(content, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
    }

    public static void RequireLocalSchema(XDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        if (document.Root?.Name != xs + "schema" || document.Descendants().Any(e =>
            e.Name == xs + "import" || e.Name == xs + "include" || e.Name == xs + "redefine"
            || e.Name == xs + "pattern"))
            throw new XmlException("A standalone XSD is required; imports, includes, redefinitions and patterns are unsupported.");
    }
}
