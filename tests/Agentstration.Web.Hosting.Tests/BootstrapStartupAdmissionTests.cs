using System.Security.Claims;
using Agentstration.Aep.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Web.Hosting;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class BootstrapStartupAdmissionTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void WorkerRequestPathWithoutARegisteredEndpointCannotGrantStartupAdmission()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/api/awp/v1/workers/register";
        Assert.IsFalse(BootstrapAdministrationAccess.IsWorkerCommunicationEndpoint(context.GetEndpoint()));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(AgentstrationPolicies.AwpWorker, false, true)]
    [DataRow(AgentstrationPolicies.AwpWorker, true, false)]
    [DataRow(AgentstrationPolicies.PlatformAdmin, false, false)]
    [DataRow(AgentstrationPolicies.Authenticated, false, false)]
    public void WorkerStartupAdmissionRequiresTheWorkerPolicyWithoutAnonymousOverride(string policy, bool anonymous, bool expected)
    {
        List<object> metadata = [new AuthorizeAttribute { Policy = policy }];
        if (anonymous) metadata.Add(new AllowAnonymousAttribute());
        var endpoint = new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "Fixture");
        Assert.AreEqual(expected, BootstrapAdministrationAccess.IsWorkerCommunicationEndpoint(endpoint));
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("/api/awp/enrollment/announce", "POST", true)]
    [DataRow("/api/awp/enrollment/claim", "POST", true)]
    [DataRow(AepProtocol.SecretAccessPath, "POST", true)]
    [DataRow("/api/awp/enrollment/announce", "GET", false)]
    [DataRow("/api/awp/enrollment/claim", "GET", false)]
    [DataRow(AepProtocol.SecretAccessPath, "GET", false)]
    [DataRow("/api/awp/v1/unknown", "POST", false)]
    [DataRow("/api/work-items", "POST", false)]
    public void AnonymousStartupProtocolExceptionsRequireTheDeclaredRouteAndMethod(string pattern, string method, bool expected)
    {
        var endpoint = new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0,
            new EndpointMetadataCollection(new HttpMethodMetadata([method]), new AllowAnonymousAttribute()), "Fixture");
        Assert.AreEqual(expected, BootstrapAdministrationAccess.IsWorkerCommunicationEndpoint(endpoint));
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("/_blazor/negotiate")]
    [DataRow("/api/auth/protected")]
    [DataRow("/api/internal/bff/trust")]
    [DataRow("/health/private")]
    [DataRow("/css/private")]
    public async Task ProtectedEndpointsCannotSkipAdmissionByUsingAnInfrastructurePrefix(string path)
    {
        var context = AuthenticatedContext(path);
        var admission = new Admission(false);
        var invoked = false;
        await new BootstrapStartupAdmissionMiddleware(_ => { invoked = true; return Task.CompletedTask; })
            .InvokeAsync(context, PendingStartup(), admission);

        Assert.AreEqual(1, admission.Calls);
        Assert.AreEqual(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.IsFalse(invoked);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("/_blazor/negotiate")]
    [DataRow("/api/extensionregistrations")]
    public async Task AdmittedAdministratorCanReachProtectedEndpoints(string path)
    {
        var context = AuthenticatedContext(path);
        var admission = new Admission(true);
        var invoked = false;
        await new BootstrapStartupAdmissionMiddleware(_ => { invoked = true; return Task.CompletedTask; })
            .InvokeAsync(context, PendingStartup(), admission);

        Assert.AreEqual(1, admission.Calls);
        Assert.IsTrue(invoked);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow("/login", true)]
    [DataRow("/auth.css", true)]
    [DataRow("/health/live", true)]
    [DataRow("/logout", false)]
    [DataRow("/api/auth/logout", false)]
    [DataRow("/startup/progress", false)]
    public async Task DeniedSessionRetainsOnlyPublicEndpointsSessionExitAndTheDeniedProgressPage(string path, bool anonymousEndpoint)
    {
        var context = AuthenticatedContext(path);
        if (anonymousEndpoint)
            context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AllowAnonymousAttribute()), path));
        var admission = new Admission(false);
        var invoked = false;
        await new BootstrapStartupAdmissionMiddleware(_ => { invoked = true; return Task.CompletedTask; })
            .InvokeAsync(context, PendingStartup(), admission);

        Assert.AreEqual(1, admission.Calls);
        Assert.IsTrue(invoked);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task VerifiedBffWorkloadIsNotTreatedAsAnInteractiveSession()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/internal/bff/trust";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([], AgentstrationAuthenticationDefaults.BffWorkloadScheme));
        var admission = new Admission(false);
        var invoked = false;
        await new BootstrapStartupAdmissionMiddleware(_ => { invoked = true; return Task.CompletedTask; })
            .InvokeAsync(context, PendingStartup(), admission);

        Assert.AreEqual(0, admission.Calls);
        Assert.IsTrue(invoked);
    }

    private static DefaultHttpContext AuthenticatedContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.User = new ClaimsPrincipal(new ClaimsIdentity([], "cookie"));
        context.Features.Set(new ResolvedPrincipalFeature(Guid.NewGuid(), "Fixture"));
        return context;
    }

    private static BootstrapStartupState PendingStartup()
    {
        var startup = new BootstrapStartupState();
        startup.Begin();
        startup.EnableAdministration();
        return startup;
    }

    private sealed class Admission(bool allowed) : IAuthenticationAdmissionPolicy
    {
        public int Calls { get; private set; }
        public Task<bool> CanSignInAsync(Guid principalId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(allowed);
        }
    }
}
