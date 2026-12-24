using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement.Contracts;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    internal bool IsAdministration(BootstrapResourceDocument resource) =>
        handlers.TryGetValue(resource.Kind, out var handler) && handler.IsAdministration(resource);

    internal Task ResolveMaterializedRequirementAsync(BootstrapContributionSelector selector, Agentstration.Resources.ResourceScopeRef consumer, CancellationToken token) =>
        (administrationResources ?? throw new DeclarativeBootstrapException("Bootstrap administration resolution is not configured.")).ResolveRequirementAsync(selector, consumer, token);

    private static string AdministrationDigest(string digest, BootstrapProfileSelection selection) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digest + ":" +
            JsonSerializer.Serialize(new { selection.Bindings, selection.Inputs }, JsonOptions))));

    private async Task<BootstrapCompositionPreview> PreviewAdministrationCompositionAsync(BootstrapProfileSelection selection,
        IReadOnlyList<LoadedBootstrapProfile> profiles, CancellationToken token)
    {
        ValidateStartupProfiles(profiles);
        var administration = await PreviewPhaseAsync(selection, BootstrapStartupPhase.Administration, token);
        var known = administration.Resources.ToDictionary(value => (value.Profile, value.Location));
        return administration with
        {
            Digest = AdministrationDigest(administration.Digest, selection),
            Resources = profiles.SelectMany(profile => profile.Resources.Select(source =>
                known.TryGetValue((profile.Summary.Name, source.Location), out var reviewed) ? reviewed
                : new BootstrapResourcePreview(profile.Summary.Name, source.Location, source.Resource.Kind, source.Resource.Metadata.Name,
                    BootstrapResourceDisposition.Create, "bootstrap_validation_after_administration") { ValidationDeferred = true })).ToArray()
        };
    }

    private async Task<BootstrapExecutionResult> ExecuteCompositionAsync(BootstrapProfileSelection selection,
        string? expectedDigest, Func<BootstrapExecutionProgress, CancellationToken, Task>? report,
        bool waitForDependencies, Guid? actor, Guid? correlationId, Func<bool>? cancellationRequested, CancellationToken token)
    {
        await using var loaded = await LoadAsync(selection, token);
        if (!loaded.Profiles.Any(profile => profile.Resources.Any(source => IsAdministration(source.Resource))))
            return await ExecutePhaseAsync(selection, BootstrapStartupPhase.All, token, expectedDigest: expectedDigest,
                reportProgress: report, waitForDependencies: waitForDependencies, actorPrincipalId: actor,
                correlationId: correlationId, cancellationRequested: cancellationRequested);
        if (waitForDependencies) await WaitForAdministrationAsync(selection, token);
        var preview = await PreviewAsync(selection, token);
        if (!preview.CanApply || expectedDigest is not null && expectedDigest != preview.Digest)
            return new(preview, [], "bootstrap_application_invalid");
        var administration = await PreviewPhaseAsync(selection, BootstrapStartupPhase.Administration, token);
        if (AdministrationDigest(administration.Digest, selection) != preview.Digest)
            return new(preview, [], "bootstrap_application_invalid");
        var completed = new List<BootstrapAppliedResource>();
        foreach (var phase in new[] { BootstrapStartupPhase.Topology, BootstrapStartupPhase.Policies,
            BootstrapStartupPhase.Administration, BootstrapStartupPhase.Resources })
        {
            var previous = completed.ToArray();
            var result = await ExecutePhaseAsync(selection, phase, token,
                expectedProfileDigests: preview.Profiles.Select(value => value.Digest).ToArray(),
                expectedDigest: phase == BootstrapStartupPhase.Administration ? administration.Digest : null,
                reportProgress: report is null ? null : (progress, ct) => report(new(preview,
                    previous.Concat(progress.Resources).ToArray(), progress.CurrentResource) { Operation = progress.Operation }, ct),
                waitForDependencies: waitForDependencies, actorPrincipalId: actor,
                correlationId: correlationId, cancellationRequested: cancellationRequested);
            completed.AddRange(result.Resources);
            preview = preview with
            {
                Bindings = preview.Bindings.Concat(result.Preview.Bindings).GroupBy(value => (value.Profile, value.Name)).Select(group => group.Last()).ToArray(),
                Inputs = preview.Inputs.Concat(result.Preview.Inputs).GroupBy(value => (value.Profile, value.Configuration)).Select(group => group.Last()).ToArray(),
                Resources = preview.Resources.Select(value => result.Preview.Resources.FirstOrDefault(current => current.Profile == value.Profile && current.Location == value.Location) ?? value).ToArray()
            };
            if (result.Error is not null)
            {
                if (result.Resources.Count == 0 && result.Preview.Resources.FirstOrDefault(value => value.Disposition == BootstrapResourceDisposition.Invalid) is { } invalid)
                {
                    var code = invalid.Message is { Length: > 0 and <= 128 } message
                        && message.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') ? message : "bootstrap_configuration_invalid";
                    completed.Add(new(invalid.Profile, invalid.Location, invalid.Kind, invalid.Name, BootstrapResourceDisposition.Failed, code)
                    { Failure = new(code.Contains("denied", StringComparison.Ordinal) ? "access" : code.StartsWith("contribution_", StringComparison.Ordinal) || code.StartsWith("extension_", StringComparison.Ordinal) ? "dependency" : "validation", code, Guid.NewGuid().ToString("N")) });
                }
                return new(preview, completed, result.Error);
            }
        }
        return new(preview, completed, null);
    }

    internal async Task WaitForAdministrationAsync(BootstrapProfileSelection selection, CancellationToken token, IReadOnlyList<string>? startupPaths = null)
    {
        await using var loaded = await LoadAsync(selection, token, BootstrapStartupPhase.Administration, startupPaths);
        var pending = loaded.Profiles.SelectMany(profile => profile.Resources.Select(source => (Profile: profile, Source: source))).ToArray();
        if (pending.Length == 0) return;
        var resolver = administrationResources ?? throw new DeclarativeBootstrapException("Bootstrap administration resolution is not configured.");
        var options = configuration.GetSection(ConfigurationSection).Get<DeclarativeBootstrapOptions>() ?? new();
        using var deadline = new CancellationTokenSource(options.ExtensionDependencyTimeout, timeProvider ?? TimeProvider.System);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var diagnostic = "contribution_unavailable";
        var required = pending.Select(value => value.Source.Resource.Definition.GetProperty("resource")
                .Deserialize<BootstrapAdministrationResourceSelector>(BootstrapAdministrationResources.JsonOptions)?.ExtensionRef?.Registration.Id)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        try
        {
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                if (automaticEnrollment is not null && required.Count > 0) await automaticEnrollment.ProcessPendingAsync(wait.Token, required);
                var missing = false;
                foreach (var (profile, source) in pending)
                {
                    var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, selection.Target);
                    try
                    {
                        var selector = source.Resource.Definition.GetProperty("resource")
                            .Deserialize<BootstrapAdministrationResourceSelector>(BootstrapAdministrationResources.JsonOptions)
                            ?? throw new DeclarativeBootstrapException("An administration target is required.");
                        var identity = await resolver.ResolveAsync(selector, BootstrapExtensionReferencePreparation.ConsumerScope(operation), wait.Token);
                        if (source.Resource.Definition.TryGetProperty("selection", out var selectionNode) && selectionNode.ValueKind != JsonValueKind.Null)
                            _ = await resolver.FingerprintAsync(identity, true, wait.Token);
                    }
                    catch (BootstrapDependencyException exception) when (exception.Code == "contribution_unavailable")
                    {
                        diagnostic = $"{profile.Summary.Name}/{source.Location}: [{exception.Code}] {exception.Message}";
                        missing = true;
                    }
                }
                if (!missing) return;
                await Task.Delay(TimeSpan.FromMilliseconds(250), timeProvider ?? TimeProvider.System, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new DeclarativeBootstrapException($"[bootstrap_dependency_timeout] Administration targets were not materialized. {diagnostic}");
        }
    }
}
