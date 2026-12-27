using System.Globalization;
using System.Text;
using System.Text.Json;
using PotatoVN.PlaySessions.Models;

namespace PotatoVN.PlaySessions.Storage;

internal sealed class PlaySessionStore
{
    private const string StorageFolderName = ".potatovn-playsessions";
    private const string ActiveSessionsFileName = "active-sessions.json";
    private const string SessionsLogFileName = "sessions.jsonl";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonLineOptions = new()
    {
        WriteIndented = false
    };

    private static readonly JsonSerializerOptions ActiveDocOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string[] ExactDateFormats =
    {
        "yyyy/M/d",
        "yyyy/MM/dd",
        "yyyy-M-d",
        "yyyy-MM-dd"
    };

    private static readonly CultureInfo[] FallbackCultures =
    {
        CultureInfo.InvariantCulture,
        CultureInfo.GetCultureInfo("en-US"),
        CultureInfo.GetCultureInfo("en-GB"),
        CultureInfo.GetCultureInfo("ja-JP"),
        CultureInfo.GetCultureInfo("zh-CN")
    };

    private readonly object _ioLock = new();

    public string DataDirectory { get; }
    public string ActiveSessionsFilePath { get; }
    public string SessionsLogFilePath { get; }

    public PlaySessionStore(string? customDataDirectory = null)
    {
        DataDirectory = string.IsNullOrWhiteSpace(customDataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StorageFolderName)
            : customDataDirectory!;
        ActiveSessionsFilePath = Path.Combine(DataDirectory, ActiveSessionsFileName);
        SessionsLogFilePath = Path.Combine(DataDirectory, SessionsLogFileName);
    }

    public void EnsureDataDirectory()
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(DataDirectory);
        }
    }

    /// <summary>
    /// Returns the physical data directory path for display and Explorer launch.
    /// Because %UserProfile%\.potatovn-playsessions lives outside %LocalAppData%,
    /// it is not redirected by MSIX LocalCache virtualization.
    /// </summary>
    public string ResolveExplorerDirectory()
    {
        EnsureDataDirectory();
        return DataDirectory;
    }

    public List<ActiveSessionEntry> LoadActiveSessions()
    {
        lock (_ioLock)
        {
            if (!File.Exists(ActiveSessionsFilePath))
            {
                return new List<ActiveSessionEntry>();
            }

            try
            {
                string json = File.ReadAllText(ActiveSessionsFilePath, Utf8NoBom);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return new List<ActiveSessionEntry>();
                }

                ActiveSessionsDocument? doc = JsonSerializer.Deserialize<ActiveSessionsDocument>(json, ActiveDocOptions);
                return doc?.Sessions is { Count: > 0 }
                    ? doc.Sessions.Where(static s => s is not null && !string.IsNullOrWhiteSpace(s.GameUuid)).ToList()
                    : new List<ActiveSessionEntry>();
            }
            catch
            {
                return new List<ActiveSessionEntry>();
            }
        }
    }

    public void SaveActiveSessions(IEnumerable<ActiveSessionEntry> sessions)
    {
        lock (_ioLock)
        {
            Directory.CreateDirectory(DataDirectory);

            var document = new ActiveSessionsDocument
            {
                Version = 1,
                Sessions = sessions.Select(static s => new ActiveSessionEntry
                {
                    Version = 1,
                    Id = s.Id,
                    GameUuid = s.GameUuid,
                    GameName = string.IsNullOrWhiteSpace(s.GameName) ? null : s.GameName,
                    StartedAt = TrimToSeconds(s.StartedAt),
                    LastSeenAt = TrimToSeconds(s.LastSeenAt)
                }).ToList()
            };

            string payload = JsonSerializer.Serialize(document, ActiveDocOptions);
            string tempPath = ActiveSessionsFilePath + ".tmp";

            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(payload);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, ActiveSessionsFilePath, overwrite: true);
        }
    }

    public void AppendCompletedSession(PlaySessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var normalized = new PlaySessionRecord
        {
            Version = 1,
            Id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id,
            GameUuid = record.GameUuid,
            Start = TrimToSeconds(record.Start),
            End = TrimToSeconds(record.End),
            EndReason = string.IsNullOrWhiteSpace(record.EndReason) ? SessionEndReasons.Normal : record.EndReason
        };

        string line = JsonSerializer.Serialize(normalized, JsonLineOptions);

        lock (_ioLock)
        {
            Directory.CreateDirectory(DataDirectory);
            using var stream = new FileStream(SessionsLogFilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, Utf8NoBom);
            writer.WriteLine(line);
            writer.Flush();
        }
    }

    public void ReplaceSessionsForGame(
        Guid gameUuid,
        IReadOnlyList<PlaySessionRecord> updatedGameSessions,
        IReadOnlySet<string>? originalIds = null)
    {
        if (gameUuid == Guid.Empty) return;

        string targetUuid = gameUuid.ToString("D");

        lock (_ioLock)
        {
            var outputLines = new List<string>();

            if (File.Exists(SessionsLogFilePath))
            {
                using var readStream = new FileStream(SessionsLogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(readStream, Utf8NoBom);
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    PlaySessionRecord? parsed = null;
                    try
                    {
                        parsed = JsonSerializer.Deserialize<PlaySessionRecord>(line, JsonLineOptions);
                    }
                    catch
                    {
                        // Preserve unrecognized/corrupted lines verbatim.
                    }

                    if (parsed is not null && MatchesUuid(parsed.GameUuid, targetUuid, gameUuid)
                        && (originalIds is null || originalIds.Contains(parsed.Id) || parsed.EndReason == SessionEndReasons.Active))
                    {
                        continue;
                    }

                    outputLines.Add(line);
                }
            }

            foreach (PlaySessionRecord record in updatedGameSessions)
            {
                if (record.EndReason == SessionEndReasons.Active) continue;
                DateTimeOffset start = TrimToSeconds(record.Start);
                DateTimeOffset end = TrimToSeconds(record.End);
                if (end <= start) continue;

                var normalized = new PlaySessionRecord
                {
                    Version = 1,
                    Id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id,
                    GameUuid = targetUuid,
                    Start = start,
                    End = end,
                    EndReason = string.IsNullOrWhiteSpace(record.EndReason) ? SessionEndReasons.Normal : record.EndReason
                };
                outputLines.Add(JsonSerializer.Serialize(normalized, JsonLineOptions));
            }

            Directory.CreateDirectory(DataDirectory);
            string tempPath = SessionsLogFilePath + ".tmp";
            using (var writeStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(writeStream, Utf8NoBom))
            {
                foreach (string line in outputLines)
                {
                    writer.WriteLine(line);
                }
                writer.Flush();
                writeStream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, SessionsLogFilePath, overwrite: true);
        }
    }

    public List<PlaySessionRecord> ReadSessionsForGame(Guid gameUuid)
    {
        var result = new List<PlaySessionRecord>();
        if (gameUuid == Guid.Empty)
        {
            return result;
        }

        string targetUuid = gameUuid.ToString("D");

        lock (_ioLock)
        {
            if (!File.Exists(SessionsLogFilePath))
            {
                return result;
            }

            try
            {
                using var stream = new FileStream(SessionsLogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Utf8NoBom);

                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        PlaySessionRecord? record = JsonSerializer.Deserialize<PlaySessionRecord>(line, JsonLineOptions);
                        if (record is null) continue;
                        if (string.IsNullOrWhiteSpace(record.GameUuid)) continue;
                        if (!MatchesUuid(record.GameUuid, targetUuid, gameUuid)) continue;
                        if (record.End <= record.Start) continue;
                        result.Add(record);
                    }
                    catch
                    {
                        // Skip corrupted jsonl lines gracefully.
                    }
                }
            }
            catch
            {
                // Ignore transient I/O read failures.
            }
        }

        return result;
    }

    public Dictionary<DateOnly, List<DailySessionSlice>> ReadDailySlicesForGame(
        Guid gameUuid,
        PlaySessionRecord? activeSession = null)
    {
        List<PlaySessionRecord> records = ReadSessionsForGame(gameUuid);
        return BuildDailySlices(records, activeSession);
    }

    public static Dictionary<DateOnly, List<DailySessionSlice>> BuildDailySlices(
        IEnumerable<PlaySessionRecord> completedRecords,
        PlaySessionRecord? activeSession = null)
    {
        if (activeSession is null || activeSession.End <= activeSession.Start)
        {
            return SliceSessionsByLocalDate(completedRecords);
        }

        var combined = new List<PlaySessionRecord>(completedRecords)
        {
            activeSession
        };
        return SliceSessionsByLocalDate(combined);
    }

    public static Dictionary<DateOnly, List<DailySessionSlice>> SliceSessionsByLocalDate(IEnumerable<PlaySessionRecord> records)
    {
        var byDate = new Dictionary<DateOnly, List<DailySessionSlice>>();

        foreach (PlaySessionRecord record in records)
        {
            DateTimeOffset startLocal = record.Start.ToLocalTime();
            DateTimeOffset endLocal = record.End.ToLocalTime();
            if (endLocal <= startLocal) continue;

            string endReason = string.IsNullOrWhiteSpace(record.EndReason) ? SessionEndReasons.Normal : record.EndReason;
            bool isActive = string.Equals(endReason, SessionEndReasons.Active, StringComparison.Ordinal);

            DateOnly startDate = DateOnly.FromDateTime(startLocal.DateTime);
            DateOnly endDate = DateOnly.FromDateTime(endLocal.DateTime);

            for (DateOnly day = startDate; day <= endDate; day = day.AddDays(1))
            {
                DateTimeOffset dayStart = LocalMidnight(day);
                DateTimeOffset nextDayStart = LocalMidnight(day.AddDays(1));

                DateTimeOffset segStart = startLocal > dayStart ? startLocal : dayStart;
                DateTimeOffset segEnd = endLocal < nextDayStart ? endLocal : nextDayStart;
                if (segEnd <= segStart) continue;

                bool continuesToNext = endLocal > nextDayStart;

                if (!byDate.TryGetValue(day, out List<DailySessionSlice>? list))
                {
                    list = new List<DailySessionSlice>();
                    byDate[day] = list;
                }

                list.Add(new DailySessionSlice(
                    segStart,
                    segEnd,
                    endReason,
                    continuesToNext,
                    isActive));
            }
        }

        foreach (List<DailySessionSlice> list in byDate.Values)
        {
            list.Sort(static (a, b) => a.SliceStart.CompareTo(b.SliceStart));
        }

        return byDate;
    }

    public void CleanupOnUninstall(bool deleteData)
    {
        lock (_ioLock)
        {
            if (!deleteData)
            {
                // Preserve active-sessions.json and sessions.jsonl across hot-reload / upgrade
                // so the new plugin instance can seamlessly resume in-progress sessions.
                TryDeleteFile(ActiveSessionsFilePath + ".tmp");
                return;
            }

            TryDeleteFile(ActiveSessionsFilePath);
            TryDeleteFile(ActiveSessionsFilePath + ".tmp");
            TryDeleteFile(SessionsLogFilePath);
            TryDeleteFile(SessionsLogFilePath + ".tmp");
            try
            {
                if (Directory.Exists(DataDirectory) && !Directory.EnumerateFileSystemEntries(DataDirectory).Any())
                {
                    Directory.Delete(DataDirectory, recursive: false);
                }
            }
            catch
            {
                // Ignore directory removal failure.
            }
        }
    }

    public static DateTimeOffset TrimToSeconds(DateTimeOffset value)
    {
        return new DateTimeOffset(
            value.Year,
            value.Month,
            value.Day,
            value.Hour,
            value.Minute,
            value.Second,
            value.Offset);
    }

    public static DateOnly? TryParseHostDate(string? dateText)
    {
        if (string.IsNullOrWhiteSpace(dateText))
        {
            return null;
        }

        string trimmed = dateText.Trim();
        if (DateTime.TryParseExact(trimmed, ExactDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime exact))
        {
            return DateOnly.FromDateTime(exact);
        }

        foreach (CultureInfo culture in FallbackCultures)
        {
            if (DateTime.TryParse(trimmed, culture, DateTimeStyles.None, out DateTime parsed))
            {
                return DateOnly.FromDateTime(parsed);
            }
        }

        return null;
    }

    private static DateTimeOffset LocalMidnight(DateOnly date)
    {
        var naive = new DateTime(date.Year, date.Month, date.Day, 0, 0, 0, DateTimeKind.Unspecified);
        TimeZoneInfo tz = TimeZoneInfo.Local;
        if (tz.IsInvalidTime(naive))
        {
            naive = naive.AddHours(1);
        }
        return new DateTimeOffset(naive, tz.GetUtcOffset(naive));
    }

    private static bool MatchesUuid(string storedUuid, string targetD, Guid targetGuid)
    {
        if (string.Equals(storedUuid, targetD, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Guid.TryParse(storedUuid, out Guid parsed) && parsed == targetGuid;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore file-lock errors during cleanup.
        }
    }
}
