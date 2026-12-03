using System.Xml.Linq;
namespace Agentstration.ArchitectureTests;

[TestClass]
public sealed class NativeFunctionBoundaryTests
{
    [TestMethod]
    public void FunctionAndFlowCoreHaveNoBuiltinIdentifiersOrImplementationDependencies()
    {
        var root = Root();
        var modules = new[] { "Agentstration.Functions", "Agentstration.Functions.Contracts", "Agentstration.Functions.Abstractions", "Agentstration.Flows", "Agentstration.Flows.Application" };
        var identities = new[] { "json.select", "json.project", "json.explode", "artifact.explode", "xml.to_json", "collection.filter", "collection.distinct" };
        foreach (var module in modules)
        {
            var directory = Path.Combine(root, "src", module);
            var references = XDocument.Load(Path.Combine(directory, module + ".csproj")).Descendants("ProjectReference").Select(value => value.Attribute("Include")!.Value).ToArray();
            Assert.IsFalse(references.Any(value => value.Contains("Functions.Builtins", StringComparison.Ordinal) || value.Contains("Infrastructure", StringComparison.Ordinal)), module);
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories).Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin")))
            {
                var source = File.ReadAllText(file);
                foreach (var identity in identities) Assert.IsFalse(source.Contains("\"" + identity + "\"", StringComparison.Ordinal), file + ": " + identity);
            }
        }
        var builtins = XDocument.Load(Path.Combine(root, "src", "Agentstration.Functions.Builtins", "Agentstration.Functions.Builtins.csproj"));
        Assert.IsFalse(builtins.Descendants("ProjectReference").Any(value => value.Attribute("Include")!.Value.Contains("Infrastructure", StringComparison.Ordinal)));
    }
    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Agentstration.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
