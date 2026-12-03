using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.Models;

public sealed class ModelProfileResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => ModelResourceKinds.ModelProfile;
    public ResourceGraphDescription Describe(JsonElement nativeDefinition) => new([
        ResourceGraphNativeReference.Requirement("provider", "Provider supplying the model selected by this profile.", "ModelProvider", "definition.provider",
            ResourceGraphNativeReference.Field(nativeDefinition, "provider"))]);
    public JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target) => requirement == "provider"
        ? ResourceGraphNativeReference.Write(nativeDefinition, target, "provider") : throw new ArgumentException("unknown_model_requirement", nameof(requirement));
}

public sealed class ModelProviderResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => ModelResourceKinds.ModelProvider;
    public ResourceGraphDescription Describe(JsonElement nativeDefinition) => new([
        ResourceGraphNativeReference.Requirement("extension", "Extension registration providing this model provider.", "ExtensionRegistration", "definition.extension",
            ResourceGraphNativeReference.Field(nativeDefinition, "extension"))]);
    public JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target) => requirement == "extension"
        ? ResourceGraphNativeReference.Write(nativeDefinition, target, "extension") : throw new ArgumentException("unknown_provider_requirement", nameof(requirement));
}
