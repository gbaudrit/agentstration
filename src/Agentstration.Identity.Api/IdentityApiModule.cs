using System.Threading.RateLimiting;
using Agentstration.Identity.Api.Api;
using Agentstration.Identity.Api.Security;
using Agentstration.Identity.Contracts;
using Agentstration.Web;
using Agentstration.Web.Configuration;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;

namespace Agentstration.Identity.Api;

public static class IdentityApiModule
{
    public static IServiceCollection AddIdentityApi(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        services.AddOptions<AgentstrationApiOptions>()
            .Bind(configuration.GetSection(AgentstrationApiOptions.SectionName));
        var options = configuration.GetSection($"{AgentstrationApiOptions.SectionName}:Authentication")
            .Get<ApiAuthenticationOptions>() ?? new();
        services.AddHttpContextAccessor();
        services.AddAgentstrationWorkloadTrust(configuration);
        services.AddAgentstrationEnrollmentRateLimiting();
        services.AddAgentstrationApiAuthentication(options, environment);
        services.AddAgentstrationApiAuthorization();
        return services;
    }

    internal static IServiceCollection AddAgentstrationWorkloadTrust(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<BffWorkloadTrustOptions>()
            .Bind(configuration.GetSection(BffWorkloadTrustOptions.SectionName))
            .Validate(value => value.Validate(), "BFF workload trust configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<AwpWorkerTrustOptions>()
            .Bind(configuration.GetSection(AwpWorkerTrustOptions.SectionName))
            .Validate(value => value.Validate(), "AWP Worker trust configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<InternalDelegationOptions>()
            .Bind(configuration.GetSection(InternalDelegationOptions.SectionName))
            .Validate(value => value.Validate(), "Internal delegation configuration is invalid.")
            .ValidateOnStart();
        services.AddSingleton<InternalDelegationKeys>();
        services.AddScoped<InternalDelegationService>();
        services.AddSingleton<IBffWorkloadReplayCache, BffWorkloadReplayCache>();
        services.AddSingleton<IAwpWorkerReplayCache, AwpWorkerReplayCache>();
        services.AddScoped<BffSessionAuthorityService>();
        services.AddHostedService<BffWorkloadTrustAuditService>();
        return services;
    }

    internal static IServiceCollection AddAgentstrationEnrollmentRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(rateLimiting =>
        {
            rateLimiting.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            rateLimiting.AddPolicy("awp-enrollment-public", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
        });
        return services;
    }

    public static IEndpointRouteBuilder MapIdentityApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapAgentstrationAuthentication();
        endpoints.MapAgentstrationLocalAccountAdministration();
        endpoints.MapAgentstrationIdentityApi();
        endpoints.MapBffWorkloadEndpoints();
        endpoints.MapAwpWorkerEndpoints();
        return endpoints;
    }

    internal static IServiceCollection AddAgentstrationApiAuthentication(
        this IServiceCollection services,
        ApiAuthenticationOptions options,
        IHostEnvironment environment)
    {
        var local = string.Equals(options.Mode, ApiAuthenticationOptions.Local, StringComparison.OrdinalIgnoreCase);
        var oidc = string.Equals(options.Mode, ApiAuthenticationOptions.Oidc, StringComparison.OrdinalIgnoreCase);
        var hybrid = string.Equals(options.Mode, ApiAuthenticationOptions.Hybrid, StringComparison.OrdinalIgnoreCase);
        if (local || oidc || hybrid)
        {
            if ((oidc || hybrid) && (string.IsNullOrWhiteSpace(options.Authority) || string.IsNullOrWhiteSpace(options.Audience)
                || string.IsNullOrWhiteSpace(options.ClientId)))
                throw new InvalidOperationException("OIDC authentication requires Authority, Audience, and ClientId.");

            var authentication = services.AddAuthentication(authenticationOptions =>
                {
                    authenticationOptions.DefaultScheme = AgentstrationAuthenticationDefaults.PolicyScheme;
                    authenticationOptions.DefaultChallengeScheme = AgentstrationAuthenticationDefaults.PolicyScheme;
                })
                .AddPolicyScheme(AgentstrationAuthenticationDefaults.PolicyScheme, "Agentstration authentication", policy =>
                {
                    policy.ForwardDefaultSelector = context =>
                    {
                        if (context.Request.Path.StartsWithSegments("/api/internal/bff"))
                            return AgentstrationAuthenticationDefaults.BffWorkloadScheme;
                        if (context.Request.Path.StartsWithSegments("/api/awp/v1"))
                            return AgentstrationAuthenticationDefaults.AwpWorkerScheme;
                        if (IsInternalDelegation(context))
                            return InternalDelegationDefaults.Scheme;
                        var bearer = context.Request.Headers.Authorization.ToString()
                            .StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
                        var personalAccessToken = context.Request.Headers.Authorization.ToString()
                            .StartsWith($"Bearer {PersonalAccessTokenService.TokenPrefix}", StringComparison.Ordinal);
                        var apiWithoutWebSession = oidc
                            && (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/mcp"))
                            && !context.Request.Cookies.ContainsKey(AgentstrationAuthenticationDefaults.ApplicationCookie);
                        if (personalAccessToken) return PersonalAccessTokenAuthenticationDefaults.Scheme;
                        return (oidc || hybrid) && (bearer || apiWithoutWebSession)
                            ? JwtBearerDefaults.AuthenticationScheme
                            : IdentityConstants.ApplicationScheme;
                    };
                })
                .AddCookie(IdentityConstants.ApplicationScheme, cookie =>
                {
                    cookie.Cookie.Name = AgentstrationAuthenticationDefaults.ApplicationCookie;
                    cookie.LoginPath = "/login";
                    cookie.AccessDeniedPath = "/access-denied";
                    cookie.SlidingExpiration = true;
                    if (oidc) cookie.ForwardChallenge = OpenIdConnectDefaults.AuthenticationScheme;
                    cookie.Events.OnValidatePrincipal = SecurityStampValidator.ValidatePrincipalAsync;
                    cookie.Events.OnRedirectToLogin = context => ApiStatusOrRedirect(context, StatusCodes.Status401Unauthorized);
                    cookie.Events.OnRedirectToAccessDenied = context => ApiStatusOrRedirect(context, StatusCodes.Status403Forbidden);
                })
                .AddCookie(IdentityConstants.ExternalScheme)
                .AddCookie(IdentityConstants.TwoFactorRememberMeScheme)
                .AddCookie(IdentityConstants.TwoFactorUserIdScheme)
                .AddScheme<AuthenticationSchemeOptions, PersonalAccessTokenAuthenticationHandler>(
                    PersonalAccessTokenAuthenticationDefaults.Scheme,
                    _ => { })
                .AddScheme<AuthenticationSchemeOptions, BffWorkloadAuthenticationHandler>(
                    AgentstrationAuthenticationDefaults.BffWorkloadScheme,
                    _ => { })
                .AddScheme<AuthenticationSchemeOptions, AwpWorkerAuthenticationHandler>(
                    AgentstrationAuthenticationDefaults.AwpWorkerScheme,
                    _ => { })
                .AddScheme<AuthenticationSchemeOptions, InternalDelegationAuthenticationHandler>(
                    InternalDelegationDefaults.Scheme,
                    _ => { });

            if (oidc || hybrid)
            {
                authentication.AddJwtBearer(jwt =>
                {
                    jwt.Authority = options.Authority;
                    jwt.Audience = options.Audience;
                    jwt.RequireHttpsMetadata = options.RequireHttpsMetadata;
                    jwt.MapInboundClaims = false;
                }).AddOpenIdConnect(oidcOptions =>
                {
                    oidcOptions.Authority = options.Authority;
                    oidcOptions.ClientId = options.ClientId;
                    oidcOptions.ClientSecret = options.ClientSecret;
                    oidcOptions.RequireHttpsMetadata = options.RequireHttpsMetadata;
                    oidcOptions.ResponseType = "code";
                    oidcOptions.UsePkce = true;
                    oidcOptions.SaveTokens = true;
                    oidcOptions.MapInboundClaims = false;
                    oidcOptions.SignInScheme = IdentityConstants.ApplicationScheme;
                    oidcOptions.Scope.Clear();
                    oidcOptions.Scope.Add("openid");
                    oidcOptions.Scope.Add("profile");
                    oidcOptions.Scope.Add("email");
                });
            }
        }
        else
        {
            if (!string.Equals(options.Mode, ApiAuthenticationOptions.Development, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(options.Mode, ApiAuthenticationOptions.Disabled, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unsupported authentication mode '{options.Mode}'.");
            if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
                throw new InvalidOperationException($"Authentication mode '{options.Mode}' is permitted only in Development or Testing.");
            services.AddAuthentication(authenticationOptions =>
                {
                    authenticationOptions.DefaultScheme = AgentstrationAuthenticationDefaults.PolicyScheme;
                    authenticationOptions.DefaultChallengeScheme = AgentstrationAuthenticationDefaults.PolicyScheme;
                })
                .AddPolicyScheme(AgentstrationAuthenticationDefaults.PolicyScheme, "Agentstration development authentication", policy =>
                {
                    policy.ForwardDefaultSelector = context =>
                    {
                        if (context.Request.Path.StartsWithSegments("/api/internal/bff"))
                            return AgentstrationAuthenticationDefaults.BffWorkloadScheme;
                        if (context.Request.Path.StartsWithSegments("/api/awp/v1"))
                            return AgentstrationAuthenticationDefaults.AwpWorkerScheme;
                        return IsInternalDelegation(context)
                            ? InternalDelegationDefaults.Scheme
                            : DevelopmentAuthenticationHandler.SchemeName;
                    };
                })
                .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthenticationHandler>(DevelopmentAuthenticationHandler.SchemeName, _ => { })
                .AddScheme<AuthenticationSchemeOptions, BffWorkloadAuthenticationHandler>(
                    AgentstrationAuthenticationDefaults.BffWorkloadScheme,
                    _ => { })
                .AddScheme<AuthenticationSchemeOptions, AwpWorkerAuthenticationHandler>(
                    AgentstrationAuthenticationDefaults.AwpWorkerScheme,
                    _ => { })
                .AddScheme<AuthenticationSchemeOptions, InternalDelegationAuthenticationHandler>(
                    InternalDelegationDefaults.Scheme,
                    _ => { });
        }

        return services;
    }

    internal static IServiceCollection AddAgentstrationApiAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<IAuthorizationHandler, WorkspacePermissionHandler>();
        services.AddSingleton<IAuthorizationHandler, WorkspaceResourcePermissionHandler>();
        services.AddSingleton<IAuthorizationHandler, PlatformAdministratorHandler>();
        services.AddSingleton<IAuthorizationHandler, InteractiveUserHandler>();
        services.AddSingleton<IAuthorizationHandler, ScopedOperationHandler>();
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(AgentstrationPolicies.Authenticated, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(AgentstrationPolicies.ScopedOperation, policy => policy.RequireAuthenticatedUser()
                .AddRequirements(new ScopedOperationRequirement()))
            .AddPolicy(AgentstrationPolicies.BffWorkload, policy =>
            {
                policy.AuthenticationSchemes.Add(AgentstrationAuthenticationDefaults.BffWorkloadScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(BffWorkloadAuthentication.WorkloadClaim);
                policy.RequireClaim(BffWorkloadAuthentication.CredentialClaim);
            })
            .AddPolicy(AgentstrationPolicies.AwpWorker, policy =>
            {
                policy.AuthenticationSchemes.Add(AgentstrationAuthenticationDefaults.AwpWorkerScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(AwpWorkerAuthentication.WorkerClaim);
                policy.RequireClaim(AwpWorkerAuthentication.SessionClaim);
                policy.RequireClaim(AwpWorkerAuthentication.CredentialClaim);
                policy.RequireClaim(AwpWorkerAuthentication.ProtocolClaim, AwpWorkerAuthentication.ProtocolVersion);
            })
            .AddPolicy(AgentstrationPolicies.PlatformAdmin, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new InteractiveUserRequirement());
                policy.AddRequirements(new PlatformAdministratorRequirement());
            })
            .AddPolicy(AgentstrationPolicies.InteractiveUser, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new InteractiveUserRequirement());
            })
            .AddPolicy(AgentstrationPolicies.ConsoleContextReader, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new WorkspacePermissionRequirement(
                    AuthorizationPermissions.WorkspacesRead, AllowsInstanceContext: true));
            })
            .AddPolicy(AgentstrationPolicies.WorkspaceReader, policy => WorkspacePolicy(policy, AuthorizationPermissions.WorkspacesRead))
            .AddPolicy(AgentstrationPolicies.WorkspaceAdmin, policy => WorkspacePolicy(policy, AuthorizationPermissions.WorkspacesWrite))
            .AddPolicy(AgentstrationPolicies.AuthorizationReader, policy => WorkspacePolicy(policy, AuthorizationPermissions.AuthorizationRead))
            .AddPolicy(AgentstrationPolicies.AuthorizationAdmin, policy => WorkspacePolicy(policy, AuthorizationPermissions.AuthorizationWrite))
            .AddPolicy(AgentstrationPolicies.CanReadResources, policy => WorkspacePolicy(policy, AuthorizationPermissions.ResourcesRead))
            .AddPolicy(AgentstrationPolicies.CanWriteResources, policy => WorkspacePolicy(policy, AuthorizationPermissions.ResourcesWrite))
            .AddPolicy(AgentstrationPolicies.CanDeleteResources, policy => WorkspacePolicy(policy, AuthorizationPermissions.ResourcesDelete))
            .AddPolicy(AgentstrationPolicies.CanReadRuns, policy => WorkspacePolicy(policy, AuthorizationPermissions.RunsRead))
            .AddPolicy(AgentstrationPolicies.CanExecuteRuns, policy => WorkspacePolicy(policy, AuthorizationPermissions.RunsExecute))
            .AddPolicy(AgentstrationPolicies.CanDeleteRuns, policy => WorkspacePolicy(policy, AuthorizationPermissions.RunsDelete));
        return services;
    }

    private static void WorkspacePolicy(AuthorizationPolicyBuilder policy, string permission)
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new WorkspacePermissionRequirement(permission));
    }

    private static bool IsInternalDelegation(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && authorization.AsSpan("Bearer ".Length)
                .StartsWith(InternalDelegationDefaults.TokenPrefix, StringComparison.Ordinal);
    }

    private static Task ApiStatusOrRedirect(RedirectContext<CookieAuthenticationOptions> context, int statusCode)
    {
        if (context.Request.Path.StartsWithSegments("/api")
            || context.Request.Path.StartsWithSegments("/hubs")
            || context.Request.Path.StartsWithSegments("/mcp"))
            context.Response.StatusCode = statusCode;
        else context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }
}
