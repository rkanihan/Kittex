using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed record BrowserScreenshotResult(
    string SessionId,
    string TabId,
    string Url,
    string Title,
    byte[] PngBytes,
    string RelativePath,
    string Sha256,
    int WidthPx,
    int HeightPx);

public sealed record BrowserActionOutcome(
    bool Ok,
    string Action,
    BrowserSessionRecord Session,
    string Summary,
    bool PausedForUserHandoff = false,
    bool PausedForSubmissionApproval = false,
    bool HaltedByStopOrTakeover = false,
    string? ErrorCode = null,
    BrowserSensitiveKind SensitiveKind = BrowserSensitiveKind.None,
    ConsequentialSubmissionPreview? SubmissionPreview = null,
    WorkApprovalRecord? PendingApproval = null,
    BrowserPageInspection? Inspection = null,
    int CharactersTyped = 0);

public sealed class BrowserSessionManager : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly WorkspaceStore _store;
    private readonly WorkCoordinator? _coordinator;
    private readonly Func<IBrowserCdpTransport> _transportFactory;
    private readonly ConcurrentDictionary<string, ActiveBrowserSessionHandle> _sessions = new(StringComparer.Ordinal);
    private int _disposed;

    public BrowserSessionManager(
        WorkspaceStore store,
        WorkCoordinator? coordinator = null,
        Func<IBrowserCdpTransport>? transportFactory = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _coordinator = coordinator;
        _transportFactory = transportFactory ?? (static () => new BrowserCdpClient());
    }

    public WorkspaceStore Store => _store;

    public WorkCoordinator? Coordinator => _coordinator;

    public event Action<BrowserSessionRecord>? SessionUpdated;

    public int ActiveSessionCount => _sessions.Count;

    public bool HasActiveControlSession =>
        _sessions.Values.Any(static h => !h.IsClosed && !h.IsTakeoverActive);

    public LoopbackBrowserCdpFixture? GetOwnedLoopbackFixture(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        return _sessions.TryGetValue(sessionId.Trim(), out var handle) ? handle.OwnedFixture : null;
    }

    public BrowserSessionRecord? ResolveSessionForContext(
        string? sessionId,
        string? projectId = null,
        string? threadId = null)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            return _store.GetBrowserSession(sessionId.Trim());
        }

        var candidates = _store.ListBrowserSessions(projectId, threadId);
        var active = candidates.FirstOrDefault(static s => s.Status is not BrowserSessionStatus.Disconnected);
        if (active is not null)
            return active;

        if (!string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(projectId))
        {
            var projCandidates = _store.ListBrowserSessions(projectId, threadId: null);
            var projActive = projCandidates.FirstOrDefault(static s => s.Status is not BrowserSessionStatus.Disconnected);
            if (projActive is not null)
                return projActive;
        }

        // Fall back to any live in-memory session if context was unbound
        foreach (var (id, handle) in _sessions)
        {
            if (!handle.IsClosed && _store.GetBrowserSession(id) is { Status: not BrowserSessionStatus.Disconnected } rec)
                return rec;
        }

        return candidates.FirstOrDefault();
    }

    public BrowserSessionRecord? TryResolveReusableSession(
        string? requestedSessionId,
        string? projectId,
        string? threadId,
        string? profileName = null,
        bool useLoopbackFixture = false,
        bool headless = false)
    {
        ThrowIfDisposed();

        bool IsCandidateReusable(BrowserSessionRecord rec)
        {
            if (rec.Status is not (BrowserSessionStatus.Connected or BrowserSessionStatus.Stopped))
                return false;

            if (!_sessions.TryGetValue(rec.Id, out var handle) || handle.IsClosed || handle.IsTakeoverActive)
                return false;

            if (handle.LaunchedProcess is { IsAlive: false })
                return false;

            if ((handle.OwnedFixture is not null) != useLoopbackFixture)
                return false;

            if (handle.Headless != headless)
                return false;

            if (!string.IsNullOrWhiteSpace(profileName) &&
                !string.Equals(rec.ProfileName, profileName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        if (!string.IsNullOrWhiteSpace(requestedSessionId))
        {
            var explicitSession = _store.GetBrowserSession(requestedSessionId.Trim());
            return explicitSession is not null && IsCandidateReusable(explicitSession)
                ? explicitSession
                : null;
        }

        var directCandidates = _store.ListBrowserSessions(projectId, threadId);
        var directMatch = directCandidates.FirstOrDefault(IsCandidateReusable);
        if (directMatch is not null)
            return directMatch;

        if (!string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(projectId))
        {
            var projectCandidates = _store.ListBrowserSessions(projectId, threadId: null);
            var projectMatch = projectCandidates.FirstOrDefault(IsCandidateReusable);
            if (projectMatch is not null)
                return projectMatch;
        }

        return null;
    }

    public BrowserSessionRecord? TryFindSessionUnderUserControl(string? projectId, string? threadId)
    {
        ThrowIfDisposed();

        bool IsUnderUserControl(BrowserSessionRecord rec)
        {
            if (!_sessions.TryGetValue(rec.Id, out var handle) || handle.IsClosed)
                return false;

            if (handle.LaunchedProcess is { IsAlive: false })
                return false;

            return handle.IsTakeoverActive ||
                   rec.Status is BrowserSessionStatus.TakeoverActive or BrowserSessionStatus.AwaitingUserHandoff;
        }

        var directMatch = _store.ListBrowserSessions(projectId, threadId).FirstOrDefault(IsUnderUserControl);
        if (directMatch is not null)
            return directMatch;

        if (!string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(projectId))
        {
            var projectMatch = _store.ListBrowserSessions(projectId, threadId: null).FirstOrDefault(IsUnderUserControl);
            if (projectMatch is not null)
                return projectMatch;
        }

        return null;
    }

    internal BrowserSessionRecord PrepareReusableSession(BrowserSessionRecord existing)
    {
        if (_sessions.TryGetValue(existing.Id, out var handle) && !handle.IsTakeoverActive)
        {
            handle.ClearTakeoverAndAbortState();
        }

        if (existing.Status == BrowserSessionStatus.Stopped)
        {
            var reconnected = _store.UpsertBrowserSession(existing with
            {
                Status = BrowserSessionStatus.Connected,
                LastErrorCode = null,
                LastErrorMessage = null,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            NotifySessionUpdated(reconnected);
            return reconnected;
        }

        return existing;
    }

    // ==================== Launch & Attach ====================

    public async Task<BrowserSessionRecord> LaunchOrAttachAsync(
        string? projectId = null,
        string? threadId = null,
        string? profileName = null,
        string? cdpEndpointUrl = null,
        int? cdpPort = null,
        string? browserExecutablePath = null,
        string? initialUrl = null,
        bool headless = false,
        bool useLoopbackFixture = false,
        bool attachOnly = false,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        string effectiveSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? $"bsess_{Guid.NewGuid():N}"
            : sessionId.Trim();
        string? normProjectId = NormalizeNullable(projectId);
        string? normThreadId = NormalizeNullable(threadId);
        string effectiveProfileName = string.IsNullOrWhiteSpace(profileName) ? "default" : profileName.Trim();
        string safeProfileId = ConnectorFormatters.SanitizeSlug(effectiveProfileName, "default");

        if (_sessions.TryRemove(effectiveSessionId, out var priorHandle))
        {
            await priorHandle.DisposeAsync().ConfigureAwait(false);
        }

        string baseUserDataDir = Path.GetFullPath(Path.Combine(_store.ProfileDirectory, "browser-profiles", safeProfileId));
        if (_sessions.Values.Any(h => !h.IsClosed && ScopedFileExplorer.PathsEqual(h.UserDataDir, baseUserDataDir)))
        {
            string shortSuffix = effectiveSessionId.Length > 8 ? effectiveSessionId[^8..] : effectiveSessionId;
            baseUserDataDir = Path.GetFullPath(Path.Combine(_store.ProfileDirectory, "browser-profiles", $"{safeProfileId}_{shortSuffix}"));
        }
        Directory.CreateDirectory(baseUserDataDir);

        IBrowserCdpTransport transport = _transportFactory();
        LaunchedBrowserProcess? launchedProcess = null;
        LoopbackBrowserCdpFixture? ownedFixture = null;
        bool isManagedProcess;
        string endpointUrl;
        int port;
        string exeDisplay;

        try
        {
            bool shouldAttachExisting = attachOnly || !string.IsNullOrWhiteSpace(cdpEndpointUrl);
            if (shouldAttachExisting)
            {
                string rawAttachEndpoint = !string.IsNullOrWhiteSpace(cdpEndpointUrl)
                    ? cdpEndpointUrl.Trim()
                    : cdpPort is > 0
                        ? string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{cdpPort.Value}")
                        : throw new WorkspaceValidationException("invalid_argument", "cdpEndpointUrl or cdpPort is required when attaching to a browser session.");

                var validatedUri = BrowserCdpClient.ValidateAndNormalizeLoopbackHttpEndpoint(rawAttachEndpoint);
                endpointUrl = validatedUri.GetLeftPart(UriPartial.Authority);
                port = validatedUri.Port;
                isManagedProcess = false;
                exeDisplay = "attached-cdp";
            }
            else if (useLoopbackFixture)
            {
                ownedFixture = await LoopbackBrowserCdpFixture.StartAsync(ct).ConfigureAwait(false);
                endpointUrl = ownedFixture.EndpointBaseUrl;
                port = ownedFixture.Port;
                isManagedProcess = true;
                exeDisplay = "loopback-cdp-fixture";
            }
            else
            {
                launchedProcess = await BrowserCdpClient.LaunchDedicatedBrowserProcessAsync(
                    storeProfileDirectory: _store.ProfileDirectory,
                    profileName: effectiveProfileName,
                    explicitExecutablePath: browserExecutablePath,
                    explicitPort: cdpPort,
                    headless: headless,
                    userDataDirOverride: baseUserDataDir,
                    readyTimeoutMs: BrowserCdpClient.DefaultStartupReadyTimeoutMs,
                    ct: ct).ConfigureAwait(false);

                endpointUrl = launchedProcess.EndpointBaseUrl;
                port = launchedProcess.Port;
                isManagedProcess = true;
                exeDisplay = launchedProcess.ExecutablePath;
            }

            var tabs = await transport.ListTabsAsync(endpointUrl, ct).ConfigureAwait(false);
            BrowserTabInfo activeTab;
            if (tabs.Count == 0)
            {
                string startUrl = NormalizeNavigationUrl(initialUrl ?? "about:blank", endpointUrl, allowRelativeToEndpoint: ownedFixture is not null);
                activeTab = await transport.OpenNewTabAsync(endpointUrl, startUrl, ct).ConfigureAwait(false);
            }
            else
            {
                activeTab = tabs.FirstOrDefault(static t => t.IsActive) ?? tabs[0];
            }

            if (!string.IsNullOrWhiteSpace(activeTab.WebSocketDebuggerUrl))
            {
                await transport.ConnectTabWebSocketAsync(activeTab.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(initialUrl) &&
                !string.Equals(initialUrl.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(activeTab.Url, initialUrl.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                string navTarget = NormalizeNavigationUrl(initialUrl, endpointUrl, allowRelativeToEndpoint: true);
                _ = await transport.SendCdpCommandAsync("Page.navigate", new { url = navTarget }, ct).ConfigureAwait(false);
                await WaitForPageReadyBestEffortAsync(transport, ct).ConfigureAwait(false);
            }

            var handle = new ActiveBrowserSessionHandle(
                effectiveSessionId,
                baseUserDataDir,
                endpointUrl,
                transport,
                launchedProcess,
                ownedFixture,
                headless);
            handle.ActiveTabId = activeTab.TabId;
            _sessions[effectiveSessionId] = handle;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var initialRecord = _store.UpsertBrowserSession(new BrowserSessionRecord(
                Id: effectiveSessionId,
                ProjectId: normProjectId,
                ThreadId: normThreadId,
                ProfileName: effectiveProfileName,
                UserDataDir: baseUserDataDir,
                BrowserExecutable: exeDisplay,
                CdpEndpointUrl: endpointUrl,
                CdpPort: port,
                BrowserPid: launchedProcess?.Pid,
                IsManagedProcess: isManagedProcess,
                Status: BrowserSessionStatus.Connected,
                ActiveTabId: activeTab.TabId,
                ActiveUrl: activeTab.Url,
                ActiveTitle: activeTab.Title,
                TakeoverReason: null,
                PendingApprovalId: null,
                PendingSubmissionJson: null,
                LastSnapshotPngRelPath: null,
                LastSnapshotSha256: null,
                LastErrorCode: null,
                LastErrorMessage: null,
                CreatedUtc: now,
                UpdatedUtc: now));

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                initialRecord,
                captureScreenshot: true,
                recordNavigationKind: string.IsNullOrWhiteSpace(initialUrl) ? "session_open" : "navigate",
                ct: ct).ConfigureAwait(false);

            var updated = _store.RequireBrowserSession(effectiveSessionId);
            _ = inspection;
            NotifySessionUpdated(updated);
            return updated;
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            launchedProcess?.Dispose();
            if (ownedFixture is not null)
                await ownedFixture.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<BrowserSessionRecord> GetSessionStatusAsync(string sessionId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var record = _store.RequireBrowserSession(sessionId);
        if (_sessions.TryGetValue(record.Id, out var handle) &&
            handle.LaunchedProcess is { IsAlive: false } &&
            record.Status is BrowserSessionStatus.Connected or BrowserSessionStatus.TakeoverActive)
        {
            record = _store.UpsertBrowserSession(record with
            {
                Status = BrowserSessionStatus.Disconnected,
                LastErrorCode = "browser_process_exited",
                LastErrorMessage = "Managed Chromium/Edge process has exited.",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            NotifySessionUpdated(record);
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return record;
    }

    // ==================== Tab Management & Navigation History ====================

    public async Task<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(string sessionId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: true, ct).ConfigureAwait(false);
        var tabs = await handle.Transport.ListTabsAsync(record.CdpEndpointUrl, ct).ConfigureAwait(false);
        string? activeId = record.ActiveTabId ?? handle.ActiveTabId;

        return tabs
            .Select(t => t with { IsActive = string.Equals(t.TabId, activeId, StringComparison.OrdinalIgnoreCase) })
            .ToArray();
    }

    public async Task<BrowserTabInfo> OpenTabAsync(string sessionId, string? url, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        string targetUrl = NormalizeNavigationUrl(url ?? "about:blank", record.CdpEndpointUrl, allowRelativeToEndpoint: true);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureAgentControlPermitted(_store.RequireBrowserSession(record.Id), handle);

            var createdTab = await handle.Transport.OpenNewTabAsync(record.CdpEndpointUrl, targetUrl, ct).ConfigureAwait(false);
            handle.ActiveTabId = createdTab.TabId;

            if (!string.IsNullOrWhiteSpace(createdTab.WebSocketDebuggerUrl))
            {
                await handle.Transport.ConnectTabWebSocketAsync(createdTab.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
                await WaitForPageReadyBestEffortAsync(handle.Transport, ct).ConfigureAwait(false);
            }

            var updatedRec = _store.UpsertBrowserSession(record with
            {
                ActiveTabId = createdTab.TabId,
                ActiveUrl = createdTab.Url,
                ActiveTitle = createdTab.Title,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                updatedRec,
                captureScreenshot: true,
                recordNavigationKind: "new_tab",
                ct: ct).ConfigureAwait(false);

            var finalRec = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalRec);
            return createdTab with
            {
                Url = inspection.Url,
                Title = inspection.Title,
                IsActive = true
            };
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserSessionRecord> SelectTabAsync(string sessionId, string tabId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(tabId))
            throw new WorkspaceValidationException("invalid_argument", "Browser tab ID is required.");

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        string trimmedTabId = tabId.Trim();
        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureAgentControlPermitted(_store.RequireBrowserSession(record.Id), handle);

            var tabs = await handle.Transport.ListTabsAsync(record.CdpEndpointUrl, ct).ConfigureAwait(false);
            var target = tabs.FirstOrDefault(t => string.Equals(t.TabId, trimmedTabId, StringComparison.OrdinalIgnoreCase))
                ?? throw new WorkspaceNotFoundException("tab_not_found", $"Browser tab '{trimmedTabId}' was not found in session '{record.Id}'.");

            await handle.Transport.ActivateTabAsync(record.CdpEndpointUrl, target.TabId, ct).ConfigureAwait(false);
            handle.ActiveTabId = target.TabId;

            if (!string.IsNullOrWhiteSpace(target.WebSocketDebuggerUrl))
            {
                await handle.Transport.ConnectTabWebSocketAsync(target.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
            }

            var updated = _store.UpsertBrowserSession(record with
            {
                ActiveTabId = target.TabId,
                ActiveUrl = target.Url,
                ActiveTitle = target.Title,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            _ = await InspectAndPersistSnapshotInternalAsync(
                handle,
                updated,
                captureScreenshot: true,
                recordNavigationKind: "tab_switch",
                ct: ct).ConfigureAwait(false);

            var finalRec = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalRec);
            return finalRec;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserSessionRecord> CloseTabAsync(string sessionId, string tabId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(tabId))
            throw new WorkspaceValidationException("invalid_argument", "Browser tab ID is required.");

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        string trimmedTabId = tabId.Trim();
        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await handle.Transport.CloseTabAsync(record.CdpEndpointUrl, trimmedTabId, ct).ConfigureAwait(false);
            var remaining = await handle.Transport.ListTabsAsync(record.CdpEndpointUrl, ct).ConfigureAwait(false);

            if (remaining.Count == 0)
            {
                var blank = await handle.Transport.OpenNewTabAsync(record.CdpEndpointUrl, "about:blank", ct).ConfigureAwait(false);
                remaining = [blank];
            }

            var nextActive = remaining.FirstOrDefault(t => string.Equals(t.TabId, record.ActiveTabId, StringComparison.OrdinalIgnoreCase))
                             ?? remaining[0];
            handle.ActiveTabId = nextActive.TabId;
            if (!string.IsNullOrWhiteSpace(nextActive.WebSocketDebuggerUrl))
            {
                await handle.Transport.ConnectTabWebSocketAsync(nextActive.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
            }

            var updated = _store.UpsertBrowserSession(record with
            {
                ActiveTabId = nextActive.TabId,
                ActiveUrl = nextActive.Url,
                ActiveTitle = nextActive.Title,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            _ = await InspectAndPersistSnapshotInternalAsync(handle, updated, captureScreenshot: true, recordNavigationKind: null, ct: ct)
                .ConfigureAwait(false);

            var finalRec = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalRec);
            return finalRec;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public IReadOnlyList<BrowserNavigationEntryRecord> ListNavigationHistory(
        string sessionId,
        string? tabId = null,
        int limit = 100) =>
        _store.ListBrowserNavigationHistory(sessionId, tabId, limit);

    // ==================== Navigation, History & Inspection ====================

    public async Task<BrowserPageInspection> NavigateAsync(
        string sessionId,
        string url,
        string? taskId = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(url))
            throw new WorkspaceValidationException("invalid_argument", "Navigation URL is required.");

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        string baseRef = !string.IsNullOrWhiteSpace(record.ActiveUrl) && !string.Equals(record.ActiveUrl, "about:blank", StringComparison.OrdinalIgnoreCase)
            ? record.ActiveUrl
            : record.CdpEndpointUrl;
        string normalizedUrl = NormalizeNavigationUrl(url, baseRef, allowRelativeToEndpoint: true);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);
            handle.LastTaskId = NormalizeNullable(taskId) ?? handle.LastTaskId;

            var navResp = await handle.Transport.SendCdpCommandAsync("Page.navigate", new { url = normalizedUrl }, ct).ConfigureAwait(false);
            if (navResp.ValueKind == JsonValueKind.Object &&
                navResp.TryGetProperty("errorText", out var errProp) &&
                errProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(errProp.GetString()))
            {
                throw new WorkspaceValidationException("browser_navigation_failed", $"Navigation to '{normalizedUrl}' failed: {errProp.GetString()}");
            }

            await WaitForPageReadyBestEffortAsync(handle.Transport, ct).ConfigureAwait(false);

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: true,
                recordNavigationKind: "navigate",
                ct: ct).ConfigureAwait(false);

            NotifySessionUpdated(_store.RequireBrowserSession(record.Id));
            return inspection;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserPageInspection> NavigateHistoryAsync(
        string sessionId,
        string directionOrEntryId,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(directionOrEntryId))
            throw new WorkspaceValidationException("invalid_argument", "History direction ('back' or 'forward') or entry ID is required.");

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        string directive = directionOrEntryId.Trim();
        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);

            var histJson = await handle.Transport.SendCdpCommandAsync("Page.getNavigationHistory", null, ct).ConfigureAwait(false);
            int currentIndex = histJson.TryGetProperty("currentIndex", out var ciProp) && ciProp.TryGetInt32(out int ci) ? ci : -1;
            var cdpEntries = new List<(int Id, string Url, string Title)>();

            if (histJson.TryGetProperty("entries", out var entriesArr) && entriesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in entriesArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;
                    int eid = item.TryGetProperty("id", out var idP) && idP.TryGetInt32(out int parsedId) ? parsedId : -1;
                    string eurl = GetJsonString(item, "url") ?? "";
                    string etitle = GetJsonString(item, "title") ?? "";
                    if (eid >= 0)
                        cdpEntries.Add((eid, eurl, etitle));
                }
            }

            string transitionKind;
            int? targetCdpEntryId = null;
            string? fallbackUrl = null;

            if (string.Equals(directive, "back", StringComparison.OrdinalIgnoreCase))
            {
                transitionKind = "history_back";
                if (currentIndex > 0 && currentIndex - 1 < cdpEntries.Count)
                {
                    targetCdpEntryId = cdpEntries[currentIndex - 1].Id;
                }
                else
                {
                    throw new WorkspaceValidationException("navigation_history_boundary", "Cannot navigate back: browser tab is already at the earliest history entry.");
                }
            }
            else if (string.Equals(directive, "forward", StringComparison.OrdinalIgnoreCase))
            {
                transitionKind = "history_forward";
                if (currentIndex >= 0 && currentIndex + 1 < cdpEntries.Count)
                {
                    targetCdpEntryId = cdpEntries[currentIndex + 1].Id;
                }
                else
                {
                    throw new WorkspaceValidationException("navigation_history_boundary", "Cannot navigate forward: browser tab is already at the latest history entry.");
                }
            }
            else
            {
                transitionKind = "history_jump";
                if (int.TryParse(directive, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numericId))
                {
                    int matchedIdx = cdpEntries.FindIndex(e => e.Id == numericId);
                    if (matchedIdx >= 0)
                        targetCdpEntryId = cdpEntries[matchedIdx].Id;
                }

                if (targetCdpEntryId is null)
                {
                    var dbHistory = _store.ListBrowserNavigationHistory(latestRecord.Id, latestRecord.ActiveTabId, 500);
                    var dbMatch = dbHistory.FirstOrDefault(h => string.Equals(h.Id, directive, StringComparison.OrdinalIgnoreCase));
                    if (dbMatch is not null)
                    {
                        int cdpMatch = cdpEntries.FindLastIndex(e => string.Equals(e.Url, dbMatch.Url, StringComparison.OrdinalIgnoreCase));
                        if (cdpMatch >= 0)
                            targetCdpEntryId = cdpEntries[cdpMatch].Id;
                        else
                            fallbackUrl = dbMatch.Url;
                    }
                }

                if (targetCdpEntryId is null && fallbackUrl is null)
                {
                    throw new WorkspaceNotFoundException("history_entry_not_found", $"Browser navigation history entry '{directive}' was not found.");
                }
            }

            if (targetCdpEntryId is { } cdpId)
            {
                _ = await handle.Transport.SendCdpCommandAsync("Page.navigateToHistoryEntry", new { entryId = cdpId }, ct).ConfigureAwait(false);
            }
            else if (fallbackUrl is not null)
            {
                _ = await handle.Transport.SendCdpCommandAsync("Page.navigate", new { url = fallbackUrl }, ct).ConfigureAwait(false);
            }

            await WaitForPageReadyBestEffortAsync(handle.Transport, ct).ConfigureAwait(false);

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: true,
                recordNavigationKind: transitionKind,
                ct: ct).ConfigureAwait(false);

            NotifySessionUpdated(_store.RequireBrowserSession(record.Id));
            return inspection;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserPageInspection> InspectPageAsync(
        string sessionId,
        bool captureScreenshot = true,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: captureScreenshot,
                recordNavigationKind: null,
                ct: ct).ConfigureAwait(false);

            NotifySessionUpdated(_store.RequireBrowserSession(record.Id));
            return inspection;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public Task<BrowserScreenshotResult> CaptureScreenshotAsync(string sessionId, CancellationToken ct = default) =>
        CaptureScreenshotAsync(sessionId, fullPage: false, allowPausedUserPreview: false, ct);

    public Task<BrowserScreenshotResult> CaptureScreenshotAsync(
        string sessionId,
        bool fullPage,
        CancellationToken ct = default) =>
        CaptureScreenshotAsync(sessionId, fullPage, allowPausedUserPreview: false, ct);

    public async Task<BrowserScreenshotResult> CaptureScreenshotAsync(
        string sessionId,
        bool fullPage,
        bool allowPausedUserPreview,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: allowPausedUserPreview, ct).ConfigureAwait(false);
        if (!allowPausedUserPreview)
        {
            EnsureAgentControlPermitted(record, handle);
        }

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            if (!allowPausedUserPreview)
            {
                EnsureAgentControlPermitted(latestRecord, handle);
            }

            var (pngBytes, relPath, sha256, width, height) = await CaptureRawScreenshotAndSaveAsync(handle.Transport, fullPage, ct)
                .ConfigureAwait(false);

            var updated = _store.UpsertBrowserSession(latestRecord with
            {
                LastSnapshotPngRelPath = relPath,
                LastSnapshotSha256 = sha256,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            NotifySessionUpdated(updated);

            return new BrowserScreenshotResult(
                SessionId: updated.Id,
                TabId: updated.ActiveTabId ?? handle.ActiveTabId ?? "tab_1",
                Url: updated.ActiveUrl,
                Title: updated.ActiveTitle,
                PngBytes: pngBytes,
                RelativePath: relPath,
                Sha256: sha256,
                WidthPx: width,
                HeightPx: height);
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    // ==================== Interactive Actions, Sensitive Handoff & Consequential Gate ====================

    public async Task<BrowserActionOutcome> ClickAsync(
        string sessionId,
        string? refId = null,
        string? selector = null,
        string button = "left",
        string? taskId = null,
        string? stepId = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(refId) && string.IsNullOrWhiteSpace(selector))
            throw new WorkspaceValidationException("invalid_argument", "Either refId or selector is required for browser_click.");

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);
            handle.LastTaskId = NormalizeNullable(taskId) ?? handle.LastTaskId;

            // Pre-check target for sensitive handoff OR consequential submission
            string previewScript = BuildPreviewSubmitScript(refId, selector);
            var previewEval = await EvaluateJsObjectAsync(handle.Transport, previewScript, ct).ConfigureAwait(false);

            if (!(GetJsonBool(previewEval, "found") ?? false))
            {
                throw new WorkspaceNotFoundException(
                    "element_not_found",
                    $"Browser element '{refId ?? selector}' was not found on '{latestRecord.ActiveUrl}'.");
            }

            string targetKind = GetJsonString(previewEval, "kind") ?? "benign";
            if (string.Equals(targetKind, "sensitive", StringComparison.OrdinalIgnoreCase))
            {
                var sensKind = M8AutomationFormatters.ParseBrowserSensitiveKind(GetJsonString(previewEval, "sensitiveKind") ?? "signin");
                string sensReason = GetJsonString(previewEval, "sensitiveReason")
                    ?? $"Sensitive {M8AutomationFormatters.FormatBrowserSensitiveKind(sensKind)} page requires manual user completion.";
                return await PauseForSensitiveHandoffInternalAsync(
                    handle,
                    latestRecord,
                    "click",
                    sensKind,
                    sensReason,
                    taskId,
                    stepId,
                    ct).ConfigureAwait(false);
            }

            if (string.Equals(targetKind, "consequential", StringComparison.OrdinalIgnoreCase))
            {
                return await PauseForConsequentialSubmissionInternalAsync(
                    handle,
                    latestRecord,
                    "click",
                    previewEval,
                    refId,
                    selector,
                    taskId,
                    stepId,
                    ct).ConfigureAwait(false);
            }

            // Benign interactive click
            string clickScript = BuildClickNowScript(refId, selector, button);
            var clickRes = await EvaluateJsObjectAsync(handle.Transport, clickScript, ct).ConfigureAwait(false);
            bool navigated = GetJsonBool(clickRes, "navigated") ?? false;
            await Task.Delay(80, ct).ConfigureAwait(false);
            await WaitForPageReadyBestEffortAsync(handle.Transport, ct).ConfigureAwait(false);

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: true,
                recordNavigationKind: navigated ? "click_navigate" : null,
                ct: ct).ConfigureAwait(false);

            var finalSession = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalSession);
            string clickedName = GetJsonString(previewEval, "name") ?? (refId ?? selector ?? "element");
            return new BrowserActionOutcome(
                Ok: true,
                Action: "click",
                Session: finalSession,
                Summary: $"Clicked '{clickedName}' on '{inspection.Url}'.",
                Inspection: inspection);
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserActionOutcome> TypeAsync(
        string sessionId,
        string text,
        string? refId = null,
        string? selector = null,
        bool clearFirst = false,
        bool pressEnter = false,
        string? taskId = null,
        string? stepId = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(text);

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        using var inputRegistration = handle.BeginCancellableInput(ct, out CancellationToken linkedInputCt);

        await handle.ActionGate.WaitAsync(linkedInputCt).ConfigureAwait(false);
        int typedChars = 0;
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);
            handle.LastTaskId = NormalizeNullable(taskId) ?? handle.LastTaskId;

            string focusScript = BuildFocusTargetScript(refId, selector, clearFirst);
            var focusEval = await EvaluateJsObjectAsync(handle.Transport, focusScript, linkedInputCt).ConfigureAwait(false);

            if (GetJsonBool(focusEval, "isSensitive") ?? false)
            {
                var sensKind = M8AutomationFormatters.ParseBrowserSensitiveKind(GetJsonString(focusEval, "sensitiveKind") ?? "signin");
                string sensReason = GetJsonString(focusEval, "sensitiveReason")
                    ?? $"Sensitive {M8AutomationFormatters.FormatBrowserSensitiveKind(sensKind)} field requires manual user entry.";
                return await PauseForSensitiveHandoffInternalAsync(
                    handle,
                    latestRecord,
                    "type",
                    sensKind,
                    sensReason,
                    taskId,
                    stepId,
                    CancellationToken.None).ConfigureAwait(false);
            }

            if (!(GetJsonBool(focusEval, "found") ?? false))
            {
                throw new WorkspaceNotFoundException(
                    "element_not_found",
                    $"Browser input '{refId ?? selector ?? "(focused)"}' was not found on '{latestRecord.ActiveUrl}'.");
            }

            bool isConsequentialForm = GetJsonBool(focusEval, "isConsequentialForm") ?? false;
            string effectiveText = (pressEnter && !isConsequentialForm) ? text + "\n" : text;

            string? abortReason;
            (typedChars, abortReason) = await BrowserCdpClient.TypeTextOverCdpDetailedAsync(
                handle.Transport,
                effectiveText,
                () => handle.CheckImmediateAbortReason(),
                linkedInputCt).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(abortReason))
            {
                return BuildHaltedInputOutcome(handle, record.Id, typedChars, text.Length, abortReason);
            }

            if (pressEnter && isConsequentialForm)
            {
                string previewScript = BuildPreviewSubmitScript(null, null);
                var previewEval = await EvaluateJsObjectAsync(handle.Transport, previewScript, linkedInputCt).ConfigureAwait(false);
                if (string.Equals(GetJsonString(previewEval, "kind"), "consequential", StringComparison.OrdinalIgnoreCase))
                {
                    return await PauseForConsequentialSubmissionInternalAsync(
                        handle,
                        latestRecord,
                        "type_submit",
                        previewEval,
                        null,
                        GetJsonString(previewEval, "targetSelector"),
                        taskId,
                        stepId,
                        linkedInputCt,
                        charactersTyped: typedChars).ConfigureAwait(false);
                }
            }

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: true,
                recordNavigationKind: null,
                ct: linkedInputCt).ConfigureAwait(false);

            var finalSession = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalSession);
            string fieldLabel = GetJsonString(focusEval, "name") ?? (refId ?? selector ?? "input");

            return new BrowserActionOutcome(
                Ok: true,
                Action: "type",
                Session: finalSession,
                Summary: $"Typed {typedChars} character(s) into '{fieldLabel}'.",
                Inspection: inspection,
                CharactersTyped: typedChars);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            string reason = handle.CheckImmediateAbortReason() ?? "browser_input_stopped";
            return BuildHaltedInputOutcome(handle, record.Id, typedChars, text.Length, reason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (typedChars < text.Length)
            {
                _ = BuildHaltedInputOutcome(handle, record.Id, typedChars, text.Length, "cancellation_requested");
            }

            throw;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserActionOutcome> FillFormAsync(
        string sessionId,
        IReadOnlyDictionary<string, string> fields,
        bool submit = false,
        string? taskId = null,
        string? stepId = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
            throw new WorkspaceValidationException("invalid_argument", "At least one field entry is required for browser_fill_form.");

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);
            handle.LastTaskId = NormalizeNullable(taskId) ?? handle.LastTaskId;

            string fillScript = BuildFillFieldsScript(fields);
            var fillEval = await EvaluateJsObjectAsync(handle.Transport, fillScript, ct).ConfigureAwait(false);

            if (GetJsonBool(fillEval, "isSensitive") ?? false)
            {
                var sensKind = M8AutomationFormatters.ParseBrowserSensitiveKind(GetJsonString(fillEval, "sensitiveKind") ?? "signin");
                string sensReason = GetJsonString(fillEval, "sensitiveReason")
                    ?? $"Sensitive {M8AutomationFormatters.FormatBrowserSensitiveKind(sensKind)} form requires manual user completion.";
                return await PauseForSensitiveHandoffInternalAsync(
                    handle,
                    latestRecord,
                    "fill_form",
                    sensKind,
                    sensReason,
                    taskId,
                    stepId,
                    ct).ConfigureAwait(false);
            }

            if (!(GetJsonBool(fillEval, "ok") ?? false))
            {
                string err = GetJsonString(fillEval, "error") ?? "Failed to populate browser form fields.";
                throw new WorkspaceValidationException("form_fill_failed", err);
            }

            int filledCount = GetJsonInt(fillEval, "filledCount") ?? fields.Count;
            string? submitSelector = GetJsonString(fillEval, "submitSelector");

            if (submit)
            {
                string previewScript = BuildPreviewSubmitScript(null, submitSelector);
                var previewEval = await EvaluateJsObjectAsync(handle.Transport, previewScript, ct).ConfigureAwait(false);
                string kind = GetJsonString(previewEval, "kind") ?? "benign";

                if (string.Equals(kind, "sensitive", StringComparison.OrdinalIgnoreCase))
                {
                    var sensKind = M8AutomationFormatters.ParseBrowserSensitiveKind(GetJsonString(previewEval, "sensitiveKind") ?? "signin");
                    string sensReason = GetJsonString(previewEval, "sensitiveReason") ?? "Form submission requires manual user sign-in.";
                    return await PauseForSensitiveHandoffInternalAsync(
                        handle, latestRecord, "fill_form", sensKind, sensReason, taskId, stepId, ct).ConfigureAwait(false);
                }

                if (string.Equals(kind, "consequential", StringComparison.OrdinalIgnoreCase))
                {
                    return await PauseForConsequentialSubmissionInternalAsync(
                        handle,
                        latestRecord,
                        "fill_form",
                        previewEval,
                        null,
                        GetJsonString(previewEval, "targetSelector") ?? submitSelector,
                        taskId,
                        stepId,
                        ct).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(submitSelector))
                {
                    _ = await EvaluateJsObjectAsync(handle.Transport, BuildClickNowScript(null, submitSelector, "left"), ct).ConfigureAwait(false);
                    await Task.Delay(80, ct).ConfigureAwait(false);
                    await WaitForPageReadyBestEffortAsync(handle.Transport, ct).ConfigureAwait(false);
                }
            }

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: true,
                recordNavigationKind: submit ? "form_submit" : null,
                ct: ct).ConfigureAwait(false);

            var finalSession = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalSession);
            return new BrowserActionOutcome(
                Ok: true,
                Action: "fill_form",
                Session: finalSession,
                Summary: $"Populated {filledCount} form field(s) on '{inspection.Url}'.",
                Inspection: inspection);
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserActionOutcome> ScrollAsync(
        string sessionId,
        int deltaX = 0,
        int deltaY = 0,
        string? direction = null,
        string? selector = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: false, ct).ConfigureAwait(false);
        EnsureAgentControlPermitted(record, handle);

        if (deltaX == 0 && deltaY == 0 && string.IsNullOrWhiteSpace(direction))
        {
            deltaY = 320;
        }

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            EnsureAgentControlPermitted(latestRecord, handle);

            string scrollScript = BuildScrollScript(deltaX, deltaY, direction, selector);
            var scrollRes = await EvaluateJsObjectAsync(handle.Transport, scrollScript, ct).ConfigureAwait(false);
            int scrollY = GetJsonInt(scrollRes, "scrollY") ?? 0;

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                latestRecord,
                captureScreenshot: true,
                recordNavigationKind: null,
                ct: ct).ConfigureAwait(false);

            var finalSession = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalSession);
            return new BrowserActionOutcome(
                Ok: true,
                Action: "scroll",
                Session: finalSession,
                Summary: $"Scrolled '{inspection.Url}' (scrollY={scrollY}).",
                Inspection: inspection);
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    // ==================== Manual Takeover, Resume & Submission Approval/Denial ====================

    public Task<BrowserSessionRecord> TakeOverAsync(
        string sessionId,
        string? reason = null,
        CancellationToken ct = default) =>
        TakeOverAsync(sessionId, reason, focusWindow: false, ct);

    public async Task<BrowserSessionRecord> TakeOverAsync(
        string sessionId,
        string? reason,
        bool focusWindow,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var existing = _store.RequireBrowserSession(sessionId);
        if (existing.Status == BrowserSessionStatus.Disconnected)
        {
            throw new WorkspaceValidationException("browser_session_disconnected", $"Browser session '{existing.Id}' is disconnected.");
        }

        string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Manual browser takeover activated by user." : reason.Trim();

        // Cancel active CDP input IMMEDIATELY without waiting on ActionGate so mid-word typing halts instantaneously!
        if (_sessions.TryGetValue(existing.Id, out var handle))
        {
            handle.ActivateTakeoverImmediately(effectiveReason);
        }

        var updated = _store.UpsertBrowserSession(existing with
        {
            Status = BrowserSessionStatus.TakeoverActive,
            TakeoverReason = effectiveReason,
            LastErrorCode = "browser_takeover_active",
            LastErrorMessage = effectiveReason,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        NotifySessionUpdated(updated);
        if (focusWindow)
        {
            _ = await FocusBrowserWindowAsync(updated.Id, ct).ConfigureAwait(false);
        }

        return updated;
    }

    public async Task<bool> FocusBrowserWindowAsync(string sessionId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        var record = _store.GetBrowserSession(sessionId.Trim());
        if (record is null || record.Status == BrowserSessionStatus.Disconnected)
            return false;

        _sessions.TryGetValue(record.Id, out var handle);
        if (handle is { Headless: true })
            return false;

        bool cdpBroughtToFront = false;
        if (handle is { IsClosed: false } && handle.Transport.IsConnected)
        {
            try
            {
                _ = await handle.Transport.SendCdpCommandAsync("Page.bringToFront", new { }, ct).ConfigureAwait(false);
                cdpBroughtToFront = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }

        bool winFocused = false;
        if (OperatingSystem.IsWindows() && handle?.OwnedFixture is null)
        {
            try
            {
                var uia = new WindowsUiaBackend();
                var windows = uia.ListTopLevelWindows(includeMinimized: true);
                UiaWindowSummary? match = null;

                if (record.BrowserPid is > 0)
                {
                    match = windows.FirstOrDefault(w =>
                        w.ProcessId == record.BrowserPid.Value &&
                        !WindowsUiaBackend.IsBlockedSecuritySurface(w.ProcessName, w.ExecutablePath, w.ClassName, w.WindowTitle) &&
                        !WindowsUiaBackend.IsKittexOwnApplicationProcess(w.ProcessId, w.ProcessName, w.ExecutablePath));
                }

                if (match is null && !string.IsNullOrWhiteSpace(record.ActiveTitle))
                {
                    match = windows.FirstOrDefault(w =>
                        IsChromiumBrowserProcessName(w.ProcessName) &&
                        w.WindowTitle.Contains(record.ActiveTitle, StringComparison.OrdinalIgnoreCase) &&
                        !WindowsUiaBackend.IsBlockedSecuritySurface(w.ProcessName, w.ExecutablePath, w.ClassName, w.WindowTitle));
                }

                if (match is null && record.BrowserPid is > 0 && !string.IsNullOrWhiteSpace(record.BrowserExecutable))
                {
                    string exeStem = Path.GetFileNameWithoutExtension(record.BrowserExecutable);
                    if (!string.IsNullOrWhiteSpace(exeStem))
                    {
                        match = windows.FirstOrDefault(w =>
                            string.Equals(Path.GetFileNameWithoutExtension(w.ProcessName), exeStem, StringComparison.OrdinalIgnoreCase) &&
                            !WindowsUiaBackend.IsBlockedSecuritySurface(w.ProcessName, w.ExecutablePath, w.ClassName, w.WindowTitle));
                    }
                }

                if (match is { HwndValue: not 0 })
                {
                    winFocused = WindowsDesktopAndCaptureBackend.TryActivateWindowHandle((nint)match.HwndValue);
                }
            }
            catch
            {
            }
        }

        return cdpBroughtToFront || winFocused;
    }

    private static bool IsChromiumBrowserProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string stem = Path.GetFileNameWithoutExtension(processName.Trim());
        return stem.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("chromium", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("brave", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<BrowserSessionRecord> ResumeAsync(string sessionId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: true, ct).ConfigureAwait(false);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            handle.ClearTakeoverAndAbortState();

            var latestRecord = _store.RequireBrowserSession(record.Id);
            if (!string.IsNullOrWhiteSpace(latestRecord.PendingApprovalId) &&
                _store.GetWorkApproval(latestRecord.PendingApprovalId) is { Status: WorkApprovalStatus.Pending } pendingApp &&
                pendingApp.RequestIdKey.StartsWith("browser_handoff:", StringComparison.OrdinalIgnoreCase))
            {
                if (_coordinator is not null)
                    _ = _coordinator.DecideApproval(pendingApp.Id, CodexApprovalDecision.Accept);
                else
                    _ = _store.ResolveWorkApproval(pendingApp.Id, CodexApprovalDecision.Accept);
            }

            // Re-query live CDP tab list, active tab, current URL, title, DOM summary, and screenshot
            var tabs = await handle.Transport.ListTabsAsync(latestRecord.CdpEndpointUrl, ct).ConfigureAwait(false);
            if (tabs.Count == 0)
            {
                var opened = await handle.Transport.OpenNewTabAsync(latestRecord.CdpEndpointUrl, "about:blank", ct).ConfigureAwait(false);
                tabs = [opened];
            }

            var activeTab = tabs.FirstOrDefault(t => string.Equals(t.TabId, latestRecord.ActiveTabId, StringComparison.OrdinalIgnoreCase))
                            ?? tabs.FirstOrDefault(static t => t.IsActive)
                            ?? tabs[0];
            handle.ActiveTabId = activeTab.TabId;

            if (!string.IsNullOrWhiteSpace(activeTab.WebSocketDebuggerUrl))
            {
                await handle.Transport.ConnectTabWebSocketAsync(activeTab.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
            }

            var resumedRecord = _store.UpsertBrowserSession(latestRecord with
            {
                Status = BrowserSessionStatus.Connected,
                ActiveTabId = activeTab.TabId,
                ActiveUrl = activeTab.Url,
                ActiveTitle = activeTab.Title,
                TakeoverReason = null,
                PendingApprovalId = latestRecord.Status == BrowserSessionStatus.AwaitingUserHandoff ? null : latestRecord.PendingApprovalId,
                LastErrorCode = null,
                LastErrorMessage = null,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            _ = await InspectAndPersistSnapshotInternalAsync(
                handle,
                resumedRecord,
                captureScreenshot: true,
                recordNavigationKind: "resume_from_user",
                ct: ct).ConfigureAwait(false);

            var finalRec = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalRec);
            return finalRec;
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public async Task<BrowserActionOutcome> ApproveSubmissionAsync(
        string sessionId,
        string? grantId = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        _ = grantId;

        var (record, handle) = await RequireConnectedHandleAsync(sessionId, allowWhenPausedOrTakeover: true, ct).ConfigureAwait(false);

        await handle.ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var latestRecord = _store.RequireBrowserSession(record.Id);
            if (string.IsNullOrWhiteSpace(latestRecord.PendingSubmissionJson))
            {
                if (latestRecord.Status == BrowserSessionStatus.Connected)
                {
                    return new BrowserActionOutcome(
                        Ok: true,
                        Action: "approve_submission",
                        Session: latestRecord,
                        Summary: "Submission was already completed.");
                }

                throw new WorkspaceValidationException(
                    "no_pending_submission",
                    $"Browser session '{latestRecord.Id}' has no pending consequential submission to approve.");
            }

            var envelope = JsonSerializer.Deserialize<StoredPendingSubmission>(latestRecord.PendingSubmissionJson, WireJsonOptions)
                ?? throw new WorkspaceValidationException("invalid_submission_state", "Stored pending browser submission payload is malformed.");

            if (!string.IsNullOrWhiteSpace(latestRecord.PendingApprovalId) &&
                _store.GetWorkApproval(latestRecord.PendingApprovalId) is { Status: WorkApprovalStatus.Pending } pendingApp)
            {
                if (_coordinator is not null)
                    _ = _coordinator.DecideApproval(pendingApp.Id, CodexApprovalDecision.Accept);
                else
                    _ = _store.ResolveWorkApproval(pendingApp.Id, CodexApprovalDecision.Accept);
            }

            string clickScript = BuildClickNowScript(envelope.TargetRefId, envelope.TargetSelector, "left");
            _ = await EvaluateJsObjectAsync(handle.Transport, clickScript, ct).ConfigureAwait(false);
            await Task.Delay(100, ct).ConfigureAwait(false);
            await WaitForPageReadyBestEffortAsync(handle.Transport, ct).ConfigureAwait(false);

            var clearedRecord = _store.UpsertBrowserSession(latestRecord with
            {
                Status = BrowserSessionStatus.Connected,
                PendingApprovalId = null,
                PendingSubmissionJson = null,
                LastErrorCode = null,
                LastErrorMessage = null,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            var inspection = await InspectAndPersistSnapshotInternalAsync(
                handle,
                clearedRecord,
                captureScreenshot: true,
                recordNavigationKind: "consequential_submit",
                ct: ct).ConfigureAwait(false);

            var finalSession = _store.RequireBrowserSession(record.Id);
            NotifySessionUpdated(finalSession);
            return new BrowserActionOutcome(
                Ok: true,
                Action: "approve_submission",
                Session: finalSession,
                Summary: $"Approved and submitted '{envelope.ActionLabel}' to '{envelope.DestinationUrl}'.",
                SubmissionPreview: envelope.ToPreview(),
                Inspection: inspection);
        }
        finally
        {
            handle.ActionGate.Release();
        }
    }

    public Task<BrowserSessionRecord> DenySubmissionAsync(
        string sessionId,
        string? reason = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var latestRecord = _store.RequireBrowserSession(sessionId);
        if (!string.IsNullOrWhiteSpace(latestRecord.PendingApprovalId) &&
            _store.GetWorkApproval(latestRecord.PendingApprovalId) is { Status: WorkApprovalStatus.Pending } pendingApp)
        {
            if (_coordinator is not null)
                _ = _coordinator.DecideApproval(pendingApp.Id, CodexApprovalDecision.Decline);
            else
                _ = _store.ResolveWorkApproval(pendingApp.Id, CodexApprovalDecision.Decline);
        }

        string denialMsg = string.IsNullOrWhiteSpace(reason)
            ? "Consequential browser submission denied by user."
            : reason.Trim();

        var updated = _store.UpsertBrowserSession(latestRecord with
        {
            Status = latestRecord.Status == BrowserSessionStatus.Disconnected
                ? BrowserSessionStatus.Disconnected
                : BrowserSessionStatus.Connected,
            PendingApprovalId = null,
            PendingSubmissionJson = null,
            LastErrorCode = "permission_denied",
            LastErrorMessage = denialMsg,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        NotifySessionUpdated(updated);
        return Task.FromResult(updated);
    }

    public Task<BrowserSessionRecord> StopSessionInputAsync(string sessionId, string reason = "keyboard_stop")
    {
        ThrowIfDisposed();
        var record = _store.RequireBrowserSession(sessionId);
        string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "keyboard_stop" : reason.Trim();

        if (_sessions.TryGetValue(record.Id, out var handle))
        {
            handle.StopPendingInputImmediately(effectiveReason);
        }

        if (record.Status is not BrowserSessionStatus.Disconnected)
        {
            record = _store.UpsertBrowserSession(record with
            {
                Status = BrowserSessionStatus.Stopped,
                LastErrorCode = "browser_input_stopped",
                LastErrorMessage = $"Browser input halted ({effectiveReason}).",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            NotifySessionUpdated(record);
        }

        return Task.FromResult(record);
    }

    public Task<int> StopAllPendingInputAsync(string reason = "emergency_stop")
    {
        string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "emergency_stop" : reason.Trim();
        int stoppedCount = 0;

        foreach (var (sessionId, handle) in _sessions)
        {
            if (handle.IsClosed)
                continue;

            handle.StopPendingInputImmediately(effectiveReason);
            try
            {
                var existing = _store.GetBrowserSession(sessionId);
                if (existing is { Status: not BrowserSessionStatus.Disconnected and not BrowserSessionStatus.Stopped })
                {
                    var updated = _store.UpsertBrowserSession(existing with
                    {
                        Status = BrowserSessionStatus.Stopped,
                        LastErrorCode = "browser_input_stopped",
                        LastErrorMessage = $"Browser automation stopped ({effectiveReason}).",
                        UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    });
                    NotifySessionUpdated(updated);
                    stoppedCount++;
                }
            }
            catch
            {
            }
        }

        return Task.FromResult(stoppedCount);
    }

    public Task<int> CancelTaskSessionsAsync(string taskId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return Task.FromResult(0);

        ct.ThrowIfCancellationRequested();
        string trimmedTaskId = taskId.Trim();
        int stopped = 0;

        foreach (var (sessionId, handle) in _sessions)
        {
            if (handle.IsClosed)
                continue;

            if (string.Equals(handle.LastTaskId, trimmedTaskId, StringComparison.Ordinal))
            {
                handle.StopPendingInputImmediately("task_cancelled");
                try
                {
                    if (_store.GetBrowserSession(sessionId) is { Status: not BrowserSessionStatus.Disconnected } rec)
                    {
                        var updated = _store.UpsertBrowserSession(rec with
                        {
                            Status = BrowserSessionStatus.Stopped,
                            PendingApprovalId = null,
                            PendingSubmissionJson = null,
                            LastErrorCode = "task_cancelled",
                            LastErrorMessage = $"Cancelled with task '{trimmedTaskId}'.",
                            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });
                        NotifySessionUpdated(updated);
                    }
                }
                catch
                {
                }

                stopped++;
            }
        }

        return Task.FromResult(stopped);
    }

    public async Task<BrowserSessionRecord> CloseSessionAsync(string sessionId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        var record = _store.RequireBrowserSession(sessionId);
        if (_sessions.TryRemove(record.Id, out var handle))
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }

        var updated = _store.UpsertBrowserSession(record with
        {
            Status = BrowserSessionStatus.Disconnected,
            TakeoverReason = null,
            PendingApprovalId = null,
            PendingSubmissionJson = null,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        NotifySessionUpdated(updated);
        return updated;
    }

    public static ConsequentialSubmissionPreview? TryParsePendingSubmissionPreview(string? pendingSubmissionJson)
    {
        if (string.IsNullOrWhiteSpace(pendingSubmissionJson))
            return null;

        try
        {
            var stored = JsonSerializer.Deserialize<StoredPendingSubmission>(pendingSubmissionJson, WireJsonOptions);
            return stored?.ToPreview();
        }
        catch
        {
            return null;
        }
    }

    // ==================== Internal Inspection, Snapshot & Pause Helpers ====================

    private async Task<BrowserPageInspection> InspectAndPersistSnapshotInternalAsync(
        ActiveBrowserSessionHandle handle,
        BrowserSessionRecord currentRecord,
        bool captureScreenshot,
        string? recordNavigationKind,
        CancellationToken ct)
    {
        string inspectScript = BuildInspectDomScript();
        var evalObj = await EvaluateJsObjectAsync(handle.Transport, inspectScript, ct).ConfigureAwait(false);

        string url = GetJsonString(evalObj, "url") ?? currentRecord.ActiveUrl;
        string title = GetJsonString(evalObj, "title") ?? currentRecord.ActiveTitle;
        string textExcerpt = GetJsonString(evalObj, "textExcerpt") ?? "";
        var sensitiveKind = M8AutomationFormatters.ParseBrowserSensitiveKind(GetJsonString(evalObj, "sensitiveKind"));
        string? sensitiveReason = NormalizeNullable(GetJsonString(evalObj, "sensitiveReason"));

        var elements = new List<BrowserInteractiveElement>();
        if (evalObj.ValueKind == JsonValueKind.Object &&
            evalObj.TryGetProperty("elements", out var elArr) &&
            elArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in elArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string inputType = GetJsonString(item, "inputType") ?? "";
                bool isPassword = string.Equals(inputType, "password", StringComparison.OrdinalIgnoreCase);
                string rawPreview = isPassword
                    ? "[REDACTED PASSWORD FIELD]"
                    : (GetJsonString(item, "redactedValuePreview") ?? "");

                elements.Add(new BrowserInteractiveElement(
                    RefId: GetJsonString(item, "refId") ?? $"e{elements.Count + 1}",
                    TagName: GetJsonString(item, "tagName") ?? "div",
                    Role: GetJsonString(item, "role") ?? "",
                    Name: GetJsonString(item, "name") ?? "",
                    Selector: GetJsonString(item, "selector") ?? "",
                    InputType: inputType,
                    RedactedValuePreview: rawPreview,
                    IsSensitiveInput: isPassword || (GetJsonBool(item, "isSensitiveInput") ?? false),
                    IsConsequentialSubmit: GetJsonBool(item, "isConsequentialSubmit") ?? false,
                    Bounds: new ArtifactRect(
                        GetJsonDouble(item, "x") ?? 0,
                        GetJsonDouble(item, "y") ?? 0,
                        GetJsonDouble(item, "width") ?? 0,
                        GetJsonDouble(item, "height") ?? 0)));
            }
        }

        string? snapRelPath = currentRecord.LastSnapshotPngRelPath;
        string? snapSha256 = currentRecord.LastSnapshotSha256;
        if (captureScreenshot)
        {
            var (_, relPath, sha, _, _) = await CaptureRawScreenshotAndSaveAsync(handle.Transport, fullPage: false, ct)
                .ConfigureAwait(false);
            snapRelPath = relPath;
            snapSha256 = sha;
        }

        string tabId = currentRecord.ActiveTabId ?? handle.ActiveTabId ?? "tab_1";
        var latestInDb = _store.RequireBrowserSession(currentRecord.Id);

        // Preserve TakeoverActive if user pressed Take over concurrently
        BrowserSessionStatus nextStatus = handle.IsTakeoverActive || latestInDb.Status == BrowserSessionStatus.TakeoverActive
            ? BrowserSessionStatus.TakeoverActive
            : latestInDb.Status is BrowserSessionStatus.Stopped
                ? BrowserSessionStatus.Connected
                : latestInDb.Status;

        var savedSession = _store.UpsertBrowserSession(latestInDb with
        {
            Status = nextStatus,
            ActiveTabId = tabId,
            ActiveUrl = url,
            ActiveTitle = title,
            LastSnapshotPngRelPath = snapRelPath,
            LastSnapshotSha256 = snapSha256,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        if (!string.IsNullOrWhiteSpace(recordNavigationKind) && !string.IsNullOrWhiteSpace(url))
        {
            string domSummary = BuildCompactDomSummary(title, textExcerpt, elements.Count);
            _ = _store.AppendBrowserNavigationEntry(new BrowserNavigationEntryRecord(
                Id: $"bnav_{Guid.NewGuid():N}",
                SessionId: savedSession.Id,
                TabId: tabId,
                Ordinal: 0,
                Url: url,
                Title: title,
                TransitionKind: recordNavigationKind,
                DomSummary: domSummary,
                SnapshotPngRelPath: snapRelPath,
                SnapshotSha256: snapSha256,
                SensitiveKind: sensitiveKind,
                CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }

        return new BrowserPageInspection(
            SessionId: savedSession.Id,
            TabId: tabId,
            Url: url,
            Title: title,
            TextExcerpt: textExcerpt,
            SensitiveKind: sensitiveKind,
            SensitiveReason: sensitiveReason,
            Elements: elements,
            SnapshotPngRelPath: snapRelPath,
            SnapshotSha256: snapSha256);
    }

    private async Task<(byte[] PngBytes, string RelativePath, string Sha256, int Width, int Height)> CaptureRawScreenshotAndSaveAsync(
        IBrowserCdpTransport transport,
        bool fullPage,
        CancellationToken ct)
    {
        object prms = fullPage
            ? new { format = "png", captureBeyondViewport = true }
            : new { format = "png" };

        var shotJson = await transport.SendCdpCommandAsync("Page.captureScreenshot", prms, ct).ConfigureAwait(false);
        string? b64 = GetJsonString(shotJson, "data");
        byte[] pngBytes = !string.IsNullOrWhiteSpace(b64)
            ? Convert.FromBase64String(b64)
            : PngCodec.EncodeSolidPng(320, 200, 0xFF, 0xFC, 0xF8);

        if (!PngCodec.TryReadPngDimensions(pngBytes, out int width, out int height))
        {
            pngBytes = PngCodec.EncodeSolidPng(320, 200, 0xFF, 0xFC, 0xF8);
            width = 320;
            height = 200;
        }

        var (relPath, sha256) = _store.SaveAutomationSnapshotPng(pngBytes, "browser");
        return (pngBytes, relPath, sha256, width, height);
    }

    private async Task<BrowserActionOutcome> PauseForSensitiveHandoffInternalAsync(
        ActiveBrowserSessionHandle handle,
        BrowserSessionRecord currentRecord,
        string attemptedAction,
        BrowserSensitiveKind sensitiveKind,
        string reason,
        string? taskId,
        string? stepId,
        CancellationToken ct)
    {
        var inspection = await InspectAndPersistSnapshotInternalAsync(
            handle,
            currentRecord,
            captureScreenshot: true,
            recordNavigationKind: "sensitive_handoff",
            ct: ct).ConfigureAwait(false);

        WorkApprovalRecord? pendingApproval = null;

        // Rootless & unbound FK invariant: ONLY call CreatePendingApproval when ProjectId is non-empty!
        if (!string.IsNullOrWhiteSpace(currentRecord.ProjectId) && _coordinator is not null)
        {
            var ensuredTask = _store.EnsureWorkTaskForAutomation(
                currentRecord.ProjectId,
                taskId ?? handle.LastTaskId,
                currentRecord.ThreadId,
                $"Browser handoff: {inspection.Title}");

            if (ensuredTask is not null)
            {
                handle.LastTaskId = ensuredTask.Id;
                string? validStepId = ResolveValidStepId(ensuredTask.Id, stepId);
                string sensLabel = M8AutomationFormatters.FormatBrowserSensitiveKind(sensitiveKind);
                pendingApproval = _coordinator.CreatePendingApproval(
                    projectId: currentRecord.ProjectId!,
                    taskId: ensuredTask.Id,
                    stepId: validStepId,
                    request: new CodexApprovalRequest(
                        RequestIdKey: $"browser_handoff:{currentRecord.Id}",
                        Kind: CodexApprovalKind.CommandExecution,
                        ThreadId: currentRecord.ThreadId ?? "",
                        TurnId: "",
                        ItemId: validStepId ?? currentRecord.Id,
                        Command: $"Manual {sensLabel} handoff on {inspection.Url}",
                        WorkingDirectory: TryExtractOrigin(inspection.Url),
                        Reason: reason,
                        GrantRoot: inspection.Url),
                    source: WorkApprovalSource.LocalWork);
            }
        }

        var pausedSession = _store.UpsertBrowserSession(_store.RequireBrowserSession(currentRecord.Id) with
        {
            Status = BrowserSessionStatus.AwaitingUserHandoff,
            TakeoverReason = reason,
            PendingApprovalId = pendingApproval?.Id,
            LastErrorCode = "sensitive_handoff_required",
            LastErrorMessage = reason,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        NotifySessionUpdated(pausedSession);
        return new BrowserActionOutcome(
            Ok: false,
            Action: attemptedAction,
            Session: pausedSession,
            Summary: reason,
            PausedForUserHandoff: true,
            ErrorCode: "sensitive_handoff_required",
            SensitiveKind: sensitiveKind,
            PendingApproval: pendingApproval,
            Inspection: inspection,
            CharactersTyped: 0);
    }

    private async Task<BrowserActionOutcome> PauseForConsequentialSubmissionInternalAsync(
        ActiveBrowserSessionHandle handle,
        BrowserSessionRecord currentRecord,
        string attemptedAction,
        JsonElement previewEval,
        string? refId,
        string? selector,
        string? taskId,
        string? stepId,
        CancellationToken ct,
        int charactersTyped = 0)
    {
        var inspection = await InspectAndPersistSnapshotInternalAsync(
            handle,
            currentRecord,
            captureScreenshot: true,
            recordNavigationKind: null,
            ct: ct).ConfigureAwait(false);

        string previewId = $"bsub_{Guid.NewGuid():N}";
        string httpMethod = (GetJsonString(previewEval, "httpMethod") ?? "POST").ToUpperInvariant();
        string destUrl = GetJsonString(previewEval, "destinationUrl") ?? inspection.Url;
        string destOrigin = GetJsonString(previewEval, "destinationOrigin") ?? TryExtractOrigin(destUrl);
        string actionLabel = GetJsonString(previewEval, "actionLabel") ?? "Submit";
        string? resolvedTargetSelector = GetJsonString(previewEval, "targetSelector") ?? selector;

        var sanitizedFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (previewEval.TryGetProperty("sanitizedFields", out var fieldsProp) && fieldsProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in fieldsProp.EnumerateObject())
            {
                string val = p.Value.ValueKind == JsonValueKind.String
                    ? p.Value.GetString() ?? ""
                    : p.Value.GetRawText();

                sanitizedFields[p.Name] = IsSensitiveFieldName(p.Name) ? "[REDACTED]" : val;
            }
        }

        string tabId = inspection.TabId;
        var preview = new ConsequentialSubmissionPreview(
            PreviewId: previewId,
            SessionId: currentRecord.Id,
            TabId: tabId,
            HttpMethod: httpMethod,
            DestinationOrigin: destOrigin,
            DestinationUrl: destUrl,
            ActionLabel: actionLabel,
            SanitizedFields: sanitizedFields,
            SnapshotPngRelPath: inspection.SnapshotPngRelPath);

        var storedEnvelope = new StoredPendingSubmission(
            PreviewId: preview.PreviewId,
            SessionId: preview.SessionId,
            TabId: preview.TabId,
            HttpMethod: preview.HttpMethod,
            DestinationOrigin: preview.DestinationOrigin,
            DestinationUrl: preview.DestinationUrl,
            ActionLabel: preview.ActionLabel,
            SanitizedFields: sanitizedFields,
            SnapshotPngRelPath: preview.SnapshotPngRelPath,
            TargetRefId: refId,
            TargetSelector: resolvedTargetSelector);

        string pendingJson = JsonSerializer.Serialize(storedEnvelope, WireJsonOptions);
        string approvalReason = BuildSubmissionDisclosureSummary(preview);

        WorkApprovalRecord? pendingApproval = null;
        if (!string.IsNullOrWhiteSpace(currentRecord.ProjectId) && _coordinator is not null)
        {
            var ensuredTask = _store.EnsureWorkTaskForAutomation(
                currentRecord.ProjectId,
                taskId ?? handle.LastTaskId,
                currentRecord.ThreadId,
                $"Review submission: {actionLabel}");

            if (ensuredTask is not null)
            {
                handle.LastTaskId = ensuredTask.Id;
                string? validStepId = ResolveValidStepId(ensuredTask.Id, stepId);
                pendingApproval = _coordinator.CreatePendingApproval(
                    projectId: currentRecord.ProjectId!,
                    taskId: ensuredTask.Id,
                    stepId: validStepId,
                    request: new CodexApprovalRequest(
                        RequestIdKey: $"browser_submit:{currentRecord.Id}:{previewId}",
                        Kind: CodexApprovalKind.CommandExecution,
                        ThreadId: currentRecord.ThreadId ?? "",
                        TurnId: "",
                        ItemId: validStepId ?? previewId,
                        Command: $"{httpMethod} {destUrl} ({actionLabel})",
                        WorkingDirectory: destOrigin,
                        Reason: approvalReason,
                        GrantRoot: destUrl),
                    source: WorkApprovalSource.LocalWork);
            }
        }

        var pausedSession = _store.UpsertBrowserSession(_store.RequireBrowserSession(currentRecord.Id) with
        {
            Status = BrowserSessionStatus.AwaitingSubmissionApproval,
            PendingApprovalId = pendingApproval?.Id,
            PendingSubmissionJson = pendingJson,
            LastErrorCode = "consequential_submission_approval_required",
            LastErrorMessage = approvalReason,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        NotifySessionUpdated(pausedSession);
        return new BrowserActionOutcome(
            Ok: false,
            Action: attemptedAction,
            Session: pausedSession,
            Summary: approvalReason,
            PausedForSubmissionApproval: true,
            ErrorCode: "consequential_submission_approval_required",
            SensitiveKind: BrowserSensitiveKind.ConsequentialSubmit,
            SubmissionPreview: preview,
            PendingApproval: pendingApproval,
            Inspection: inspection,
            CharactersTyped: charactersTyped);
    }

    private BrowserActionOutcome BuildHaltedInputOutcome(
        ActiveBrowserSessionHandle handle,
        string sessionId,
        int typedChars,
        int totalRequestedChars,
        string abortReason)
    {
        var current = _store.RequireBrowserSession(sessionId);
        bool isTakeover = handle.IsTakeoverActive ||
                          current.Status == BrowserSessionStatus.TakeoverActive ||
                          string.Equals(abortReason, "browser_takeover_active", StringComparison.OrdinalIgnoreCase);

        string errCode = isTakeover ? "browser_takeover_active" : "browser_input_stopped";
        string summary = isTakeover
            ? $"Halted browser typing after {typedChars} of {totalRequestedChars} character(s) due to manual takeover."
            : $"Halted browser typing after {typedChars} of {totalRequestedChars} character(s) on stop ({abortReason}).";

        if (!isTakeover && current.Status is not BrowserSessionStatus.Disconnected)
        {
            current = _store.UpsertBrowserSession(current with
            {
                Status = BrowserSessionStatus.Stopped,
                LastErrorCode = errCode,
                LastErrorMessage = summary,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            NotifySessionUpdated(current);
        }

        return new BrowserActionOutcome(
            Ok: false,
            Action: "type",
            Session: current,
            Summary: summary,
            HaltedByStopOrTakeover: true,
            ErrorCode: errCode,
            CharactersTyped: typedChars);
    }

    private async Task<(BrowserSessionRecord Record, ActiveBrowserSessionHandle Handle)> RequireConnectedHandleAsync(
        string sessionId,
        bool allowWhenPausedOrTakeover,
        CancellationToken ct)
    {
        var record = _store.RequireBrowserSession(sessionId);
        if (record.Status == BrowserSessionStatus.Disconnected)
        {
            throw new WorkspaceValidationException("browser_session_disconnected", $"Browser session '{record.Id}' is disconnected.");
        }

        if (!allowWhenPausedOrTakeover)
        {
            if (record.Status == BrowserSessionStatus.TakeoverActive)
            {
                throw new WorkspaceValidationException(
                    "browser_takeover_active",
                    record.TakeoverReason ?? "Manual browser takeover is active. Resume session before running agent browser actions.");
            }
        }

        if (_sessions.TryGetValue(record.Id, out var existingHandle) && !existingHandle.IsClosed)
        {
            if (!existingHandle.Transport.IsConnected)
            {
                var tabs = await existingHandle.Transport.ListTabsAsync(record.CdpEndpointUrl, ct).ConfigureAwait(false);
                var tab = tabs.FirstOrDefault(t => string.Equals(t.TabId, record.ActiveTabId, StringComparison.OrdinalIgnoreCase))
                          ?? tabs.FirstOrDefault();
                if (tab is not null && !string.IsNullOrWhiteSpace(tab.WebSocketDebuggerUrl))
                {
                    await existingHandle.Transport.ConnectTabWebSocketAsync(tab.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
                    existingHandle.ActiveTabId = tab.TabId;
                }
            }

            return (record, existingHandle);
        }

        // Rehydrate transport against live loopback CDP endpoint if session row exists across cold restart
        _ = BrowserCdpClient.ValidateAndNormalizeLoopbackHttpEndpoint(record.CdpEndpointUrl);
        var transport = _transportFactory();
        try
        {
            var tabs = await transport.ListTabsAsync(record.CdpEndpointUrl, ct).ConfigureAwait(false);
            var activeTab = tabs.FirstOrDefault(t => string.Equals(t.TabId, record.ActiveTabId, StringComparison.OrdinalIgnoreCase))
                            ?? tabs.FirstOrDefault();
            if (activeTab is null)
            {
                activeTab = await transport.OpenNewTabAsync(record.CdpEndpointUrl, "about:blank", ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(activeTab.WebSocketDebuggerUrl))
            {
                await transport.ConnectTabWebSocketAsync(activeTab.WebSocketDebuggerUrl, ct).ConfigureAwait(false);
            }

            var rehydrated = new ActiveBrowserSessionHandle(
                record.Id,
                record.UserDataDir,
                record.CdpEndpointUrl,
                transport,
                launchedProcess: null,
                ownedFixture: null)
            {
                ActiveTabId = activeTab.TabId
            };
            if (record.Status == BrowserSessionStatus.TakeoverActive)
            {
                rehydrated.ActivateTakeoverImmediately(record.TakeoverReason ?? "Manual takeover");
            }

            _sessions[record.Id] = rehydrated;
            return (record, rehydrated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            _ = _store.UpsertBrowserSession(record with
            {
                Status = BrowserSessionStatus.Disconnected,
                LastErrorCode = "browser_session_disconnected",
                LastErrorMessage = $"Browser CDP endpoint '{record.CdpEndpointUrl}' is no longer reachable: {ex.Message}",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            throw new WorkspaceValidationException(
                "browser_session_disconnected",
                $"Browser session '{record.Id}' CDP endpoint is no longer reachable.",
                ex);
        }
    }

    private static void EnsureAgentControlPermitted(BrowserSessionRecord record, ActiveBrowserSessionHandle handle)
    {
        if (handle.IsTakeoverActive || record.Status == BrowserSessionStatus.TakeoverActive)
        {
            throw new WorkspaceValidationException(
                "browser_takeover_active",
                record.TakeoverReason ?? "Manual browser takeover is active. Resume the browser session before invoking agent tools.");
        }

        if (record.Status == BrowserSessionStatus.AwaitingUserHandoff)
        {
            throw new WorkspaceValidationException(
                "sensitive_handoff_required",
                record.TakeoverReason ?? "Browser session is awaiting manual user sign-in or CAPTCHA completion. Click Continue/Resume when ready.");
        }

        if (record.Status == BrowserSessionStatus.AwaitingSubmissionApproval)
        {
            throw new WorkspaceValidationException(
                "consequential_submission_approval_required",
                "Browser session is awaiting user approval or denial of a consequential form submission.");
        }
    }

    private static async Task<JsonElement> EvaluateJsObjectAsync(
        IBrowserCdpTransport transport,
        string expression,
        CancellationToken ct)
    {
        var raw = await transport.SendCdpCommandAsync(
            "Runtime.evaluate",
            new
            {
                expression,
                returnByValue = true,
                awaitPromise = true
            },
            ct).ConfigureAwait(false);

        if (raw.ValueKind == JsonValueKind.Object)
        {
            if (raw.TryGetProperty("exceptionDetails", out var exProp) && exProp.ValueKind == JsonValueKind.Object)
            {
                string exText = GetJsonString(exProp, "text") ?? "JavaScript evaluation threw an exception.";
                throw new WorkspaceValidationException("browser_script_error", exText);
            }

            if (raw.TryGetProperty("result", out var resProp) &&
                resProp.ValueKind == JsonValueKind.Object &&
                resProp.TryGetProperty("value", out var valProp))
            {
                return valProp.Clone();
            }
        }

        return raw;
    }

    private static async Task WaitForPageReadyBestEffortAsync(IBrowserCdpTransport transport, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var readyRes = await transport.SendCdpCommandAsync(
                    "Runtime.evaluate",
                    new { expression = "document.readyState", returnByValue = true },
                    ct).ConfigureAwait(false);

                if (readyRes.ValueKind == JsonValueKind.Object &&
                    readyRes.TryGetProperty("result", out var rProp) &&
                    rProp.ValueKind == JsonValueKind.Object)
                {
                    string? state = GetJsonString(rProp, "value");
                    if (string.IsNullOrEmpty(state) ||
                        state is "complete" or "interactive" ||
                        readyRes.TryGetProperty("result", out _) && rProp.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Object)
                    {
                        return;
                    }
                }
                else
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return;
            }

            await Task.Delay(80, ct).ConfigureAwait(false);
        }
    }

    private static string NormalizeNavigationUrl(string rawUrl, string baseEndpointOrPageUrl, bool allowRelativeToEndpoint)
    {
        string trimmed = (rawUrl ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase))
            return "about:blank";

        if (trimmed.StartsWith('/') && allowRelativeToEndpoint)
        {
            string authority = TryExtractOrigin(baseEndpointOrPageUrl);
            trimmed = authority + trimmed;
        }
        else if (!trimmed.Contains("://", StringComparison.Ordinal) &&
                 !trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) &&
                 !trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
                 !trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                 !trimmed.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid browser navigation URL '{rawUrl}'.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException(
                "blocked_browser_url_scheme",
                $"Browser navigation scheme '{uri.Scheme}://' is blocked. Only http://, https://, and about:blank are allowed.");
        }

        return uri.AbsoluteUri;
    }

    private string? ResolveValidStepId(string taskId, string? stepId)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            return null;

        var step = _store.GetWorkStep(stepId.Trim());
        return step is not null && string.Equals(step.TaskId, taskId, StringComparison.Ordinal)
            ? step.Id
            : null;
    }

    private void NotifySessionUpdated(BrowserSessionRecord session)
    {
        try
        {
            SessionUpdated?.Invoke(session);
        }
        catch
        {
        }
    }

    private static string BuildSubmissionDisclosureSummary(ConsequentialSubmissionPreview preview)
    {
        var sb = new StringBuilder();
        sb.Append(preview.HttpMethod)
          .Append(' ')
          .Append(preview.DestinationUrl)
          .Append(" — ")
          .Append(preview.ActionLabel);

        if (preview.SanitizedFields.Count > 0)
        {
            sb.Append(" | Fields: ");
            bool first = true;
            foreach (var (k, v) in preview.SanitizedFields)
            {
                if (!first)
                    sb.Append(", ");
                first = false;
                sb.Append(k).Append('=').Append(v);
            }
        }

        return sb.ToString();
    }

    private static string BuildCompactDomSummary(string title, string excerpt, int elementCount)
    {
        string cleanExcerpt = excerpt.Length > 240 ? excerpt[..240] + "…" : excerpt;
        return $"{title} ({elementCount} interactive controls) — {cleanExcerpt}";
    }

    private static bool IsSensitiveFieldName(string fieldName)
    {
        string lower = (fieldName ?? "").ToLowerInvariant();
        return lower.Contains("password", StringComparison.Ordinal) ||
               lower.Contains("passwd", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("token", StringComparison.Ordinal) ||
               lower.Contains("otp", StringComparison.Ordinal) ||
               lower.Contains("2fa", StringComparison.Ordinal) ||
               lower.Contains("cvv", StringComparison.Ordinal) ||
               lower.Contains("cvc", StringComparison.Ordinal);
    }

    private static string TryExtractOrigin(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            return u.GetLeftPart(UriPartial.Authority);
        return url;
    }

    private static string? NormalizeNullable(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? GetJsonString(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? GetJsonInt(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.TryGetInt32(out int v)
            ? v
            : null;

    private static double? GetJsonDouble(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.TryGetDouble(out double v)
            ? v
            : null;

    private static bool? GetJsonBool(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : null;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    // ==================== CDP JavaScript Builders (Dual Real-V8 + LoopbackFixture Compatible) ====================

    private static string BuildInspectDomScript()
    {
        string header = """/*KITTEX_CDP:{"op":"inspect"}*/""";
        return header + """
            (() => {
              const otpRe = /\b(otp|2fa|mfa|totp|two[-_]?factor|verification[-_ ]?code|auth[-_ ]?code|security[-_ ]?code)\b/i;
              const conseqBtnRe = /\b(place order|checkout|pay\b|purchase|buy now|complete order|submit order|transfer|wire|delete|remove|publish|send payment|confirm order)\b/i;

              const nodes = Array.from(document.querySelectorAll(
                'a[href], button, input:not([type="hidden"]), select, textarea, [role="button"], [role="link"], [role="checkbox"], [role="textbox"], .cf-turnstile, .g-recaptcha, .h-captcha, [data-sitekey], iframe[src*="turnstile"], iframe[src*="recaptcha"], iframe[src*="hcaptcha"]'
              )).slice(0, 80);

              let hasCaptcha = false;
              let hasPassword = false;
              let hasOtp = false;
              let hasConsequential = false;

              const labelFor = (el) => {
                if (el.id) {
                  const lbl = document.querySelector('label[for="' + CSS.escape(el.id) + '"]');
                  if (lbl && lbl.innerText) return lbl.innerText.trim();
                }
                const parentLbl = el.closest('label');
                if (parentLbl && parentLbl.innerText) return parentLbl.innerText.trim();
                return el.getAttribute('aria-label') || el.getAttribute('placeholder') || (el.innerText || '').trim() || el.getAttribute('name') || el.id || el.tagName.toLowerCase();
              };

              const elements = nodes.map((el, idx) => {
                const refId = 'e' + (idx + 1);
                try { el.setAttribute('data-kittex-ref', refId); } catch {}
                const tag = (el.tagName || 'div').toLowerCase();
                const type = (el.getAttribute('type') || (tag === 'select' ? 'select-one' : '')).toLowerCase();
                const isPassword = tag === 'input' && type === 'password';
                const isCaptchaEl = el.classList.contains('cf-turnstile') || el.classList.contains('g-recaptcha') || el.classList.contains('h-captcha') || el.hasAttribute('data-sitekey') || (tag === 'iframe' && /turnstile|recaptcha|hcaptcha/i.test(el.src || ''));
                const label = String(labelFor(el)).slice(0, 120);
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
                const identCorpus = ((el.getAttribute('name') || '') + ' ' + (el.id || '') + ' ' + (el.getAttribute('placeholder') || '') + ' ' + label);
                const isOtp = !isPassword && !isCaptchaEl && (ac === 'one-time-code' || otpRe.test(identCorpus));

                if (isCaptchaEl) hasCaptcha = true;
                if (isPassword) hasPassword = true;
                if (isOtp) hasOtp = true;

                // NEVER read .value on password inputs!
                let preview = '';
                if (isPassword) {
                  preview = '[REDACTED PASSWORD FIELD]';
                } else if (isOtp) {
                  preview = '[REDACTED OTP FIELD]';
                } else if (tag === 'input' || tag === 'textarea' || tag === 'select') {
                  preview = String(el.value || '').slice(0, 120);
                }

                const form = el.closest('form');
                const formMethod = form ? String(form.getAttribute('method') || 'GET').toUpperCase() : '';
                const formActionUrl = form ? new URL(form.getAttribute('action') || window.location.href, window.location.href).href : '';
                const formHasSens = form ? !!form.querySelector('input[type="password"], input[autocomplete="one-time-code"]') : false;

                const isSubmitControl = (tag === 'button' && (type === 'submit' || !el.hasAttribute('type'))) || (tag === 'input' && (type === 'submit' || type === 'image'));
                const isMutatingMethod = formMethod === 'POST' || formMethod === 'PUT' || formMethod === 'PATCH' || formMethod === 'DELETE';
                const isConseq = !formHasSens && ((isSubmitControl && isMutatingMethod) || conseqBtnRe.test(label));
                if (isConseq) hasConsequential = true;

                const selector = el.id ? ('#' + CSS.escape(el.id)) : (el.getAttribute('name') ? (tag + '[name="' + CSS.escape(el.getAttribute('name')) + '"]') : ('[data-kittex-ref="' + refId + '"]'));
                const rect = el.getBoundingClientRect();
                const role = isCaptchaEl ? 'captcha' : (el.getAttribute('role') || (tag === 'a' ? 'link' : tag === 'button' ? 'button' : tag === 'select' ? 'combobox' : type === 'search' ? 'searchbox' : type === 'number' ? 'spinbutton' : 'textbox'));

                return {
                  refId,
                  tagName: tag,
                  role,
                  name: label,
                  selector,
                  inputType: isCaptchaEl ? 'captcha' : type,
                  redactedValuePreview: preview,
                  isSensitiveInput: isPassword || isOtp || isCaptchaEl,
                  sensitiveSubkind: isCaptchaEl ? 'captcha' : isPassword ? 'signin' : isOtp ? 'two_factor' : 'none',
                  isConsequentialSubmit: isConseq,
                  formMethod,
                  formActionUrl,
                  x: Math.round(rect.x),
                  y: Math.round(rect.y),
                  width: Math.round(rect.width),
                  height: Math.round(rect.height)
                };
              });

              let sensitiveKind = 'none';
              let sensitiveReason = null;
              if (hasCaptcha) {
                sensitiveKind = 'captcha';
                sensitiveReason = 'Page contains an active CAPTCHA verification challenge.';
              } else if (hasPassword) {
                sensitiveKind = 'signin';
                sensitiveReason = 'Page contains a password sign-in field requiring user entry.';
              } else if (hasOtp) {
                sensitiveKind = 'two_factor';
                sensitiveReason = 'Page contains a two-factor / OTP verification field requiring user entry.';
              } else if (hasConsequential) {
                sensitiveKind = 'consequential_submit';
                sensitiveReason = 'Page contains a consequential form submission control.';
              }

              const bodyText = ((document.body && document.body.innerText) || '').replace(/\s+/g, ' ').trim().slice(0, 1200);
              return {
                url: window.location.href,
                title: document.title || '',
                textExcerpt: bodyText,
                sensitiveKind,
                sensitiveReason,
                scrollX: Math.round(window.scrollX || 0),
                scrollY: Math.round(window.scrollY || 0),
                elements
              };
            })()
            """;
    }

    private static string BuildFocusTargetScript(string? refId, string? selector, bool clearFirst)
    {
        string opJson = JsonSerializer.Serialize(new
        {
            op = "focus_target",
            refId,
            selector,
            clearFirst
        }, WireJsonOptions);

        return $"/*KITTEX_CDP:{opJson}*/" + $$"""
            (() => {
              const cfg = {{opJson}};
              const otpRe = /\b(otp|2fa|mfa|totp|two[-_]?factor|verification[-_ ]?code|auth[-_ ]?code|security[-_ ]?code)\b/i;
              if (document.querySelector('.cf-turnstile, .g-recaptcha, .h-captcha, [data-sitekey], iframe[src*="turnstile"], iframe[src*="recaptcha"], iframe[src*="hcaptcha"]')) {
                return { found: true, isSensitive: true, sensitiveKind: 'captcha', sensitiveReason: 'Active CAPTCHA challenge requires user handoff.' };
              }
              const findEl = (r, s) => {
                if (r) {
                  const byRef = document.querySelector('[data-kittex-ref="' + CSS.escape(r) + '"]');
                  if (byRef) return byRef;
                }
                if (s) {
                  try { const q = document.querySelector(s); if (q) return q; } catch {}
                  const byId = document.getElementById(s.replace(/^#/, ''));
                  if (byId) return byId;
                  const byName = document.querySelector('[name="' + CSS.escape(s) + '"]');
                  if (byName) return byName;
                }
                return document.activeElement && document.activeElement !== document.body ? document.activeElement : document.querySelector('input:not([type="hidden"]), textarea');
              };
              const el = findEl(cfg.refId, cfg.selector);
              if (!el) return { found: false, isSensitive: false };

              const tag = (el.tagName || '').toLowerCase();
              const type = (el.getAttribute('type') || '').toLowerCase();
              const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
              const ident = (el.getAttribute('name') || '') + ' ' + (el.id || '') + ' ' + (el.getAttribute('placeholder') || '');
              if (tag === 'input' && type === 'password') {
                return { found: true, isSensitive: true, sensitiveKind: 'signin', sensitiveReason: 'Refusing automated input into password field.' };
              }
              if (ac === 'one-time-code' || otpRe.test(ident)) {
                return { found: true, isSensitive: true, sensitiveKind: 'two_factor', sensitiveReason: 'Refusing automated input into two-factor / OTP field.' };
              }

              try { el.scrollIntoView({ block: 'center', inline: 'nearest' }); } catch {}
              el.focus();
              if (cfg.clearFirst && (tag === 'input' || tag === 'textarea')) {
                el.value = '';
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
              }

              const form = el.closest('form');
              const formMethod = form ? String(form.getAttribute('method') || 'GET').toUpperCase() : '';
              const formActionUrl = form ? new URL(form.getAttribute('action') || window.location.href, window.location.href).href : '';
              const isConseqForm = form && (formMethod === 'POST' || formMethod === 'PUT' || formMethod === 'PATCH' || formMethod === 'DELETE') && !form.querySelector('input[type="password"]');

              return {
                found: true,
                isSensitive: false,
                tagName: tag,
                name: el.getAttribute('name') || el.id || tag,
                selector: el.id ? ('#' + el.id) : (cfg.selector || ''),
                formMethod,
                formActionUrl,
                isConsequentialForm: !!isConseqForm
              };
            })()
            """;
    }

    private static string BuildFillFieldsScript(IReadOnlyDictionary<string, string> fields)
    {
        string opJson = JsonSerializer.Serialize(new
        {
            op = "fill_fields",
            fields
        }, WireJsonOptions);

        return $"/*KITTEX_CDP:{opJson}*/" + $$"""
            (() => {
              const cfg = {{opJson}};
              const otpRe = /\b(otp|2fa|mfa|totp|two[-_]?factor|verification[-_ ]?code|auth[-_ ]?code|security[-_ ]?code)\b/i;
              if (document.querySelector('.cf-turnstile, .g-recaptcha, .h-captcha, [data-sitekey], iframe[src*="turnstile"], iframe[src*="recaptcha"], iframe[src*="hcaptcha"]')) {
                return { ok: false, isSensitive: true, sensitiveKind: 'captcha', sensitiveReason: 'Active CAPTCHA challenge requires user handoff.' };
              }
              const resolveKey = (k) => {
                const byRef = document.querySelector('[data-kittex-ref="' + CSS.escape(k) + '"]');
                if (byRef) return byRef;
                try { const q = document.querySelector(k); if (q) return q; } catch {}
                const byId = document.getElementById(k.replace(/^#/, ''));
                if (byId) return byId;
                return document.querySelector('[name="' + CSS.escape(k) + '"]');
              };

              const plan = [];
              for (const [k, v] of Object.entries(cfg.fields || {})) {
                const el = resolveKey(k);
                if (!el) {
                  if (/password|passwd/i.test(k)) return { ok: false, isSensitive: true, sensitiveKind: 'signin', sensitiveReason: 'Refusing automated fill of password field.' };
                  if (otpRe.test(k)) return { ok: false, isSensitive: true, sensitiveKind: 'two_factor', sensitiveReason: 'Refusing automated fill of OTP field.' };
                  continue;
                }
                const tag = (el.tagName || '').toLowerCase();
                const type = (el.getAttribute('type') || '').toLowerCase();
                const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
                const ident = (el.getAttribute('name') || '') + ' ' + (el.id || '') + ' ' + (el.getAttribute('placeholder') || '');
                if (tag === 'input' && type === 'password') {
                  return { ok: false, isSensitive: true, sensitiveKind: 'signin', sensitiveReason: 'Refusing automated fill of password field.' };
                }
                if (ac === 'one-time-code' || otpRe.test(ident)) {
                  return { ok: false, isSensitive: true, sensitiveKind: 'two_factor', sensitiveReason: 'Refusing automated fill of two-factor / OTP field.' };
                }
                plan.push([el, String(v ?? '')]);
              }

              let lastForm = null;
              for (const [el, val] of plan) {
                el.focus();
                el.value = val;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
                if (el.closest('form')) lastForm = el.closest('form');
              }

              const submitBtn = (lastForm && lastForm.querySelector('button[type="submit"], input[type="submit"], button:not([type])')) || document.querySelector('button[type="submit"], input[type="submit"]');
              const submitSel = submitBtn ? (submitBtn.id ? ('#' + CSS.escape(submitBtn.id)) : (submitBtn.getAttribute('data-kittex-ref') ? ('[data-kittex-ref="' + submitBtn.getAttribute('data-kittex-ref') + '"]') : 'button[type="submit"]')) : null;

              return {
                ok: true,
                isSensitive: false,
                filledCount: plan.length,
                hasConsequentialForm: !!(lastForm && /^(POST|PUT|PATCH|DELETE)$/i.test(lastForm.getAttribute('method') || '')),
                submitSelector: submitSel
              };
            })()
            """;
    }

    private static string BuildPreviewSubmitScript(string? refId, string? selector)
    {
        string opJson = JsonSerializer.Serialize(new
        {
            op = "preview_submit",
            refId,
            selector
        }, WireJsonOptions);

        return $"/*KITTEX_CDP:{opJson}*/" + $$"""
            (() => {
              const cfg = {{opJson}};
              const otpRe = /\b(otp|2fa|mfa|totp|two[-_]?factor|verification[-_ ]?code|auth[-_ ]?code|security[-_ ]?code)\b/i;
              const conseqBtnRe = /\b(place order|checkout|pay\b|purchase|buy now|complete order|submit order|transfer|wire|delete|remove|publish|send payment|confirm order)\b/i;

              if (document.querySelector('.cf-turnstile, .g-recaptcha, .h-captcha, [data-sitekey], iframe[src*="turnstile"], iframe[src*="recaptcha"], iframe[src*="hcaptcha"]')) {
                return { found: true, kind: 'sensitive', sensitiveKind: 'captcha', sensitiveReason: 'Active CAPTCHA challenge requires manual user verification.' };
              }

              const findEl = (r, s) => {
                if (r) {
                  const byRef = document.querySelector('[data-kittex-ref="' + CSS.escape(r) + '"]');
                  if (byRef) return byRef;
                }
                if (s) {
                  try { const q = document.querySelector(s); if (q) return q; } catch {}
                  const byId = document.getElementById(s.replace(/^#/, ''));
                  if (byId) return byId;
                }
                return document.querySelector('button[type="submit"], input[type="submit"]');
              };

              const el = findEl(cfg.refId, cfg.selector);
              if (!el) return { found: false };

              const tag = (el.tagName || '').toLowerCase();
              const type = (el.getAttribute('type') || '').toLowerCase();
              const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
              const label = ((el.innerText || el.getAttribute('value') || el.getAttribute('aria-label') || el.id || tag) + '').trim();
              const ident = (el.getAttribute('name') || '') + ' ' + (el.id || '') + ' ' + (el.getAttribute('placeholder') || '');

              if (tag === 'input' && type === 'password') {
                return { found: true, kind: 'sensitive', sensitiveKind: 'signin', sensitiveReason: 'Password input requires manual user entry.' };
              }
              if (ac === 'one-time-code' || otpRe.test(ident)) {
                return { found: true, kind: 'sensitive', sensitiveKind: 'two_factor', sensitiveReason: 'Two-factor / OTP input requires manual user entry.' };
              }

              const form = el.closest('form');
              if (form) {
                const hasPwd = !!form.querySelector('input[type="password"]');
                const hasOtp = Array.from(form.querySelectorAll('input')).some(inp => (inp.getAttribute('autocomplete') || '').toLowerCase() === 'one-time-code' || otpRe.test((inp.name || '') + ' ' + (inp.id || '') + ' ' + (inp.placeholder || '')));
                const isSubmitBtn = (tag === 'button' && (type === 'submit' || !el.hasAttribute('type'))) || (tag === 'input' && (type === 'submit' || type === 'image'));
                if (isSubmitBtn && (hasPwd || hasOtp)) {
                  return {
                    found: true,
                    kind: 'sensitive',
                    sensitiveKind: hasPwd ? 'signin' : 'two_factor',
                    sensitiveReason: 'Sign-in / two-factor submission requires manual user completion.'
                  };
                }

                const method = String(form.getAttribute('method') || 'GET').toUpperCase();
                const isMutating = method === 'POST' || method === 'PUT' || method === 'PATCH' || method === 'DELETE';
                if ((isSubmitBtn && isMutating) || conseqBtnRe.test(label)) {
                  const destUrl = new URL(form.getAttribute('action') || window.location.href, window.location.href).href;
                  const destOrigin = new URL(destUrl).origin;
                  const sanitizedFields = {};
                  for (const fld of Array.from(form.querySelectorAll('input:not([type="hidden"]):not([type="submit"]):not([type="button"]), select, textarea'))) {
                    const key = fld.getAttribute('name') || fld.id;
                    if (!key) continue;
                    const fType = (fld.getAttribute('type') || '').toLowerCase();
                    if (fType === 'password' || /password|secret|token|otp|cvv|cvc/i.test(key)) {
                      sanitizedFields[key] = '[REDACTED]';
                    } else {
                      sanitizedFields[key] = String(fld.value || '').slice(0, 200);
                    }
                  }
                  const targetSel = el.id ? ('#' + CSS.escape(el.id)) : (cfg.selector || 'button[type="submit"]');
                  return {
                    found: true,
                    kind: 'consequential',
                    httpMethod: isMutating ? method : 'POST',
                    destinationOrigin: destOrigin,
                    destinationUrl: destUrl,
                    actionLabel: label || 'Submit',
                    targetSelector: targetSel,
                    sanitizedFields
                  };
                }
              } else if (conseqBtnRe.test(label)) {
                const targetSel = el.id ? ('#' + CSS.escape(el.id)) : (cfg.selector || '');
                return {
                  found: true,
                  kind: 'consequential',
                  httpMethod: 'POST',
                  destinationOrigin: window.location.origin,
                  destinationUrl: window.location.href,
                  actionLabel: label,
                  targetSelector: targetSel,
                  sanitizedFields: {}
                };
              }

              const rect = el.getBoundingClientRect();
              return {
                found: true,
                kind: 'benign',
                tagName: tag,
                name: label,
                selector: el.id ? ('#' + CSS.escape(el.id)) : (cfg.selector || ''),
                x: Math.round(rect.x + rect.width / 2),
                y: Math.round(rect.y + rect.height / 2)
              };
            })()
            """;
    }

    private static string BuildClickNowScript(string? refId, string? selector, string button)
    {
        string opJson = JsonSerializer.Serialize(new
        {
            op = "click_now",
            refId,
            selector,
            button
        }, WireJsonOptions);

        return $"/*KITTEX_CDP:{opJson}*/" + $$"""
            (() => {
              const cfg = {{opJson}};
              let el = null;
              if (cfg.refId) el = document.querySelector('[data-kittex-ref="' + CSS.escape(cfg.refId) + '"]');
              if (!el && cfg.selector) {
                try { el = document.querySelector(cfg.selector); } catch {}
                if (!el) el = document.getElementById(cfg.selector.replace(/^#/, ''));
              }
              if (!el) el = document.querySelector('button[type="submit"], input[type="submit"]');
              if (!el) return { ok: false, error: 'Target element not found.' };

              const beforeUrl = window.location.href;
              try { el.scrollIntoView({ block: 'center', inline: 'nearest' }); } catch {}
              el.click();
              return {
                ok: true,
                navigated: window.location.href !== beforeUrl || (el.tagName || '').toLowerCase() === 'a',
                url: window.location.href,
                title: document.title || ''
              };
            })()
            """;
    }

    private static string BuildScrollScript(int deltaX, int deltaY, string? direction, string? selector)
    {
        string opJson = JsonSerializer.Serialize(new
        {
            op = "scroll",
            deltaX,
            deltaY,
            direction,
            selector
        }, WireJsonOptions);

        return $"/*KITTEX_CDP:{opJson}*/" + $$"""
            (() => {
              const cfg = {{opJson}};
              let dx = cfg.deltaX || 0;
              let dy = cfg.deltaY || 0;
              const dir = String(cfg.direction || '').toLowerCase();
              const container = cfg.selector ? document.querySelector(cfg.selector) : null;

              if (dir === 'top') {
                if (container) container.scrollTop = 0; else window.scrollTo(0, 0);
              } else if (dir === 'bottom') {
                if (container) container.scrollTop = container.scrollHeight; else window.scrollTo(0, document.documentElement.scrollHeight || 2000);
              } else {
                if (dir === 'down' && dy === 0) dy = 320;
                if (dir === 'up') dy = dy === 0 ? -320 : -Math.abs(dy);
                if (container) { container.scrollLeft += dx; container.scrollTop += dy; }
                else { window.scrollBy(dx, dy); }
              }

              return {
                ok: true,
                scrollX: Math.round(container ? container.scrollLeft : (window.scrollX || 0)),
                scrollY: Math.round(container ? container.scrollTop : (window.scrollY || 0))
              };
            })()
            """;
    }

    // ==================== Disposal ====================

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var handles = _sessions.Values.ToArray();
        _sessions.Clear();

        foreach (var handle in handles)
        {
            try
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                if (_store.GetBrowserSession(handle.SessionId) is { Status: not BrowserSessionStatus.Disconnected } rec)
                {
                    _ = _store.UpsertBrowserSession(rec with
                    {
                        Status = BrowserSessionStatus.Disconnected,
                        UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    });
                }
            }
            catch
            {
            }
        }
    }

    // ==================== Internal Handle & Envelope Records ====================

    private sealed record StoredPendingSubmission(
        string PreviewId,
        string SessionId,
        string TabId,
        string HttpMethod,
        string DestinationOrigin,
        string DestinationUrl,
        string ActionLabel,
        Dictionary<string, string> SanitizedFields,
        string? SnapshotPngRelPath,
        string? TargetRefId,
        string? TargetSelector)
    {
        public ConsequentialSubmissionPreview ToPreview() => new(
            PreviewId: PreviewId,
            SessionId: SessionId,
            TabId: TabId,
            HttpMethod: HttpMethod,
            DestinationOrigin: DestinationOrigin,
            DestinationUrl: DestinationUrl,
            ActionLabel: ActionLabel,
            SanitizedFields: SanitizedFields ?? new Dictionary<string, string>(),
            SnapshotPngRelPath: SnapshotPngRelPath);
    }

    private sealed class ActiveBrowserSessionHandle(
        string sessionId,
        string userDataDir,
        string endpointUrl,
        IBrowserCdpTransport transport,
        LaunchedBrowserProcess? launchedProcess,
        LoopbackBrowserCdpFixture? ownedFixture,
        bool headless = false) : IAsyncDisposable
    {
        private readonly object _inputSync = new();
        private CancellationTokenSource? _activeInputCts;
        private string? _volatileAbortReason;
        private bool _takeoverActive;
        private int _closed;

        public string SessionId { get; } = sessionId;
        public string UserDataDir { get; } = userDataDir;
        public string EndpointUrl { get; } = endpointUrl;
        public IBrowserCdpTransport Transport { get; } = transport;
        public LaunchedBrowserProcess? LaunchedProcess { get; } = launchedProcess;
        public LoopbackBrowserCdpFixture? OwnedFixture { get; } = ownedFixture;
        public bool Headless { get; } = headless;
        public SemaphoreSlim ActionGate { get; } = new(1, 1);

        public string? ActiveTabId { get; set; }
        public string? LastTaskId { get; set; }

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public bool IsTakeoverActive
        {
            get
            {
                lock (_inputSync)
                {
                    return _takeoverActive;
                }
            }
        }

        public IDisposable BeginCancellableInput(CancellationToken outerCt, out CancellationToken linkedToken)
        {
            lock (_inputSync)
            {
                if (_takeoverActive)
                {
                    throw new WorkspaceValidationException(
                        "browser_takeover_active",
                        "Manual browser takeover is active. Resume session before running agent browser actions.");
                }

                _volatileAbortReason = null;
                var sessionInputCts = new CancellationTokenSource();
                _activeInputCts = sessionInputCts;
                var combined = CancellationTokenSource.CreateLinkedTokenSource(outerCt, sessionInputCts.Token);
                linkedToken = combined.Token;
                return new InputRegistrationScope(this, sessionInputCts, combined);
            }
        }

        public string? CheckImmediateAbortReason()
        {
            lock (_inputSync)
            {
                if (_takeoverActive)
                    return "browser_takeover_active";
                return _volatileAbortReason;
            }
        }

        public void ActivateTakeoverImmediately(string reason)
        {
            CancellationTokenSource? toCancel;
            lock (_inputSync)
            {
                _takeoverActive = true;
                _volatileAbortReason = "browser_takeover_active";
                _ = reason;
                toCancel = _activeInputCts;
            }

            try
            {
                toCancel?.Cancel();
            }
            catch
            {
            }
        }

        public void StopPendingInputImmediately(string reason)
        {
            CancellationTokenSource? toCancel;
            lock (_inputSync)
            {
                _volatileAbortReason = string.IsNullOrWhiteSpace(reason) ? "keyboard_stop" : reason;
                toCancel = _activeInputCts;
            }

            try
            {
                toCancel?.Cancel();
            }
            catch
            {
            }
        }

        public void ClearTakeoverAndAbortState()
        {
            lock (_inputSync)
            {
                _takeoverActive = false;
                _volatileAbortReason = null;
            }
        }

        private void ReleaseInputScope(CancellationTokenSource sessionInputCts, CancellationTokenSource linkedCts)
        {
            lock (_inputSync)
            {
                if (ReferenceEquals(_activeInputCts, sessionInputCts))
                {
                    _activeInputCts = null;
                }
            }

            linkedCts.Dispose();
            sessionInputCts.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return;

            StopPendingInputImmediately("session_closed");

            try
            {
                await Transport.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                LaunchedProcess?.Dispose();
            }
            catch
            {
            }

            if (OwnedFixture is not null)
            {
                try
                {
                    await OwnedFixture.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            ActionGate.Dispose();
        }

        private sealed class InputRegistrationScope(
            ActiveBrowserSessionHandle owner,
            CancellationTokenSource sessionInputCts,
            CancellationTokenSource linkedCts) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.ReleaseInputScope(sessionInputCts, linkedCts);
                }
            }
        }
    }
}
