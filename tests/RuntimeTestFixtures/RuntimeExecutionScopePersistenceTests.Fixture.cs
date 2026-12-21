using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeExecutionScopePersistenceTests
{
    private static RuntimeRun Run(RuntimeRunScope scope, string id) => new()
    {
        WorkspaceId = scope.WorkspaceId,
        Scope = scope,
        Id = id,
        Name = id,
        Properties = new RuntimeRunProperties
        {
            Agent = new RuntimeAgentReference("assistant", 1),
            Input = new RuntimeRunInput { Messages = [new(RuntimeMessageRole.User, "test")] },
            Execution = new RuntimeExecutionOptions(),
            Scope = scope
        },
        Status = new RuntimeRunStatus
        {
            State = RuntimeRunState.Pending,
            CreatedAt = new DateTimeOffset(2026, 10, 15, 10, 0, 0, TimeSpan.Zero)
        }
    };
}
