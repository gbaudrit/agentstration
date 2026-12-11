using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Infrastructure.Runtime;

internal sealed class RuntimeDeferredPayloadProtector(IDataProtectionProvider provider) : IRuntimeDeferredPayloadProtector
{
    public string Protect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, JsonElement value) =>
        Protector(scope, assignment, purpose).Protect(value.GetRawText());

    public JsonElement Unprotect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, string value) =>
        JsonSerializer.Deserialize<JsonElement>(Protector(scope, assignment, purpose).Unprotect(value));

    private IDataProtector Protector(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose) =>
        provider.CreateProtector("Agentstration.Runtime.DeferredKnowledge.v1", scope.Value, assignment.Value.ToString("N"), purpose);
}
