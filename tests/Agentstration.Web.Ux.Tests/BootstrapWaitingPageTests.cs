using Agentstration.Infrastructure;
using Agentstration.Web.Hosting;
using Agentstration.Web.Pages;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Tests;

[TestClass]
[TestCategory("ServerUx")]
[TestCategory("Component")]
public sealed class BootstrapStartupAdmissionTests
{
    [TestMethod]
    [DataRow("//example.com", "")]
    [DataRow("/\\example.com", "")]
    [DataRow("/console", "/console")]
    [DataRow("", "")]
    public async Task WaitingPageUsesOnlyLocalUrlsIncludingWithAPathBase(string pathBase, string expectedBase)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = HttpMethods.Get;
        context.Request.PathBase = pathBase;
        context.Request.Path = "/startup";
        context.Request.QueryString = new QueryString("?ReturnUrl=https%3A%2F%2Fexample.com");
        using var body = new MemoryStream();
        context.Response.Body = body;
        var startup = new BootstrapStartupState();
        startup.Begin();
        var middleware = new BootstrapStartupPageMiddleware(_ => throw new AssertFailedException("Unexpected continuation."));
        var strings = provider.GetRequiredService<IStringLocalizer<AuthStrings>>();

        await middleware.InvokeAsync(context, startup, strings);
        body.Position = 0;
        using var reader = new StreamReader(body);
        var html = await reader.ReadToEndAsync();
        StringAssert.Contains(html, $"const readyUrl = \"{expectedBase}/startup/ready\";");
        StringAssert.Contains(html, $"const loginUrl = \"{expectedBase}/login?ReturnUrl=%2F\";");

        startup.EnableAdministration();
        await middleware.InvokeAsync(context, startup, strings);
        Assert.AreEqual(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.AreEqual($"{expectedBase}/login?ReturnUrl=%2F", context.Response.Headers.Location.ToString());
    }
}
