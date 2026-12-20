using System.Text.Json;

namespace Agentstration.Flows;

/// <summary>Content contracts used to initialize a transformation draft. Input data is passed directly.</summary>
public sealed record FlowTransformationTemplate(JsonElement InputSchema, JsonElement OutputSchema);
