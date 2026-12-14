using System.Reflection;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.JsonSchemaToEdm;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Microsoft.OData.Edm;

namespace Agentstration.DataSpaces;

public sealed class DataMaterializationService(
    IResourceStore resources, IResourceScopeOperations scopes, IResourceAccessPolicyService access,
    ISchemaBindingResolver bindings, DataSpaceService spaces, TimeProvider clock)
{
    public const string MappingVersion = "1";
    private const string Kind = DataMaterializationKinds.DataMaterialization;
    private static readonly string ConverterVersion = typeof(JsonSchemaConverter).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public async Task<IReadOnlyList<StoredResource<DataMaterializationResource>>> ListAsync(int skip, int take, CancellationToken ct)
    {
        if (skip < 0 || take is < 1 or > 101)
            throw Error("data_materialization_page_invalid", "The requested page is invalid.");
        var scope = scopes.DefaultScopeRef(Kind);
        await spaces.EnsureAsync(DataSpacePermissions.ListMaterializations, scope, ct);
        return await resources.ListVisibleAsync<DataMaterializationResource>(scope, Kind, skip, take, ct);
    }

    public async Task<StoredResource<DataMaterializationResource>?> FindAsync(
        ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct)
    {
        await spaces.EnsureAsync(DataSpacePermissions.ReadMaterialization, scopes.DefaultScopeRef(Kind), ct);
        return await FindExactAsync(scope, ns, name, ct);
    }

    internal Task<StoredResource<DataMaterializationResource>?> FindExactAsync(
        ResourceScopeRef scope, ResourceNamespace ns, string name, CancellationToken ct) =>
        resources.GetExactAsync<DataMaterializationResource>(new(scope, ns, Kind, name), ct);

    public Task<DataMaterializationPreview> PreviewAsync(DataMaterializationPreviewRequest request, CancellationToken ct) =>
        PreviewAsync(request, bindings, ct);

    public async Task<DataMaterializationPreview> PreviewForAuthoringAsync(DataMaterializationPreviewRequest request, CancellationToken ct)
    {
        await spaces.EnsureWriteAsync(DataSpacePermissions.ReadMaterialization, request.ScopeRef, ct);
        return await PreviewAsync(request, ct);
    }

    // Bootstrap supplies the same resolver with visibility of earlier planned Schema publications.
    public async Task<DataMaterializationPreview> PreviewAsync(DataMaterializationPreviewRequest request,
        ISchemaBindingResolver resolver, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Draft);
        ResourceScopePolicy.EnsureAllowed(Kind, request.ScopeRef.Kind);
        var draft = request.Draft;
        var context = new SchemaBindingResolutionContext(request.ScopeRef, request.Namespace, SchemaFormatIds.JsonSchema);
        var source = await resolver.ResolveAsync("/source", draft.Source, context, ct);
        var options = new ConversionOptions(source.Dialect ?? JsonSchemaConverter.Draft202012, Namespace: draft.ModelNamespace,
            EntityType: draft.EntityType, EntitySet: draft.EntitySet, BusinessKeySourceName: draft.BusinessKeySourceName,
            GeneratedKeyName: draft.GeneratedKeyName);
        SchemaBindingSnapshot? target = null;
        IEdmEntitySet? entitySet = null;
        if (draft.Target is not null)
        {
            target = await resolver.ResolveAsync("/target", draft.Target, context with { RequiredFormat = SchemaFormatIds.CsdlJson }, ct);
            var parsed = BuiltinCsdlJsonFormatHandler.Parse(target.Content, target.Dialect, ct, out var edm);
            entitySet = edm?.EntityContainer?.FindEntitySet(draft.EntitySet);
            if (!parsed.IsValid || entitySet is null)
                throw Error("data_materialization_target_invalid", "The target model does not expose the requested entity set.");
        }

        var recommendation = JsonSchemaConverter.Recommend(source.Content, options, entitySet);
        var selection = draft.Selection ?? recommendation.Recommended;
        if (selection is null)
            return new(source, target, recommendation, null, null, options, recommendation.Diagnostics, ConverterVersion, null);

        StructuralMapping? mapping;
        IReadOnlyList<ConversionDiagnostic> diagnostics;
        if (entitySet is null)
        {
            var result = JsonSchemaConverter.Convert(source.Content, selection, options);
            mapping = result.Mapping;
            diagnostics = result.Diagnostics;
            if (result.Csdl is { } csdl)
                target = new("/target", SchemaFormatIds.CsdlJson, JsonSchemaConverter.Csdl401, csdl,
                    JsonSchemaSelection.DefinitionHash(SchemaFormatIds.CsdlJson, JsonSchemaConverter.Csdl401, csdl));
        }
        else
        {
            if (draft.BusinessKeySourceName is null && draft.Selection is null && entitySet.EntityType.Key().Take(2).ToArray() is [{ } key]
                && key.Type.PrimitiveKind() != EdmPrimitiveTypeKind.Guid && selection.Properties.Any(property => property.SourceName == key.Name))
                options = options with { BusinessKeySourceName = key.Name };
            var result = JsonSchemaConverter.MapToExisting(source.Content, selection, options, entitySet);
            mapping = result.Mapping;
            diagnostics = result.Diagnostics;
        }

        var fingerprint = mapping is not null && target is not null
            ? Fingerprint(source, target, selection, mapping, options, ConverterVersion)
            : null;
        return new(source, target, recommendation, selection, mapping, options,
            [.. recommendation.Diagnostics.Where(issue => issue.Severity == ConversionDiagnosticSeverity.Warning), .. diagnostics],
            ConverterVersion, fingerprint);
    }

    public async Task<DataMaterializationPreview> PreviewEffectiveAsync(DataMaterializationEffectiveDefinition definition,
        ResourceScopeRef scope, ResourceNamespace ns, ISchemaBindingResolver? resolver, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.MappingVersion != MappingVersion || definition.ConversionProfile != JsonSchemaConverter.Profile
            || string.IsNullOrWhiteSpace(definition.ConverterVersion) || definition.Mapping is null || definition.Selection is null || definition.Options is null)
            throw Error("data_materialization_format_unsupported", "The effective definition uses an unsupported mapping or conversion profile.");
        resolver ??= bindings;
        var context = new SchemaBindingResolutionContext(scope, ns, SchemaFormatIds.JsonSchema);
        var source = await resolver.ResolveAsync("/source", definition.Source, context, ct);
        var target = await resolver.ResolveAsync("/target", definition.Target, context with { RequiredFormat = SchemaFormatIds.CsdlJson }, ct);
        var parsed = BuiltinCsdlJsonFormatHandler.Parse(target.Content, target.Dialect, ct, out var edm);
        var set = edm?.EntityContainer?.FindEntitySet(definition.Mapping.TargetEntitySet);
        if (!parsed.IsValid || set is null)
            throw Error("data_materialization_target_invalid", "The effective target does not contain the entity set.");
        var checkedMapping = JsonSchemaConverter.MapToExisting(source.Content, definition.Selection, definition.Options, set);
        if (checkedMapping.Mapping is null || !JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(checkedMapping.Mapping, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToElement(definition.Mapping, JsonSerializerOptions.Web)))
            throw Error("data_materialization_mapping_invalid", "The effective mapping is incompatible with its declared models and selection.");
        var fingerprint = Fingerprint(source, target, definition.Selection, definition.Mapping, definition.Options, definition.ConverterVersion);
        return new(source, target, new([], definition.Selection, []), definition.Selection, definition.Mapping,
            definition.Options, checkedMapping.Diagnostics, definition.ConverterVersion, fingerprint);
    }

    public Task<DataMaterializationReference> PublishEffectiveAsync(string name, string displayName, string version,
        DataMaterializationEffectiveDefinition definition, ResourceScopeRef scope, ResourceNamespace ns, string? etag,
        string? expectedFingerprint, CancellationToken ct) => PublishCoreAsync(name, displayName, version, scope, ns, etag,
            expectedFingerprint, AuthoringDigest(definition), token => PreviewEffectiveAsync(definition, scope, ns, null, token), ct);

    public Task<DataMaterializationReference> PublishAsync(PublishDataMaterializationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Design);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedFingerprint);
        return PublishCoreAsync(request.Name, request.DisplayName, request.Version, request.Design.ScopeRef, request.Design.Namespace,
            request.ExpectedETag, request.ExpectedFingerprint, AuthoringDigest(request.Design.Draft), token => PreviewAsync(request.Design, token), ct);
    }

    private async Task<DataMaterializationReference> PublishCoreAsync(string name, string displayName, string versionName,
        ResourceScopeRef scope, ResourceNamespace ns, string? etag, string? expectedFingerprint, string authoringDigest,
        Func<CancellationToken, Task<DataMaterializationPreview>> previewDesign, CancellationToken ct)
    {
        SchemaManagementService.ValidatePublicationVersion(versionName);
        if (name is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(name[0])
            || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            || displayName is not { Length: > 0 and <= 200 } || string.IsNullOrWhiteSpace(displayName))
            throw Error("data_materialization_identity_invalid", "Provide a technical name and display name.");

        var draft = new DataMaterializationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = Kind,
            ScopeRef = scope,
            Metadata = new() { Name = name, Namespace = ns },
            DisplayName = displayName,
            Generation = 1,
            Status = new() { ProvisioningState = ProvisioningState.Succeeded }
        };
        ResourceScopePolicy.EnsureAllowed(draft, scope);
        return await scopes.WriteAsync(draft, scope, DataSpacePermissions.PublishMaterialization, async token =>
        {
            var previous = await FindExactAsync(scope, ns, name, token);
            if (previous?.Value.Versions.SingleOrDefault(version => version.Version == versionName) is { } published)
            {
                if (published.AuthoringDigest != authoringDigest
                    || expectedFingerprint is not null && published.Fingerprint != expectedFingerprint)
                    throw Error("data_materialization_version_conflict", "This version was already published with a different definition.", 409);
                return Reference(previous.Value, published);
            }
            if (previous?.ETag != etag)
                throw Error("data_materialization_revision_conflict", "Refresh before publishing a new version.", 409);

            var preview = await previewDesign(token);
            if (preview.Fingerprint is null || expectedFingerprint is not null && preview.Fingerprint != expectedFingerprint
                || preview.Target is null || preview.Selection is null || preview.Mapping is null)
                throw Error("data_materialization_preview_stale", "Review a valid materialization preview before publishing.", 409);

            var version = new DataMaterializationVersion(versionName, preview.Fingerprint, preview.Source, preview.Target,
                preview.Selection, preview.Mapping, MappingVersion, JsonSchemaConverter.Profile, preview.ConverterVersion,
                preview.Options, preview.Diagnostics, clock.GetUtcNow(), authoringDigest);
            var value = previous is null ? draft with { Versions = [version] }
                : previous.Value with { Generation = checked(previous.Value.Generation + 1), Versions = [.. previous.Value.Versions, version] };
            var saved = await resources.PutExactAsync(scope, value, previous?.ETag, previous is null, token);
            return Reference(saved.Value, version);
        }, ct);
    }

    public async Task<DataMaterializationVersion> ResolveAsync(DataMaterializationReference reference, ResourceScopeRef consumer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var address = reference.Address;
        if (address.Kind != Kind || reference.Uid == Guid.Empty)
            throw Error("data_materialization_reference_invalid", "An exact published materialization is required.");
        var resource = (await FindExactAsync(address.ScopeRef, address.Namespace, address.Name, ct))?.Value;
        if (resource is null || resource.Uid != reference.Uid)
            throw Error("data_materialization_unavailable", "The exact materialization is unavailable.", 404);
        var decision = await access.EvaluateAsync(new(resource.Uid, address.ScopeRef, address.Namespace, Kind, resource.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!decision.Allowed)
            throw Error("data_materialization_use_denied", "The current scope cannot use this materialization.", 403);
        var version = resource.Versions.SingleOrDefault(candidate => candidate.Version == reference.Version && candidate.Fingerprint == reference.Fingerprint)
            ?? throw Error("data_materialization_version_unavailable", "The exact materialization version is unavailable.", 404);
        await EnsureSnapshotAsync(version.Source, consumer, address.Namespace, ct);
        await EnsureSnapshotAsync(version.Target, consumer, address.Namespace, ct);
        return version;
    }

    public static string AuthoringDigest<T>(T draft) => JsonSchemaSelection.DefinitionHash(
        "data-materialization-draft", MappingVersion, JsonSerializer.SerializeToElement(draft, JsonSerializerOptions.Web));

    public static DataMaterializationReference Reference(DataMaterializationResource resource, DataMaterializationVersion version) =>
        new(new(resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Name), resource.Uid, version.Version, version.Fingerprint);

    public static SchemaBinding Binding(SchemaBindingSnapshot snapshot) => snapshot.Source is { } reference
        ? new() { Reference = reference }
        : new() { Inline = new() { Format = snapshot.Format, Dialect = snapshot.Dialect, Content = snapshot.Content } };

    public static DataMaterializationEffectiveDefinition PortableDefinition(DataMaterializationVersion version) => new(
        new() { Inline = new() { Format = version.Source.Format, Dialect = version.Source.Dialect, Content = version.Source.Content } },
        new() { Inline = new() { Format = version.Target.Format, Dialect = version.Target.Dialect, Content = version.Target.Content } },
        version.Selection, version.Mapping, version.Options, version.ConversionProfile, version.ConverterVersion, version.MappingVersion);

    public static bool SameDefinition(SchemaBindingSnapshot left, SchemaBindingSnapshot right) =>
        left.Format == right.Format && left.Dialect == right.Dialect && JsonElement.DeepEquals(left.Content, right.Content);

    internal static DataSpaceException Error(string code, string message, int status = 422) => new(code, message, status);

    private async Task EnsureSnapshotAsync(SchemaBindingSnapshot expected, ResourceScopeRef consumer, ResourceNamespace ns, CancellationToken ct)
    {
        if (expected.Source is null)
            return;
        var current = await bindings.ResolveAsync(expected.Path, Binding(expected), new(consumer, ns, expected.Format), ct);
        if (current.SchemaUid != expected.SchemaUid || current.DefinitionHash != expected.DefinitionHash
            || current.ParentDefinitionHash != expected.ParentDefinitionHash)
            throw Error("data_materialization_schema_changed", "The published materialization Schema was replaced.", 409);
    }

    private static string Fingerprint(SchemaBindingSnapshot source, SchemaBindingSnapshot target,
        StructuralSelection selection, StructuralMapping mapping, ConversionOptions options, string converterVersion)
    {
        var content = JsonSerializer.SerializeToElement(new
        {
            Source = source,
            Target = target,
            Selection = selection,
            Mapping = mapping,
            Version = MappingVersion,
            Profile = JsonSchemaConverter.Profile,
            Options = options,
            Converter = converterVersion
        },
            JsonSerializerOptions.Web);
        return JsonSchemaSelection.DefinitionHash("data-materialization", MappingVersion, content);
    }
}
