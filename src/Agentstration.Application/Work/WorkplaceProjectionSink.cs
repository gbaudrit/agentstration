using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Application.Work;

public sealed class WorkplaceProjectionSink(
    IWorkplaceRepository repository,
    IEnumerable<IWorkplaceEventSink> eventSinks) : IWorkTaskEventSink
{
    private long sequence;

    public async Task PublishAsync(WorkItemSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!TryContext(snapshot, out var workspaceId, out var interactionId, out var taskId, out var autonomous)) return;
        var activityType = snapshot.History.LastOrDefault()?.Type switch
        {
            "WorkItemQueued" => WorkTaskActivityType.TaskCreated,
            "WorkItemStarted" => WorkTaskActivityType.TaskStarted,
            "WorkItemPaused" => WorkTaskActivityType.TaskPaused,
            "WorkItemResumed" => WorkTaskActivityType.TaskResumed,
            "WorkItemCancelled" => WorkTaskActivityType.TaskCancelled,
            "WorkItemInputRequested" or "WorkItemApprovalRequested" => WorkTaskActivityType.ActionRequired,
            "WorkItemCompleted" => WorkTaskActivityType.TaskCompleted,
            "WorkItemFailed" => WorkTaskActivityType.TaskFailed,
            _ => (WorkTaskActivityType?)null
        };
        if (activityType is not null)
        {
            var existing = await repository.ListActivitiesAsync(workspaceId, taskId, cancellationToken);
            var marker = $"{snapshot.Id}:{snapshot.Version}";
            if (!existing.Any(value => value.Metadata?.GetValueOrDefault("workVersion") == marker))
            {
                var activityTitle = snapshot.Metadata.ContainsKey("workplace.continuation") && activityType == WorkTaskActivityType.TaskCompleted ? "New version generated" : Title(activityType.Value);
                var activity = new WorkTaskActivity(WorkTaskActivityId.New(), workspaceId, taskId, activityType.Value, activityTitle, null, snapshot.UpdatedAt, Actor(activityType.Value), snapshot.Result?.Metadata.GetValueOrDefault("flowRunId"), new Dictionary<string, string> { ["workVersion"] = marker });
                await repository.AddActivityAsync(activity, cancellationToken);
                await EmitAsync(snapshot.OwnerPrincipalId, new TaskActivityAddedEvent(Id(), workspaceId.Value, Next(), snapshot.UpdatedAt, activity), cancellationToken);
            }
        }

        await EmitAsync(snapshot.OwnerPrincipalId, new TaskStatusChangedEvent(Id(), workspaceId.Value, Next(), snapshot.UpdatedAt, taskId.Value, WorkplaceService.ToTaskStatus(snapshot.Status), snapshot.Version), cancellationToken);
        if (snapshot.Status == WorkItemStatus.Running && !autonomous)
            await EmitAsync(snapshot.OwnerPrincipalId, new FlowRunStartedEvent(Id(), workspaceId.Value, Next(), snapshot.UpdatedAt, interactionId.Value, taskId.Value, snapshot.Metadata.GetValueOrDefault("workplace.parentFlowRunId")), cancellationToken);
        if (snapshot.Status == WorkItemStatus.Completed) await CompleteAsync(snapshot, workspaceId, interactionId, taskId, autonomous, cancellationToken);
        if (snapshot.Status == WorkItemStatus.Failed)
        {
            if (!autonomous)
            {
                await FailInteractionAsync(snapshot.OwnerPrincipalId, workspaceId, interactionId, taskId, snapshot.Error?.Message ?? "Agentstration could not complete the Task.", snapshot.UpdatedAt, cancellationToken);
                await NotifyAsync(snapshot.OwnerPrincipalId, workspaceId, WorkNotificationKind.TaskFailed, "Task failed", snapshot.Error?.Message ?? "Agentstration could not complete the Task.", taskId, snapshot.UpdatedAt, cancellationToken);
            }
        }
    }

    private async Task CompleteAsync(WorkItemSnapshot snapshot, WorkspaceId workspaceId, InteractionId interactionId, WorkTaskId taskId, bool autonomous, CancellationToken token)
    {
        var existingResults = await repository.ListResultsAsync(workspaceId, taskId, token);
        var content = snapshot.Result?.Contents.FirstOrDefault(); var structured = content?.Structured ?? JsonSerializer.SerializeToElement(content?.Text ?? string.Empty);
        var flowRunId = snapshot.Result?.Metadata.GetValueOrDefault("flowRunId");
        if (flowRunId is not null && existingResults.Any(value => value.FlowRunId == flowRunId)) return;
        var resultSequence = existingResults.Count + 1;
        var resultTitle = resultSequence switch { 1 => "Result", 2 => "Updated result", _ => $"Updated result {resultSequence}" };
        var result = new WorkTaskResult(WorkTaskResultId.New(), workspaceId, taskId, flowRunId, content?.Text is null ? WorkTaskResultKind.Structured : WorkTaskResultKind.Text, resultTitle, structured, snapshot.UpdatedAt, resultSequence);
        await repository.AddResultAsync(result, token); await EmitAsync(snapshot.OwnerPrincipalId, new TaskResultAddedEvent(Id(), workspaceId.Value, Next(), snapshot.UpdatedAt, result), token);
        foreach (var produced in snapshot.Result?.Artifacts ?? [])
        {
            var artifact = new WorkTaskArtifact(
                WorkTaskArtifactId.New(), workspaceId, taskId, flowRunId,
                produced.Name, produced.Content.MediaType ?? "application/octet-stream", produced.Size ?? 0,
                produced.Content.Uri, snapshot.UpdatedAt, resultSequence);
            await repository.AddArtifactAsync(artifact, token);
            await EmitAsync(snapshot.OwnerPrincipalId, new TaskArtifactAddedEvent(Id(), workspaceId.Value, Next(), snapshot.UpdatedAt, new(artifact.Id.Value, artifact.WorkTaskId.Value, artifact.FlowRunId, artifact.Name, artifact.ContentType, artifact.Length, artifact.CreatedAt, artifact.Sequence)), token);
        }
        if (flowRunId is not null && !autonomous) await EmitAsync(snapshot.OwnerPrincipalId, new FlowRunCompletedEvent(Id(), workspaceId.Value, Next(), snapshot.UpdatedAt, interactionId.Value, taskId.Value, flowRunId), token);
        if (autonomous) return;
        await CompleteInteractionAsync(snapshot.OwnerPrincipalId, workspaceId, interactionId, taskId, flowRunId, resultTitle, ConversationText(content, structured), snapshot.UpdatedAt, token);
        var artifactCount = snapshot.Result?.Artifacts.Count ?? 0;
        var notification = artifactCount switch
        {
            0 => $"{resultTitle} is ready.",
            1 => $"{resultTitle} and its deliverable are ready.",
            _ => $"{resultTitle} and {artifactCount} deliverables are ready."
        };
        await NotifyAsync(snapshot.OwnerPrincipalId, workspaceId, WorkNotificationKind.TaskCompleted, resultSequence == 1 ? "Task completed" : "New version ready", notification, taskId, snapshot.UpdatedAt, token);
    }

    private async Task CompleteInteractionAsync(Guid ownerPrincipalId, WorkspaceId workspaceId, InteractionId interactionId, WorkTaskId taskId, string? flowRunId, string resultTitle, string? conversationText, DateTimeOffset now, CancellationToken token)
    {
        var interaction = await repository.GetInteractionForProjectionAsync(workspaceId, interactionId, token);
        if (interaction is null || interaction.OwnerPrincipalId != ownerPrincipalId || interaction.Status == InteractionStatus.Closed) return;
        var messageText = string.IsNullOrWhiteSpace(conversationText)
            ? $"{resultTitle} is ready. You can ask for another version or continue with a follow-up."
            : conversationText;
        var message = new ConversationMessage(Guid.NewGuid(), workspaceId, interactionId, taskId, ConversationRole.Agentstration, messageText, now);
        await repository.AddMessageAsync(message, token);
        await EmitAsync(ownerPrincipalId, new MessageAddedEvent(Id(), workspaceId.Value, Next(), now, message), token);
        var updated = interaction with { Status = InteractionStatus.Idle, LastFlowRunId = flowRunId ?? interaction.LastFlowRunId, LastActivityAt = now, ImmediateResult = new ShowResultAction(resultTitle, conversationText), Messages = [.. interaction.Messages, message], Version = interaction.Version + 1 };
        try
        {
            await repository.SaveInteractionAsync(updated, interaction.Version, token);
            await EmitAsync(ownerPrincipalId, new InteractionUpdatedEvent(Id(), workspaceId.Value, Next(), now, interactionId.Value, InteractionStatus.Idle), token);
        }
        catch (WorkplaceConcurrencyException) { }
    }

    private async Task FailInteractionAsync(Guid ownerPrincipalId, WorkspaceId workspaceId, InteractionId interactionId, WorkTaskId taskId, string error, DateTimeOffset now, CancellationToken token)
    {
        var interaction = await repository.GetInteractionForProjectionAsync(workspaceId, interactionId, token);
        if (interaction is null || interaction.OwnerPrincipalId != ownerPrincipalId || interaction.Status == InteractionStatus.Closed) return;
        var message = new ConversationMessage(Guid.NewGuid(), workspaceId, interactionId, taskId, ConversationRole.Agentstration, $"I couldn’t complete that update. {error}", now);
        await repository.AddMessageAsync(message, token);
        await EmitAsync(ownerPrincipalId, new MessageAddedEvent(Id(), workspaceId.Value, Next(), now, message), token);
        var updated = interaction with { Status = InteractionStatus.Failed, LastActivityAt = now, ImmediateResult = new ShowErrorAction("Task failed", error), Messages = [.. interaction.Messages, message], Version = interaction.Version + 1 };
        try
        {
            await repository.SaveInteractionAsync(updated, interaction.Version, token);
            await EmitAsync(ownerPrincipalId, new InteractionUpdatedEvent(Id(), workspaceId.Value, Next(), now, interactionId.Value, InteractionStatus.Failed), token);
        }
        catch (WorkplaceConcurrencyException) { }
    }

    private async Task NotifyAsync(Guid ownerPrincipalId, WorkspaceId workspaceId, WorkNotificationKind kind, string title, string message, WorkTaskId taskId, DateTimeOffset now, CancellationToken token)
    {
        var notification = new WorkNotification { Id = WorkNotificationId.New(), WorkspaceId = workspaceId, Kind = kind, Title = title, Message = message, CreatedAt = now, WorkTaskId = taskId, ActionUrl = $"/tasks/{taskId}" };
        await repository.CreateNotificationAsync(notification, token); await EmitAsync(ownerPrincipalId, new NotificationCreatedEvent(Id(), workspaceId.Value, Next(), now, notification), token);
    }

    private async Task EmitAsync(Guid ownerPrincipalId, WorkplaceEventContract value, CancellationToken token) { foreach (var sink in eventSinks) await sink.PublishAsync(ownerPrincipalId, value, token); }
    private long Next() => Interlocked.Increment(ref sequence);
    private static string Id() => Guid.NewGuid().ToString("N");
    private static bool TryContext(WorkItemSnapshot snapshot, out WorkspaceId workspaceId, out InteractionId interactionId, out WorkTaskId taskId, out bool autonomous)
    {
        taskId = snapshot.Metadata.TryGetValue("workplace.taskId", out var taskValue) && Guid.TryParse(taskValue, out var taskGuid) ? new(taskGuid) : WorkTaskId.FromWorkItem(snapshot.Id);
        interactionId = snapshot.Metadata.TryGetValue("workplace.interactionId", out var interactionValue) && Guid.TryParse(interactionValue, out var interactionGuid) ? new(interactionGuid) : default;
        autonomous = snapshot.Metadata.GetValueOrDefault("origin") == "trigger";
        if (autonomous) { workspaceId = snapshot.WorkspaceId; return true; }
        if (snapshot.Metadata.TryGetValue("workplace.workspaceId", out var value) && Guid.TryParse(value, out var workspaceGuid) && workspaceGuid == snapshot.WorkspaceId.Value && interactionId != default) { workspaceId = snapshot.WorkspaceId; return true; }
        workspaceId = default; return false;
    }
    private static WorkActorKind Actor(WorkTaskActivityType type) => type is WorkTaskActivityType.TaskPaused or WorkTaskActivityType.TaskResumed or WorkTaskActivityType.TaskCancelled ? WorkActorKind.User : WorkActorKind.Agentstration;
    private static string Title(WorkTaskActivityType type) => type switch { WorkTaskActivityType.TaskCreated => "Task created", WorkTaskActivityType.TaskStarted => "Work started", WorkTaskActivityType.TaskPaused => "Task paused", WorkTaskActivityType.TaskResumed => "Task resumed", WorkTaskActivityType.TaskCancelled => "Task cancelled", WorkTaskActivityType.ActionRequired => "Action required", WorkTaskActivityType.TaskCompleted => "Task completed", WorkTaskActivityType.TaskFailed => "Task failed", _ => type.ToString() };
    private static string? ConversationText(WorkResultContent? content, JsonElement structured)
    {
        if (!string.IsNullOrWhiteSpace(content?.Text)) return content.Text;
        if (structured.ValueKind == JsonValueKind.String) return structured.GetString();
        if (structured.ValueKind == JsonValueKind.Object
            && structured.TryGetProperty("finalOutput", out var finalOutput)
            && finalOutput.ValueKind == JsonValueKind.String)
            return finalOutput.GetString();
        return null;
    }
}
