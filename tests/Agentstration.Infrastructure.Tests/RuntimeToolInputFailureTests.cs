using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class RuntimeToolInputFailureTests
{
    [TestMethod]
    [DataRow("request", "$.request")]
    [DataRow("request.nested", "$")]
    [DataRow("request[0]", "$")]
    [DataRow("with\nnewline", "$")]
    public void RejectedPropertyProducesOnlyABoundedPath(string name, string expectedPath)
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var arguments = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [name] = "private value" });
        var rejection = Assert.ThrowsExactly<ToolInputValidationException>(() => ToolInputSchemaValidator.Validate(schema, arguments));

        var diagnostic = RuntimeToolInputFailure.Create(rejection.Code, "query-documents", rejection.Path);

        Assert.AreEqual("tool_argument_unknown", diagnostic.Code);
        Assert.AreEqual(expectedPath, diagnostic.Path);
        Assert.DoesNotContain("private value", JsonSerializer.Serialize(diagnostic));
    }

    [TestMethod]
    public void AssignmentDiagnosticDropsUncheckedDetailFields()
    {
        const string code = "tool_argument_unknown";
        var diagnostic = RuntimeToolInputFailure.Create(code, "query-documents", "$.documents[0].request")
            with
        { Path = "$." + new string('x', 500), Actual = "private value", FlowRunId = "unrelated-run" };

        var published = RuntimeToolInputFailure.FromAssignmentFailure(code, JsonSerializer.Serialize(diagnostic));

        Assert.IsNotNull(published);
        Assert.AreEqual("$", published.Path);
        Assert.AreEqual("invalid", published.Actual);
        Assert.IsNull(published.FlowRunId);
        Assert.AreEqual("query-documents", RuntimeToolInputFailure.GetToolName(published));
        Assert.IsNull(RuntimeToolInputFailure.FromAssignmentFailure("tool_argument_required", JsonSerializer.Serialize(diagnostic)));
    }
}
