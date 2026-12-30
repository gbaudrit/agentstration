namespace Agentstration.Web.Components;

public sealed record SystemExplorerPaneSizes(int Library = 272, int Inspector = 352, int Bottom = 288)
{
    public string Style => $"--explorer-library-width:{Library}px;--explorer-inspector-width:{Inspector}px;--explorer-bottom-height:{Bottom}px";
    public SystemExplorerPaneSizes Resize(string pane, int value) => pane switch
    {
        "library" => this with { Library = Math.Clamp(value, 200, 520) },
        "inspector" => this with { Inspector = Math.Clamp(value, 280, 640) },
        "bottom" => this with { Bottom = Math.Clamp(value, 120, 600) },
        _ => this
    };
}
