using System.Linq.Expressions;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components;
using Agentstration.Web.Tests;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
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

    [TestMethod]
    [DataRow("initial", "-1", "2", "en-US", "Enter a nonnegative delay")]
    [DataRow("maximum", "1000000000000", "9", "fr-FR", "Saisissez un délai")]
    public async Task OutOfRangeDelayKeepsDraftAndPreventsFormSubmission(
        string field, string invalid, string corrected, string culture, string message)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var policy = new RetryPolicy
        {
            MaximumRetries = 4,
            InitialDelay = TimeSpan.FromSeconds(2),
            Progression = RetryDelayProgression.Linear,
            MaximumDelay = TimeSpan.FromSeconds(7)
        };
        var draft = new PolicyDraft { Policy = policy };
        var editContext = new EditContext(draft);
        var sections = new Dictionary<string, ResourceSectionPresentation>
        {
            ["definition/configuration"] = new() { Fields = [nameof(draft.Policy)] }
        };
        RetryPolicy? selected = policy;
        var submissions = 0;
        var invalidInput = false;
        var form = context.Render<ResourceDefinitionForm>(parameters => parameters
            .Add(value => value.Id, "retry-form")
            .Add(value => value.EditContext, editContext)
            .Add(value => value.InvalidInputChanged, (bool invalid) => invalidInput = invalid)
            .Add(value => value.OnValidSubmit, (EditContext _) => submissions++)
            .AddChildContent<RetryPolicyEditor>(editor => editor
                .Add(value => value.Title, "Technical retry")
                .Add(value => value.Value, policy)
                .Add(value => value.ValueChanged, (RetryPolicy? value) => selected = value)
                .Add(value => value.ValueExpression, (Expression<Func<RetryPolicy?>>)(() => draft.Policy))));
        var inputSelector = $"input[id$='-{field}']";

        form.Find(inputSelector).Change(invalid);
        var input = form.Find(inputSelector);
        Assert.IsTrue(invalidInput);
        Assert.AreEqual(invalid, input.GetAttribute("value"));
        Assert.AreEqual("true", input.GetAttribute("aria-invalid"));
        StringAssert.Contains(form.Find($"#{input.GetAttribute("aria-describedby")}").TextContent, message);
        await form.Find("form").SubmitAsync();

        Assert.AreEqual(0, submissions);
        Assert.AreEqual("definition/configuration", ResourceDefinitionForm.FirstInvalidSection(editContext, sections));
        Assert.AreEqual(policy, selected);

        form.Find(inputSelector).Change(corrected);
        Assert.IsFalse(invalidInput);
        Assert.IsFalse(form.Find(inputSelector).HasAttribute("aria-invalid"));
        await form.Find("form").SubmitAsync();

        Assert.AreEqual(1, submissions);
        Assert.IsNull(ResourceDefinitionForm.FirstInvalidSection(editContext, sections));
        Assert.AreEqual(4, selected!.MaximumRetries);
        Assert.AreEqual(TimeSpan.FromSeconds(2), selected.InitialDelay);
        Assert.AreEqual(field == "maximum" ? TimeSpan.FromSeconds(9) : TimeSpan.FromSeconds(7), selected.MaximumDelay);
    }

    private sealed class PolicyDraft
    {
        public RetryPolicy? Policy { get; set; }
    }
}
