using Agentstration.Functions.Contracts;
namespace Agentstration.Functions.Builtins;

public sealed partial class JsonSelectFunction
{
    public NativeFunctionCapabilities Capabilities => new(Preview: true);
}
