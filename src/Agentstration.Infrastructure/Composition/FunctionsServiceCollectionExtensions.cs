using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure;

internal static class FunctionsServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationFunctions(this IServiceCollection services, AgentstrationCompositionContext context)
    {
        services.AddSingleton(context.Options.FunctionContent);
        services.AddBuiltinTransformationFunctions();
        services.AddSingleton<NativeFunctionRegistry>();
        services.AddSingleton<NativeFunctionExecutionContext>();
        services.AddSingleton<INativeFunctionExecutionContext>(provider => provider.GetRequiredService<NativeFunctionExecutionContext>());
        services.AddSingleton<TransformationFunctionService>();
        services.AddSingleton<Agentstration.Infrastructure.Functions.NativeFunctionPlatformResourceProvisioner>();
        services.AddSingleton<ITransformationFunctionResolver>(provider => provider.GetRequiredService<TransformationFunctionService>());
        return services;
    }
}
