using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapExtensionReferencePreparationTests
{
    [TestMethod]
    [DataRow("extension.public", "ExtensionRegistration", null)]
    [DataRow("extension.public", "Tool", null)]
    [DataRow(null, "Tool", "search")]
    [DataRow("extension.public", null, "search")]
    [DataRow("extension.public", "Tool", " ")]
    public void IncompleteIdentityUsesTheTypedSelectorDiagnostic(string? extensionId, string? kind, string? contributionId)
    {
        var exception = Assert.ThrowsExactly<BootstrapDependencyException>(() => BootstrapExtensionReferencePreparation.Validate(new()
        {
            ExtensionId = extensionId!,
            Kind = kind!,
            ContributionId = contributionId!
        }));

        Assert.AreEqual("contribution_selector_invalid", exception.Code);
    }

    [TestMethod]
    [DataRow("ExtensionRegistration", "", null)]
    [DataRow("Tool", "search", "1.0.0")]
    public void CompleteRegistrationAndContributionIdentitiesRemainValid(string kind, string contributionId, string? version)
    {
        BootstrapExtensionReferencePreparation.Validate(new()
        {
            ExtensionId = "extension.public",
            Kind = kind,
            ContributionId = contributionId,
            Version = version
        });
    }

    [TestMethod]
    [DataRow("""{"extensionContribution":{"extensionId":"extension.public","kind":"Tool"}}""")]
    [DataRow("""{"extension":{"id":"extension.public","instanceId":false}}""")]
    public async Task InvalidStructuredResourceSelectorIsRejectedBeforeResolution(string definition)
    {
        var preparation = new BootstrapExtensionReferencePreparation(resolver: null);
        var exception = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() => preparation.ResolveDocumentAsync(
            Resource(definition), ["extension"], ResourceScopeRef.Instance, [], default));

        Assert.AreEqual("contribution_selector_invalid", exception.Code);
        Assert.IsNull(exception.InnerException);
    }

    [TestMethod]
    public void RequirementDiscoveryUsesTheSameTypedDiagnosticForIncompleteContribution()
    {
        var profile = new LoadedBootstrapProfile(
            new BootstrapProfileSummary("profile", "Profile", null, BootstrapProfileScope.Instance, 1, 1, "digest", []),
            ".", [new(Resource("""{"extensionContribution":{"extensionId":"extension.public","kind":"Tool"}}"""), "resource.yaml")]);
        var operation = new BootstrapResourceOperationContext("profile", ".", BootstrapProfileScope.Instance);

        var exception = Assert.ThrowsExactly<BootstrapDependencyException>(() => BootstrapExtensionReferencePreparation.Requirements(
            profile, operation, new Dictionary<string, IBootstrapResourceHandler>(), []));

        Assert.AreEqual("contribution_selector_invalid", exception.Code);
        Assert.IsNull(exception.InnerException);
    }

    private static BootstrapResourceDocument Resource(string definition) => new()
    {
        Kind = "Fixture",
        Metadata = new() { Name = "resource" },
        Definition = JsonSerializer.Deserialize<JsonElement>(definition)
    };
}
