using Agentstration.Resources;

namespace Agentstration.Web.FlowDesigner.Components;

public sealed record FlowNodeInteractionContext(Func<string, Task> OpenSettingsAsync,
    Func<string, string, Task>? InspectPortAsync = null,
    Func<string, string, string>? DescribePort = null,
    Func<string, string?>? DescribeResource = null)
{
    public Func<string, Task>? OpenCollection { get; init; }
    public Func<ResourceReference, string>? DescribeCollectionResource { get; init; }
}
