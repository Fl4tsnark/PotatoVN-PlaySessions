using CommunityToolkit.Mvvm.Messaging;
using GalgameManager.Models;
using GalgameManager.Models.BgTasks;
using GalgameManager.WinApp.Base.Contracts;
using GalgameManager.WinApp.Base.Models.Msgs;
using Microsoft.UI.Xaml.Controls;
using PotatoVN.PlaySessions.Models;
using PotatoVN.PlaySessions.Storage;

namespace PotatoVN.PlaySessions.Services;

internal sealed class PlaySessionTracker
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinSessionDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SleepGapThreshold = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TaskGracePeriod = TimeSpan.FromSeconds(15);

    internal static (DateTimeOffset End, string EndReason) ResolveStopSettlement(
        DateTimeOffset startedAt,
        DateTimeOffset lastSeenAt,
        DateTimeOffset? lastTickAt,
        DateTimeOffset now)
    {
        bool isSleepGap = lastTickAt is { } prevTick && (now - prevTick) > SleepGapThreshold;
        if (isSleepGap)
        {
            return (lastSeenAt, SessionEndReasons.SleepSplit);
        }

        return (now >= startedAt ? now : lastSeenAt, SessionEndReasons.Normal);
    }

    private readonly IPotatoVnApi _hostApi;
    private readonly PlaySessionStore _store;
    private readonly Action<InfoBarSeverity, string> _log;

    private readonly object _stateLock = new();
    private readonly object _messengerToken = new();
    private readonly Dictionary<Guid, ActiveSessionEntry> _activeSessions = new();
    private readonly Dictionary<Guid, int> _consecutiveTaskMisses = new();

    private Timer? _heartbeatTimer;
    private DateTimeOffset? _lastTickAt;
    private int _tickInProgress;
    private volatile bool _disposed;

    public event Action<Guid>? GameStopped;
    public event Action<Guid>? SessionStateChanged;

    public bool HasActiveSession(Guid gameUuid)
    {
        if (gameUuid == Guid.Empty) return false;
        lock (_stateLock)
        {
            return _activeSessions.ContainsKey(gameUuid);
        }
    }

    /// <summary>
    /// Returns a live point-in-time record for the game's currently-running session,
    /// or null if no session is active for that game. Caps the end timestamp at LastSeenAt
    /// if a sleep gap is detected before the next heartbeat splits the session.
    /// </summary>
    public PlaySessionRecord? GetLiveActiveSessionRecord(Guid gameUuid, DateTimeOffset? nowOverride = null)
    {
        if (gameUuid == Guid.Empty) return null;

        DateTimeOffset now = PlaySessionStore.TrimToSeconds(nowOverride ?? DateTimeOffset.Now);

        lock (_stateLock)
        {
            if (!_activeSessions.TryGetValue(gameUuid, out ActiveSessionEntry? entry))
            {
                return null;
            }

            DateTimeOffset start = PlaySessionStore.TrimToSeconds(entry.StartedAt);
            DateTimeOffset lastSeen = PlaySessionStore.TrimToSeconds(entry.LastSeenAt);
            bool isSleepGap = _lastTickAt is { } prevTick && (now - prevTick) > SleepGapThreshold;

            DateTimeOffset end = isSleepGap
                ? lastSeen
                : (now >= lastSeen ? now : lastSeen);

            if (end <= start)
            {
                end = start.AddSeconds(1);
            }

            return new PlaySessionRecord
            {
                Version = 1,
                Id = entry.Id,
                GameUuid = entry.GameUuid,
                Start = start,
                End = end,
                EndReason = SessionEndReasons.Active
            };
        }
    }

    public PlaySessionTracker(
        IPotatoVnApi hostApi,
        PlaySessionStore store,
        Action<InfoBarSeverity, string> log)
    {
        _hostApi = hostApi;
        _store = store;
        _log = log;
    }

    public void Start()
    {
        try
        {
            _hostApi.Messenger?.Register<GalgamePlayedMessage>(
                _messengerToken,
                (_, msg) => OnGamePlayed(msg.Value));

            _hostApi.Messenger?.Register<GalgameStoppedMessage>(
                _messengerToken,
                (_, msg) => OnGameStopped(msg.Value));
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"注册游玩消息监听失败: {ex.Message}");
        }

        ReconcileOnStartup();
    }

    public void Stop(bool preserveActiveSessions = false)
    {
        _disposed = true;

        try
        {
            _hostApi.Messenger?.UnregisterAll(_messengerToken);
        }
        catch
        {
            // Ignore messenger unregister errors during uninstall.
        }

        bool hasActiveSessions = false;
        if (preserveActiveSessions)
        {
            lock (_stateLock)
            {
                hasActiveSessions = _activeSessions.Count > 0;
            }
        }

        List<BgTaskBase>? bgTasks = hasActiveSessions ? SafeGetBgTasks() : null;
        DateTimeOffset now = PlaySessionStore.TrimToSeconds(DateTimeOffset.Now);

        lock (_stateLock)
        {
            DateTimeOffset? prevTick = _lastTickAt;
            StopHeartbeatTimerLocked();

            if (preserveActiveSessions && _activeSessions.Count > 0)
            {
                bool isSleepGap = prevTick is { } lastTick && (now - lastTick) > SleepGapThreshold;
                if (!isSleepGap)
                {
                    foreach ((Guid gameUuid, ActiveSessionEntry entry) in _activeSessions)
                    {
                        string? resolvedName = ResolveGameName(gameUuid, entry.GameName);
                        if (!string.IsNullOrWhiteSpace(resolvedName))
                        {
                            entry.GameName = resolvedName;
                        }

                        bool pastGrace = (now - entry.StartedAt) >= TaskGracePeriod;
                        bool taskStillRunning = bgTasks is null
                            || !pastGrace
                            || IsHostPlayTimeTaskRunning(bgTasks, gameUuid, resolvedName);

                        if (taskStillRunning && now > entry.LastSeenAt)
                        {
                            entry.LastSeenAt = now;
                        }
                    }
                }

                SafeSaveActiveSessionsLocked();
            }

            _activeSessions.Clear();
            _consecutiveTaskMisses.Clear();
        }
    }

    private void ReconcileOnStartup()
    {
        List<ActiveSessionEntry> persisted = _store.LoadActiveSessions();
        if (persisted.Count == 0)
        {
            return;
        }

        List<BgTaskBase>? bgTasks = SafeGetBgTasks();
        DateTimeOffset now = PlaySessionStore.TrimToSeconds(DateTimeOffset.Now);

        lock (_stateLock)
        {
            if (_disposed) return;

            foreach (ActiveSessionEntry entry in persisted)
            {
                if (!Guid.TryParse(entry.GameUuid, out Guid gameUuid) || gameUuid == Guid.Empty)
                {
                    continue;
                }

                string? resolvedName = ResolveGameName(gameUuid, entry.GameName);
                bool hostTaskRunning = IsHostPlayTimeTaskRunning(bgTasks, gameUuid, resolvedName);
                bool withinGrace = (now - entry.StartedAt) >= TimeSpan.Zero
                    && (now - entry.StartedAt) < TaskGracePeriod;

                if (hostTaskRunning || bgTasks is null || withinGrace)
                {
                    if (!_activeSessions.ContainsKey(gameUuid))
                    {
                        // Only advance lastSeenAt to `now` once the host play-time task is confirmed running.
                        DateTimeOffset resumedLastSeen = hostTaskRunning && now >= entry.LastSeenAt
                            ? now
                            : entry.LastSeenAt;
                        _activeSessions[gameUuid] = new ActiveSessionEntry
                        {
                            Version = 1,
                            Id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id,
                            GameUuid = gameUuid.ToString("D"),
                            GameName = resolvedName,
                            StartedAt = PlaySessionStore.TrimToSeconds(entry.StartedAt),
                            LastSeenAt = PlaySessionStore.TrimToSeconds(resumedLastSeen)
                        };
                        _consecutiveTaskMisses.Remove(gameUuid);
                    }
                }
                else
                {
                    // Never use `now` for recovered sessions; settle strictly at lastSeenAt.
                    FinalizeSessionLocked(
                        entry.Id,
                        gameUuid,
                        entry.StartedAt,
                        entry.LastSeenAt,
                        SessionEndReasons.Recovered);
                }
            }

            SafeSaveActiveSessionsLocked();
            _lastTickAt = _activeSessions.Count > 0 ? now : null;
            UpdateHeartbeatTimerLocked();
        }
    }

    private void OnGamePlayed(Galgame? game)
    {
        if (_disposed || game is null || game.Uuid == Guid.Empty)
        {
            return;
        }

        DateTimeOffset now = PlaySessionStore.TrimToSeconds(DateTimeOffset.Now);

        lock (_stateLock)
        {
            if (_disposed) return;

            string? gameName = string.IsNullOrWhiteSpace(game.Name?.Value) ? null : game.Name.Value;
            if (_activeSessions.TryGetValue(game.Uuid, out ActiveSessionEntry? existing))
            {
                existing.LastSeenAt = now;
                if (!string.IsNullOrWhiteSpace(gameName))
                {
                    existing.GameName = gameName;
                }
            }
            else
            {
                _activeSessions[game.Uuid] = new ActiveSessionEntry
                {
                    Version = 1,
                    Id = Guid.NewGuid().ToString("N"),
                    GameUuid = game.Uuid.ToString("D"),
                    GameName = gameName,
                    StartedAt = now,
                    LastSeenAt = now
                };
            }

            _consecutiveTaskMisses.Remove(game.Uuid);

            // Persist synchronously before host's potential 1s-delayed `/r` tray restart.
            SafeSaveActiveSessionsLocked();
            _lastTickAt ??= now;
            UpdateHeartbeatTimerLocked();
        }

        NotifySessionStateChanged(game.Uuid);
    }

    private void OnGameStopped(Galgame? game)
    {
        if (_disposed || game is null || game.Uuid == Guid.Empty)
        {
            return;
        }

        DateTimeOffset now = PlaySessionStore.TrimToSeconds(DateTimeOffset.Now);

        lock (_stateLock)
        {
            if (_disposed) return;

            if (_activeSessions.Remove(game.Uuid, out ActiveSessionEntry? entry))
            {
                _consecutiveTaskMisses.Remove(game.Uuid);
                (DateTimeOffset end, string endReason) = ResolveStopSettlement(
                    entry.StartedAt,
                    entry.LastSeenAt,
                    _lastTickAt,
                    now);
                FinalizeSessionLocked(
                    entry.Id,
                    game.Uuid,
                    entry.StartedAt,
                    end,
                    endReason);

                SafeSaveActiveSessionsLocked();
                UpdateHeartbeatTimerLocked();
            }
        }

        try
        {
            GameStopped?.Invoke(game.Uuid);
        }
        catch
        {
            // Ignore observer errors.
        }

        NotifySessionStateChanged(game.Uuid);
    }

    private void OnHeartbeatTick(object? _)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _tickInProgress, 1) == 1) return;

        try
        {
            List<BgTaskBase>? bgTasks = SafeGetBgTasks();
            DateTimeOffset now = PlaySessionStore.TrimToSeconds(DateTimeOffset.Now);
            List<Guid>? stateChangedGames = null;

            lock (_stateLock)
            {
                if (_disposed || _activeSessions.Count == 0)
                {
                    StopHeartbeatTimerLocked();
                    return;
                }

                bool isSleepGap = _lastTickAt is { } prevTick && (now - prevTick) > SleepGapThreshold;
                bool anyActiveTrayTask = HasAnyActiveTrayTask(bgTasks);
                List<Guid>? toRemove = null;

                foreach ((Guid gameUuid, ActiveSessionEntry entry) in _activeSessions)
                {
                    bool pastGrace = (now - entry.StartedAt) >= TaskGracePeriod;
                    string? resolvedName = ResolveGameName(gameUuid, entry.GameName);
                    if (!string.IsNullOrWhiteSpace(resolvedName))
                    {
                        entry.GameName = resolvedName;
                    }

                    bool taskStillRunning = bgTasks is null
                        || !pastGrace
                        || IsHostPlayTimeTaskRunning(bgTasks, gameUuid, resolvedName);

                    if (taskStillRunning)
                    {
                        _consecutiveTaskMisses.Remove(gameUuid);
                    }
                    else if (anyActiveTrayTask)
                    {
                        // A tray play-time task is still running; tolerate one transient miss before recovering.
                        int misses = _consecutiveTaskMisses.TryGetValue(gameUuid, out int prev) ? prev + 1 : 1;
                        _consecutiveTaskMisses[gameUuid] = misses;
                        if (misses < 2)
                        {
                            taskStillRunning = true;
                        }
                    }

                    if (isSleepGap)
                    {
                        FinalizeSessionLocked(
                            entry.Id,
                            gameUuid,
                            entry.StartedAt,
                            entry.LastSeenAt,
                            SessionEndReasons.SleepSplit);
                        stateChangedGames ??= new List<Guid>();
                        stateChangedGames.Add(gameUuid);

                        if (taskStillRunning)
                        {
                            entry.Id = Guid.NewGuid().ToString("N");
                            entry.StartedAt = now;
                            entry.LastSeenAt = now;
                        }
                        else
                        {
                            toRemove ??= new List<Guid>();
                            toRemove.Add(gameUuid);
                        }
                    }
                    else if (!taskStillRunning)
                    {
                        FinalizeSessionLocked(
                            entry.Id,
                            gameUuid,
                            entry.StartedAt,
                            entry.LastSeenAt,
                            SessionEndReasons.Recovered);
                        stateChangedGames ??= new List<Guid>();
                        stateChangedGames.Add(gameUuid);
                        toRemove ??= new List<Guid>();
                        toRemove.Add(gameUuid);
                    }
                    else
                    {
                        entry.LastSeenAt = now;
                    }
                }

                if (toRemove is not null)
                {
                    foreach (Guid id in toRemove)
                    {
                        _activeSessions.Remove(id);
                        _consecutiveTaskMisses.Remove(id);
                    }
                }

                _lastTickAt = _activeSessions.Count > 0 ? now : null;
                SafeSaveActiveSessionsLocked();
                UpdateHeartbeatTimerLocked();
            }

            if (stateChangedGames is not null)
            {
                foreach (Guid id in stateChangedGames)
                {
                    NotifySessionStateChanged(id);
                }
            }
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"心跳更新异常: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _tickInProgress, 0);
        }
    }

    private void NotifySessionStateChanged(Guid gameUuid)
    {
        try
        {
            SessionStateChanged?.Invoke(gameUuid);
        }
        catch
        {
            // Ignore observer errors.
        }
    }

    private void FinalizeSessionLocked(
        string sessionId,
        Guid gameUuid,
        DateTimeOffset start,
        DateTimeOffset end,
        string endReason)
    {
        DateTimeOffset normalizedStart = PlaySessionStore.TrimToSeconds(start);
        DateTimeOffset normalizedEnd = PlaySessionStore.TrimToSeconds(end);
        TimeSpan duration = normalizedEnd - normalizedStart;

        if (duration < MinSessionDuration || duration <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            _store.AppendCompletedSession(new PlaySessionRecord
            {
                Version = 1,
                Id = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N") : sessionId,
                GameUuid = gameUuid.ToString("D"),
                Start = normalizedStart,
                End = normalizedEnd,
                EndReason = endReason
            });
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"写入游玩时段记录失败: {ex.Message}");
        }
    }

    private void SafeSaveActiveSessionsLocked()
    {
        try
        {
            _store.SaveActiveSessions(_activeSessions.Values);
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"保存活跃游玩会话失败: {ex.Message}");
        }
    }

    private void UpdateHeartbeatTimerLocked()
    {
        if (_disposed || _activeSessions.Count == 0)
        {
            StopHeartbeatTimerLocked();
            return;
        }

        _heartbeatTimer ??= new Timer(OnHeartbeatTick, null, HeartbeatInterval, HeartbeatInterval);
    }

    private void StopHeartbeatTimerLocked()
    {
        if (_heartbeatTimer is not null)
        {
            try
            {
                _heartbeatTimer.Dispose();
            }
            catch
            {
                // Ignore timer dispose errors.
            }
            _heartbeatTimer = null;
        }
        _lastTickAt = null;
    }

    private List<BgTaskBase>? SafeGetBgTasks()
    {
        try
        {
            return _hostApi.GetBgTasks()?.ToList();
        }
        catch
        {
            return null;
        }
    }

    private string? ResolveGameName(Guid gameUuid, string? cachedName)
    {
        if (!string.IsNullOrWhiteSpace(cachedName))
        {
            return cachedName;
        }

        try
        {
            List<Galgame>? games = _hostApi.GetAllGames();
            if (games is null) return null;
            foreach (Galgame game in games)
            {
                if (game.Uuid == gameUuid)
                {
                    string? hostName = game.Name?.Value;
                    return string.IsNullOrWhiteSpace(hostName) ? null : hostName;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsActiveTrayTask(BgTaskBase task)
    {
        try
        {
            if (!task.ProgressOnTrayIcon) return false;
            return task.IsRunning || (task.Task is not null && !task.Task.IsCompleted);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasAnyActiveTrayTask(IEnumerable<BgTaskBase>? tasks)
    {
        if (tasks is null) return false;
        foreach (BgTaskBase task in tasks)
        {
            if (IsActiveTrayTask(task)) return true;
        }
        return false;
    }

    /// <summary>
    /// Zero-reflection detection of PotatoVN's RecordPlayTimeTask using its unique ProgressOnTrayIcon == true
    /// override. Supports both PotatoVN >= 1.10.3 (UUID-based OnSearch override) and PotatoVN 1.10.2
    /// (where RecordPlayTimeTask does not override OnSearch and embeds Galgame.Name in CurrentProgress.Message).
    /// </summary>
    internal static bool IsHostPlayTimeTaskRunning(
        IEnumerable<BgTaskBase>? tasks,
        Guid gameUuid,
        string? gameName = null)
    {
        if (tasks is null || gameUuid == Guid.Empty)
        {
            return false;
        }

        string uuid = gameUuid.ToString("D");
        List<BgTaskBase>? activeTrayTasks = null;

        foreach (BgTaskBase task in tasks)
        {
            if (!IsActiveTrayTask(task)) continue;

            activeTrayTasks ??= new List<BgTaskBase>();
            activeTrayTasks.Add(task);

            // Tier 1: Exact UUID match on PotatoVN builds where RecordPlayTimeTask overrides OnSearch.
            try
            {
                if (task.OnSearch(uuid) && !task.OnSearch("__probe__"))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore defective third-party BgTask implementations.
            }
        }

        if (activeTrayTasks is null || activeTrayTasks.Count == 0)
        {
            return false;
        }

        // Tier 2: Compatibility with PotatoVN 1.10.2 where RecordPlayTimeTask inherits BgTaskBase.OnSearch => false.
        // RecordPlayTimeTask puts Galgame.Name.Value into CurrentProgress.Message.
        if (!string.IsNullOrWhiteSpace(gameName))
        {
            foreach (BgTaskBase task in activeTrayTasks)
            {
                try
                {
                    string? progressMsg = task.CurrentProgress?.Message;
                    if (!string.IsNullOrWhiteSpace(progressMsg)
                        && progressMsg.Contains(gameName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore progress read failures.
                }
            }
        }

        // Tier 3: Transition safety when a RecordPlayTimeTask has just started/recovered
        // and has not emitted its first progress message yet.
        foreach (BgTaskBase task in activeTrayTasks)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(task.CurrentProgress?.Message))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore progress read failures.
            }
        }

        return false;
    }
}
