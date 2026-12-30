using System.ComponentModel.DataAnnotations;
using Agentstration.Flows.Contracts;

namespace Agentstration.Web.Console;

/// <summary>Flow identity and descriptive metadata. The Designer edits the draft graph.</summary>
public sealed class FlowDefinitionEditorModel : FlowMetadataEditorModel
{
    public string Name { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;
    [Required] public string DisplayName { get; set; } = string.Empty;
    public string? Description { get; set; }

    // The draft command checks the submitted, trimmed name.
    public bool HasValidDisplayName => !string.IsNullOrWhiteSpace(DisplayName) && DisplayName.Trim().Length <= 200;

    public static FlowDefinitionEditorModel From(FlowResponse saved, FlowDraftResponse? draft = null)
    {
        var model = new FlowDefinitionEditorModel
        {
            Name = saved.Id,
            Namespace = saved.Namespace.Value,
            DisplayName = draft?.Value.DisplayName ?? saved.DisplayName ?? saved.Name,
            Description = draft is null ? saved.Description : draft.Value.Description
        };
        model.LoadMetadata(draft?.Metadata ?? saved.Metadata, draft?.MetadataETag ?? saved.MetadataETag);
        return model;
    }
}
