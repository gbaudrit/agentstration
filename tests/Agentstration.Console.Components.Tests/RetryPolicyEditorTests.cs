using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Console.Components.Tests;

[TestClass]
public sealed class RetryPolicyEditorTests
{
    [TestMethod]
    public void ShowsCalculatedDelaysAndReturnsToInheritance()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var policy = new RetryPolicy
        {
            MaximumRetries = 3,
            InitialDelay = TimeSpan.FromSeconds(2),
            Progression = RetryDelayProgression.Exponential,
            MaximumDelay = TimeSpan.FromSeconds(7)
        };
        RetryPolicy? selected = policy;
        var editor = context.Render<RetryPolicyEditor>(parameters => parameters
            .Add(value => value.Title, "Technical retry")
            .Add(value => value.Value, policy)
            .Add(value => value.ValueChanged, (RetryPolicy? value) => selected = value));

        StringAssert.Contains(editor.Find("output").TextContent, "2 s, 4 s, 7 s");
        editor.FindAll("input")[0].Change("5");
        Assert.AreEqual(5, selected!.MaximumRetries);
        editor.FindAll("input")[1].Change("1.5");
        Assert.AreEqual(TimeSpan.FromSeconds(1.5), selected!.InitialDelay);
        editor.FindAll("input")[2].Change("");
        Assert.IsNull(selected!.MaximumDelay);
        editor.FindAll("select")[1].Change("Fixed");
        Assert.AreEqual(RetryDelayProgression.Fixed, selected!.Progression);
        Assert.IsNull(selected.MaximumDelay);
        editor.FindAll("select")[0].Change("inherit");
        Assert.IsNull(selected);
    }
}
