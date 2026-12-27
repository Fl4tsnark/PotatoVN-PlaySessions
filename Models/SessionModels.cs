using System.Text.Json.Serialization;

namespace PotatoVN.PlaySessions.Models;

internal static class SessionEndReasons
{
    public const string Normal = "normal";
    public const string Recovered = "recovered";
    public const string SleepSplit = "sleep_split";
    public const string Manual = "manual";
    public const string Active = "active";
}

internal sealed class PlaySessionRecord
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("gameUuid")]
    public string GameUuid { get; set; } = string.Empty;

    [JsonPropertyName("start")]
    public DateTimeOffset Start { get; set; }

    [JsonPropertyName("end")]
    public DateTimeOffset End { get; set; }

    [JsonPropertyName("endReason")]
    public string EndReason { get; set; } = SessionEndReasons.Normal;
}

internal sealed class ActiveSessionEntry
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("gameUuid")]
    public string GameUuid { get; set; } = string.Empty;

    [JsonPropertyName("gameName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameName { get; set; }

    [JsonPropertyName("startedAt")]
    public DateTimeOffset StartedAt { get; set; }

    [JsonPropertyName("lastSeenAt")]
    public DateTimeOffset LastSeenAt { get; set; }
}

internal sealed class ActiveSessionsDocument
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("sessions")]
    public List<ActiveSessionEntry> Sessions { get; set; } = new();
}

internal sealed record DailySessionSlice(
    DateTimeOffset SliceStart,
    DateTimeOffset SliceEnd,
    string EndReason,
    bool ContinuesToNextDay,
    bool IsActive = false)
{
    public TimeSpan Duration => SliceEnd - SliceStart;
}
