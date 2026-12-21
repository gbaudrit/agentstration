using Agentstration.Functions.Contracts;
namespace Agentstration.Functions.Builtins;

public sealed partial class CollectionFilterFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true);
}
