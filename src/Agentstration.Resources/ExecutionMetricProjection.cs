using System.Globalization;
using System.Text.Json;

namespace Agentstration.Resources;

/// <summary>One scoped read of the metadata needed to account for a Run.</summary>
public sealed record ExecutionMetricProjection<T>(IReadOnlyList<T> Observations, bool IsComplete);

public sealed record ExecutionMetricRow(string Key, string Payload);

/// <summary>
/// The journal and its sparse projection share a transactional sequence allocator.
/// Ordinal zero holds the cursor. Only metric observations consume other ordinals.
/// </summary>
public sealed class ExecutionMetricCursor
{
    public const string Kind = "execution-metrics-v1";
    public const string Header = "0000000000000000000";
    private static readonly JsonSerializerOptions Json = ExecutionOriginPersistence.Options();

    public long Sequence { get; set; }
    public long Count { get; set; }
    public HashSet<string?> ActiveSteps { get; init; } = [];

    public static ExecutionMetricCursor Parse(string value) =>
        JsonSerializer.Deserialize<ExecutionMetricCursor>(value, Json)
            ?? throw new InvalidOperationException("Missing execution metric cursor.");

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public ExecutionMetricRow Add<T>(T observation) =>
        new(Key(checked(++Count)), JsonSerializer.Serialize(observation, Json));

    private static string Key(long ordinal) => ordinal.ToString("D19", CultureInfo.InvariantCulture);

    // Stream one ordered, indexed statement so the cursor and observations
    // belong to the same committed snapshot, including during concurrent appends.
    public static async Task<ExecutionMetricProjection<T>> ReadAsync<T>(IAsyncEnumerable<ExecutionMetricRow> rows,
        Func<T, long> sequence, CancellationToken cancellationToken) where T : class
    {
        ExecutionMetricCursor? cursor = null;
        var observations = new List<T>();
        var complete = true;
        long last = 0;
        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            T? observation;
            try
            {
                if (row.Key == Header)
                {
                    cursor = JsonSerializer.Deserialize<ExecutionMetricCursor>(row.Payload, Json);
                    continue;
                }

                observation = JsonSerializer.Deserialize<T>(row.Payload, Json);
            }
            catch (JsonException)
            {
                complete = false;
                continue;
            }

            var next = observation is null ? 0 : sequence(observation);
            if (observation is null || next <= 0)
            {
                complete = false;
                continue;
            }
            complete &= row.Key == Key(observations.Count + 1L) && next > last;
            last = next;
            observations.Add(observation);
        }

        return new(observations, complete && cursor is not null && cursor.Count == observations.Count && cursor.Sequence >= last);
    }
}
