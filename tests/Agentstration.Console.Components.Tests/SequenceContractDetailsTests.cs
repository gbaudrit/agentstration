using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.Schemas;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class SequenceContractDetailsTests
{
    [TestMethod]
    [DataRow("en-US", "Derived", "Exact reference")]
    [DataRow("fr-FR", "Déduit", "Référence exacte")]
    public void LongNamesAndVersionRemainCompleteWithExactEvidenceInsideTheDisclosure(string locale, string derived, string reference)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context();
        const string name = "schema-des-actualites-des-collectivites-et-des-alertes-territoriales";
        var contract = new SchemaBindingSnapshot("operation.content", BuiltinXmlSchemaFormatHandler.Format, null,
            JsonSerializer.SerializeToElement("<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"/>"), "exact-definition-hash",
            new() { Name = name, Version = "1.2.3", ScopeRef = ResourceScopeRef.Instance, Namespace = ResourceNamespace.Default, SchemaPath = "/items" })
        { ParentDefinitionHash = "exact-parent-hash" };
        var rendered = context.Render<SequenceContractDetails>(p => p.Add(c => c.Label, "Input").Add(c => c.Contract, contract).Add(c => c.Provenance, derived));
        var summary = rendered.Find("summary");
        Assert.Contains(name, summary.TextContent);
        Assert.Contains("1.2.3", summary.TextContent);
        Assert.Contains(derived, summary.TextContent);
        Assert.DoesNotContain("exact-definition-hash", summary.TextContent);
        Assert.DoesNotContain("xml-xsd", summary.TextContent);
        Assert.IsFalse(rendered.Find("details").HasAttribute("open"));
        Assert.Contains(reference, rendered.Find("dl").TextContent);
        Assert.Contains("/items", rendered.Find("dl").TextContent);
        Assert.Contains("exact-definition-hash", rendered.Find("dl").TextContent);
        Assert.Contains("exact-parent-hash", rendered.Find("dl").TextContent);
        Assert.IsTrue(rendered.FindComponent<SchemaDocumentEditor>().Instance.ReadOnly);
    }

    [TestMethod]
    [DataRow("en-US", "Undetermined")]
    [DataRow("fr-FR", "Non déterminé")]
    public void UnknownContractDoesNotInventANameVersionOrProvenance(string locale, string unknown)
    {
        using var culture = new TestCultureScope(locale);
        using var context = Context();
        var rendered = context.Render<SequenceContractDetails>();
        Assert.Contains(unknown, rendered.Find("summary").TextContent);
        Assert.IsEmpty(rendered.FindAll(".sequence-contract-version,.sequence-contract-origin,dl"));
    }

    [TestMethod]
    public void AParentHashAloneDoesNotClaimThatAnAdoptedContractWasDerived()
    {
        using var context = Context();
        var contract = new SchemaBindingSnapshot("operation.content", BuiltinXmlSchemaFormatHandler.Format, null,
            JsonSerializer.SerializeToElement("<schema/>"), "hash")
        { ParentDefinitionHash = "parent" };
        var rendered = context.Render<SequenceContractDetails>(p => p.Add(c => c.Contract, contract));
        Assert.IsEmpty(rendered.FindAll(".sequence-contract-origin"));
    }

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(o => o.ResourcesPath = "Resources");
        return context;
    }
}
