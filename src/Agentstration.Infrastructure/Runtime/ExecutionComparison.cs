using Agentstration.Api.Contracts;

namespace Agentstration.Infrastructure.Runtime;

public sealed record ExecutionComparisonResult(ExecutionComparison? Value, ExecutionComparisonError? Error = null);

public sealed record ExecutionLinkResult(ExecutionLinkPage? Value, ExecutionComparisonError? Error = null);

public enum ExecutionComparisonError { InvalidSelection, DuplicateReference, RunNotFound, RunNotTerminal }
