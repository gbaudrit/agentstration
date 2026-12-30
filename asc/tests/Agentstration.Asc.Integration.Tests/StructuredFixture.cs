using System.Text.Json;
using Agentstration.Asc.Abstractions;

namespace Agentstration.Asc.Tests;

internal static class StructuredFixture
{
    private static readonly JsonElement Data = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StructuredFixture.json")));

    public static string Pair => JsonSerializer.Serialize(Data.GetProperty("pair"));
    public static string Empty => JsonSerializer.Serialize(Data.GetProperty("empty"));
    public static AscIngestionReceipt PairReceipt() => Data.GetProperty("receipt").Deserialize<AscIngestionReceipt>(AscContract.JsonOptions)!;
    public static AscQueryProfileReference ReadProfile => Data.GetProperty("readProfile").Deserialize<AscQueryProfileReference>(AscContract.JsonOptions)!;
}
