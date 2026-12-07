using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed record DesktopLockStatusSnapshot(
    bool IsLocked,
    bool HeldByCurrentProcess,
    string? SessionOwnerId,
    string? ProjectId,
    string? TaskId,
    string? ThreadId,
    string? AgentRunId,
    int RefCount,
    long? AcquiredUtc);

public sealed class DesktopLockLease : IDisposable
{
    private readonly DesktopSessionLock _owner;
    private readonly DesktopSessionLock.ActiveLeaseState _state;
    private readonly long _epoch;
    private int _disposed;

    internal DesktopLockLease(
        DesktopSessionLock owner,
        DesktopSessionLock.ActiveLeaseState state,
        long epoch)
    {
        _owner = owner;
        _state = state;
        _epoch = epoch;
    }

    public string SessionOwnerId => _state.SessionOwnerId;

    public string OwnerSessionId => _state.SessionOwnerId;

    public string? ProjectId => _state.ProjectId;

    public string? TaskId => _state.TaskId;

    public string? ThreadId => _state.ThreadId;

    public string? AgentRunId => _state.AgentRunId;

    public long AcquiredUtc => _state.AcquiredUtc;

    public int RefCount => _owner.ReadRefCount(_epoch);

    public bool IsActive => _owner.IsEpochActive(_epoch);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _owner.ReleaseLeaseHandle(_epoch);
        }
    }
}

public sealed class DesktopSessionLock : IDisposable
{
    public const string LockFileName = "desktop-session.lock";

    private static readonly JsonSerializerOptions LockJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Lock _gate = new();
    private readonly string _profileDirectory;
    private readonly string _lockFilePath;
    private ActiveLeaseState? _activeState;
    private long _nextEpoch;
    private bool _disposed;

    public DesktopSessionLock(string profileDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);

        string fullInput = Path.GetFullPath(profileDirectory.Trim());
        if (!Directory.Exists(fullInput) &&
            (fullInput.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
             fullInput.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)))
        {
            _profileDirectory = Path.GetDirectoryName(fullInput)
                ?? throw new ArgumentException("Profile directory could not be resolved from database path.", nameof(profileDirectory));
        }
        else
        {
            _profileDirectory = Path.TrimEndingDirectorySeparator(fullInput);
        }

        Directory.CreateDirectory(_profileDirectory);
        _lockFilePath = Path.Combine(_profileDirectory, LockFileName);
    }

    public string ProfileDirectory => _profileDirectory;

    public string LockFilePath => _lockFilePath;

    public DesktopLockLease? CurrentLease
    {
        get
        {
            lock (_gate)
            {
                return _activeState?.PrimaryLease;
            }
        }
    }

    public bool IsHeldInProcess
    {
        get
        {
            lock (_gate)
            {
                return _activeState is not null;
            }
        }
    }

    public DesktopLockLease Acquire(
        string sessionOwnerId,
        string? projectId = null,
        string? taskId = null,
        string? threadId = null,
        string? agentRunId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionOwnerId))
            throw new WorkspaceValidationException("invalid_argument", "Desktop session owner ID is required.");

        string trimmedOwner = sessionOwnerId.Trim();
        string? normProjectId = NormalizeNullable(projectId);
        string? normTaskId = NormalizeNullable(taskId);
        string? normThreadId = NormalizeNullable(threadId);
        string? normAgentRunId = NormalizeNullable(agentRunId);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_activeState is not null)
            {
                if (string.Equals(_activeState.SessionOwnerId, trimmedOwner, StringComparison.Ordinal))
                {
                    _activeState.RefCount++;
                    return new DesktopLockLease(this, _activeState, _activeState.Epoch);
                }

                throw new WorkspaceValidationException(
                    "desktop_session_locked",
                    $"Desktop session is already locked by active session '{_activeState.SessionOwnerId}'. Only one session may control the desktop at a time.");
            }

            FileStream stream;
            try
            {
                Directory.CreateDirectory(_profileDirectory);
                stream = new FileStream(
                    _lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1024);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkspaceValidationException(
                    "desktop_session_locked",
                    $"Desktop session lock '{_lockFilePath}' is currently held by another process.",
                    ex);
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long epoch = ++_nextEpoch;

            try
            {
                byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    sessionOwnerId = trimmedOwner,
                    pid = Environment.ProcessId,
                    projectId = normProjectId,
                    taskId = normTaskId,
                    threadId = normThreadId,
                    agentRunId = normAgentRunId,
                    acquiredUtc = now
                }, LockJsonOptions);

                stream.Position = 0;
                stream.SetLength(0);
                stream.Write(metadata);
                stream.Flush(flushToDisk: false);
            }
            catch
            {
                // Metadata payload is diagnostic; exclusive FileShare.None handle is authoritative.
            }

            var state = new ActiveLeaseState(
                epoch,
                stream,
                trimmedOwner,
                normProjectId,
                normTaskId,
                normThreadId,
                normAgentRunId,
                now);
            var primaryLease = new DesktopLockLease(this, state, epoch);
            state.PrimaryLease = primaryLease;
            _activeState = state;
            return primaryLease;
        }
    }

    public bool TryAcquire(
        string sessionOwnerId,
        out DesktopLockLease? lease,
        string? projectId = null,
        string? taskId = null,
        string? threadId = null,
        string? agentRunId = null)
    {
        try
        {
            lease = Acquire(sessionOwnerId, projectId, taskId, threadId, agentRunId);
            return true;
        }
        catch (WorkspaceValidationException ex) when (ex.ErrorCode == "desktop_session_locked")
        {
            lease = null;
            return false;
        }
    }

    public DesktopLockStatusSnapshot GetLockStatus()
    {
        lock (_gate)
        {
            if (_activeState is { } active)
            {
                return new DesktopLockStatusSnapshot(
                    IsLocked: true,
                    HeldByCurrentProcess: true,
                    SessionOwnerId: active.SessionOwnerId,
                    ProjectId: active.ProjectId,
                    TaskId: active.TaskId,
                    ThreadId: active.ThreadId,
                    AgentRunId: active.AgentRunId,
                    RefCount: active.RefCount,
                    AcquiredUtc: active.AcquiredUtc);
            }

            if (_disposed || !File.Exists(_lockFilePath))
            {
                return new DesktopLockStatusSnapshot(
                    IsLocked: false,
                    HeldByCurrentProcess: false,
                    SessionOwnerId: null,
                    ProjectId: null,
                    TaskId: null,
                    ThreadId: null,
                    AgentRunId: null,
                    RefCount: 0,
                    AcquiredUtc: null);
            }

            // Probe whether another process currently holds FileShare.None on desktop-session.lock
            try
            {
                using var probe = new FileStream(
                    _lockFilePath,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 256);

                return new DesktopLockStatusSnapshot(
                    IsLocked: false,
                    HeldByCurrentProcess: false,
                    SessionOwnerId: null,
                    ProjectId: null,
                    TaskId: null,
                    ThreadId: null,
                    AgentRunId: null,
                    RefCount: 0,
                    AcquiredUtc: null);
            }
            catch (FileNotFoundException)
            {
                return new DesktopLockStatusSnapshot(
                    IsLocked: false,
                    HeldByCurrentProcess: false,
                    SessionOwnerId: null,
                    ProjectId: null,
                    TaskId: null,
                    ThreadId: null,
                    AgentRunId: null,
                    RefCount: 0,
                    AcquiredUtc: null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new DesktopLockStatusSnapshot(
                    IsLocked: true,
                    HeldByCurrentProcess: false,
                    SessionOwnerId: "external_process",
                    ProjectId: null,
                    TaskId: null,
                    ThreadId: null,
                    AgentRunId: null,
                    RefCount: 1,
                    AcquiredUtc: null);
            }
        }
    }

    public void ForceReleaseAll()
    {
        lock (_gate)
        {
            ForceReleaseCore();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            ForceReleaseCore();
        }
    }

    internal int ReadRefCount(long epoch)
    {
        lock (_gate)
        {
            return _activeState is { } s && s.Epoch == epoch ? s.RefCount : 0;
        }
    }

    internal bool IsEpochActive(long epoch)
    {
        lock (_gate)
        {
            return _activeState is { } s && s.Epoch == epoch && s.RefCount > 0;
        }
    }

    internal void ReleaseLeaseHandle(long epoch)
    {
        lock (_gate)
        {
            if (_activeState is not { } s || s.Epoch != epoch)
                return;

            s.RefCount--;
            if (s.RefCount <= 0)
            {
                ForceReleaseCore();
            }
        }
    }

    private void ForceReleaseCore()
    {
        var state = _activeState;
        if (state is null)
            return;

        _activeState = null;
        state.RefCount = 0;

        try
        {
            state.Stream.Position = 0;
            state.Stream.SetLength(0);
            state.Stream.Flush(flushToDisk: false);
        }
        catch
        {
        }

        try
        {
            state.Stream.Dispose();
        }
        catch
        {
        }
    }

    private static string? NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal sealed class ActiveLeaseState(
        long epoch,
        FileStream stream,
        string sessionOwnerId,
        string? projectId,
        string? taskId,
        string? threadId,
        string? agentRunId,
        long acquiredUtc)
    {
        public long Epoch { get; } = epoch;
        public FileStream Stream { get; } = stream;
        public string SessionOwnerId { get; } = sessionOwnerId;
        public string? ProjectId { get; } = projectId;
        public string? TaskId { get; } = taskId;
        public string? ThreadId { get; } = threadId;
        public string? AgentRunId { get; } = agentRunId;
        public long AcquiredUtc { get; } = acquiredUtc;
        public int RefCount { get; set; } = 1;
        public DesktopLockLease? PrimaryLease { get; set; }
    }
}
