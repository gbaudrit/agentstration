using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.Asc.Abstractions;

public static class AscStoreWriteModes
{
    public const string Append = "append";
    public const string Replace = "replace";
    public const string Upsert = "upsert";
    public const string Create = "create";
    public const string Update = "update";
    public const string Delete = "delete";
    public static IReadOnlyList<string> All { get; } = [Append, Replace, Upsert, Create, Update, Delete];
}

public sealed record AscStoreWrite(string RequestId, DateTimeOffset NotAfter, string Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ExpectedHead, IReadOnlyList<JsonElement> Records, string? RecordId = null, string? ExpectedRevision = null);

public sealed record AscStoreWriteReceipt(AscStoreTarget Target, string Mode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PreviousHead,
    AscDocumentPublication Publication, string Producer, IReadOnlyList<string> AffectedRecords);

public interface IAscStoreWriter
{
    IReadOnlyList<string> WriteModes { get; }
    ValueTask<AscStoreWriteReceipt> WriteAsync(AscDocumentContext context, AscStoreWrite request, CancellationToken ct);
}
