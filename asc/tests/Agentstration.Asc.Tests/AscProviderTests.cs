using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class AscProviderTests
{
    [TestMethod]
    [TestCategory("Architecture")]
    public void StandaloneSdkDoesNotDependOnProvidersOrProductModules()
    {
        foreach (var assembly in new[] { typeof(AscContract).Assembly, typeof(AscClient).Assembly, typeof(AscMcpServer).Assembly, typeof(Agentstration.Asc.Xml.XmlInput).Assembly })
            Assert.IsFalse(assembly.GetReferencedAssemblies().Any(r => r.Name!.StartsWith("Agentstration.", StringComparison.Ordinal) && !r.Name.StartsWith("Agentstration.Asc.", StringComparison.Ordinal) || r.Name!.Contains("OpenDAL", StringComparison.Ordinal)));
    }
    [TestMethod]
    [TestCategory("Component")]
    public void CanonicalSchemasMatchEveryPublishedOperation()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Asc.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        foreach (var operation in new[] { "describe", "list", "stat", "read_text", "read_blob", "write_text", "write_blob", "close_read", "abort_write", "write_status" })
            foreach (var direction in new[] { "input", "output" })
            {
                using var snapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "docs/schemas", operation + "." + direction + ".json")));
                Assert.IsTrue(JsonElement.DeepEquals(snapshot.RootElement, direction == "input" ? AscSchemas.Input(operation) : AscSchemas.Output(operation)));
            }
    }
}
