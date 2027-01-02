using Agentstration.Web.Components.Bootstrap;

namespace Agentstration.Web.Components.Pages;

/// <summary>Retains the exact read-only selection in the current Console circuit.</summary>
public sealed class BootstrapAepSelectionHandoff
{
    private Entry? current;

    public string Stage(BootstrapResourceSelectionPreview selection, string returnHref)
    {
        var id = Guid.NewGuid();
        var destination = returnHref == "extensions" || returnHref.StartsWith("extensions/", StringComparison.Ordinal)
            || returnHref.StartsWith("extensions?", StringComparison.Ordinal) ? $"/{returnHref}" : "/extensions";
        current = new(id, selection, destination);
        return $"/settings/bootstrap?stage=preview&aepSelection={id:D}";
    }

    internal Entry? Find(Guid id) => current?.Id == id ? current : null;

    internal void Forget(Guid id)
    {
        if (current?.Id == id) current = null;
    }

    internal sealed record Entry(Guid Id, BootstrapResourceSelectionPreview Selection, string ReturnHref);
}
