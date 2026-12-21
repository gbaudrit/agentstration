using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Web.Components.Pages;

public sealed record StructuredModelSchemaSelection(SchemaVersionResource Schema, string EntitySet)
{
    internal SchemaBinding Binding => new()
    {
        Reference = new()
        {
            Name = Schema.SchemaName,
            Version = Schema.Version,
            Namespace = Schema.SchemaNamespace,
            ScopeRef = Schema.ScopeRef
        }
    };
}
