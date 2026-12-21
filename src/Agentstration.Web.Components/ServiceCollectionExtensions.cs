using Agentstration.Web.Components.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Web.Components;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAgentstrationWebComponents(this IServiceCollection services)
    {
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<NavigationState>();
        services.AddScoped<UserPreferencesState>();
        services.AddScoped<NotificationState>();
        services.TryAddScoped<IConsoleNotificationSource, EmptyConsoleNotificationSource>();
        services.AddScoped<PlatformStatusState>();
        services.AddScoped<ConsoleContextState>();
        services.TryAddScoped<ConsoleResourceNavigationState>();
        services.AddScoped<IConsoleNavigationContext, ConsoleNavigationContext>();
        services.AddScoped<WorkplaceContextState>();
        services.TryAddScoped<IConsoleContextProvider, EmptyConsoleContextProvider>();
        services.TryAddScoped<IConsoleContextSwitchResolver, DefaultConsoleContextSwitchResolver>();
        services.TryAddScoped<IResourceSearchProvider, EmptyResourceSearchProvider>();
        services.TryAddScoped<IPlatformStatusProvider, EmptyPlatformStatusProvider>();
        services.TryAddScoped<ICommandPaletteFallbackProvider, EmptyCommandPaletteFallbackProvider>();
        services.TryAddScoped<IRecentConversationNavigationProvider, EmptyRecentConversationNavigationProvider>();
        services.TryAddScoped<IUserPreferencesClient, EmptyUserPreferencesClient>();
        return services;
    }
}
