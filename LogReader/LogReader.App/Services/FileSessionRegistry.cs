namespace LogReader.App.Services;

using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal sealed class FileSessionRegistry
{
    private static readonly TimeSpan DefaultWarmRetentionDuration = TimeSpan.FromMinutes(2);

    private readonly ILogReaderService _logReader;
    private readonly IFileTailService _tailService;
    private readonly IEncodingDetectionService _encodingDetectionService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, DateTime?>? _lastModifiedLocalProvider;
    private readonly ByteWindowPageCache? _byteWindowCache;
    private readonly object _gate = new();
    private readonly Dictionary<FileSessionKey, RegistryEntry> _entries = new();
    internal DashboardLoadScheduler LoadScheduler { get; } = new();
    internal Task ShutdownTask { get; private set; } = Task.CompletedTask;

    public FileSessionRegistry(
        ILogReaderService logReader,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        IUiDispatcher? uiDispatcher = null,
        TimeProvider? timeProvider = null,
        Func<string, DateTime?>? lastModifiedLocalProvider = null,
        bool useByteNavigation = false)
    {
        _logReader = logReader;
        _tailService = tailService;
        _encodingDetectionService = encodingDetectionService;
        _uiDispatcher = uiDispatcher ?? WpfUiDispatcher.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastModifiedLocalProvider = lastModifiedLocalProvider;
        _byteWindowCache = useByteNavigation ? new() : null;
    }

    internal TimeSpan WarmRetentionDuration { get; set; } = DefaultWarmRetentionDuration;

    internal bool SupportsInteractiveOpen => _byteWindowCache != null || _logReader is IInteractiveLogReaderService;

    internal int ActiveSessionCount
    {
        get
        {
            lock (_gate)
                return _entries.Values.Count(entry => entry.RefCount > 0);
        }
    }

    internal int RetainedSessionCount
    {
        get
        {
            lock (_gate)
                return _entries.Values.Count(entry => entry.RefCount == 0);
        }
    }

    public FileSessionLease Acquire(string filePath, FileEncoding requestedEncoding, string? scopeDashboardId = null)
        => Acquire(new FileSessionKey(filePath, requestedEncoding, scopeDashboardId));

    public FileSessionLease Acquire(FileSessionKey key)
    {
        var diagnostics = BaselineIoDiagnostics.Current;
        SweepExpiredSessions();

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                diagnostics?.Record(existing.RefCount == 0 ? "retainedSessionReuse" : "sharedSessionReuse", key.FilePath);
                existing.RefCount++;
                existing.ReleasedAtUtc = DateTime.MinValue;
                return new FileSessionLease(this, key, existing.Session);
            }

            var session = new FileSession(key, _logReader, _tailService, _encodingDetectionService,
                _uiDispatcher, _timeProvider, LoadScheduler, _lastModifiedLocalProvider, _byteWindowCache);
            _entries[key] = new RegistryEntry(session);
            diagnostics?.Record("sessionCreated", key.FilePath);
            return new FileSessionLease(this, key, session);
        }
    }

    internal void Release(FileSessionKey key)
    {
        FileSession? sessionToDispose = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry))
                return;

            entry.RefCount--;
            if (entry.RefCount > 0)
                return;

            if (WarmRetentionDuration <= TimeSpan.Zero)
            {
                _entries.Remove(key);
                sessionToDispose = entry.Session;
            }
            else
            {
                entry.ReleasedAtUtc = DateTime.UtcNow;
            }
        }

        if (sessionToDispose != null)
        {
            sessionToDispose.Dispose();
            TrackShutdown([sessionToDispose]);
        }
    }

    internal void DiscardScopeSessions(string? scopeDashboardId, IReadOnlySet<string> paths)
    {
        var retired = new List<FileSession>();
        lock (_gate)
        {
            foreach (var (key, entry) in _entries.ToArray())
            {
                if (key.ScopeDashboardId != (scopeDashboardId ?? string.Empty) || !paths.Contains(key.FilePath))
                    continue;

                if (entry.RefCount > 0)
                {
                    entry.Session.RequireRefreshOnNextOpen();
                    continue;
                }

                _entries.Remove(key);
                retired.Add(entry.Session);
            }
        }

        foreach (var session in retired)
            session.Dispose();
        if (retired.Count > 0)
            TrackShutdown(retired);
    }

    internal int SweepExpiredSessions()
        => SweepExpiredSessions(DateTime.UtcNow);

    internal int SweepExpiredSessions(DateTime utcNow)
    {
        List<FileSession>? sessionsToDispose = null;
        lock (_gate)
        {
            foreach (var (key, entry) in _entries.ToList())
            {
                if (entry.RefCount > 0 || entry.ReleasedAtUtc == DateTime.MinValue)
                    continue;

                if (utcNow - entry.ReleasedAtUtc < WarmRetentionDuration)
                    continue;

                _entries.Remove(key);
                sessionsToDispose ??= new List<FileSession>();
                sessionsToDispose.Add(entry.Session);
            }
        }

        if (sessionsToDispose == null)
            return 0;

        foreach (var session in sessionsToDispose)
            session.Dispose();

        TrackShutdown(sessionsToDispose);

        return sessionsToDispose.Count;
    }

    public void Dispose()
    {
        LoadScheduler.Dispose();
        List<FileSession>? sessionsToDispose = null;
        lock (_gate)
        {
            if (_entries.Count == 0)
                return;

            sessionsToDispose = _entries.Values
                .Select(entry => entry.Session)
                .ToList();
            _entries.Clear();
        }

        foreach (var session in sessionsToDispose)
            session.Dispose();

        TrackShutdown(sessionsToDispose);
    }

    private void TrackShutdown(IEnumerable<FileSession> sessions)
    {
        lock (_gate)
            ShutdownTask = Task.WhenAll(new[] { ShutdownTask }.Concat(sessions.Select(session => session.ShutdownTask)));
    }

    private sealed class RegistryEntry
    {
        public RegistryEntry(FileSession session)
        {
            Session = session;
            RefCount = 1;
        }

        public int RefCount { get; set; }

        public DateTime ReleasedAtUtc { get; set; }

        public FileSession Session { get; }
    }
}
