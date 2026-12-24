using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components;

/// <summary>Retained presentation state shared by the resource and feature access editors.</summary>
public sealed class ResourceAccessDraftSession
{
    public EventCallback Changed { get; set; }
    public bool HasRelated { get; set; }
    public ResourceAccessPolicy? ParentPolicy { get; private set; }
    public string? ParentETag { get; private set; }
    public bool ParentDirty { get; private set; }
    public bool RelatedDirty { get; private set; }
    public bool Busy { get; private set; }
    public bool IsDirty => ParentDirty || RelatedDirty;
    public bool CanSave => !Busy && parentReady && (!HasRelated || relatedReady);
    public Func<Task<bool>>? PrepareParent { get; set; }
    public Func<Task<bool>>? SaveParent { get; set; }
    public Func<Task>? ReloadParent { get; set; }
    public Func<Task>? DiscardParent { get; set; }
    public Func<Task>? ReviewParent { get; set; }
    public Func<Task>? PreviewRelated { get; set; }
    public Func<Task<bool>>? SaveRelated { get; set; }
    public Func<Task>? DiscardRelated { get; set; }
    private bool parentReady, relatedReady;
    private string? parentFingerprint;

    public async Task SetParentAsync(ResourceAccessPolicy? policy, string? etag, bool dirty, bool ready)
    {
        var fingerprint = JsonSerializer.Serialize(new { policy, etag, dirty, ready });
        if (parentFingerprint == fingerprint) return;
        parentFingerprint = fingerprint; ParentPolicy = policy; ParentETag = etag; ParentDirty = dirty; parentReady = ready;
        if (!Busy && PreviewRelated is not null)
        {
            relatedReady = false; await Changed.InvokeAsync(); await PreviewRelated();
        }
        await Changed.InvokeAsync();
    }

    public async Task SetRelatedAsync(bool dirty, bool ready)
    {
        if (RelatedDirty == dirty && relatedReady == ready) return;
        RelatedDirty = dirty; relatedReady = ready; await Changed.InvokeAsync();
    }

    public async Task SaveAsync()
    {
        if (!CanSave || !IsDirty) return;
        Busy = true; await Changed.InvokeAsync();
        try
        {
            if (PrepareParent is not null && !await PrepareParent()) return;
            if (HasRelated)
            {
                if (SaveRelated is not null && await SaveRelated() && ReloadParent is not null) await ReloadParent();
            }
            else if (SaveParent is not null) await SaveParent();
        }
        finally { Busy = false; relatedReady = false; if (PreviewRelated is not null) await PreviewRelated(); await Changed.InvokeAsync(); }
    }

    public async Task DiscardAsync()
    {
        if (Busy) return;
        Busy = true; await Changed.InvokeAsync();
        try
        {
            if (DiscardParent is not null) await DiscardParent();
            if (DiscardRelated is not null) await DiscardRelated();
        }
        finally { Busy = false; relatedReady = false; if (PreviewRelated is not null) await PreviewRelated(); await Changed.InvokeAsync(); }
    }
}
