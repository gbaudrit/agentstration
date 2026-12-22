# Reusable notification delivery

This sample keeps delivery as an ordinary Flow rather than an engine-specific notification step or a `NotificationChannel` resource.

- `flows/notification-delivery.yaml` maps the functional delivery contract to the atomic internal MCP Tool `work.notification.create`; Agentstration generates each notification identity.
- `flows/news-alert-parent.yaml` calls that delivery Flow through the generic Flow card.
- `tooldefinitions/notification-send.yaml` optionally publishes the delivery Flow as `notification.send` for Agents and external MCP clients.

To try the atomic Tool in the Console, open **Tools → Create in-product notification → Execution**. Set a title and message, select **Real execution**, and leave `dryRun` off. Open the **Notifications** menu in the same Instance or Workspace context to see the saved message. Simulation returns a preview without writing a notification.

The Console reads the 50 latest notifications and the total unread count in the selected context through `GET /api/work/notifications`. **Mark all as read** applies to all notifications in that context through `POST /api/work/notifications/read-all`, including those outside the latest 50.

List the Tools in the Console once before importing the Flow so the workspace-scoped internal Tool projection is available to the designer and validator. The local implementation needs no external service or credential.

To move delivery to Slack, Teams, email, or another MCP provider, create a new `notification-delivery` draft version, replace the Tool card with that provider's ordinary Tool, explicitly map the stable input to its schema, publish, and activate the version. The parent Flow and `notification.send` ToolDefinition keep their active Flow reference and do not change. Ordinary Condition, Transform, Tool, and Failure cards can implement fan-out and fallback.

This is explicit delivery requested by a Workflow. Event-driven rules that observe run outcomes and decide whether to notify belong to #251; they can invoke the same delivery Flow.

For a notification with expandable details, add optional `category`, `severity`, and `details` to the atomic Tool call:

```json
{
  "title": "Low disk space",
  "message": "5% of disk space remains.",
  "category": "storage",
  "severity": "warning",
  "details": {
    "description": "The backup completed. The next backup may run out of space.",
    "infos": [
      { "key": "Volume", "value": "/data" },
      { "key": "Free space", "value": "12 GB of 240 GB" }
    ]
  }
}
```

Categories such as `storage` are case-insensitive identifiers. Severity accepts `info`, `success`, `warning`, or `error` regardless of case and defaults to `info`. Supply a plain-text description, ordered information rows, or both. The Console displays the short message before expansion. When passing these fields through a reusable delivery Flow, declare them in its input contract and map them into the atomic Tool step.

The category filter selects the 50 newest matching notifications in the active context. The unread count and **Mark all as read** always apply to the entire context. The sender and initiator come from authenticated execution context. For nested delivery Flows, the sender is the business Flow that started the chain, and the initiator is the principal or scheduled trigger. The Console links to the source Flow Run and step when the viewer has access to that run.

Use the chevron to expand details in the notification drawer. Select a notification title to read the full text in a dialog. Use the previous and next buttons or the Left and Right arrow keys to move through the active category. Use **Copy notification** to copy the full text, facts, provenance, and available links. Opening the details marks that notification as read for users with run execution permission through `POST /api/work/notifications/{notificationId}/read`. Supply an optional local `actionUrl` to show a direct link in the drawer and in the reader. Query parameters and fragments are preserved.
