using System.Net;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class FlowDetailsDesignerTests
{
    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, false, true)]
    [DataRow(false, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, false)]
    [DataRow(true, true, true)]
    public async Task ManagedFlowMetadataRemainsReadOnlyInTheOwnerScope(bool extension, bool orchestration, bool administrator)
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var owner = administrator ? ResourceScopeRef.Instance : ResourceScopeRef.Workspace(workspaceId);
        var permissions = new HashSet<string>(StringComparer.Ordinal)
        {
            AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite,
            AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute
        };
        if (administrator)
        {
            permissions.UnionWith([AuthorizationPermissions.TenantsRead, AuthorizationPermissions.ResourcesDelete,
                AuthorizationPermissions.AuthorizationRead, AuthorizationPermissions.AuthorizationWrite]);
        }
        var snapshot = new ConsoleContextSnapshot(Guid.NewGuid(), administrator ? "Administrator" : "Local writer",
            owner.Value, administrator ? ConsoleContextKind.Instance : ConsoleContextKind.Workspace,
            Guid.NewGuid(), "test", "Test tenant", workspaceId, "default", "Default workspace", permissions, [], []);
        context.Services.AddSingleton<IConsoleNavigationContext>(new FlowCollectionNavigation(owner.Value));
        context.Services.AddSingleton<IConsoleContextProvider>(new TestConsoleContextProvider(snapshot));
        context.Services.AddScoped<ConsoleContextState>();
        var client = new FlowClientStub(orchestration, scopeRef: owner, managed: !extension, extensionManaged: extension);
        var supplied = await client.GetFlowAsync("sample", CancellationToken.None);
        client.SnapshotOverride = new(supplied with
        {
            Metadata = supplied.Metadata with { Annotations = new Dictionary<string, string> { ["note"] = "Supplied" } }
        }, "\"managed\"");
        context.Services.AddSingleton<IFlowApiClient>(client);
        if (orchestration) context.Services.AddSingleton<IManagementApiClient>(new ManagementClientStub());

        var page = context.Render<FlowDetails>(p => p.Add(c => c.FlowId, "sample"));
        page.WaitForElement("[data-testid=flow-identity-summary]");
        SelectFlowSection(context, "definition/identity");
        var form = page.WaitForElement(orchestration ? "[data-testid=flow-orchestration-editor]" : "[data-testid=flow-definition-form]");
        Assert.AreEqual(ResourceReadOnlyReason.Managed, page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.DefinitionReadOnlyReason);
        Assert.IsTrue(page.FindComponent<ResourceDefinitionForm>().Instance.ReadOnly);
        Assert.AreEqual("owner", page.Find("[data-testid=label-key]").GetAttribute("value"));
        Assert.AreEqual("platform", page.Find("[data-testid=label-value]").GetAttribute("value"));
        Assert.AreEqual("note", page.Find("[data-testid=flow-annotation-key]").GetAttribute("value"));
        Assert.AreEqual("Supplied", page.Find("[data-testid=flow-annotation-value]").GetAttribute("value"));
        Assert.IsTrue(page.Find("[data-testid=label-key]").HasAttribute("disabled"));
        Assert.IsTrue(page.Find("[data-testid=label-value]").HasAttribute("disabled"));
        Assert.IsTrue(page.Find("[data-testid=flow-annotation-key]").HasAttribute("readonly"));
        Assert.IsTrue(page.Find("[data-testid=flow-annotation-value]").HasAttribute("readonly"));
        Assert.IsEmpty(page.FindAll("[data-testid=labels-editor] button, [data-testid=flow-annotations] button, .flow-header-designer"));
        await form.SubmitAsync();
        Assert.AreEqual(0, client.DraftLoadCount);
        Assert.IsEmpty(client.Writes);
        Assert.IsNull(client.LastDefinitionUpdate);
        SelectFlowSection(context, "yaml");
        var editor = page.FindComponent<ResourceYamlEditor>().Instance;
        Assert.IsTrue(editor.ReadOnly);
        var metadata = ResourceManifestSerializer.FromYaml<JsonElement>(editor.Value).GetProperty("metadata");
        Assert.AreEqual("platform", metadata.GetProperty("tags").GetProperty("owner").GetString());
        Assert.AreEqual("Supplied", metadata.GetProperty("annotations").GetProperty("note").GetString());
    }

    private static void EditFlowMetadata(IRenderedComponent<FlowDetails> page)
    {
        page.Find("[data-testid=label-value]").Input("reviewers");
        page.Find("[data-testid=flow-annotation-add]").Click();
        page.Find("[data-testid=flow-annotation-key]").Input("note");
        page.Find("[data-testid=flow-annotation-value]").Input("null");
    }

    [TestMethod]
    [DataRow("en-US")]
    [DataRow("fr-FR")]
    public async Task NavigatingToTheSavedManifestNeverDiscardsOrExportsPendingMaps(string locale)
    {
        using var culture = new TestCultureScope(locale);
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            var form = page.FindComponent<ResourceDefinitionForm>().Instance.EditContext;
            EditFlowMetadata(page);
            SelectFlowSection(context, "yaml");
            var editor = page.FindComponent<ResourceYamlEditor>().Instance;
            Assert.IsTrue(editor.ReadOnly);
            var prior = ResourceManifestSerializer.FromYaml<JsonElement>(editor.Value).GetProperty("metadata");
            Assert.AreEqual("platform", prior.GetProperty("tags").GetProperty("owner").GetString());
            Assert.IsFalse(prior.GetProperty("annotations").TryGetProperty("note", out _));
            Assert.IsEmpty(client.Writes);
            SelectFlowSection(context, "definition/identity");
            Assert.AreSame(form, page.FindComponent<ResourceDefinitionForm>().Instance.EditContext);
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            SelectFlowSection(context, "yaml");
            var saved = ResourceManifestSerializer.FromYaml<JsonElement>(page.FindComponent<ResourceYamlEditor>().Instance.Value).GetProperty("metadata");
            Assert.AreEqual("reviewers", saved.GetProperty("tags").GetProperty("owner").GetString());
            Assert.AreEqual("null", saved.GetProperty("annotations").GetProperty("note").GetString());
            CollectionAssert.AreEqual(new[] { "metadata" }, client.Writes);
        }
    }

    [TestMethod]
    public async Task LosingWritePermissionAfterConfigurationStopsMetadataWithoutDroppingTheLocalDraft()
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            var permissions = (HashSet<string>)context.Services.GetRequiredService<ConsoleContextState>().Current!.Permissions;
            client.AfterConfiguration = () => permissions.Remove("resources/write");
            page.Find("[data-testid=flow-definition-display-name]").Input("Changed");
            EditFlowMetadata(page);
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            CollectionAssert.AreEqual(new[] { "configuration" }, client.Writes);
            Assert.IsNull(client.LastMetadataPatch);
            Assert.HasCount(1, page.FindAll("[data-testid=flow-configuration-saved]"));
            Assert.IsTrue(page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.HasDraft);
            Assert.IsTrue(page.FindComponent<ResourceDefinitionForm>().Instance.ReadOnly);
            Assert.AreEqual("reviewers", page.Find("[data-testid=label-value]").GetAttribute("value"));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MixedSaveRejectsEitherStaleRevisionBeforeWritingAndRetainsBothDrafts(bool staleConfiguration)
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            page.Find("[data-testid=flow-definition-display-name]").Input("Local");
            EditFlowMetadata(page);
            var prior = await client.GetDraftAsync("sample", CancellationToken.None);
            client.DraftOverride = staleConfiguration ? prior with { ETag = "\"other\"" } : prior with { MetadataETag = "\"other\"" };
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();

            Assert.IsEmpty(client.Writes);
            Assert.AreEqual("Local", page.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
            Assert.AreEqual("reviewers", page.Find("[data-testid=label-value]").GetAttribute("value"));
            Assert.AreEqual("null", page.Find("textarea[data-testid=flow-annotation-value]").GetAttribute("value"));
            Assert.HasCount(1, page.FindAll("[data-testid=flow-refresh-conflict]"));
            Assert.HasCount(1, page.FindAll(".unsaved-changes-bar"));
        }
    }

    [TestMethod]
    public async Task FailedConfigurationDoesNotWriteMetadata()
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            client.SimulateDraftConflict = true;
            page.Find("[data-testid=flow-definition-display-name]").Input("Changed");
            EditFlowMetadata(page);
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            CollectionAssert.AreEqual(new[] { "configuration" }, client.Writes);
            Assert.IsNull(client.LastMetadataPatch);
            Assert.IsEmpty(page.FindAll("[data-testid=flow-configuration-saved]"));
            Assert.HasCount(1, page.FindAll(".unsaved-changes-bar"));
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(403)]
    [DataRow(412)]
    public async Task ManualRetryOnlyResubmitsPendingMetadataAndHonorsServerRechecks(int retryStatus)
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            client.MetadataFailure = HttpStatusCode.ServiceUnavailable;
            page.Find("[data-testid=flow-definition-display-name]").Input("Changed");
            EditFlowMetadata(page);
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            Assert.AreEqual("\"metadata-1\"", client.LastDraftUpdate?.ExpectedMetadataETag);
            Assert.AreEqual("\"etag-1\"", client.LastDraftETag);
            Assert.AreEqual("reviewers", client.LastMetadataPatch?.Tags?["owner"]);
            Assert.AreEqual("null", client.LastMetadataPatch?.Annotations?["note"]);
            Assert.HasCount(1, page.FindAll("[data-testid=flow-configuration-saved]"));
            Assert.HasCount(1, page.FindAll(".unsaved-changes-bar"));

            await page.InvokeAsync(() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync());
            CollectionAssert.AreEqual(new[] { "configuration", "metadata" }, client.Writes);
            client.MetadataFailure = retryStatus == 0 ? null : (HttpStatusCode)retryStatus;
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            CollectionAssert.AreEqual(new[] { "configuration", "metadata", "metadata" }, client.Writes);
            Assert.AreEqual("reviewers", page.Find("[data-testid=label-value]").GetAttribute("value"));
            Assert.AreEqual("null", page.Find("textarea[data-testid=flow-annotation-value]").GetAttribute("value"));
            Assert.HasCount(retryStatus == 0 ? 0 : 1, page.FindAll(".unsaved-changes-bar"));
            Assert.HasCount(retryStatus == 0 ? 0 : 1, page.FindAll("[data-testid=flow-configuration-saved]"));
            Assert.HasCount(retryStatus == 0 ? 1 : 0, page.FindAll(".flow-definition-success"));
        }
    }

    [TestMethod]
    public async Task LargeMultilineAnnotationRoundTripsWithoutChangingTagsOrConfiguration()
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            var text = new string('é', 8192) + "\n  line=null\ntrailing  ";
            page.Find("[data-testid=flow-annotation-add]").Click();
            page.Find("[data-testid=flow-annotation-key]").Input("note");
            page.Find("[data-testid=flow-annotation-value]").Input(text);
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();

            CollectionAssert.AreEqual(new[] { "metadata" }, client.Writes);
            Assert.IsNull(client.LastMetadataPatch?.Tags);
            Assert.AreEqual(text, client.LastMetadataPatch?.Annotations?["note"]);
            Assert.IsEmpty(page.FindAll(".unsaved-changes-bar"));
        }
    }

    [TestMethod]
    public async Task ClearingTheOnlyTagWritesAnEmptyMapWithoutAnnotationsOrFunctionalChanges()
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            page.Find(".label-remove").Click();
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            CollectionAssert.AreEqual(new[] { "metadata" }, client.Writes);
            Assert.IsNotNull(client.LastMetadataPatch);
            Assert.IsNotNull(client.LastMetadataPatch.Tags);
            Assert.IsEmpty(client.LastMetadataPatch.Tags);
            Assert.IsNull(client.LastMetadataPatch.Annotations);
            Assert.IsEmpty(page.FindAll(".unsaved-changes-bar"));
        }
    }

    [TestMethod]
    [DataRow(false, "en-US")]
    [DataRow(true, "fr-FR")]
    public async Task ReservedTagShowsTheLocalizedErrorAndCanBeCorrectedBeforeSaving(bool orchestration, string locale)
    {
        using var culture = new TestCultureScope(locale);
        var (context, client, page) = DetailsFoundation(orchestration);
        using (context)
        {
            var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();
            var form = orchestration ? "[data-testid=flow-orchestration-editor]" : "[data-testid=flow-definition-form]";
            page.Find("[data-testid=label-key]").Input(FlowMetadataKeys.Contract);
            await page.Find(form).SubmitAsync();
            Assert.AreEqual(strings["InvalidMetadata"].Value, page.Find(form + " .validation-message[role=alert]").TextContent.Trim());
            Assert.IsEmpty(client.Writes);
            Assert.IsNull(client.LastDefinitionUpdate);
            Assert.AreEqual("platform", page.Find("[data-testid=label-value]").GetAttribute("value"));

            page.Find("[data-testid=label-key]").Input("team");
            Assert.IsEmpty(page.FindAll(form + " .validation-message"));
            await page.Find(form).SubmitAsync();
            CollectionAssert.AreEqual(new[] { "metadata" }, client.Writes);
            Assert.AreEqual("platform", client.LastMetadataPatch?.Tags?["team"]);
            Assert.IsNull(client.LastDefinitionUpdate);
        }
    }

    [TestMethod]
    public async Task OrchestrationMetadataSaveAdoptsRefreshedConfigurationAndKeepsPublicationInput()
    {
        var (context, client, page) = DetailsFoundation(orchestration: true);
        using (context)
        {
            SelectFlowSection(context, "definition/configuration");
            page.Find("[data-testid=flow-publish-version]").Input("9.0.0");
            SelectFlowSection(context, "definition/identity");
            EditFlowMetadata(page);
            var prior = await client.GetFlowAsync("sample", CancellationToken.None);
            client.SnapshotOverride = new(prior with { DisplayName = "Concurrent title" }, "\"newer-definition\"");
            await page.InvokeAsync(() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync());
            Assert.HasCount(1, page.FindAll("[data-testid=flow-refresh-conflict]"));
            await page.Find("[data-testid=flow-orchestration-editor]").SubmitAsync();

            CollectionAssert.AreEqual(new[] { "metadata" }, client.Writes);
            Assert.IsNull(client.LastDefinitionUpdate);
            Assert.IsEmpty(page.FindAll("[data-testid=flow-refresh-conflict]"));
            var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();
            Assert.AreEqual(strings["MetadataSaved"].Value, page.Find("[data-testid=flow-status-message]").TextContent.Trim());
            Assert.AreEqual("Concurrent title", page.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
            Assert.AreEqual("9.0.0", page.Find("[data-testid=flow-publish-version]").GetAttribute("value"));
            SelectFlowSection(context, "yaml");
            var manifest = ResourceManifestSerializer.FromYaml<JsonElement>(page.FindComponent<ResourceYamlEditor>().Instance.Value);
            Assert.AreEqual("Concurrent title", manifest.GetProperty("definition").GetProperty("displayName").GetString());
            Assert.AreEqual("null", manifest.GetProperty("metadata").GetProperty("annotations").GetProperty("note").GetString());

            SelectFlowSection(context, "definition/identity");
            page.Find("[data-testid=flow-definition-display-name]").Input("Subsequent edit");
            await page.Find("[data-testid=flow-orchestration-editor]").SubmitAsync();
            Assert.AreEqual("\"newer-definition\"", client.LastDefinitionETag);
            Assert.AreEqual("Subsequent edit", client.LastDefinitionUpdate?.DisplayName);
        }
    }

    [TestMethod]
    public async Task OrchestrationMetadataRetryPreservesTheNewLocalConfigurationAndBufferedRefresh()
    {
        var (context, client, page) = DetailsFoundation(orchestration: true);
        using (context)
        {
            client.MetadataFailure = HttpStatusCode.ServiceUnavailable;
            page.Find("[data-testid=flow-definition-display-name]").Input("First save");
            EditFlowMetadata(page);
            await page.Find("[data-testid=flow-orchestration-editor]").SubmitAsync();
            Assert.HasCount(1, page.FindAll("[data-testid=flow-configuration-saved]"));
            page.Find("[data-testid=flow-definition-display-name]").Input("Keep this local edit");
            var prior = await client.GetFlowAsync("sample", CancellationToken.None);
            client.SnapshotOverride = new(prior with { DisplayName = "Concurrent title" }, "\"newer-definition\"");
            await page.InvokeAsync(() => page.FindComponent<ConsoleResourceDetailsTemplate>().Instance.OnRefresh.InvokeAsync());
            client.MetadataFailure = null;
            await page.Find("[data-testid=flow-orchestration-editor]").SubmitAsync();

            CollectionAssert.AreEqual(new[] { "metadata", "metadata" }, client.Writes);
            Assert.AreEqual("First save", client.LastDefinitionUpdate?.DisplayName);
            Assert.AreEqual("Keep this local edit", page.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
            Assert.HasCount(1, page.FindAll("[data-testid=flow-refresh-conflict]"));
            await page.Find(".unsaved-changes-bar button[type=button]").ClickAsync();
            Assert.AreEqual("Concurrent title", page.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
            Assert.AreEqual("reviewers", page.Find("[data-testid=label-value]").GetAttribute("value"));
        }
    }

    [TestMethod]
    public async Task ProtectedAnnotationCannotBeInjectedDuringMixedSave()
    {
        var (context, client, page) = DetailsFoundation();
        using (context)
        {
            page.Find("[data-testid=flow-definition-display-name]").Input("Changed");
            EditFlowMetadata(page);
            page.Find("[data-testid=flow-annotation-key]").Input(FlowMetadataKeys.Contract);
            await page.Find("[data-testid=flow-definition-form]").SubmitAsync();
            Assert.IsEmpty(client.Writes);
            Assert.IsNotEmpty(page.FindComponent<ResourceDefinitionForm>().Instance.EditContext.GetValidationMessages());
        }
    }
}
