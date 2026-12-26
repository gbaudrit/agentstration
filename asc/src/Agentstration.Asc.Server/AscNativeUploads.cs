using System.Text.Json;
using Agentstration.Asc.Abstractions;

namespace Agentstration.Asc.Server;

/// <summary>Private bounded upload sessions. No content object is created or exposed to readers.</summary>
public sealed class AscNativeUploads : IAsyncDisposable
{
    internal AscTransfers Transfers { get; }
    internal int MaximumChunkBytes { get; }

    public AscNativeUploads(TimeProvider clock, int maximumChunkBytes = AscContract.MaxContentBytes, AscSessionLimits? limits = null)
    {
        AscValidation.Require(maximumChunkBytes is > 0 and <= AscContract.MaxContentBytes, "invalid_policy", "Invalid upload chunk limit.");
        Transfers = new(clock, new(clock), limits ?? new());
        MaximumChunkBytes = maximumChunkBytes;
    }

    internal AscAccessContext Authority(AscDocumentContext context, AscNativeIngest input)
    {
        var scope = AscValidation.Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            context.Selection,
            context.AuthorizationRevision,
            context.Policy,
            Header = input with { SessionRef = null }
        }, AscContract.JsonOptions));
        return new(context.Store, context.Subject, scope, new(false, false, false, true, "", 1, MaximumChunkBytes, 1));
    }

    public ValueTask DisposeAsync() => Transfers.DisposeAsync();
}

internal sealed partial class AscTransfers
{
    internal ValueTask<AscSessionResult> AbortInputAsync(AscAccessContext context, AscNativeAbort request, CancellationToken ct) =>
        ControlAsync(context, "abort_write", new(request.RequestId, request.SessionRef), ct);

    internal ValueTask<object> StageAsync(AscAccessContext context, AscNativeChunk chunk, CancellationToken ct)
    {
        var header = chunk.Input;
        var start = chunk.SessionRef is null;
        var upload = new AscWriteBlobRequest(chunk.RequestId, chunk.Sequence, chunk.Final, chunk.ContentBase64, chunk.SessionRef,
            start ? new(header.PublicationId, ExpectedLength: header.Length, ExpectedSha256: header.Sha256) : null,
            start ? header.NotAfter : null);
        return TransferAsync(null, context, "write_blob", JsonSerializer.SerializeToElement(upload, AscContract.JsonOptions),
            null, chunk.Offset, ct);
    }

    internal async ValueTask<ReadOnlyMemory<byte>> ReadInputAsync(AscAccessContext context, string token, CancellationToken ct)
    {
        Session session = null!;
        lock (gate)
            AscValidation.Require(token.Length <= 4096 && sessions.TryGetValue(token, out session!) && session.Scope == Scope(context),
                "invalid_reference", "Unknown input session or changed authorization.");
        await session.Gate.WaitAsync(ct);
        try
        {
            AscValidation.Require(clock.GetUtcNow() < session.Expires, "request_expired", "The input session has expired.");
            AscValidation.Require(session.State == "finalized" && session.Staging is not null,
                "sequence_conflict", "Only a completed upload can be ingested.");
            return session.Staging;
        }
        finally { session.Gate.Release(); }
    }
}
