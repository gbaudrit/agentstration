using System.Text.Json;
using Agentstration.Functions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions;

public sealed partial class TransformationFunctionService
{
    private static TransformationSchemaDeclaration ParseDeclaration(JsonElement value) => NativeFunctionDeclarations.Parse(value);

    private async Task<TransformationSchemaSnapshot> ResolveTransformationAsync(SchemaVersionReference reference,
        ResourceScopeRef owner, ResourceNamespace ns, ResourceScopeRef consumer, CancellationToken ct, ISchemaBindingResolver? resolver = null)
    {
        if (!string.IsNullOrEmpty(reference.SchemaPath)) throw Error("transformation_reference_invalid", "A whole published transformation Schema is required.");
        // Omitted references belong to the declaration's owner, never to a downstream consumer.
        SchemaBindingSnapshot? declaration = null;
        foreach (var format in registry.DeclarationFormats())
        {
            try { declaration = await Bind(reference with { ScopeRef = reference.ScopeRef ?? owner, Namespace = reference.Namespace ?? ns }, format, owner, ns, ct, resolver); break; }
            catch (Agentstration.Functions.Abstractions.TransformationFunctionException error) when (error.Code == "schema_format_incompatible") { }
        }
        if (declaration is null) throw Error("schema_format_incompatible", "The declaration format is not supported by a registered native engine.");
        _ = await Bind(declaration.Source!, declaration.Format, consumer, ns, ct, resolver);
        var parsed = ParseDeclaration(declaration.Content);
        var declarationOwner = declaration.Source!.ScopeRef!.Value;
        var declarationNamespace = declaration.Source.Namespace!.Value;
        var inputReference = parsed.Input with { ScopeRef = parsed.Input.ScopeRef ?? declarationOwner, Namespace = parsed.Input.Namespace ?? declarationNamespace };
        var outputReference = parsed.Output with { ScopeRef = parsed.Output.ScopeRef ?? declarationOwner, Namespace = parsed.Output.Namespace ?? declarationNamespace };
        var engineReference = parsed.Engine with { ScopeRef = parsed.Engine.ScopeRef ?? declarationOwner, Namespace = parsed.Engine.Namespace ?? declarationNamespace };
        var engineResource = (await GetAsync(engineReference.ScopeRef!.Value, engineReference.Namespace!.Value, engineReference.Name, ct))?.Value;
        var engineVersion = engineResource?.Definition.Versions.SingleOrDefault(v => v.Version == engineReference.Version);
        if (engineVersion is null || engineVersion.TransformationSchema is not null)
            throw Error("transformation_engine_invalid", "An exact native engine function is required; declaration chains are unsupported.");
        var engine = await ResolveAsync(engineReference, owner, ct);
        _ = await ResolveAsync(engine.Reference, consumer, ct);
        var capability = registry.Capabilities(engine.ImplementationId, engine.ImplementationVersion).Declaration;
        if (capability is null || capability.Format != declaration.Format)
            throw Error("transformation_engine_invalid", "The native engine does not accept this declaration format.");
        var input = await Bind(inputReference, capability.InputFormat, owner, ns, ct, resolver);
        var output = await Bind(outputReference, capability.OutputFormat, owner, ns, ct, resolver);
        _ = await Bind(inputReference, capability.InputFormat, consumer, ns, ct, resolver);
        _ = await Bind(outputReference, capability.OutputFormat, consumer, ns, ct, resolver);
        return new(declaration, input, output, engine.Reference, FunctionDigests.Compute(engine));
    }

    public Task<TransformationSchemaSnapshot> ResolveContentAdaptationAsync(SchemaVersionReference reference,
        ResourceScopeRef owner, ResourceNamespace ns, ResourceScopeRef consumer, CancellationToken ct) =>
        ResolveTransformationAsync(reference, owner, ns, consumer, ct);

    public async Task<JsonElement> AdaptContentAsync(TransformationSchemaSnapshot accepted, JsonElement content,
        ResourceScopeRef owner, ResourceNamespace ns, ResourceScopeRef consumer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        var reference = accepted.Declaration.Source
            ?? throw Error("transformation_reference_invalid", "An exact published adaptation is required.");
        var resolved = await ResolveTransformationAsync(reference, owner, ns, consumer, ct);
        if (FunctionDigests.Compute(resolved) != FunctionDigests.Compute(accepted))
            throw Error("transformation_contract_changed", "The accepted adaptation contract is unavailable.");
        var engine = await ResolveAsync(accepted.Engine, consumer, ct);
        if (FunctionDigests.Compute(engine) != accepted.EngineContractDigest)
            throw Error("transformation_contract_changed", "The accepted adaptation implementation has changed.");
        using var invocation = execution.Enter(Guid.NewGuid().ToString("N"), null);
        var input = JsonSerializer.SerializeToElement(new { value = content });
        var result = await ExecuteResolvedAsync(engine with { Transformation = accepted }, input, ct);
        var validator = await schemaFormats.ResolveAsync(accepted.Output.Format, SchemaFormatCapabilities.ValidateInstance,
            cancellationToken: ct);
        var validation = await validator.ValidateInstanceAsync(accepted.Output.Content, result, accepted.Output.Dialect, ct);
        if (!validation.IsValid)
            throw Error("transformation_output_invalid", "The adapted value does not match the pinned logical schema.");
        return result;
    }

    private async Task<SchemaBindingSnapshot> Bind(SchemaVersionReference reference, string format,
        ResourceScopeRef consumer, ResourceNamespace ns, CancellationToken ct, ISchemaBindingResolver? resolver = null)
    {
        try { return await (resolver ?? schemaResolver).ResolveAsync("$.transformation", new() { Reference = reference }, new(consumer, ns, format), ct); }
        catch (SchemaBindingResolutionException error) { throw Error(error.Code, error.Message); }
    }

    public Task<TransformationSchemaSnapshot> ValidateExposureAsync(ExposeTransformationSchemaRequest request, CancellationToken ct, ISchemaBindingResolver? resolver = null)
    {
        if (request.Schema is null) throw Error("transformation_reference_invalid", "An exact transformation Schema reference is required.");
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128 || !char.IsLetterOrDigit(request.Name[0])
            || request.Name.Any(c => !char.IsLower(c) && !char.IsDigit(c) && c is not ('-' or '.')))
            throw Error("function_definition_invalid", "A bounded lowercase function name is required.");
        Versions([request.Version]);
        ValidateResource(new TransformationFunctionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FunctionResourceKinds.TransformationFunction,
            ScopeRef = request.ScopeRef,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace },
            Definition = new(request.DisplayName, [])
        }, FunctionResourceKinds.TransformationFunction, request.DisplayName);
        return ResolveTransformationAsync(request.Schema, request.ScopeRef, request.Namespace, request.ScopeRef, ct, resolver);
    }

    public async Task<StoredResource<TransformationFunctionResource>> ExposeAsync(ExposeTransformationSchemaRequest request, CancellationToken ct)
    {
        var mapping = await ValidateExposureAsync(request, ct);
        var engine = await ResolveAsync(mapping.Engine, request.ScopeRef, ct);
        var version = new TransformationFunctionVersion(request.Version, engine.FunctionKind,
            JsonSerializer.SerializeToElement(new { implementation = new { id = engine.ImplementationId, version = engine.ImplementationVersion } }))
        {
            TransformationSchema = mapping.Declaration.Source,
            TransformationSnapshot = mapping,
            NativeContractDigest = FunctionDigests.Compute(registry.Resolve(engine.ImplementationId, engine.ImplementationVersion).Descriptor)
        };
        var existing = await GetAsync(request.ScopeRef, request.Namespace, request.Name, ct);
        if (existing is not null && existing.Value.Definition.Versions.SingleOrDefault(v => v.Version == request.Version) is { } previous)
        {
            if (FunctionDigests.Compute(previous) != FunctionDigests.Compute(version)) throw Error("transformation_exposure_conflict", "This function version already exposes a different contract.");
            // A replay still requires current write permission, even if it does not mutate storage.
            return await scopes.WriteAsync(existing.Value, request.ScopeRef, Agentstration.Identity.Contracts.AuthorizationPermissions.ResourcesWrite,
                _ => Task.FromResult(existing), ct);
        }
        var desired = existing?.Value ?? new TransformationFunctionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FunctionResourceKinds.TransformationFunction,
            ScopeRef = request.ScopeRef,
            Metadata = new() { Name = request.Name, Namespace = request.Namespace },
            Definition = new(request.DisplayName, [])
        };
        try { return await PutAsync(desired with { Definition = desired.Definition with { Versions = [.. desired.Definition.Versions, version] } }, existing?.ETag, existing is null, ct); }
        catch (ResourceConcurrencyException)
        {
            // Concurrent equivalent exposure has one winner. A retry compares exact immutable evidence.
            var winner = await GetAsync(request.ScopeRef, request.Namespace, request.Name, ct);
            if (winner?.Value.Definition.Versions.SingleOrDefault(v => v.Version == request.Version) is { } won
                && FunctionDigests.Compute(won) == FunctionDigests.Compute(version)) return winner;
            throw;
        }
    }
}
