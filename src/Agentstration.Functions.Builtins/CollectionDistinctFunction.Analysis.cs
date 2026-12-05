using Agentstration.Functions.Contracts;
namespace Agentstration.Functions.Builtins;

public sealed partial class CollectionDistinctFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true);
}
