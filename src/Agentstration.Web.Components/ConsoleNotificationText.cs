using System.Globalization;
using Agentstration.Web.Components.Localization;
using Agentstration.Web.Components.Models;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Components;

internal static class ConsoleNotificationText
{
    internal static string Category(IStringLocalizer<MainLayoutStrings> localizer, string category)
    {
        var label = localizer[$"NotificationCategory.{category}"];
        return label.ResourceNotFound ? category : label.Value;
    }

    internal static string? Actor(IStringLocalizer<MainLayoutStrings> localizer, NotificationActor? actor) =>
        actor?.DisplayName ?? (actor?.Kind == "trigger" ? localizer["NotificationScheduledTrigger"].Value : null);

    internal static string Timestamp(IStringLocalizer<MainLayoutStrings> localizer, DateTimeOffset timestamp, TimeProvider clock)
    {
        var local = TimeZoneInfo.ConvertTime(timestamp, clock.LocalTimeZone);
        var today = clock.GetLocalNow().Date;
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today)
            return localizer["NotificationTodayAt", time];
        if (local.Date == today.AddDays(-1))
            return localizer["NotificationYesterdayAt", time];
        return localizer["NotificationDateAt", local.ToString("d", CultureInfo.CurrentCulture), time];
    }
}
