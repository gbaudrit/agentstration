using Agentstration.Web.Components.Pages;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components.Bootstrap;

internal static class BootstrapContentPresentation
{
    internal static string FormatSize(int bytes, IStringLocalizer<BootstrapProfilesStrings> strings)
    {
        if (bytes == 1) return strings["Size.Byte"].Value;
        string[] units = ["Size.Bytes", "Size.KiB", "Size.MiB", "Size.GiB"];
        var value = (decimal)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return strings[units[unit], value].Value;
    }
}
