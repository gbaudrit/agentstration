using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Triggers;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Models;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class FlowDetailsDesignerTests
{
    [TestMethod]
    [DataRow("en-US", "Resource manifest")]
    [DataRow("fr-FR", "Manifeste de la ressource")]
    public void YamlUsesTheStandardEditorAndTheSavedResourceInsteadOfThePendingDraft(string language, string title)
    {
        using var culture = new TestCultureScope(language);
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub { Metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "saved/v1" } };
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var page = context.Render<FlowDetails>(p => p.Add(c => c.FlowId, "sample"));
        Assert.IsEmpty(page.FindAll(".flow-saved-configuration"));
        SelectFlowSection(context, "definition/identity");
        page.Find("[data-testid=flow-definition-display-name]").Input("Pending local title");
        SelectFlowSection(context, "yaml");

        Assert.AreEqual(title, page.Find("[data-testid=flow-yaml-editor] h2").TextContent);
        Assert.HasCount(1, page.FindComponents<ResourceYamlEditor>());
        var editor = page.FindComponent<ResourceYamlEditor>().Instance;
        Assert.IsTrue(editor.ReadOnly);
        Assert.IsFalse(editor.ValueChanged.HasDelegate);
        var manifest = ResourceManifestSerializer.FromYaml<JsonElement>(editor.Value);
        Assert.AreEqual("sample", manifest.GetProperty("metadata").GetProperty("name").GetString());
        Assert.AreEqual("default", manifest.GetProperty("metadata").GetProperty("namespace").GetString());
        Assert.AreEqual("Sample", manifest.GetProperty("definition").GetProperty("displayName").GetString());
        Assert.AreEqual("saved/v1", manifest.GetProperty("definition").GetProperty("metadata").GetProperty(FlowMetadataKeys.Contract).GetString());
        Assert.AreEqual("input", manifest.GetProperty("definition").GetProperty("graph").GetProperty("entryStep").GetString());
        Assert.AreEqual(1, client.DraftLoadCount);
        Assert.IsNull(client.LastDraftUpdate);
    }

    [TestMethod]
    [DataRow("en-US", "Published version")]
    [DataRow("fr-FR", "Version publiée")]
    public void HeaderShowsThePublishedVersionOnceBesideTheTitle(string culture, string description)
    {
        using var locale = new TestCultureScope(culture);
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub { Tags = new Dictionary<string, string> { ["team"] = "data" }, Metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "fixture/v1" } });
        AddConsoleContext(context);

        var page = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "sample"));

        Assert.AreEqual("Version 1.0.0", page.Find(".resource-header-badges .resource-version-badge").TextContent);
        Assert.AreEqual(description, page.Find(".resource-version-badge").GetAttribute("title"));
        Assert.HasCount(1, page.FindAll(".resource-header-badges .resource-metadata > .resource-metadata-badge"));
        Assert.IsEmpty(page.FindAll(".resource-header-copy > .resource-metadata"));
        Assert.Contains("team : data", page.Find(".resource-details-main .resource-identity-summary .labels-summary").TextContent);
        Assert.Contains("team : data", page.Find(".resource-identity-popover .labels-summary").TextContent);
        Assert.DoesNotContain("flow.contract", page.Find(".resource-identity-popover .labels-summary").TextContent);
        Assert.IsFalse(page.Find(".resource-metadata").TextContent.Contains("1.0.0", StringComparison.Ordinal));
        SelectFlowSection(context, "definition/configuration");
        Assert.AreEqual("Version 1.0.0", page.Find(".resource-header-badges .resource-version-badge").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "artifact_processing_json_invalid", "text/plain")]
    [DataRow("fr-FR", "artifact_processing_json_invalid", "text/plain")]
    [DataRow("en-US", "artifact_processing_input_json_invalid", "input Artifact")]
    [DataRow("fr-FR", "artifact_processing_input_json_invalid", "artefact d’entrée")]
    [DataRow("en-US", "artifact_storage_failed", "local copy")]
    [DataRow("fr-FR", "artifact_storage_failed", "copie locale")]
    public void ArtifactJsonErrorsExplainTheCorrectSideAndRemedy(string language, string code, string explanation)
    {
        using var culture = new TestCultureScope(language);
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspace = WorkspaceId.New();
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        var run = new FlowRun
        {
            Id = "invalid-json-run",
            WorkspaceId = workspace,
            FlowId = new("anonymization"),
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Failed,
            Scope = new(Guid.NewGuid(), workspace, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            Error = new(code, "Old generic error", "Tool storage.local.read requires explicit input and output schemas."),
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Instance, new("anonymization"), "1.0.0", null, definition,
                new Dictionary<string, string>(), FlowClientStub.Now)
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);
        var rendered = context.Render<FlowRunDetails>(p => p.Add(c => c.RunId, run.Id));
        Assert.Contains(explanation, rendered.Find("[data-testid='flow-run-error']").TextContent);
        Assert.DoesNotContain("Old generic error", rendered.Find("[data-testid='flow-run-error']").TextContent);
        Assert.HasCount(0, rendered.FindAll("[data-testid='flow-run-error'] .contract-failure-body"));
        if (code == "artifact_storage_failed")
        {
            Assert.HasCount(1, rendered.FindAll(".contract-failure-heading .contract-failure-icon"));
            Assert.DoesNotContain("requires explicit input", rendered.Markup);
            rendered.Find(".contract-failure-toggle").Click();
            Assert.Contains("requires explicit input", rendered.Find(".contract-failure-body").TextContent);
            Assert.Contains(code, rendered.Find(".contract-failure-body").TextContent);
            rendered.Find(".contract-failure-toggle").Click();
        }
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowRunDetailsStrings>>();
        foreach (var tab in new[] { "Causality", "Activity", "RawEvents" })
        {
            SelectFlowSection(context, tab == "RawEvents" ? "raw-events" : tab.ToLowerInvariant());
            Assert.HasCount(0, rendered.FindAll("[data-testid='flow-run-error']"));
        }
        SelectFlowSection(context, "overview");
        Assert.HasCount(1, rendered.FindAll("[data-testid='flow-run-error']"));
        Assert.HasCount(0, rendered.FindAll("[data-testid='flow-run-error'] .contract-failure-body"));
    }

    [TestMethod]
    [DataRow("/instance")]
    [DataRow("/tenants/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
    [DataRow("/workspaces/11111111-1111-1111-1111-111111111111")]
    public void FlowRunRealtimeConnectionPreservesNavigationContext(string scopeRef)
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("live-flow");
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "live-run",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Running,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Instance, flowId, "1.0.0", null, definition,
                new Dictionary<string, string>(), FlowClientStub.Now)
        };
        var realtime = new CapturingRealtimeConfigurator();
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(realtime);
        context.Services.AddSingleton(TimeProvider.System);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo($"/flow-runs/live-run?context={Uri.EscapeDataString(scopeRef)}");

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        rendered.WaitForAssertion(() => Assert.IsNotNull(realtime.Endpoint));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(realtime.Endpoint!.Query);
        Assert.AreEqual(scopeRef, query["context"].ToString());
        Assert.AreNotEqual(run.ExecutionScopeRef.Value, query["context"].ToString());
    }

    private sealed class CapturingRealtimeConfigurator : IConsoleRealtimeConnectionConfigurator
    {
        public Uri? Endpoint { get; private set; }

        public void Configure(Uri endpoint, HttpConnectionOptions options)
        {
            Endpoint = endpoint;
            options.HttpMessageHandlerFactory = _ => new OfflineHubHandler();
        }
    }

    private sealed class OfflineHubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline test hub."));
    }

    [TestMethod]
    public void FlowRunSummaryDistinguishesDefinitionAndExecutionScopes()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("inherited-flow");
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        var executionScope = ResourceScopeRef.Workspace(workspaceId.Value);
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-inherited",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            DefinitionScopeRef = ResourceScopeRef.Instance,
            Status = FlowRunStatus.Succeeded,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Instance, flowId, "1.0.0", null, definition,
                new Dictionary<string, string>(), FlowClientStub.Now)
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        Assert.AreEqual("/instance", rendered.Find("[data-testid=flow-run-definition-scope] .configuration-value").TextContent);
        Assert.AreEqual(executionScope.Value, rendered.Find("[data-testid=flow-run-execution-scope] .configuration-value").TextContent);
    }

    [TestMethod]
    [DataRow("agent_model_profile_unavailable", "Error.AgentModelProfileUnavailable", "en-US")]
    [DataRow("agent_model_profile_unavailable", "Error.AgentModelProfileUnavailable", "fr-FR")]
    [DataRow("model_output_token_limit", "Error.ModelOutputTokenLimit", "en-US")]
    [DataRow("model_output_token_limit", "Error.ModelOutputTokenLimit", "fr-FR")]
    [DataRow("model_empty_response", "Error.ModelEmptyResponse", "en-US")]
    [DataRow("model_empty_response", "Error.ModelEmptyResponse", "fr-FR")]
    public void FlowRunSummaryExplainsKnownModelFailures(string errorCode, string resourceKey, string cultureName)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("profile-diagnostic");
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        const string diagnostic = "Pinned ModelProfile 'default/default-reasoning' is unavailable in the execution context or no longer matches its published identity.";
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-profile-diagnostic",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Failed,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            Error = new(errorCode, diagnostic),
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), flowId, "1.0.0",
                null, definition, new Dictionary<string, string>(), FlowClientStub.Now)
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowRunDetailsStrings>>();

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        var error = rendered.Find(".run-error");
        Assert.IsFalse(strings[resourceKey].ResourceNotFound);
        StringAssert.Contains(error.TextContent, strings[resourceKey].Value);
        var taskStrings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<TaskFlowRunDetailsStrings>>();
        Assert.AreEqual(strings[resourceKey].Value, taskStrings[resourceKey].Value);
        if (errorCode == "agent_model_profile_unavailable")
        {
            Assert.DoesNotContain(diagnostic, error.TextContent);
            rendered.Find(".run-error .contract-failure-toggle").Click();
            StringAssert.Contains(rendered.Find(".run-error").TextContent, diagnostic);
        }
    }

    [TestMethod]
    public void FlowRunSummaryKeepsGenericRuntimeFailureMessage()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("generic-runtime-failure");
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        const string message = "The Runtime Worker could not complete the Flow Run.";
        const string detail = "The assignment failed before producing an output.";
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-generic-runtime-failure",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Failed,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            Error = new("worker_execution_failed", message, detail),
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), flowId, "1.0.0",
                null, definition, new Dictionary<string, string>(), FlowClientStub.Now)
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        var error = rendered.Find(".run-error");
        StringAssert.Contains(error.TextContent, message);
        Assert.DoesNotContain(detail, error.TextContent);
        rendered.Find(".run-error .contract-failure-toggle").Click();
        StringAssert.Contains(rendered.Find(".run-error").TextContent, detail);
        Assert.IsFalse(error.TextContent.Contains("agent_model_profile_unavailable", StringComparison.Ordinal));
    }

    [TestMethod]
    public void FlowRunGridUsesFlowNameAsDetailsLinkAndPreservesExecutionScopeAndStatusMarker()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "reviewer"));
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-review-1",
            FlowId = new FlowId("multi-agent-review"),
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Succeeded,
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            StartedAt = FlowClientStub.Now,
            CompletedAt = FlowClientStub.Now.AddSeconds(2),
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), new FlowId("multi-agent-review"), "1.0.0", null, definition, new Dictionary<string, string>(), FlowClientStub.Now)
        };

        var rendered = context.Render<RunGrid>(parameters => parameters.Add(component => component.Runs, [run]));
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowRunsStrings>>();

        var headers = rendered.FindAll("thead th").Select(header => header.TextContent.Trim()).ToArray();
        Assert.AreEqual(strings["Started"].Value, headers[2]);
        Assert.AreEqual(strings["Status.Succeeded"].Value, rendered.Find(".status-icon-only button").GetAttribute("aria-label"));
        var link = rendered.Find("tbody .resource-name-link");
        Assert.AreEqual("multi-agent-review", link.TextContent.Trim());
        Assert.AreEqual($"/flow-runs/flowrun-review-1?scopeRef={Uri.EscapeDataString(run.ExecutionScopeRef.Value)}", link.GetAttribute("href"));
        Assert.IsEmpty(rendered.FindAll("tbody .text-button"));
    }

    [TestMethod]
    public void FlowListKeepsTheClickableNameAndMovesStateIntoCompactIdentity()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = FlowContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub
        {
            FlowSummaries =
            [
                new FlowSummary("review", "Multi-agent review", "Direct", "1.0.0", "Active", 1, 0, FlowClientStub.Now)
                {
                    Namespace = new ResourceNamespace("samples")
                }
            ]
        };
        context.Services.AddSingleton<IFlowApiClient>(client);

        context.WithResourceListContext();

        var rendered = context.Render<Agentstration.Web.Components.Pages.Flows>();
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowsStrings>>();

        var headers = rendered.FindAll("thead th").Select(header => header.TextContent.Trim()).ToArray();
        Assert.HasCount(4, headers);
        Assert.AreEqual(strings["Updated"].Value, headers[2]);
        Assert.AreEqual("Active", rendered.Find("tbody .status-icon-only button").GetAttribute("aria-label"));
        var link = rendered.Find("tbody .resource-name-link");
        Assert.AreEqual("Multi-agent review", link.TextContent.Trim());
        Assert.AreEqual("/namespaces/samples/flows/review#overview", link.GetAttribute("href"));
        Assert.IsEmpty(rendered.FindAll("tbody .text-button"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ManualRunUsesPublishedSchemaAndSubmitsValidatedInput(bool retainDefinitionDraft)
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub();
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();
        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "sample"));

        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        if (retainDefinitionDraft)
        {
            SelectFlowSection(context, "definition/identity");
            rendered.Find("[data-testid=flow-definition-display-name]").Input("Unsubmitted metadata");
        }
        SelectFlowSection(context, "runs");
        rendered.Find("[data-testid=flow-run-open]").Click();
        rendered.WaitForAssertion(() => Assert.IsTrue(rendered.Find("[data-testid='flow-run-submit']").HasAttribute("disabled")));
        rendered.Find("[data-schema-path='$.request'] input").Input("Explain the plan");
        rendered.WaitForAssertion(() => Assert.IsFalse(rendered.Find("[data-testid='flow-run-submit']").HasAttribute("disabled")));
        rendered.Find("[data-testid='flow-run-submit']").Click();

        rendered.WaitForAssertion(() => Assert.IsNotNull(client.LastRunRequest));
        Assert.AreEqual("Explain the plan", client.LastRunRequest!.Input.GetProperty("request").GetString());
        Assert.AreEqual("1.0.0", client.LastRunRequest.Version);
        Assert.AreEqual("local", client.LastRunRequest.DeploymentResourceId);
        Assert.AreEqual(client.ScopeRef, client.LastRunRequest.DefinitionScopeRef);
        Assert.IsNull(client.LastRunRequest.ExecutionScopeRef);
        if (retainDefinitionDraft)
        {
            rendered.WaitForAssertion(() => Assert.HasCount(1, rendered.FindAll("[role=alertdialog]")));
            Assert.AreEqual("Unsubmitted metadata", rendered.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
            Assert.IsNull(client.LastDraftUpdate);
        }
        else
        {
            rendered.WaitForAssertion(() => StringAssert.Contains(navigation.Uri, "/flow-runs/flowrun-manual?scopeRef="));
            Assert.IsEmpty(rendered.FindAll("[role=alertdialog]"));
        }
    }

    [TestMethod]
    public void PackManagedNamespacedFlowOrdersDefinitionSecondAndExposesReadOnlyYamlLast()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var inheritedScope = ResourceScopeRef.Tenant(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        var client = new FlowClientStub(scopeRef: inheritedScope, managed: true);
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"?scopeRef={Uri.EscapeDataString(inheritedScope.Value)}");

        var rendered = context.Render<FlowDetails>(parameters => parameters
            .Add(component => component.FlowId, "sample")
            .Add(component => component.FlowNamespace, "pack.sample"));

        Assert.HasCount(0, rendered.FindAll(".resource-header .flow-header-designer"));
        CollectionAssert.AreEqual(
            new[] { "overview", "definition/identity", "definition/configuration", "runs", "deployments", "access", "yaml" },
            rendered.FindAll(".resource-navigation-rail a[data-resource-section]").Select(link => link.GetAttribute("data-resource-section")).ToArray());
        SelectFlowSection(context, "definition/identity");

        Assert.HasCount(0, rendered.FindAll(".flow-definition-heading a"));
        Assert.AreEqual(context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<SharedFormStrings>>()["Identity"].Value,
            rendered.Find(".flow-definition-form .form-section h2").TextContent);
        Assert.HasCount(0, rendered.FindAll(".flow-definition-sheet .topology-shell"));
        Assert.IsNotNull(rendered.Find("[data-testid='flow-definition-display-name']").Closest("fieldset[disabled]"));
        Assert.IsTrue(rendered.Find("[data-testid='flow-definition-name']").HasAttribute("readonly"));
        Assert.IsTrue(rendered.Find("[data-testid='flow-definition-namespace']").HasAttribute("disabled"));
        Assert.AreEqual("pack.sample", rendered.Find("[data-testid='flow-definition-namespace']").GetAttribute("value"));
        Assert.HasCount(0, rendered.FindAll(".flow-definition-form button[type=submit]"));
        Assert.AreEqual(0, client.DraftLoadCount);
        Assert.AreEqual(new ResourceNamespace("pack.sample"), client.RequestedNamespace);
        SelectFlowSection(context, "yaml");
        var yaml = rendered.Find("[data-testid='flow-yaml-editor'] textarea");
        Assert.IsTrue(yaml.HasAttribute("readonly"));
        Assert.IsTrue((yaml.GetAttribute("value") ?? string.Empty).Contains("entryStep: input", StringComparison.Ordinal));
    }

    [TestMethod]
    public void WorkspaceDefinitionSavesDraftMetadataWithoutChangingGraphOrTags()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub();
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();

        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "sample"));
        Assert.AreEqual(
            "/flows/sample/designer?scopeRef=%2Fworkspaces%2F11111111-1111-1111-1111-111111111111",
            rendered.Find(".resource-header .flow-header-designer").GetAttribute("href"));
        SelectFlowSection(context, "definition/identity");

        Assert.HasCount(0, rendered.FindAll(".flow-definition-sheet .topology-shell"));
        Assert.AreEqual("Draft Flow", rendered.Find("[data-testid='flow-definition-display-name']").GetAttribute("value"));
        Assert.IsTrue(rendered.Find("[data-testid='flow-definition-name']").HasAttribute("readonly"));
        Assert.IsTrue(rendered.Find("[data-testid='flow-definition-namespace']").HasAttribute("disabled"));
        rendered.Find("[data-testid='flow-definition-display-name']").Input("Reviewed Flow");
        rendered.Find("[data-testid='flow-definition-description']").Input("Coordinates reviewers.");
        rendered.Find("[data-testid='flow-definition-form']").Submit();

        rendered.WaitForAssertion(() => Assert.AreEqual("Reviewed Flow", client.LastDraftUpdate?.DisplayName));
        Assert.AreEqual("Coordinates reviewers.", client.LastDraftUpdate?.Description);
        Assert.AreSame(client.OriginalGraph, client.LastDraftUpdate?.Definition);
        Assert.AreEqual("fixture/v1", client.LastDraftUpdate?.Configuration?[FlowMetadataKeys.Contract]);
        Assert.IsNull(client.LastDraftUpdate?.ExpectedMetadataETag);
        Assert.IsNull(client.LastMetadataPatch);
        Assert.AreEqual("\"etag-1\"", client.LastDraftETag);
        StringAssert.Contains(rendered.Find(".flow-definition-success[role=status]").TextContent, strings["DefinitionSaved"].Value);
    }

    [TestMethod]
    public void InstanceFlowIsEditableAndIsNotPresentedAsInheritedReadOnly()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub(scopeRef: ResourceScopeRef.Instance);
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"?scopeRef={Uri.EscapeDataString(ResourceScopeRef.Instance.Value)}");

        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "instance-flow"));

        Assert.HasCount(1, rendered.FindAll(".resource-header .flow-header-designer"));
        Assert.IsFalse(rendered.Markup.Contains(strings["InheritedReadOnlyHelp"].Value, StringComparison.Ordinal));
        SelectFlowSection(context, "definition/identity");
        Assert.IsFalse(rendered.Find("[data-testid='flow-definition-display-name']").HasAttribute("disabled"));
        Assert.IsFalse(rendered.Find(".flow-definition-form fieldset").HasAttribute("disabled"));
        Assert.HasCount(0, rendered.FindAll(".unsaved-changes-bar"));
        Assert.AreEqual(1, client.DraftLoadCount);
    }

    [TestMethod]
    public void ExtensionManagedFlowShowsManagementNoticeAndRemainsReadOnly()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(
            scopeRef: ResourceScopeRef.Instance,
            extensionManaged: true));
        AddConsoleContext(context);

        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "crawl4ai-web-acquisition"));

        StringAssert.Contains(rendered.Find("[data-testid=extension-managed-resource]").TextContent, "Agentstration.Extensions.Crawl4AI");
        Assert.HasCount(0, rendered.FindAll(".resource-header .flow-header-designer"));
    }

    [TestMethod]
    public void WorkspaceDefinitionRejectsEmptyDisplayNameWithoutSaving()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub();
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();

        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "sample"));
        SelectFlowSection(context, "definition/identity");
        rendered.Find("[data-testid='flow-definition-display-name']").Input("   ");
        rendered.Find("[data-testid='flow-definition-form']").Submit();

        Assert.IsNull(client.LastDraftUpdate);
        StringAssert.Contains(rendered.Find(".validation-message").TextContent, context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<SharedFormStrings>>()["Validation.Required", strings["DisplayName"].Value].Value);
    }

    [TestMethod]
    public void WorkspaceDefinitionReportsConcurrentDraftChange()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub { SimulateDraftConflict = true };
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();

        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "sample"));
        SelectFlowSection(context, "definition/identity");
        rendered.Find("[data-testid='flow-definition-display-name']").Input("Changed elsewhere");
        rendered.Find("[data-testid='flow-definition-form']").Submit();

        StringAssert.Contains(rendered.Find("[role=alert]").TextContent, strings["DefinitionSaveConflict"].Value);
        Assert.HasCount(0, rendered.FindAll(".flow-definition-success[role=status]"));
    }

    [TestMethod]
    public void NamespacedOrchestrationPageShowsPublishedDefinitionWithoutSaveOrPublish()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub(orchestration: true, managed: true);
        context.Services.AddSingleton<IFlowApiClient>(client);
        context.Services.AddSingleton<IManagementApiClient>(new ManagementClientStub());
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowOrchestrationEditorStrings>>();

        var rendered = context.Render<FlowOrchestrationEditor>(parameters => parameters
            .Add(component => component.FlowId, "review")
            .Add(component => component.FlowNamespace, "pack.sample")
            .Add(component => component.Embedded, true));

        Assert.HasCount(1, rendered.FindAll(".resource-readonly-notice"));
        StringAssert.Contains(rendered.Markup, strings["PublishedVersion"].Value);
        Assert.IsFalse(rendered.FindAll("button").Any(button => button.TextContent.Contains(strings["Save"].Value, StringComparison.Ordinal) || button.TextContent.Contains(strings["PublishAndActivate"].Value, StringComparison.Ordinal)));
        Assert.IsTrue(rendered.Find("fieldset.orchestration-configuration").HasAttribute("disabled"));
    }

    [TestMethod]
    public void OrchestrationDefinitionTabEmbedsTheEditableEditorWithoutAnIntermediateLink()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(orchestration: true));
        context.Services.AddSingleton<IManagementApiClient>(new ManagementClientStub());
        AddConsoleContext(context);
        var detailsStrings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowDetailsStrings>>();
        var editorStrings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowOrchestrationEditorStrings>>();

        var rendered = context.Render<FlowDetails>(parameters => parameters.Add(component => component.FlowId, "review"));
        Assert.HasCount(1, rendered.FindAll(".flow-overview-preview .topology-shell"));
        StringAssert.Contains(rendered.Find(".flow-overview-preview").TextContent, detailsStrings["ExecutionPreview"].Value);
        SelectFlowSection(context, "definition/configuration");

        Assert.HasCount(1, rendered.FindAll("fieldset.orchestration-configuration"));
        Assert.IsFalse(rendered.FindAll("a, button").Any(element => element.TextContent.Contains(detailsStrings["OpenOrchestrationEditor"].Value, StringComparison.Ordinal)));
        Assert.IsFalse(rendered.Find("fieldset.resource-definition-fields").HasAttribute("disabled"));
        Assert.HasCount(0, rendered.FindAll(".unsaved-changes-bar"));
        Assert.IsTrue(rendered.FindAll("button").Any(button => button.TextContent.Contains(editorStrings["PublishAndActivate"].Value, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void FlowRunCausalityTabShowsVersionsAttemptsAndGovernanceDeepLink()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var flowId = new FlowId("news-analysis");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "analyst"));
        var run = new FlowRun
        {
            Steps = [new FlowStepRun { StepName = "notify", StepType = "toolRoute", Process = new(1, "process", true, []) }],
            WorkspaceId = workspaceId,
            Id = "flowrun-news",
            FlowId = flowId,
            FlowVersion = "2.0.0",
            ResolvedFromActiveReference = true,
            Status = FlowRunStatus.Succeeded,
            InvocationOrigin = FlowInvocationOrigin.Trigger,
            Trigger = FlowRunTrigger.Event,
            CallerId = "news-watcher",
            CorrelationId = "news-42",
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), flowId, "2.0.0", null, definition, new Dictionary<string, string>(), FlowClientStub.Now)
        };
        var correctionId = Guid.NewGuid();
        const string instruction = "Correct the previous answer.";
        const string response = """{"message":"Corrected."}""";
        var audit = new ExecutionInspectionTests.CaptureClient(new("{}", 2)
        {
            OutputCorrection = new(instruction, response, false)
        });
        context.Services.AddSingleton<IToolGovernanceAuditClient>(audit);
        var agentAddress = ScopedResourceAddress.Create(ResourceScopeRef.Instance, ResourceNamespace.Parse("city"), "Agent", "news-analyst");
        const string logicalCallId = "flow:flowrun-news:step:notify";
        const string invocationId = "flow:flowrun-news:step:notify:attempt:1";
        var node = new FlowRunCausalityNode(
            run.Id, flowId, run.FlowVersion, true, FlowDefinitionState.Published, run.Status, null, null, 0,
            run.CreatedAt, run.StartedAt, run.CompletedAt, null,
            [
                new("compose", FlowStepRunStatus.Succeeded, agentAddress.Name, 15, null, null, run.CreatedAt, null, null) { AgentAddress = agentAddress },
                new("verify", FlowStepRunStatus.Succeeded, agentAddress.Name, 15, null, null, run.CreatedAt, null, null)
            ],
            [new(logicalCallId, "notify", "notification.send", "agentstration", "notification.send", "agentstration.internal", "agentstration", "work.notification.create", "succeeded", run.CorrelationId,
                [new(invocationId, 1, "succeeded", run.CreatedAt, run.CreatedAt.AddMilliseconds(12), 12, null, null, 1)])])
        {
            Processes = new Dictionary<string, FlowProcessAdmission> { ["notify"] = new(1, "process", true, []) },
            OutputCorrectionCalls =
            [
                new(correctionId, "compose", run.CreatedAt, run.CreatedAt.AddSeconds(1), true) { HasPrompt = true },
                new(Guid.NewGuid(), "compose", run.CreatedAt.AddSeconds(2), run.CreatedAt.AddSeconds(3), false),
                new(Guid.NewGuid(), "legacy-compose", run.CreatedAt.AddSeconds(4), run.CreatedAt.AddSeconds(5), true)
            ]
        };
        var causality = new FlowRunCausalityPageResponse(
            new(run.Id, FlowInvocationOrigin.Trigger, FlowRunTrigger.Event, "news-watcher", "news-item-42", "news-42", Guid.NewGuid().ToString("D")),
            [node], 1, null);
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run, causality: causality));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowRunDetailsStrings>>();

        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo($"/flow-runs/{run.Id}?step=notify");
        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));
        var ownerHref = rendered.Find(".process-summary summary a").GetAttribute("href")!;
        Assert.Contains(run.Id, ownerHref);
        Assert.Contains("step=notify", ownerHref);
        Assert.DoesNotContain("run.Id", ownerHref);
        SelectFlowSection(context, "causality");

        rendered.WaitForElement(".execution-tool-calls .tool-call-name").Click();
        rendered.WaitForAssertion(() =>
        {
            StringAssert.Contains(rendered.Markup, "news-analysis · 2.0.0");
            StringAssert.Contains(rendered.Markup, strings["ResolvedFromActive"].Value);
            var agentCards = rendered.FindAll(".causality-agent");
            Assert.HasCount(2, agentCards);
            var correction = agentCards[0].QuerySelector("[data-testid=flow-output-correction-calls]")!;
            Assert.IsNull(agentCards[1].QuerySelector("[data-testid=flow-output-correction-calls]"));
            Assert.Contains(strings["CorrectionCallResponded"].Value, correction.TextContent);
            Assert.Contains(strings["CorrectionAttempt", 2].Value, correction.TextContent);
            Assert.AreEqual(run.CreatedAt.ToString("O"), correction.QuerySelector("time")!.GetAttribute("datetime"));
            Assert.IsNull(correction.QuerySelector("a"));
            var agentLink = agentCards[0].QuerySelector(".causality-agent-heading a")!.GetAttribute("href")!;
            Assert.StartsWith("/namespaces/city/agents/news-analyst?scopeRef=%2Finstance", agentLink);
            Assert.Contains(Uri.EscapeDataString("#causality"), agentLink);
            Assert.HasCount(1, agentCards[0].QuerySelectorAll("a[href*='/agents/']"));
            var unmatched = rendered.Find(".causality-node > .causality-correction-history");
            Assert.Contains("step=legacy-compose", unmatched.QuerySelector("a")!.GetAttribute("href")!);
            StringAssert.Contains(rendered.Markup, "notification.send");
            var causalOwner = rendered.Find(".process-summary summary a").GetAttribute("href")!;
            Assert.Contains(run.Id, causalOwner);
            Assert.Contains("step=notify", causalOwner);
            Assert.DoesNotContain("node.FlowRunId", causalOwner);
            var link = rendered.Find(".tool-detail-heading a[href*='invocationId=']");
            StringAssert.Contains(link.GetAttribute("href"), "toolCallId=flow%3Aflowrun-news%3Astep%3Anotify");
            StringAssert.Contains(link.GetAttribute("href"), "invocationId=flow%3Aflowrun-news%3Astep%3Anotify%3Aattempt%3A1");
            Assert.AreEqual(run.Id, rendered.Find(".causality-node > .panel-header .collection-qualified-name code").TextContent);
            Assert.AreEqual("agentstration/notification.send", rendered.Find(".execution-tool-detail .tool-resource").TextContent);
            Assert.IsTrue(rendered.FindAll(".tool-detail-identifiers .copyable-value code").Any(value => value.TextContent == invocationId));
            Assert.Contains(strings["Status.Succeeded"].Value, rendered.Find(".execution-tool-calls .status-badge").TextContent);
            Assert.HasCount(0, rendered.FindAll(".causality-node a button"));
        });

        var correctionRows = rendered.FindAll(".causality-agent .causality-corrections > .causality-correction");
        Assert.HasCount(2, correctionRows);
        Assert.IsNull(correctionRows[1].QuerySelector(".response-trigger"));
        Assert.AreEqual(0, audit.Reads);
        correctionRows[0].QuerySelector(".response-trigger")!.Click();
        rendered.WaitForAssertion(() =>
        {
            var details = rendered.FindAll("dialog .response-correction-details pre");
            Assert.HasCount(2, details);
            Assert.AreEqual(instruction, details[0].TextContent);
            Assert.AreEqual(response, details[1].TextContent);
            Assert.AreEqual((run.ExecutionScopeRef, run.Id, correctionId), audit.PromptRequest);
            Assert.AreEqual(1, audit.Reads);
        });
    }

    [TestMethod]
    public void MissingFlowRunRendersNotFoundStateInsteadOfThrowing()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub());
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowRunDetailsStrings>>();

        var rendered = context.Render<FlowRunDetails>(parameters => parameters
            .Add(component => component.RunId, "flowrun-missing"));

        Assert.AreEqual(ResourceLoadStatus.NotFound, rendered.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.Status);
        StringAssert.Contains(rendered.Markup, strings["NotFoundMessage"].Value);
        Assert.IsFalse(rendered.FindComponent<ResourceDetailsTemplate>().Instance.LoadState!.HasContent);
        Assert.IsEmpty(rendered.FindComponents<Agentstration.Web.FlowDesigner.Components.FlowTopologyViewer>());
    }

    [TestMethod]
    public void FlowRunTopologyInitiallyFitsTheExecutedWorkflowSnapshot()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("manual-workflow");
        var definition = new WorkflowFlowDefinition(
            "input",
            [new FlowNode("input", FlowNodeKind.Input), new FlowNode("agent", FlowNodeKind.Agent), new FlowNode("output", FlowNodeKind.Output)],
            [new FlowEdge("input", "agent"), new FlowEdge("agent", "output")]);
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            Steps =
            [
                new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "agent", Agent = new("welcome-agent") },
                new OutputFlowStepDefinition { Name = "output" }
            ],
            Transitions =
            [
                new("input-agent", "input", "completed", "agent"),
                new("agent-output", "agent", "success", "output")
            ],
            Designer = new FlowDesignerMetadata
            {
                NodePositions = new Dictionary<string, FlowNodePosition>
                {
                    ["input"] = new(0, 0),
                    ["agent"] = new(900, 0),
                    ["output"] = new(1800, 0)
                }
            }
        };
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-manual-workflow",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Succeeded,
            Trigger = FlowRunTrigger.Manual,
            CorrelationId = "manual-workflow-fit",
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), flowId, "1.0.0", null, definition,
                new Dictionary<string, string>(), FlowClientStub.Now, graph)
        };
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        Assert.IsTrue(rendered.Find(".flow-run-overview-topology .topology-canvas").ClassList.Contains("fit"));
    }

    [TestMethod]
    [DataRow("en-US", false)]
    [DataRow("en-US", true)]
    [DataRow("fr-FR", true)]
    public void FlowRunSummaryShowsDirectAndInclusiveTokenUsageWithoutSelectingAStep(string locale, bool noModel)
    {
        using var culture = new TestCultureScope(locale);
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("token-summary");
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-token-summary",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Succeeded,
            Trigger = FlowRunTrigger.Manual,
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), flowId, "1.0.0", null, definition,
                new Dictionary<string, string>(), FlowClientStub.Now),
            TokenUsage = new(
                FlowRunTokenUsageState.Final,
                new(20, 5, 25, FlowRunTokenUsageCoverage.Complete, 1, 1),
                new(27, 8, 35, FlowRunTokenUsageCoverage.Partial, 2, 3))
        };
        if (noModel)
        {
            var zero = new FlowRunTokenUsageTotal(0, 0, 0, FlowRunTokenUsageCoverage.Complete, 0, 0);
            run = run with { TokenUsage = new(FlowRunTokenUsageState.Final, zero, zero) };
        }
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);
        var strings = context.Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<FlowRunDetailsStrings>>();

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        var summary = rendered.Find("[data-testid=flow-run-token-usage]");
        StringAssert.Contains(summary.TextContent, strings["DirectUsage"].Value);
        StringAssert.Contains(summary.TextContent, strings["InclusiveUsage"].Value);
        if (noModel)
        {
            Assert.AreEqual(6, summary.QuerySelectorAll(".token-usage-values dd").Count(cell => cell.TextContent == "0"));
            StringAssert.Contains(summary.TextContent, strings["UsageCoverage.Complete"].Value);
            Assert.DoesNotContain(strings["UnavailableValue"].Value, summary.TextContent);
        }
        else
        {
            StringAssert.Contains(summary.TextContent, "25");
            StringAssert.Contains(summary.TextContent, "35");
            StringAssert.Contains(summary.TextContent, strings["UsageCoverage.Partial"].Value);
        }
        Assert.AreEqual("overview", rendered.FindComponent<ResourceNavigation>().Instance.CurrentPath);
    }

    [TestMethod]
    public void FlowRunShowsWorkerPlacementInsideTheWorkerTab()
    {
        using var culture = new TestCultureScope("en-US");
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        var flowId = new FlowId("support");
        var definition = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
        var run = new FlowRun
        {
            WorkspaceId = workspaceId,
            Id = "flowrun-runtime",
            FlowId = flowId,
            FlowVersion = "1.0.0",
            Status = FlowRunStatus.Succeeded,
            Trigger = FlowRunTrigger.Manual,
            CorrelationId = "runtime-tab",
            Scope = new FlowRunScope(Guid.NewGuid(), workspaceId, Guid.NewGuid()),
            Input = JsonSerializer.SerializeToElement(new { }),
            CreatedAt = FlowClientStub.Now,
            DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(workspaceId.Value), flowId, "1.0.0", null, definition,
                new Dictionary<string, string>(), FlowClientStub.Now)
        };
        var workerId = Guid.NewGuid();
        var now = FlowClientStub.Now;
        context.Services.AddSingleton<IFlowApiClient>(new FlowClientStub(run: run));
        context.Services.AddSingleton<IRuntimeApiClient>(new RuntimeClientStub(new(Guid.NewGuid(), "FlowRun", run.Id,
            "Succeeded", "microsoft-agent-framework", "1.0", "1.0", now, now,
            [new(Guid.NewGuid(), workerId, Guid.NewGuid(), 1, "Succeeded", now, now, now.AddSeconds(30), now, null)])));
        context.Services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(NoOpRealtimeConfigurator.Instance);
        context.Services.AddSingleton(TimeProvider.System);

        var rendered = context.Render<FlowRunDetails>(parameters => parameters.Add(component => component.RunId, run.Id));

        Assert.IsEmpty(rendered.FindAll("[data-testid=runtime-placement]"));
        SelectFlowSection(context, "worker");
        rendered.WaitForAssertion(() =>
        {
            StringAssert.Contains(rendered.Find("[data-testid=runtime-placement]").TextContent, "Worker assignment");
            StringAssert.Contains(rendered.Markup, $"/settings/runtime-workers/{workerId:D}");
        });
    }

    private sealed class FlowClientStub : IFlowApiClient
    {
        public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-08-15T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        private static readonly JsonElement InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { request = new { type = "string", description = "Request to process" } }, required = new[] { "request" }, additionalProperties = false });
        private static readonly FlowGraphDefinition Graph = new() { EntryStep = "input", InputSchema = InputSchema, Steps = [new InputFlowStepDefinition { Name = "input", Schema = InputSchema }], Transitions = [] };
        private readonly FlowDefinition definition;
        private readonly ResourceScopeRef scopeRef;
        private readonly FlowRun? run;
        private readonly bool managed;
        private readonly bool extensionManaged;
        private readonly FlowRunCausalityPageResponse? causality;
        private FlowDraftResponse? storedDraft;
        public FlowClientStub(bool orchestration = false, FlowRun? run = null, FlowRunCausalityPageResponse? causality = null, ResourceScopeRef? scopeRef = null, bool managed = false, bool extensionManaged = false)
        {
            definition = orchestration
                ? new OrchestrationFlowDefinition([new(FlowTargetKind.Agent, "agent-a"), new(FlowTargetKind.Agent, "agent-b")], new SequentialOrchestrationPattern())
                : new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "agent"));
            this.run = run;
            this.causality = causality;
            this.scopeRef = scopeRef ?? ResourceScopeRef.Workspace(Guid.Parse("11111111-1111-1111-1111-111111111111"));
            this.managed = managed;
            this.extensionManaged = extensionManaged;
        }
        public bool Unpublished { get; init; }
        public ResourceScopeRef ScopeRef => scopeRef;
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string> { ["owner"] = "platform" };
        public FlowMetadataPatch? LastMetadataPatch { get; private set; }
        public List<string> Writes { get; } = [];
        public Action? AfterConfiguration { get; set; }
        public System.Net.HttpStatusCode? MetadataFailure { get; set; }
        private ResourceMetadata? savedMetadata;
        private string metadataETag = "\"metadata-1\"";
        public ResourceNamespace RequestedNamespace { get; private set; }
        public int SnapshotReads { get; private set; }
        public FlowResourceSnapshot? SnapshotOverride { get; set; }
        public Exception? SnapshotFailure { get; set; }
        public Func<Task<FlowResourceSnapshot>>? SnapshotLoader { get; set; }
        public FlowDraftResponse? DraftOverride { get; set; }
        public UpdateFlowRequest? LastDefinitionUpdate { get; private set; }
        public string? LastDefinitionETag { get; private set; }
        public FlowGraphDefinition OriginalGraph => Graph;
        public UpdateFlowDraftRequest? LastDraftUpdate { get; private set; }
        public string? LastDraftETag { get; private set; }
        public int DraftLoadCount { get; private set; }
        public bool SimulateDraftConflict { get; set; }
        public CreateFlowRunRequest? LastRunRequest { get; private set; }
        public IReadOnlyList<FlowSummary> FlowSummaries { get; init; } = [];
        public Func<int, int, Task<FlowSummaryPage>>? PageLoader { get; init; }
        public Task<FlowSummaryPage> GetFlowsPageAsync(int skip, int take, CancellationToken cancellationToken) =>
            PageLoader?.Invoke(skip, take) ?? Task.FromResult(new FlowSummaryPage(FlowSummaries.Skip(skip).Take(take).ToArray(), FlowSummaries.Count > skip + take));

        public Task<FlowResponse> GetFlowAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken)
        {
            RequestedNamespace = @namespace;
            return Task.FromResult(new FlowResponse(flowId, "Sample", null, "1.0.0", true, Unpublished ? null : "1.0.0", definition, Metadata, Now, Now, Graph)
            {
                Metadata = savedMetadata ?? new() { Name = flowId, Namespace = @namespace, Tags = Tags },
                MetadataETag = metadataETag,
                Uid = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
                Namespace = @namespace,
                ScopeRef = scopeRef,
                Governance = extensionManaged
                    ? ResourceGovernance.Extension("/instance/ExtensionBundleInstallation/crawl4ai", "Agentstration.Extensions.Crawl4AI", "1.0.0")
                    : managed
                        ? ResourceGovernance.Pack("/instances/local/InstalledPack/sample", "publisher/sample", "1.0.0")
                        : ResourceGovernance.User
            });
        }
        public Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FlowVersionResponse>>(Unpublished ? [] : [new FlowVersionResponse(flowId, "1.0.0", null, definition, new Dictionary<string, string>(), Now, Graph) { Namespace = @namespace, ScopeRef = scopeRef }]);
        public Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(ResourceNamespace @namespace, string flowId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<FlowRun>>([]);
        public Task<IReadOnlyList<FlowSummary>> GetFlowsAsync(CancellationToken cancellationToken) => Task.FromResult(FlowSummaries);
        public Task<FlowResponse> GetFlowAsync(string flowId, CancellationToken cancellationToken) =>
            GetFlowAsync(ResourceNamespace.Default, flowId, cancellationToken);
        public async Task<FlowResourceSnapshot> GetFlowSnapshotAsync(string flowId, CancellationToken cancellationToken) =>
            new(await GetFlowAsync(ResourceNamespace.Default, flowId, cancellationToken), "\"etag-1\"");
        public async Task<FlowResourceSnapshot> GetFlowSnapshotAsync(ResourceNamespace resourceNamespace, string flowId, ResourceScopeRef owner, CancellationToken cancellationToken)
        {
            SnapshotReads++;
            if (SnapshotFailure is not null) throw SnapshotFailure;
            if (SnapshotLoader is not null) return await SnapshotLoader();
            return SnapshotOverride ?? new(await GetFlowAsync(resourceNamespace, flowId, cancellationToken), "\"etag-1\"");
        }
        public async Task<FlowResourceSnapshot> UpdateFlowAsync(ResourceNamespace resourceNamespace, string flowId, ResourceScopeRef owner, UpdateFlowRequest request, string etag, CancellationToken cancellationToken)
        {
            LastDefinitionUpdate = request; LastDefinitionETag = etag;
            var current = await GetFlowAsync(resourceNamespace, flowId, cancellationToken);
            return new(current with { Enabled = request.Enabled, Definition = request.Definition, Configuration = request.Configuration!, DisplayName = request.DisplayName, Description = request.Description, Version = request.Version }, "\"activation-etag\"");
        }
        public Task<FlowResourceSnapshot> CreateFlowAsync(CreateFlowRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowResourceSnapshot> UpdateFlowAsync(string flowId, UpdateFlowRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowVersionResponse> CreateFlowVersionAsync(string flowId, CreateFlowVersionRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<FlowVersionResponse>> GetFlowVersionsAsync(string flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<FlowRun>> GetFlowRunsAsync(string? flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public int RunReadCount { get; private set; }
        public int EventReadCount { get; private set; }
        public Func<string, Task<IReadOnlyList<FlowRunEvent>>>? RunEventLoader { get; init; }
        public Func<string, Task<FlowRun>>? RunLoader { get; init; }
        public IReadOnlyList<InputRequest> PendingInputs { get; init; } = [];
        public Task<FlowRun> GetFlowRunAsync(string runId, CancellationToken cancellationToken)
        {
            RunReadCount++;
            return RunLoader?.Invoke(runId) ?? (run is not null && run.Id == runId ? Task.FromResult(run)
                : throw new AgentstrationApiException("The Flow Run was not found.", "missing-flow-run", System.Net.HttpStatusCode.NotFound, "flow_run_not_found"));
        }
        public Task<FlowRunCausalityPageResponse> GetFlowRunCausalityAsync(string runId, CancellationToken cancellationToken) => causality is not null
            ? Task.FromResult(causality)
            : throw new NotSupportedException();
        public Task<IReadOnlyList<InputRequest>> GetFlowRunInputsAsync(string runId, CancellationToken cancellationToken) => Task.FromResult(PendingInputs);
        public Task<InputRequest> RespondToFlowRunInputAsync(string runId, string inputId, JsonElement value, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<FlowRunEvent>> GetFlowRunEventsAsync(string runId, long afterSequence, CancellationToken cancellationToken)
        { EventReadCount++; return RunEventLoader?.Invoke(runId) ?? Task.FromResult<IReadOnlyList<FlowRunEvent>>([]); }
        public Task<FlowRun> CreateFlowRunAsync(string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken)
        {
            LastRunRequest = request;
            var version = request.Version ?? "1.0.0";
            return Task.FromResult(new FlowRun
            {
                WorkspaceId = new WorkspaceId(Guid.NewGuid()),
                Id = "flowrun-manual",
                FlowId = new FlowId(flowId),
                FlowVersion = version,
                Status = FlowRunStatus.Pending,
                Trigger = request.Trigger,
                Scope = new FlowRunScope(Guid.NewGuid(), new WorkspaceId(Guid.NewGuid()), Guid.NewGuid()),
                Input = request.Input.Clone(),
                CreatedAt = Now,
                DefinitionSnapshot = new FlowVersion(ResourceScopeRef.Workspace(Guid.NewGuid()), new FlowId(flowId), version, null, definition, new Dictionary<string, string>(), Now, Graph)
            });
        }
        public Task<FlowRun> CancelFlowRunAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public async IAsyncEnumerable<FlowRun> ObserveFlowRunAsync(string runId, [EnumeratorCancellation] CancellationToken cancellationToken) { await Task.CompletedTask; yield break; }
        public Task<FlowDraftResponse> CreateDraftAsync(CreateFlowDraftRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDraftResponse> GetDraftAsync(string flowId, CancellationToken cancellationToken)
        {
            DraftLoadCount++;
            if (DraftOverride is not null) return Task.FromResult(DraftOverride);
            storedDraft ??= new(new FlowDraft
            {
                WorkspaceId = new WorkspaceId(Guid.Parse("11111111-1111-1111-1111-111111111111")),
                Id = $"{flowId}-draft",
                FlowId = new FlowId(flowId),
                ScopeRef = scopeRef,
                DisplayName = "Draft Flow",
                Description = "Existing description",
                Configuration = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "fixture/v1" },
                Definition = Graph,
                CreatedAt = Now,
                UpdatedAt = Now
            }, "\"etag-1\"")
            { Metadata = savedMetadata ?? new() { Name = flowId, Tags = Tags }, MetadataETag = metadataETag };
            return Task.FromResult(storedDraft);
        }
        public Task<FlowDraftResponse> SaveDraftAsync(string flowId, UpdateFlowDraftRequest request, string etag, CancellationToken cancellationToken)
        {
            Writes.Add("configuration");
            LastDraftUpdate = request;
            LastDraftETag = etag;
            if (SimulateDraftConflict)
                throw new AgentstrationApiException("Draft changed", "draft-conflict", System.Net.HttpStatusCode.PreconditionFailed, "flow_concurrency_conflict");
            var current = storedDraft ?? throw new InvalidOperationException("The draft was not loaded.");
            storedDraft = new(current.Value with
            {
                DisplayName = request.DisplayName,
                Description = request.Description,
                Configuration = request.Configuration ?? new Dictionary<string, string>(),
                Definition = request.Definition,
                Revision = current.Value.Revision + 1
            }, "\"etag-2\"")
            { Metadata = storedDraft!.Metadata, MetadataETag = storedDraft.MetadataETag };
            AfterConfiguration?.Invoke();
            return Task.FromResult(storedDraft);
        }
        public async Task<FlowResponse> UpdateFlowMetadataAsync(ResourceNamespace @namespace, string flowId, ResourceScopeRef owner,
            FlowMetadataPatch patch, string etag, CancellationToken cancellationToken)
        {
            Writes.Add("metadata");
            LastMetadataPatch = patch;
            if (owner != scopeRef || flowId != "sample" || !@namespace.IsDefault || etag != metadataETag)
                throw new InvalidOperationException("Unexpected metadata address or revision.");
            if (MetadataFailure is { } status)
                throw new AgentstrationApiException("Write rejected", "metadata", status, "flow_metadata_conflict");
            var current = await GetFlowAsync(@namespace, flowId, cancellationToken);
            savedMetadata = patch.Apply(current.Metadata);
            metadataETag = "\"metadata-2\"";
            if (storedDraft is not null) storedDraft = storedDraft with { Metadata = savedMetadata, MetadataETag = metadataETag };
            return current with { Metadata = savedMetadata, MetadataETag = metadataETag };
        }
        public Task<FlowValidationResponse> ValidateDraftAsync(string flowId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowSourceResponse> GetDraftSourceAsync(string flowId, string format, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDraftResponse> ReplaceDraftSourceAsync(string flowId, ReplaceFlowSourceRequest request, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowVersionResponse> PublishDraftAsync(string flowId, PublishFlowDraftRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowRun> CreateDraftRunAsync(string flowId, CreateFlowRunRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDraftResponse> CreateDraftFromVersionAsync(string flowId, string version, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [TestMethod]
    public void WorkflowMetadataDraftKeepsItsContextAcrossSectionsAndOverviewShowsTheSavedIdentity()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub();
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var rendered = context.Render<FlowDetails>(p => p.Add(value => value.FlowId, "sample"));
        rendered.WaitForElement(".resource-identity-summary");
        SelectFlowSection(context, "definition/identity");
        rendered.Find("[data-testid=flow-definition-display-name]").Input("Pending identity only");
        var editContext = rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance.EditContext;
        SelectFlowSection(context, "overview");
        Assert.Contains("Sample", rendered.Find(".resource-identity-summary").TextContent);
        Assert.DoesNotContain("Pending identity only", rendered.Find(".resource-identity-summary").TextContent);
        Assert.IsNotNull(rendered.Find(".unsaved-changes-bar button[form=flow-definition-form]"));
        SelectFlowSection(context, "definition/identity");
        Assert.AreEqual("Pending identity only", rendered.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
        Assert.AreSame(editContext, rendered.FindComponent<Microsoft.AspNetCore.Components.Forms.EditForm>().Instance.EditContext);
        Assert.AreEqual(1, client.DraftLoadCount);
        Assert.AreEqual(1, client.SnapshotReads);
    }

    [TestMethod]
    public void HeaderActivationPreservesThePendingWorkflowAndUsesTheDefinitionEtag()
    {
        using var context = FlowContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var client = new FlowClientStub();
        context.Services.AddSingleton<IFlowApiClient>(client);
        AddConsoleContext(context);
        var rendered = context.Render<FlowDetails>(p => p.Add(value => value.FlowId, "sample"));
        rendered.WaitForElement("[data-testid=flow-enabled]");
        SelectFlowSection(context, "definition/identity");
        rendered.Find("[data-testid=flow-definition-display-name]").Input("Retained metadata");
        SelectFlowSection(context, "overview");
        rendered.Find("[data-testid=flow-enabled]").Change(false);
        rendered.WaitForAssertion(() => Assert.IsNotNull(client.LastDefinitionUpdate));
        Assert.IsFalse(client.LastDefinitionUpdate!.Enabled);
        Assert.AreEqual("\"etag-1\"", client.LastDefinitionETag);
        Assert.AreEqual(1, client.DraftLoadCount);
        SelectFlowSection(context, "definition/identity");
        Assert.AreEqual("Retained metadata", rendered.Find("[data-testid=flow-definition-display-name]").GetAttribute("value"));
        rendered.Find("[data-testid=flow-definition-form]").Submit();
        rendered.WaitForAssertion(() => Assert.AreEqual("Retained metadata", client.LastDraftUpdate?.DisplayName));
        Assert.AreEqual("\"etag-1\"", client.LastDraftETag);
        Assert.AreSame(client.OriginalGraph, client.LastDraftUpdate!.Definition);
    }

    private static BunitContext FlowContext()
    {
        var context = new BunitContext().WithCollectionPresentation();
        var module = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-navigation.js");
        module.Mode = JSRuntimeMode.Loose;
        module.Setup<string>("currentLocation", _ => true).SetResult("http://localhost/#overview");
        module.Setup<string>("navigate", _ => true).SetResult("http://localhost/#overview");
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-form.js").Mode = JSRuntimeMode.Loose;
        return context;
    }
    private static void SelectFlowSection(BunitContext context, string section)
    {
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo(navigation.Uri.Split('#')[0] + "#" + section);
    }

    private static void AddConsoleContext(BunitContext context)
    {
        var tenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var workspaceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var snapshot = new ConsoleContextSnapshot(
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            "Test user",
            tenantId,
            "test",
            "Test tenant",
            workspaceId,
            "default",
            "Default workspace",
            new HashSet<string>(StringComparer.Ordinal) { "resources/read", "resources/write", "runs/read", "runs/execute" },
            [new(workspaceId, tenantId, "test", "Test tenant", "default", "Default workspace")]);
        context.Services.AddSingleton<IConsoleContextProvider>(new TestConsoleContextProvider(snapshot));
        context.Services.AddScoped<ConsoleContextState>();
    }

    private sealed class TestConsoleContextProvider(ConsoleContextSnapshot snapshot) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(snapshot);
    }

    private sealed class ManagementClientStub : IManagementApiClient
    {
        public Task<IReadOnlyList<AgentSummary>> GetAgentsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<AgentSummary>>([]);
        public Task<IReadOnlyList<DeploymentSummary>> GetDeploymentsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DeploymentSummary>>([]);
        public Task<IReadOnlyList<TriggerResource>> GetTriggersAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TriggerResource>>([]);
        public Task<ResourceSnapshot<AgentResource>> GetAgentAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceSnapshot<AgentResource>> PutAgentAsync(AgentResourceRequest request, string? etag, bool createOnly, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeleteAgentAsync(string name, string etag, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ManagementSummary> GetSummaryAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RuntimeClientStub(RuntimeAssignmentPlacementResponse placement) : IRuntimeApiClient
    {
        public Task<RuntimeAssignmentPlacementResponse?> GetPlacementAsync(RuntimeAssignmentTargetKind targetKind, string runId, CancellationToken cancellationToken) => Task.FromResult<RuntimeAssignmentPlacementResponse?>(placement);
        public Task<IReadOnlyList<ExecutionSummary>> GetExecutionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RuntimeRun> CreateRunAsync(CreateRuntimeRunRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RuntimeRun> GetRunAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RuntimeRun>> GetRunsAsync(string? agentResourceId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RuntimeRunEvent>> GetRunEventsAsync(string runId, long afterSequence, CancellationToken cancellationToken) => throw new NotSupportedException();
        public IAsyncEnumerable<RuntimeRunEvent> ObserveRunAsync(string runId, long afterSequence, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RuntimeRun> CancelRunAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RuntimeRun> RetryRunAsync(string runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoOpRealtimeConfigurator : IConsoleRealtimeConnectionConfigurator
    {
        public static NoOpRealtimeConfigurator Instance { get; } = new();

        public void Configure(Uri hubUri, HttpConnectionOptions options)
        {
        }
    }
}
