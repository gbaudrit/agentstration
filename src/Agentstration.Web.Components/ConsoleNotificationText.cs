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

    internal static string? DistinctInitiator(IStringLocalizer<MainLayoutStrings> localizer, NotificationItem item)
    {
        if (item.Sender is { } sender && item.InitiatedBy is { } initiator && sender.Kind == initiator.Kind
            && (sender.Reference is null && initiator.Reference is null
                ? sender.DisplayName == initiator.DisplayName
                : sender.Reference is not null && sender.Reference == initiator.Reference)
            && Actor(localizer, sender) is not null)
            return null;

        return Actor(localizer, item.InitiatedBy);
    }

    internal static string ClipboardText(IStringLocalizer<MainLayoutStrings> localizer,
        NotificationItem item, TimeProvider clock, Func<string, Uri> absoluteUrl)
    {
        var date = TimeZoneInfo.ConvertTime(item.Timestamp, clock.LocalTimeZone);
        var lines = new List<string>
        {
            item.Title,
            localizer[$"NotificationTone.{item.Status}"],
            date.ToString("g", CultureInfo.CurrentCulture)
        };
        if (item.Category is { } category)
            lines.Add($"{localizer["NotificationCategory"]} — {Category(localizer, category)}");
        if (Actor(localizer, item.Sender) is { } sender)
            lines.Add(localizer["NotificationSender", sender]);
        if (DistinctInitiator(localizer, item) is { } initiator)
            lines.Add(localizer["NotificationInitiator", initiator]);

        lines.Add(string.Empty);
        lines.Add(item.Message);
        if (item.Infos.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(item.Infos.Select(info => $"{info.Key} — {info.Value}"));
        }
        if (item.Description is { } description)
        {
            lines.Add(string.Empty);
            lines.Add(description);
        }
        if (item.ExecutionUrl is { } execution)
            lines.Add($"{localizer["NotificationViewRun"]} — {absoluteUrl(execution)}");
        if (item.ActionUrl is { } action)
            lines.Add($"{localizer["NotificationOpenLink"]} — {absoluteUrl(action)}");

        return string.Join(Environment.NewLine, lines);
    }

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
