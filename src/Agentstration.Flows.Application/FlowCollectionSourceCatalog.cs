using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Schemas;

namespace Agentstration.Flows.Application;

public interface IFlowCollectionSourceCatalog
{
    string Kind { get; }
    Task<IReadOnlyList<FlowCollectionSourceChoice>> ListAsync(ResourceScopeRef owner, CancellationToken ct);
    Task<FlowCollectionSourceChoice?> ResolveAsync(FlowCollectionSource source, ResourceScopeRef owner, ResourceNamespace ns, CancellationToken ct);
}

public sealed class FlowCollectionSourceCatalog(Func<IEnumerable<IFlowCollectionSourceCatalog>> catalogs)
{

    public async Task<IReadOnlyList<FlowCollectionSourceChoice>> ListAsync(ResourceScopeRef owner, CancellationToken ct)
    {
        var choices = new List<FlowCollectionSourceChoice>();
        foreach (var catalog in catalogs())
            choices.AddRange(await catalog.ListAsync(owner, ct));
        return choices;
    }

    public async Task<FlowValidationIssue?> ValidateAsync(ForeachFlowStepDefinition step, ResourceScopeRef owner, ResourceNamespace ns, CancellationToken ct)
    {
        if (step.Source is not { } source || !source.IsValid()) return null;
        var catalog = catalogs().SingleOrDefault(catalog => catalog.Kind == source.Kind);
        if (catalog is null) return null;

        var choice = await catalog.ResolveAsync(source, owner, ns, ct);
        if (choice is null)
            return Error("foreach_source_contract_unavailable", "Select an available, published collection source and operation.");

        if (FlowCollectionSourceContract.ItemSchema(choice.ResultSchema, source.ArrayPath) is null)
            return Error("foreach_source_array_missing", "Select an array declared by the collection source.");

        var arguments = source.Arguments ?? JsonSerializer.SerializeToElement(new { });
        try
        {
            if (!HasExpression(arguments))
                DataContracts.Validate(DataContracts.Declared(choice.ArgumentSchema, "foreach-source-arguments"), arguments, "foreach-source-arguments", null, step.Name);
        }
        catch (DataContractException)
        {
            return Error("foreach_source_arguments_invalid", "The collection arguments do not match the operation contract.");
        }
        return null;

        FlowValidationIssue Error(string code, string message) => new(code, FlowValidationSeverity.Error, message, step.Name, PropertyPath: "source");
    }

    public async Task DemandValidAsync(FlowGraphDefinition graph, ResourceScopeRef owner, ResourceNamespace ns, CancellationToken ct)
    {
        foreach (var step in graph.Steps.OfType<ForeachFlowStepDefinition>())
            if (await ValidateAsync(step, owner, ns, ct) is { } issue)
                throw new FlowValidationException(issue.Code, issue.Message);
    }

    private static bool HasExpression(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Contains("${", StringComparison.Ordinal),
        JsonValueKind.Object => value.EnumerateObject().Any(property => HasExpression(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasExpression),
        _ => false
    };
}
