using System.Xml;
using System.Xml.Linq;
using Agentstration.Asc.Xml;

namespace Agentstration.Schemas;

public sealed class XmlContentLimitException(string rule, DataContractLimit limit) : XmlException("An XML processing limit was exceeded.")
{
    public string Rule { get; } = rule;
    public DataContractLimit Limit { get; } = limit;
}

public static class BoundedXml
{
    public static XDocument Parse(string value, CancellationToken ct, XmlContentOptions? options = null)
    {
        var limits = options ?? new();
        limits.Validate();
        return XmlInput.Parse(value, limits.MaximumDocumentBytes, limits.MaximumDepth,
            limits.MaximumNodes, limits.MaximumAttributesPerElement, Check, ct);
    }

    private static void Check(long actual, int maximum, string unit, string setting)
    {
        if (actual > maximum) throw new XmlContentLimitException("xml_" + unit + "_limit",
            new(unit, actual, Maximum: maximum, Setting: XmlContentOptions.SectionName + ":" + setting));
    }
}
