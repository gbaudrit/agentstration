using Agentstration.Functions.Contracts;
namespace Agentstration.Functions.Builtins;

public sealed partial class JsonProjectFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true);
    public NativeFunctionAnalysis Analyze(NativeFunctionAnalysisContext context, CancellationToken ct) => JsonProjectContractAnalysis.Analyze(context, ct);
}
