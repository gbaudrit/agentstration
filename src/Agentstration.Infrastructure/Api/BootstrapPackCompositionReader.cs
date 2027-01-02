using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal sealed partial class BootstrapPackCompositionReader(PackProfileCatalog packs, PackAuthoringService authoring,
    IResourceScopeOperations scopes, DescendantResourceUseAuthorizer scopeAccess, BootstrapProfileCatalog? bundledProfiles = null,
    SourceBootstrapProfileLoader? bundledSources = null, IPackArchiveReader? bundledArchiveReader = null,
    PackManagementService? legacyPackManagement = null, PackImportService? imports = null)
{
    internal async Task<LoadedBootstrapProfile> ReadAsync(BootstrapPackProfilePin pin, ResourceScopeRef target,
        long remainingBytes, CancellationToken cancellationToken)
    {
        if (pin.Selection is not { Archive: not null, Identity: not null, Path.Length: > 0 } selection
            || new[] { selection.Source is not null, pin.Build is not null, pin.Bundle is not null, pin.Imported is not null }.Count(value => value) != 1)
            throw Invalid("A Pack profile requires one exact build, bundled archive, retained import or Source catalogue selection.");

        ResolvedPackProfile selected;
        try
        {
            if (pin.Bundle is { } bundle)
                selected = await ReopenBundledPackAsync(selection, bundle, target, remainingBytes, cancellationToken);
            else if (selection.Source is { } source)
            {
                if (source.Selection is null)
                    throw Invalid("A Source Pack profile requires an exact Source Pack catalogue selection.");
                if (!await scopeAccess.IsSameOrDescendantAsync(source.Selection.ScopeRef, target, cancellationToken))
                    throw Invalid("The selected Source Pack must belong to the Bootstrap target or one of its ancestors.");
                selected = await packs.GetSourceAsync(selection, cancellationToken);
            }
            else if (pin.Imported is { } retained)
            {
                selected = await (imports ?? throw Invalid("Retained Pack profiles are unavailable."))
                    .ReadRetainedProfileAsync(retained.CatalogueUid, selection, cancellationToken)
                    ?? throw Invalid("The exact retained Pack profile is unavailable.");
            }
            else
            {
                var build = pin.Build!;
                if (build.Owner != target || target.Kind != ResourceScopeKind.Workspace)
                    throw Invalid("The selected PackProject build must belong to the exact Bootstrap Workspace target.");
                selected = await scopes.WriteAsync(PackAuthoringKinds.PackProject, build.Owner, AuthorizationPermissions.ResourcesRead,
                    async token =>
                    {
                        await using var archive = await authoring.OpenExactBuildAsync(build.Owner, build.ProjectUid,
                            build.BuildUid, selection.Archive, token)
                            ?? throw Invalid("The exact authorized PackProject build or selected archive is unavailable.");
                        return await packs.GetAsync(archive, selection, token);
                    }, cancellationToken);
            }
        }
        catch (PackValidationException exception)
        {
            throw new DeclarativeBootstrapException($"A Pack profile pin failed validation ({exception.Code}).", exception);
        }
        catch (FileNotFoundException exception)
        {
            throw new DeclarativeBootstrapException("The selected Pack archive is unavailable.", exception);
        }

        return LoadVerifiedProfile(selected, remainingBytes, cancellationToken);
    }

    internal static LoadedBootstrapProfile LoadVerifiedProfile(ResolvedPackProfile selected, long remainingBytes,
        CancellationToken cancellationToken)
    {
        var selection = selected.Selection;
        var content = selected.Content;
        if (content.ByteCount > remainingBytes)
            throw Invalid("The selected Pack profile exceeds the remaining Bootstrap expanded-content budget.");
        var digest = PackProfileCatalog.ProfileDigest(content.Pin);
        var summary = content.Descriptor is { } descriptor
            ? ReadDescriptor(descriptor, content.Pin.Identity.Name, digest, content.Resources.Select(resource => resource.Path).ToArray(), cancellationToken)
            : FixedProfile(content.Pin.Identity, digest, selected.LegacyDefinition
                ?? throw Invalid("A legacy Pack profile requires its fixed resource selection."));
        var documents = new List<BootstrapResourceSource>(content.Resources.Count);
        var packNamespace = selection.Archive.Identity.Namespace;
        foreach (var resource in content.Resources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = $"pack/{content.Pin.Identity.Name}/{resource.Path}";
            var document = ResourceManifestSerializer.FromJson<BootstrapResourceDocument>(resource.Manifest.GetRawText());
            BootstrapProfileCatalog.ValidateEnvelope(document, location);
            if (summary.Scope == BootstrapProfileScope.Workspace)
            {
                if (!document.Metadata.Namespace.IsDefault && document.Metadata.Namespace != packNamespace)
                    throw Invalid("A supplied Pack definition must use its verified Pack namespace.");
                document = document with { Metadata = document.Metadata with { Namespace = packNamespace } };
            }
            documents.Add(new(document, location) { ResourceFile = resource.Path });
        }

        if (summary.Scope == BootstrapProfileScope.Workspace)
        {
            var claims = documents.Select((resource, index) => content.Pin.Resources[index] with
            {
                Identity = new(packNamespace, resource.Resource.Kind, resource.Resource.Metadata.Name)
            }).ToArray();
            try { PackProfileIndexReader.ValidateActiveClaims(claims, summary.Infrastructure); }
            catch (PackValidationException exception) { throw Invalid(exception.Message); }
            if (summary.Infrastructure is { } choice)
                summary = summary with
                {
                    Infrastructure = choice with
                    {
                        Variants = choice.Variants.Select(variant => variant with
                        {
                            ModelRoles = variant.ModelRoles.Select(role => role with
                            {
                                ModelProfile = role.ModelProfile.Namespace is null || role.ModelProfile.Namespace.Value.IsDefault
                                    ? role.ModelProfile with { Namespace = packNamespace } : role.ModelProfile
                            }).ToArray()
                        }).ToArray()
                    }
                };
        }

        return new(summary with
        {
            FileCount = content.Resources.Count,
            ResourceCount = documents.Count,
            InfrastructureModelInputs = BootstrapInfrastructureInputs.Read(summary.Infrastructure, documents, summary.Bindings),
            Topology = documents.Where(item => item.Resource.Kind is "Tenant" or "Workspace")
                .Select(item => new BootstrapTopologyResource(item.Resource.Kind, item.Resource.Metadata.Name,
                    item.Resource.Definition.TryGetProperty("tenantRef", out var tenant) && tenant.ValueKind == JsonValueKind.Object
                    && tenant.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null)).ToArray()
        }, string.Empty, documents.AsReadOnly())
        { ByteCount = content.ByteCount };
    }

    private static BootstrapProfileSummary ReadDescriptor(JsonElement descriptor, string name, string digest,
        IReadOnlyList<string> verifiedPaths, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(descriptor);
        return BootstrapProfileCatalog.ReadProfile(new(name, string.Empty, digest,
            new Dictionary<string, byte[]> { ["profile.yaml"] = bytes }, bytes.LongLength), cancellationToken, verifiedPaths).Summary;
    }

    private static BootstrapProfileSummary FixedProfile(PackProfileIdentity identity, string digest, PackDefinition definition)
    {
        var scope = definition.TargetScope switch
        {
            ResourceScopeKind.Instance => BootstrapProfileScope.Instance,
            ResourceScopeKind.Tenant => BootstrapProfileScope.Tenant,
            ResourceScopeKind.Workspace => BootstrapProfileScope.Workspace,
            _ => throw Invalid("The fixed Pack profile has an unsupported target scope.")
        };
        var bindings = new List<BootstrapProfileBinding>(definition.Bindings.Count);
        foreach (var binding in definition.Bindings)
        {
            if (!Enum.IsDefined(binding.TargetKind)
                || !Enum.TryParse<BootstrapBindingTargetKind>(binding.TargetKind.ToString(), out var kind))
                throw Invalid("The fixed Pack profile declares a binding kind this Bootstrap reader cannot resolve.");
            bindings.Add(new(binding.Name, kind, binding.DisplayName ?? binding.Name, binding.Description, binding.Required));
        }
        return new(identity.Name, identity.Name, null, scope, 0, 0, digest, bindings.AsReadOnly()) { Version = identity.Version };
    }

    private static DeclarativeBootstrapException Invalid(string message) => new(message);
}
