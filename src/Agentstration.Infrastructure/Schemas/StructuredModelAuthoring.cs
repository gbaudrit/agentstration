using System.Reflection;
using System.Text.Json;
using Agentstration.JsonSchemaToEdm;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Infrastructure.Schemas;

internal sealed class StructuredModelAuthoring(
    ISchemaBindingResolver bindings, IResourceScopeOperations scopes, SchemaManagementService schemas) : IStructuredModelAuthoring
{
    public async Task<StructuredModelPreview> PreviewAsync(StructuredModelPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EntitySet);
        var scope = scopes.DefaultScopeRef(SchemaResourceKinds.Schema);
        var context = new SchemaBindingResolutionContext(scope, ResourceNamespace.Default, SchemaFormatIds.JsonSchema);
        var source = await bindings.ResolveAsync("/source", request.Source, context, cancellationToken);
        var options = new ConversionOptions(source.Dialect ?? JsonSchemaConverter.Draft202012, Namespace: request.ModelNamespace,
            EntityType: request.EntityType, EntitySet: request.EntitySet, BusinessKeySourceName: request.BusinessKeySourceName,
            GeneratedKeyName: request.GeneratedKeyName);
        if (request.ExistingModel is { } selection)
        {
            var target = await bindings.ResolveAsync("/existingModel", selection,
                context with { RequiredFormat = SchemaFormatIds.CsdlJson }, cancellationToken);
            var result = BuiltinCsdlJsonFormatHandler.Parse(target.Content, target.Dialect, cancellationToken, out var model);
            var set = model?.EntityContainer?.FindEntitySet(request.EntitySet);
            if (!result.IsValid || set is null)
                throw new SchemaValidationException("structured_model_entity_set_unavailable",
                    "The adopted model does not expose the selected entity set.", result.Issues);

            var mapped = JsonSchemaConverter.MapToExisting(source.Content, request.Selection, options, set);
            return Result(null, mapped.Mapping, mapped.Diagnostics, Evidence(source, target, request.Selection, options));
        }

        var generated = JsonSchemaConverter.Convert(source.Content, request.Selection, options);
        return Result(generated.Csdl, generated.Mapping, generated.Diagnostics, Evidence(source, null, request.Selection, options));
    }

    public async Task<StoredResource<SchemaResource>> CreateSchemaAsync(
        CreateStructuredModelSchemaRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var preview = await PreviewAsync(request.Design, cancellationToken);
        if (!string.Equals(preview.Fingerprint, request.ExpectedFingerprint, StringComparison.Ordinal))
            throw new SchemaValidationException("structured_model_preview_stale", "Preview again before saving this design.");
        if (preview.Model is not { } model || preview.Mapping is null)
            throw new SchemaValidationException("structured_model_candidate_unavailable", "A valid generated model is required.");
        return await schemas.CreateAsync(new SchemaResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            ScopeRef = request.ScopeRef,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace },
            Definition = new SchemaProperties
            {
                DisplayName = request.DisplayName,
                Format = preview.Format,
                Dialect = preview.Dialect,
                Content = model,
                SourceEvidence = preview.Evidence
            }
        }, cancellationToken);
    }

    private static StructuredModelPreview Result(JsonElement? model, StructuralMapping? mapping,
        IReadOnlyList<ConversionDiagnostic> diagnostics, JsonElement evidence)
    {
        var definition = JsonSerializer.SerializeToElement(new { Model = model, Mapping = mapping, Evidence = evidence }, JsonSerializerOptions.Web);
        return new(SchemaFormatIds.CsdlJson, BuiltinCsdlJsonFormatHandler.Dialect, model, mapping, diagnostics, evidence,
            JsonSchemaSelection.DefinitionHash(SchemaFormatIds.CsdlJson, BuiltinCsdlJsonFormatHandler.Dialect, definition));
    }

    private static JsonElement Evidence(SchemaBindingSnapshot source, SchemaBindingSnapshot? target,
        StructuralSelection selection, ConversionOptions options) =>
        JsonSerializer.SerializeToElement(new
        {
            Source = Reference(source),
            Target = target is null ? null : Reference(target),
            Selection = selection,
            Options = options,
            Profile = JsonSchemaConverter.Profile,
            ConverterVersion = typeof(JsonSchemaConverter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        }, JsonSerializerOptions.Web);

    private static object Reference(SchemaBindingSnapshot value) => new
    {
        value.Format,
        value.Dialect,
        value.Source,
        value.SchemaUid,
        value.SchemaGeneration,
        value.DefinitionHash,
        value.ParentDefinitionHash
    };
}
