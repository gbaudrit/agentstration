namespace Agentstration.Identity.Contracts;

public static class WorkspaceCreationValidation
{
    public static string NormalizeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim().ToLowerInvariant();
        if (name.Length is < 2 or > 64 || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '-')))
            throw new ArgumentException("Workspace names must contain 2-64 lowercase letters, digits, or hyphens.", nameof(name));
        if (OperationalTopologyIdentities.IsReservedWorkspaceName(name))
            throw new ArgumentException("The Workspace name is reserved for Agentstration operations.", nameof(name));
        return name;
    }

    public static string NormalizeDisplayName(string displayName)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        displayName = displayName.Trim();
        if (displayName.Length is < 2 or > 120)
            throw new ArgumentException("Workspace display names must contain 2-120 characters.", nameof(displayName));
        return displayName;
    }
}
