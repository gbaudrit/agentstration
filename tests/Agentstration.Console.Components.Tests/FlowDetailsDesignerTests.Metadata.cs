using System.Net;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.ResourceManagement;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class FlowDetailsDesignerTests
{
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
