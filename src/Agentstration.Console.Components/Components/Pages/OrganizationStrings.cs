using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components.Pages;

public sealed class OrganizationStrings
{
    internal static string RoleCaption(IStringLocalizer<OrganizationStrings> localizer, string role)
    {
        var caption = localizer[$"BuiltInRole.{role}"];
        return caption.ResourceNotFound ? role : caption.Value;
    }
}
