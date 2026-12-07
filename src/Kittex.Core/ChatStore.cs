using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed class ChatStore : IDisposable
{
    public const string DefaultTitle = "New conversation";
    public const string LegacyOpenAiConnectionId = "openai-api";
    public const int CurrentSchemaVersion = 4;
    public const string VisualModePreferenceKey = "visual_mode";
    private const string LegacyOpenAiName = "OpenAI API";
    private const int SchemaVersion = CurrentSchemaVersion;

    private const string ConnectionColumns = """
        id, display_name, model, provider, credential_revision, workspace_id,
        access_kind, billing_kind, endpoint_origin, endpoint_base_url, lifecycle_state, capabilities_json, account_tier,
        COALESCE((SELECT cp.thinking_effort FROM connection_preferences cp WHERE cp.connection_id = connections.id), 'default')
        """;

    private static readonly JsonSerializerOptions CapabilitiesJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    private readonly string _databasePath;
    private readonly FileStream _profileLock;
    private readonly SqliteConnection _connection;
    private readonly string _legacyModelPath;
    private readonly string _attachmentsDirectory;
    private bool _disposed;

    public ChatStore(string databasePath)
    {
        var path = Path.GetFullPath(databasePath);
        _databasePath = path;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        _legacyModelPath = Path.Combine(directory, "openai-model.txt");
        _attachmentsDirectory = Path.Combine(directory, "attachments");

        // Keep the lock file in place. Its handle is released even after a process crash.
        _profileLock = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());

        try
        {
            _connection.Open();
            _connection.CreateFunction<string, string, bool>("chat_contains",
                (value, term) => value.Contains(term, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
            Initialize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IReadOnlyList<ChatConnection> ListConnections()
    {
        lock (_gate)
        {
            using var command = Command($"""
                SELECT {ConnectionColumns} FROM connections
                ORDER BY display_name COLLATE NOCASE, id;
                """, null);
            using var reader = command.ExecuteReader();
            var connections = new List<ChatConnection>();
            while (reader.Read())
            {
                connections.Add(ReadConnection(reader));
            }

            return connections;
        }
    }

    public ChatConnection? GetConnection(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_gate)
        {
            using var command = Command($"""
                SELECT {ConnectionColumns} FROM connections WHERE id = $id;
                """, null, ("$id", id));
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadConnection(reader) : null;
        }
    }

    public ChatConnection SaveConnection(ChatConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.DisplayName);
        ArgumentNullException.ThrowIfNull(connection.Model);
        if (connection.Provider is not ("openai" or "anthropic" or "gemini" or "deepseek" or "grok" or "compatible" or "codex" or "claude-code"))
        {
            throw new ArgumentException("Unsupported account provider.", nameof(connection));
        }

        if (connection.WorkspaceId is not null &&
            connection.Provider is not ("anthropic" or "gemini" or "codex" or "claude-code"))
        {
            throw new ArgumentException("Workspace or project IDs are not supported for this provider.", nameof(connection));
        }

        string accessKind = FormatAccessKind(connection.AccessKind);
        string billingKind = FormatBillingKind(connection.BillingKind);
        string lifecycleState = FormatLifecycleState(connection.LifecycleState);
        string? capabilitiesJson = SerializeCapabilities(connection.Capabilities);
        string? normalizedOrigin = string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? null
            : OriginCredentialGuard.NormalizeOrigin(connection.EndpointOrigin);

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            ChatConnection saved;
            using (var command = Command($"""
                INSERT INTO connections (
                    id, display_name, model, provider, credential_revision, workspace_id,
                    access_kind, billing_kind, endpoint_origin, endpoint_base_url, lifecycle_state, capabilities_json, account_tier)
                VALUES (
                    $id, $name, $model, $provider, $revision, $workspace,
                    $accessKind, $billingKind, $endpointOrigin, $endpointBaseUrl, $lifecycleState, $capabilitiesJson, $accountTier)
                ON CONFLICT (id) DO UPDATE SET
                    display_name = excluded.display_name,
                    model = excluded.model,
                    credential_revision = connections.credential_revision
                        + (connections.workspace_id IS NOT excluded.workspace_id
                           OR connections.endpoint_origin IS NOT excluded.endpoint_origin
                           OR connections.billing_kind IS NOT excluded.billing_kind),
                    workspace_id = excluded.workspace_id,
                    access_kind = excluded.access_kind,
                    billing_kind = excluded.billing_kind,
                    endpoint_origin = excluded.endpoint_origin,
                    endpoint_base_url = excluded.endpoint_base_url,
                    lifecycle_state = excluded.lifecycle_state,
                    capabilities_json = excluded.capabilities_json,
                    account_tier = excluded.account_tier
                WHERE connections.provider = excluded.provider
                    AND connections.credential_revision = excluded.credential_revision
                RETURNING {ConnectionColumns};
                """, transaction,
                ("$id", connection.Id),
                ("$name", connection.DisplayName),
                ("$model", connection.Model),
                ("$provider", connection.Provider),
                ("$revision", connection.CredentialRevision),
                ("$workspace", (object?)connection.WorkspaceId ?? DBNull.Value),
                ("$accessKind", accessKind),
                ("$billingKind", billingKind),
                ("$endpointOrigin", (object?)normalizedOrigin ?? DBNull.Value),
                ("$endpointBaseUrl", (object?)connection.EndpointBaseUrl ?? DBNull.Value),
                ("$lifecycleState", lifecycleState),
                ("$capabilitiesJson", (object?)capabilitiesJson ?? DBNull.Value),
                ("$accountTier", (object?)connection.AccountTier ?? DBNull.Value)))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                {
                    throw new InvalidOperationException("The account provider or saved credential has changed.");
                }

                saved = ReadConnection(reader);
            }

            Execute("""
                INSERT INTO connection_preferences (connection_id, thinking_effort, updated_utc)
                VALUES ($id, $effort, $now)
                ON CONFLICT (connection_id) DO UPDATE SET
                    thinking_effort = excluded.thinking_effort,
                    updated_utc = excluded.updated_utc;
                """, transaction,
                ("$id", connection.Id),
                ("$effort", ThinkingEffortFormatters.FormatWireValue(connection.ThinkingEffort)),
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            transaction.Commit();
            return saved with { ThinkingEffort = connection.ThinkingEffort };
        }
    }

    public ChatConnection AdvanceCredentialRevision(string connectionId)
    {
        lock (_gate)
        {
            using var command = Command($"""
                UPDATE connections SET credential_revision = credential_revision + 1 WHERE id = $id
                RETURNING {ConnectionColumns};
                """, null, ("$id", connectionId));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The account no longer exists.");
            }

            return ReadConnection(reader);
        }
    }

    public ChatConnection UpdateConnectionLifecycle(string connectionId, SessionLifecycleState lifecycleState)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        string formatted = FormatLifecycleState(lifecycleState);
        lock (_gate)
        {
            using var command = Command($"""
                UPDATE connections SET lifecycle_state = $state WHERE id = $id
                RETURNING {ConnectionColumns};
                """, null, ("$id", connectionId), ("$state", formatted));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The account no longer exists.");
            }

            return ReadConnection(reader);
        }
    }

    public ChatConnection UpdateConnectionCapabilities(string connectionId, EndpointCapabilities? capabilities)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        string? capabilitiesJson = SerializeCapabilities(capabilities);
        lock (_gate)
        {
            using var command = Command($"""
                UPDATE connections SET capabilities_json = $capabilities WHERE id = $id
                RETURNING {ConnectionColumns};
                """, null, ("$id", connectionId), ("$capabilities", (object?)capabilitiesJson ?? DBNull.Value));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The account no longer exists.");
            }

            return ReadConnection(reader);
        }
    }

    public ChatConnection UpdateConnectionAccountTier(string connectionId, string? accountTier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        lock (_gate)
        {
            using var command = Command($"""
                UPDATE connections SET account_tier = $tier WHERE id = $id
                RETURNING {ConnectionColumns};
                """, null, ("$id", connectionId), ("$tier", (object?)accountTier ?? DBNull.Value));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The account no longer exists.");
            }

            return ReadConnection(reader);
        }
    }

    public ChatConnection UpdateConnectionModelAndThinking(
        string connectionId,
        string model,
        ThinkingEffort? thinkingEffort = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentNullException.ThrowIfNull(model);

        string trimmedId = connectionId.Trim();
        string trimmedModel = model.Trim();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            ChatConnection updated;
            using (var command = Command($"""
                UPDATE connections SET model = $model WHERE id = $id
                RETURNING {ConnectionColumns};
                """, transaction, ("$id", trimmedId), ("$model", trimmedModel)))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                {
                    throw new InvalidOperationException("The account no longer exists.");
                }

                updated = ReadConnection(reader);
            }

            if (thinkingEffort is { } explicitEffort)
            {
                Execute("""
                    INSERT INTO connection_preferences (connection_id, thinking_effort, updated_utc)
                    VALUES ($id, $effort, $now)
                    ON CONFLICT (connection_id) DO UPDATE SET
                        thinking_effort = excluded.thinking_effort,
                        updated_utc = excluded.updated_utc;
                    """, transaction,
                    ("$id", trimmedId),
                    ("$effort", ThinkingEffortFormatters.FormatWireValue(explicitEffort)),
                    ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

                updated = updated with { ThinkingEffort = explicitEffort };
            }

            transaction.Commit();
            return updated;
        }
    }

    public ConnectionModelCatalogRecord SaveConnectionModelCatalog(
        string connectionId,
        string provider,
        IEnumerable<string> models,
        long? fetchedUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(models);

        string trimmedId = connectionId.Trim();
        string trimmedProvider = provider.Trim().ToLowerInvariant();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cleanModels = new List<string>();
        foreach (var raw in models)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string m = raw.Trim();
            if (seen.Add(m))
                cleanModels.Add(m);
        }

        long ts = fetchedUtc ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string modelsJson = JsonSerializer.Serialize(cleanModels);

        lock (_gate)
        {
            using var existsCmd = Command("SELECT 1 FROM connections WHERE id = $id;", null, ("$id", trimmedId));
            if (existsCmd.ExecuteScalar() is null)
            {
                throw new InvalidOperationException($"The account '{trimmedId}' does not exist.");
            }

            Execute("""
                INSERT INTO connection_model_catalogs (connection_id, provider, models_json, fetched_utc)
                VALUES ($id, $provider, $modelsJson, $fetchedUtc)
                ON CONFLICT (connection_id) DO UPDATE SET
                    provider = excluded.provider,
                    models_json = excluded.models_json,
                    fetched_utc = excluded.fetched_utc;
                """, null,
                ("$id", trimmedId),
                ("$provider", trimmedProvider),
                ("$modelsJson", modelsJson),
                ("$fetchedUtc", ts));

            return new ConnectionModelCatalogRecord(trimmedId, trimmedProvider, cleanModels, ts);
        }
    }

    public ConnectionModelCatalogRecord? GetConnectionModelCatalog(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
            return null;

        string trimmedId = connectionId.Trim();
        lock (_gate)
        {
            using var command = Command("""
                SELECT connection_id, provider, models_json, fetched_utc
                FROM connection_model_catalogs
                WHERE connection_id = $id;
                """, null, ("$id", trimmedId));
            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadModelCatalog(reader) : null;
        }
    }

    public IReadOnlyDictionary<string, ConnectionModelCatalogRecord> ListConnectionModelCatalogs()
    {
        lock (_gate)
        {
            using var command = Command("""
                SELECT connection_id, provider, models_json, fetched_utc
                FROM connection_model_catalogs
                ORDER BY connection_id;
                """, null);
            using var reader = command.ExecuteReader();
            var map = new Dictionary<string, ConnectionModelCatalogRecord>(StringComparer.Ordinal);
            while (reader.Read())
            {
                var record = ReadModelCatalog(reader);
                map[record.ConnectionId] = record;
            }

            return map;
        }
    }

    public bool RemoveConnection(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        lock (_gate)
        {
            return Execute("DELETE FROM connections WHERE id = $id;", null, ("$id", id)) > 0;
        }
    }

    public void DeleteConnection(string id) => _ = RemoveConnection(id);

    public bool CanImportLegacyOpenAiConnection()
    {
        lock (_gate)
        {
            return !LegacyOpenAiConnectionHandled(null);
        }
    }

    // Settings can discover a key-only M1 setup when the user opens the account manager.
    public void ImportLegacyOpenAiConnection()
    {
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (!LegacyOpenAiConnectionHandled(transaction))
            {
                ImportLegacyOpenAiConnection(ReadLegacyOpenAiModel() ?? "", transaction);
            }

            transaction.Commit();
        }
    }

    public IReadOnlyList<ChatThread> ListThreads(string search = "")
    {
        lock (_gate)
        {
            using var command = Command("""
                SELECT id, title, draft FROM threads
                WHERE $search = '' OR chat_contains(title, $search) OR EXISTS (
                    SELECT 1 FROM turns WHERE turns.thread_id = threads.id AND (
                        chat_contains(turns.text, $search) OR EXISTS (
                            SELECT 1 FROM turn_attachments
                            WHERE turn_attachments.turn_id = turns.id AND chat_contains(turn_attachments.file_name, $search)
                        )
                    )
                )
                ORDER BY touched_utc DESC, rowid DESC;
                """, null, ("$search", search.Trim()));
            using var reader = command.ExecuteReader();
            var threads = new List<ChatThread>();
            while (reader.Read())
            {
                threads.Add(new ChatThread(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }

            return threads;
        }
    }

    public ChatThread CreateThread()
    {
        lock (_gate)
        {
            var thread = new ChatThread(Guid.NewGuid().ToString("N"), DefaultTitle, "");
            Execute("""
                INSERT INTO threads (id, title, touched_utc) VALUES ($id, $title, $now);
                """, null, ("$id", thread.Id), ("$title", thread.Title), ("$now", DateTime.UtcNow.Ticks));
            return thread;
        }
    }

    public IReadOnlyList<ChatTurn> GetTurns(string threadId)
    {
        return ReadTurns(threadId, """
            SELECT id, role, text, connection_id, model, status, provider, connection_name, credential_revision,
                input_tokens, output_tokens FROM turns
            WHERE thread_id = $thread ORDER BY sequence;
            """);
    }

    // Call after preparing a reply or regeneration. The prompt includes user turns and earlier completed replies.
    public IReadOnlyList<ChatTurn> GetPromptHistory(string threadId)
    {
        return ReadTurns(threadId, """
            SELECT id, role, text, connection_id, model, status, provider, connection_name, credential_revision,
                input_tokens, output_tokens FROM turns
            WHERE thread_id = $thread AND status = 'complete'
                AND sequence <= (SELECT MAX(sequence) FROM turns WHERE thread_id = $thread AND role = 'user')
            ORDER BY sequence;
            """);
    }

    public IReadOnlyList<ChatAttachment> GetDraftAttachments(string threadId)
    {
        lock (_gate)
        {
            return ReadDraftAttachments(threadId, null);
        }
    }

    public ChatAttachment AddDraftAttachment(string threadId, ValidatedAttachment attachment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(attachment);

        lock (_gate)
        {
            using var currentCount = Command("SELECT COUNT(*) FROM draft_attachments WHERE thread_id = $thread;",
                null, ("$thread", threadId));
            var count = (long)currentCount.ExecuteScalar()!;
            if (count >= ChatAttachmentValidator.MaxAttachmentsPerTurn)
            {
                throw new InvalidOperationException($"Attach at most {ChatAttachmentValidator.MaxAttachmentsPerTurn} files per message.");
            }

            var blobPath = StoreBlob(attachment.Sha256, attachment.Bytes);
            var id = Guid.NewGuid().ToString("N");
            var kind = FormatKind(attachment.Kind);
            Execute("""
                INSERT INTO draft_attachments (id, thread_id, file_name, media_type, kind, byte_length, sha256)
                VALUES ($id, $thread, $name, $mediaType, $kind, $length, $sha256);
                """, null, ("$id", id), ("$thread", threadId), ("$name", attachment.FileName),
                ("$mediaType", attachment.MediaType), ("$kind", kind), ("$length", attachment.Bytes.LongLength),
                ("$sha256", attachment.Sha256));

            return new ChatAttachment(id, attachment.FileName, attachment.MediaType, attachment.Kind,
                attachment.Bytes.LongLength, attachment.Sha256)
            {
                StoragePath = blobPath
            };
        }
    }

    public void RemoveDraftAttachment(string threadId, string attachmentId)
    {
        lock (_gate)
        {
            string? sha256 = null;
            using (var command = Command("""
                DELETE FROM draft_attachments WHERE thread_id = $thread AND id = $id RETURNING sha256;
                """, null, ("$thread", threadId), ("$id", attachmentId)))
            {
                if (command.ExecuteScalar() is string removed)
                    sha256 = removed;
            }

            if (sha256 is not null)
                CleanupOrphanedBlobs([sha256]);
        }
    }

    public void SaveDraft(string threadId, string draft)
    {
        lock (_gate)
        {
            Execute("UPDATE threads SET draft = $draft WHERE id = $id AND draft <> $draft;",
                null, ("$id", threadId), ("$draft", draft));
        }
    }

    public void RenameThread(string threadId, string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        lock (_gate)
        {
            Execute("UPDATE threads SET title = $title, auto_title = 0 WHERE id = $id;",
                null, ("$id", threadId), ("$title", title.Trim()));
        }
    }

    public void DeleteThread(string threadId)
    {
        lock (_gate)
        {
            var hashes = CollectThreadHashes(threadId);
            Execute("DELETE FROM threads WHERE id = $id;", null, ("$id", threadId));
            CleanupOrphanedBlobs(hashes);
        }
    }

    public ChatTurn BeginReply(string threadId, string userText, ChatConnection connection)
    {
        ArgumentNullException.ThrowIfNull(userText);
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var draftAttachments = ReadDraftAttachments(threadId, transaction);
            if (string.IsNullOrWhiteSpace(userText) && draftAttachments.Count == 0)
            {
                throw new ArgumentException("Enter a message or attach a file before sending.", nameof(userText));
            }

            var titleSource = !string.IsNullOrWhiteSpace(userText) ? userText : draftAttachments[0].FileName;
            Execute("""
                UPDATE threads SET draft = '', title = CASE auto_title WHEN 1 THEN $title ELSE title END,
                    auto_title = 0, touched_utc = $now
                WHERE id = $thread;
                """, transaction, ("$thread", threadId), ("$title", TitleFrom(titleSource)), ("$now", DateTime.UtcNow.Ticks));

            var userTurn = InsertTurn(threadId, "user", userText, connection, "complete", draftAttachments, transaction);
            if (draftAttachments.Count > 0)
            {
                foreach (var attachment in draftAttachments)
                {
                    Execute("""
                        INSERT INTO turn_attachments (id, turn_id, file_name, media_type, kind, byte_length, sha256)
                        VALUES ($id, $turn, $name, $mediaType, $kind, $length, $sha256);
                        """, transaction, ("$id", attachment.Id), ("$turn", userTurn.Id), ("$name", attachment.FileName),
                        ("$mediaType", attachment.MediaType), ("$kind", FormatKind(attachment.Kind)),
                        ("$length", attachment.ByteLength), ("$sha256", attachment.Sha256));
                }

                Execute("DELETE FROM draft_attachments WHERE thread_id = $thread;", transaction, ("$thread", threadId));
            }

            var reply = InsertTurn(threadId, "assistant", "", connection, "streaming", AttachmentList.Empty, transaction);
            transaction.Commit();
            return reply;
        }
    }

    public ChatTurn BeginRegeneration(string threadId, ChatConnection connection)
    {
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            using var existingPrompt = Command("SELECT 1 FROM turns WHERE thread_id = $thread AND role = 'user' LIMIT 1;",
                transaction, ("$thread", threadId));
            if (existingPrompt.ExecuteScalar() is null)
            {
                throw new InvalidOperationException("The conversation has no message to answer.");
            }

            var reply = InsertTurn(threadId, "assistant", "", connection, "streaming", AttachmentList.Empty, transaction);
            Execute("UPDATE threads SET touched_utc = $now WHERE id = $thread;",
                transaction, ("$thread", threadId), ("$now", DateTime.UtcNow.Ticks));
            transaction.Commit();
            return reply;
        }
    }

    public void UpdateReply(string turnId, string text, string status, TokenUsage? usage = null)
    {
        if (status is not ("streaming" or "complete" or "interrupted" or "failed"))
        {
            throw new ArgumentException("Unsupported reply status.", nameof(status));
        }

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var changed = Execute("""
                UPDATE turns SET text = $text, status = $status,
                    input_tokens = COALESCE($input, input_tokens), output_tokens = COALESCE($output, output_tokens)
                WHERE id = $id AND status = 'streaming';
                """, transaction, ("$id", turnId), ("$text", text), ("$status", status),
                ("$input", (object?)usage?.InputTokens ?? DBNull.Value),
                ("$output", (object?)usage?.OutputTokens ?? DBNull.Value));
            if (changed != 1)
            {
                throw new InvalidOperationException("The reply is no longer streaming.");
            }

            if (status == "complete")
            {
                // Commit the replacement and remove prior attempts for this prompt in the same transaction.
                Execute("""
                    WITH reply AS (SELECT thread_id, sequence FROM turns WHERE id = $id)
                    DELETE FROM turns
                    WHERE thread_id = (SELECT thread_id FROM reply) AND role = 'assistant'
                        AND sequence < (SELECT sequence FROM reply)
                        AND sequence > (SELECT MAX(sequence) FROM turns
                            WHERE thread_id = (SELECT thread_id FROM reply) AND role = 'user');
                    """, transaction, ("$id", turnId));
            }

            transaction.Commit();
        }
    }

    public IReadOnlyList<ChatTurn> AppendTurnsBatch(
        string threadId,
        IReadOnlyList<(string Role, string Text, string Status)> turns,
        ChatConnection connection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(connection);

        if (turns.Count == 0)
            return [];

        string trimmedThread = threadId.Trim();
        var inserted = new List<ChatTurn>(turns.Count);

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            using (var existsCmd = Command("SELECT 1 FROM threads WHERE id = $id;", transaction, ("$id", trimmedThread)))
            {
                if (existsCmd.ExecuteScalar() is null)
                    throw new InvalidOperationException($"Thread '{trimmedThread}' does not exist.");
            }

            string? firstUserTitle = null;
            using var insertCmd = _connection.CreateCommand();
            insertCmd.Transaction = transaction;
            insertCmd.CommandText = """
                INSERT INTO turns (id, thread_id, role, text, connection_id, model, status, provider, connection_name, credential_revision)
                VALUES ($id, $thread, $role, $text, $connection, $model, $status, $provider, $name, $revision);
                """;
            var idParam = insertCmd.Parameters.Add("$id", SqliteType.Text);
            insertCmd.Parameters.AddWithValue("$thread", trimmedThread);
            var roleParam = insertCmd.Parameters.Add("$role", SqliteType.Text);
            var textParam = insertCmd.Parameters.Add("$text", SqliteType.Text);
            insertCmd.Parameters.AddWithValue("$connection", connection.Id);
            insertCmd.Parameters.AddWithValue("$model", connection.Model);
            var statusParam = insertCmd.Parameters.Add("$status", SqliteType.Text);
            insertCmd.Parameters.AddWithValue("$provider", connection.Provider);
            insertCmd.Parameters.AddWithValue("$name", connection.DisplayName);
            insertCmd.Parameters.AddWithValue("$revision", connection.CredentialRevision);

            for (int i = 0; i < turns.Count; i++)
            {
                var (role, text, status) = turns[i];
                if (role is not ("user" or "assistant"))
                    throw new ArgumentException($"Unsupported turn role '{role}'.", nameof(turns));
                string effStatus = role == "user" ? "complete" : (string.IsNullOrWhiteSpace(status) ? "complete" : status);
                if (effStatus is not ("streaming" or "complete" or "interrupted" or "failed"))
                    throw new ArgumentException($"Unsupported turn status '{effStatus}'.", nameof(turns));

                string safeText = text ?? "";
                if (firstUserTitle is null && role == "user" && !string.IsNullOrWhiteSpace(safeText))
                    firstUserTitle = TitleFrom(safeText);

                string id = Guid.NewGuid().ToString("N");
                idParam.Value = id;
                roleParam.Value = role;
                textParam.Value = safeText;
                statusParam.Value = effStatus;
                insertCmd.ExecuteNonQuery();

                inserted.Add(new ChatTurn(
                    id,
                    role,
                    safeText,
                    connection.Id,
                    connection.Model,
                    effStatus,
                    connection.Provider,
                    connection.DisplayName,
                    connection.CredentialRevision,
                    Attachments: AttachmentList.Empty));
            }

            if (firstUserTitle is not null)
            {
                Execute("""
                    UPDATE threads SET draft = '', title = CASE auto_title WHEN 1 THEN $title ELSE title END,
                        auto_title = 0, touched_utc = $now
                    WHERE id = $thread;
                    """, transaction, ("$thread", trimmedThread), ("$title", firstUserTitle), ("$now", DateTime.UtcNow.Ticks));
            }
            else
            {
                Execute("UPDATE threads SET touched_utc = $now WHERE id = $thread;",
                    transaction, ("$thread", trimmedThread), ("$now", DateTime.UtcNow.Ticks));
            }

            transaction.Commit();
        }

        return inserted;
    }

    public int SeedSyntheticTurns(
        string threadId,
        int messageCount,
        ChatConnection connection,
        Func<int, (string Role, string Text)>? turnGenerator = null)
    {
        if (messageCount <= 0)
            return 0;

        var batch = new List<(string Role, string Text, string Status)>(messageCount);
        for (int i = 0; i < messageCount; i++)
        {
            if (turnGenerator is not null)
            {
                var (role, text) = turnGenerator(i);
                batch.Add((role, text, "complete"));
            }
            else
            {
                bool isUser = (i % 2) == 0;
                string role = isUser ? "user" : "assistant";
                string text = isUser
                    ? $"User message #{i + 1}: verify responsive virtualized timeline rendering and smooth scrolling."
                    : $"Assistant response #{i + 1}: confirmed steady-state viewport virtualization at message {i + 1}.";
                batch.Add((role, text, "complete"));
            }
        }

        return AppendTurnsBatch(threadId, batch, connection).Count;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _connection.Dispose();
            }
            finally
            {
                _profileLock.Dispose();
            }
        }
    }

    private void Initialize()
    {
        // The profile lock covers schema changes, crash recovery and the lifetime of this connection.
        using var versionCommand = Command("PRAGMA user_version;", null);
        var version = (long)versionCommand.ExecuteScalar()!;
        if (version > SchemaVersion)
        {
            throw new InvalidOperationException("This chat history requires a newer version of Kittex.");
        }

        if (version is > 0 and < 4)
        {
            CreatePreMigrationBackup(_databasePath);
        }

        Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL;", null);
        using var transaction = BeginTransaction();
        if (version == 0)
        {
            Execute("""
                CREATE TABLE threads (
                    id TEXT PRIMARY KEY NOT NULL,
                    title TEXT NOT NULL,
                    draft TEXT NOT NULL DEFAULT '',
                    auto_title INTEGER NOT NULL DEFAULT 1,
                    touched_utc INTEGER NOT NULL
                );
                CREATE INDEX threads_by_activity ON threads(touched_utc);

                CREATE TABLE turns (
                    sequence INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                    role TEXT NOT NULL CHECK(role IN ('user', 'assistant')),
                    text TEXT NOT NULL,
                    connection_id TEXT NOT NULL,
                    model TEXT NOT NULL,
                    status TEXT NOT NULL CHECK(status IN ('streaming', 'complete', 'interrupted', 'failed')),
                    CHECK(role = 'assistant' OR status = 'complete')
                );
                CREATE INDEX turns_by_thread ON turns(thread_id, sequence);
                CREATE UNIQUE INDEX one_stream_per_thread ON turns(thread_id) WHERE status = 'streaming';

                """, transaction);
        }

        if (version < 2)
        {
            Execute("""
                CREATE TABLE connections (
                    id TEXT PRIMARY KEY NOT NULL,
                    display_name TEXT NOT NULL,
                    model TEXT NOT NULL,
                    provider TEXT NOT NULL CHECK(provider IN ('openai', 'anthropic')),
                    credential_revision INTEGER NOT NULL DEFAULT 0
                        CHECK(typeof(credential_revision) = 'integer' AND credential_revision >= 0),
                    workspace_id TEXT CHECK(provider = 'anthropic' OR workspace_id IS NULL)
                );
                CREATE TABLE local_migrations (name TEXT PRIMARY KEY NOT NULL);

                ALTER TABLE turns ADD COLUMN provider TEXT NOT NULL DEFAULT 'unknown';
                ALTER TABLE turns ADD COLUMN connection_name TEXT NOT NULL DEFAULT '';
                ALTER TABLE turns ADD COLUMN credential_revision INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE turns ADD COLUMN input_tokens INTEGER CHECK(input_tokens >= 0);
                ALTER TABLE turns ADD COLUMN output_tokens INTEGER CHECK(output_tokens >= 0);
                UPDATE turns SET
                    provider = CASE connection_id WHEN 'openai-api' THEN 'openai' WHEN 'local-demo' THEN 'local' ELSE 'unknown' END,
                    connection_name = CASE connection_id
                        WHEN 'openai-api' THEN 'OpenAI API' WHEN 'local-demo' THEN 'Local demo' ELSE connection_id END;

                PRAGMA user_version = 2;
                """, transaction);
        }

        if (version < 3)
        {
            Execute("""
                CREATE TABLE draft_attachments (
                    position INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                    file_name TEXT NOT NULL,
                    media_type TEXT NOT NULL,
                    kind TEXT NOT NULL CHECK(kind IN ('image', 'pdf', 'text')),
                    byte_length INTEGER NOT NULL CHECK(byte_length > 0),
                    sha256 TEXT NOT NULL
                );
                CREATE INDEX draft_attachments_by_thread ON draft_attachments(thread_id, position);

                CREATE TABLE turn_attachments (
                    position INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    turn_id TEXT NOT NULL REFERENCES turns(id) ON DELETE CASCADE,
                    file_name TEXT NOT NULL,
                    media_type TEXT NOT NULL,
                    kind TEXT NOT NULL CHECK(kind IN ('image', 'pdf', 'text')),
                    byte_length INTEGER NOT NULL CHECK(byte_length > 0),
                    sha256 TEXT NOT NULL
                );
                CREATE INDEX turn_attachments_by_turn ON turn_attachments(turn_id, position);

                PRAGMA user_version = 3;
                """, transaction);
        }

        if (version < 4)
        {
            Execute("""
                CREATE TABLE connections_v4 (
                    id TEXT PRIMARY KEY NOT NULL,
                    display_name TEXT NOT NULL,
                    model TEXT NOT NULL,
                    provider TEXT NOT NULL CHECK(provider IN ('openai', 'anthropic', 'gemini', 'deepseek', 'grok', 'compatible', 'codex', 'claude-code')),
                    credential_revision INTEGER NOT NULL DEFAULT 0
                        CHECK(typeof(credential_revision) = 'integer' AND credential_revision >= 0),
                    workspace_id TEXT CHECK(provider IN ('anthropic', 'gemini', 'codex', 'claude-code') OR workspace_id IS NULL),
                    access_kind TEXT NOT NULL DEFAULT 'native_chat'
                        CHECK(access_kind IN ('native_chat', 'subscription_session', 'external_handoff')),
                    billing_kind TEXT NOT NULL DEFAULT 'work_api'
                        CHECK(billing_kind IN ('work_api', 'personal_subscription', 'personal_api', 'local_endpoint')),
                    endpoint_origin TEXT,
                    endpoint_base_url TEXT,
                    lifecycle_state TEXT NOT NULL DEFAULT 'active'
                        CHECK(lifecycle_state IN ('active', 'signed_out', 'cancelled', 'expired', 'revoked', 'quota_exhausted')),
                    capabilities_json TEXT,
                    account_tier TEXT
                );

                INSERT INTO connections_v4 (
                    id, display_name, model, provider, credential_revision, workspace_id,
                    access_kind, billing_kind, endpoint_origin, endpoint_base_url, lifecycle_state, capabilities_json, account_tier)
                SELECT
                    id, display_name, model, provider, credential_revision, workspace_id,
                    'native_chat', 'work_api', NULL, NULL, 'active', NULL, NULL
                FROM connections;

                DROP TABLE connections;
                ALTER TABLE connections_v4 RENAME TO connections;

                PRAGMA user_version = 4;
                """, transaction);
        }

        Execute("""
            CREATE TABLE IF NOT EXISTS connection_model_catalogs (
                connection_id TEXT PRIMARY KEY NOT NULL REFERENCES connections(id) ON DELETE CASCADE,
                provider TEXT NOT NULL,
                models_json TEXT NOT NULL DEFAULT '[]',
                fetched_utc INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS connection_preferences (
                connection_id TEXT PRIMARY KEY NOT NULL REFERENCES connections(id) ON DELETE CASCADE,
                thinking_effort TEXT NOT NULL DEFAULT 'default',
                updated_utc INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_preferences (
                key TEXT PRIMARY KEY NOT NULL,
                value TEXT NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            """, transaction);

        if (!LegacyOpenAiConnectionHandled(transaction))
        {
            string? legacyModel = null;
            try
            {
                legacyModel = ReadLegacyOpenAiModel();
            }
            catch (IOException)
            {
                // An unavailable legacy settings file should leave the conversation history usable.
            }
            catch (UnauthorizedAccessException)
            {
                // Retry if access to the legacy settings file is restored.
            }

            if (legacyModel is not null)
            {
                ImportLegacyOpenAiConnection(legacyModel, transaction);
            }
        }

        Execute("UPDATE turns SET status = 'interrupted' WHERE status = 'streaming';", transaction);
        transaction.Commit();
    }

    private void CreatePreMigrationBackup(string databasePath)
    {
        var backupPath = databasePath + ".bak-v3";
        if (File.Exists(backupPath))
            File.Delete(backupPath);
        if (File.Exists(backupPath + "-wal"))
            File.Delete(backupPath + "-wal");
        if (File.Exists(backupPath + "-shm"))
            File.Delete(backupPath + "-shm");

        Execute("PRAGMA wal_checkpoint(TRUNCATE);", null);
        using var backupConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Pooling = false
        }.ToString());
        backupConnection.Open();
        _connection.BackupDatabase(backupConnection);
    }

    private bool LegacyOpenAiConnectionHandled(SqliteTransaction? transaction)
    {
        using var command = Command("""
            SELECT 1 FROM local_migrations WHERE name = 'legacy_openai_connection';
            """, transaction);
        return command.ExecuteScalar() is not null;
    }

    private string? ReadLegacyOpenAiModel()
    {
        try
        {
            return File.ReadAllText(_legacyModelPath).Trim();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private void ImportLegacyOpenAiConnection(string model, SqliteTransaction transaction)
    {
        Execute("""
            INSERT INTO connections (id, display_name, model, provider) VALUES ($id, $name, $model, 'openai')
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO local_migrations (name) VALUES ('legacy_openai_connection');
            """, transaction, ("$id", LegacyOpenAiConnectionId), ("$name", LegacyOpenAiName), ("$model", model));
    }

    private static ChatConnection ReadConnection(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        DisplayName: reader.GetString(1),
        Model: reader.GetString(2),
        Provider: reader.GetString(3),
        CredentialRevision: reader.GetInt64(4),
        WorkspaceId: reader.IsDBNull(5) ? null : reader.GetString(5),
        AccessKind: ParseAccessKind(reader.GetString(6)),
        BillingKind: ParseBillingKind(reader.GetString(7)),
        EndpointOrigin: reader.IsDBNull(8) ? null : reader.GetString(8),
        EndpointBaseUrl: reader.IsDBNull(9) ? null : reader.GetString(9),
        LifecycleState: ParseLifecycleState(reader.GetString(10)),
        Capabilities: reader.IsDBNull(11) ? null : DeserializeCapabilities(reader.GetString(11)),
        AccountTier: reader.IsDBNull(12) ? null : reader.GetString(12),
        ThinkingEffort: reader.IsDBNull(13) ? ThinkingEffort.Default : ThinkingEffortFormatters.ParseWireValue(reader.GetString(13)));

    private static ConnectionModelCatalogRecord ReadModelCatalog(SqliteDataReader reader)
    {
        string connectionId = reader.GetString(0);
        string provider = reader.GetString(1);
        string modelsJson = reader.IsDBNull(2) ? "[]" : reader.GetString(2);
        long fetchedUtc = reader.GetInt64(3);

        var parsedModels = new List<string>();
        try
        {
            var rawArray = JsonSerializer.Deserialize<string[]>(modelsJson);
            if (rawArray is not null)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in rawArray)
                {
                    if (!string.IsNullOrWhiteSpace(item) && seen.Add(item.Trim()))
                        parsedModels.Add(item.Trim());
                }
            }
        }
        catch (JsonException)
        {
        }

        return new ConnectionModelCatalogRecord(connectionId, provider, parsedModels, fetchedUtc);
    }

    public static string FormatAccessKind(ConnectionAccessKind kind) => kind switch
    {
        ConnectionAccessKind.NativeChat => "native_chat",
        ConnectionAccessKind.SubscriptionSession => "subscription_session",
        ConnectionAccessKind.ExternalHandoff => "external_handoff",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static ConnectionAccessKind ParseAccessKind(string value) => value switch
    {
        "native_chat" => ConnectionAccessKind.NativeChat,
        "subscription_session" => ConnectionAccessKind.SubscriptionSession,
        "external_handoff" => ConnectionAccessKind.ExternalHandoff,
        _ => throw new InvalidOperationException($"Unsupported saved connection access kind: {value}.")
    };

    public static string FormatBillingKind(BillingProfileKind kind) => kind switch
    {
        BillingProfileKind.WorkApi => "work_api",
        BillingProfileKind.PersonalSubscription => "personal_subscription",
        BillingProfileKind.PersonalApi => "personal_api",
        BillingProfileKind.LocalEndpoint => "local_endpoint",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static BillingProfileKind ParseBillingKind(string value) => value switch
    {
        "work_api" => BillingProfileKind.WorkApi,
        "personal_subscription" => BillingProfileKind.PersonalSubscription,
        "personal_api" => BillingProfileKind.PersonalApi,
        "local_endpoint" => BillingProfileKind.LocalEndpoint,
        _ => throw new InvalidOperationException($"Unsupported saved billing profile kind: {value}.")
    };

    public string? GetAppPreference(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        lock (_gate)
        {
            using var command = Command(
                "SELECT value FROM app_preferences WHERE key = $key;",
                null,
                ("$key", key.Trim()));
            return command.ExecuteScalar() as string;
        }
    }

    public void SetAppPreference(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        lock (_gate)
        {
            Execute("""
                INSERT INTO app_preferences (key, value, updated_utc)
                VALUES ($key, $val, $now)
                ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_utc = excluded.updated_utc;
                """, null, ("$key", key.Trim()), ("$val", value), ("$now", DateTime.UtcNow.Ticks));
        }
    }

    public static string FormatLifecycleState(SessionLifecycleState state) => state switch
    {
        SessionLifecycleState.Active => "active",
        SessionLifecycleState.SignedOut => "signed_out",
        SessionLifecycleState.Cancelled => "cancelled",
        SessionLifecycleState.Expired => "expired",
        SessionLifecycleState.Revoked => "revoked",
        SessionLifecycleState.QuotaExhausted => "quota_exhausted",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    public static SessionLifecycleState ParseLifecycleState(string value) => value switch
    {
        "active" => SessionLifecycleState.Active,
        "signed_out" => SessionLifecycleState.SignedOut,
        "cancelled" => SessionLifecycleState.Cancelled,
        "expired" => SessionLifecycleState.Expired,
        "revoked" => SessionLifecycleState.Revoked,
        "quota_exhausted" => SessionLifecycleState.QuotaExhausted,
        _ => throw new InvalidOperationException($"Unsupported saved session lifecycle state: {value}.")
    };

    private static string? SerializeCapabilities(EndpointCapabilities? capabilities) =>
        capabilities is null ? null : JsonSerializer.Serialize(capabilities, CapabilitiesJsonOptions);

    private static EndpointCapabilities DeserializeCapabilities(string json) =>
        JsonSerializer.Deserialize<EndpointCapabilities>(json, CapabilitiesJsonOptions)
        ?? throw new InvalidOperationException("Saved endpoint capabilities could not be read.");

    private IReadOnlyList<ChatAttachment> ReadDraftAttachments(string threadId, SqliteTransaction? transaction)
    {
        using var command = Command("""
            SELECT id, file_name, media_type, kind, byte_length, sha256 FROM draft_attachments
            WHERE thread_id = $thread ORDER BY position;
            """, transaction, ("$thread", threadId));
        using var reader = command.ExecuteReader();
        var attachments = new List<ChatAttachment>();
        while (reader.Read())
        {
            attachments.Add(ReadAttachment(reader));
        }

        return attachments;
    }

    private Dictionary<string, List<ChatAttachment>> ReadTurnAttachments(string threadId)
    {
        using var command = Command("""
            SELECT turn_attachments.turn_id, turn_attachments.id, turn_attachments.file_name,
                turn_attachments.media_type, turn_attachments.kind, turn_attachments.byte_length, turn_attachments.sha256
            FROM turn_attachments
            JOIN turns ON turns.id = turn_attachments.turn_id
            WHERE turns.thread_id = $thread
            ORDER BY turn_attachments.position;
            """, null, ("$thread", threadId));
        using var reader = command.ExecuteReader();
        var byTurn = new Dictionary<string, List<ChatAttachment>>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var turnId = reader.GetString(0);
            if (!byTurn.TryGetValue(turnId, out var list))
            {
                list = [];
                byTurn[turnId] = list;
            }

            list.Add(ReadAttachment(reader, offset: 1));
        }

        return byTurn;
    }

    private ChatAttachment ReadAttachment(SqliteDataReader reader, int offset = 0)
    {
        var sha256 = reader.GetString(offset + 5);
        return new ChatAttachment(
            reader.GetString(offset),
            reader.GetString(offset + 1),
            reader.GetString(offset + 2),
            ParseKind(reader.GetString(offset + 3)),
            reader.GetInt64(offset + 4),
            sha256)
        {
            StoragePath = Path.Combine(_attachmentsDirectory, sha256)
        };
    }

    private IReadOnlyList<ChatTurn> ReadTurns(string threadId, string sql)
    {
        lock (_gate)
        {
            var attachmentsByTurn = ReadTurnAttachments(threadId);
            using var command = Command(sql, null, ("$thread", threadId));
            using var reader = command.ExecuteReader();
            var turns = new List<ChatTurn>();
            while (reader.Read())
            {
                var turnId = reader.GetString(0);
                long? inputTokens = reader.IsDBNull(9) ? null : reader.GetInt64(9);
                long? outputTokens = reader.IsDBNull(10) ? null : reader.GetInt64(10);
                var usage = inputTokens is null && outputTokens is null ? null : new TokenUsage(inputTokens, outputTokens);
                var attachments = attachmentsByTurn.TryGetValue(turnId, out var attached)
                    ? new AttachmentList(attached)
                    : AttachmentList.Empty;
                turns.Add(new ChatTurn(turnId, reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                    reader.GetString(7), reader.GetInt64(8), usage, attachments));
            }

            return turns;
        }
    }

    private ChatTurn InsertTurn(string threadId, string role, string text, ChatConnection connection,
        string status, IEnumerable<ChatAttachment> attachments, SqliteTransaction transaction)
    {
        var id = Guid.NewGuid().ToString("N");
        Execute("""
            INSERT INTO turns (id, thread_id, role, text, connection_id, model, status, provider, connection_name,
                credential_revision)
            VALUES ($id, $thread, $role, $text, $connection, $model, $status, $provider, $name, $revision);
            """, transaction, ("$id", id), ("$thread", threadId), ("$role", role), ("$text", text),
            ("$connection", connection.Id), ("$model", connection.Model), ("$status", status),
            ("$provider", connection.Provider), ("$name", connection.DisplayName), ("$revision", connection.CredentialRevision));
        return new ChatTurn(id, role, text, connection.Id, connection.Model, status, connection.Provider,
            connection.DisplayName, connection.CredentialRevision, Attachments: new AttachmentList(attachments));
    }

    private string StoreBlob(string sha256, byte[] bytes)
    {
        Directory.CreateDirectory(_attachmentsDirectory);
        var destination = Path.Combine(_attachmentsDirectory, sha256);
        if (File.Exists(destination))
            return destination;

        var staging = Path.Combine(_attachmentsDirectory, $"{sha256}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(staging, bytes);
            File.Move(staging, destination, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
            catch (IOException)
            {
            }
        }

        return destination;
    }

    private List<string> CollectThreadHashes(string threadId)
    {
        using var command = Command("""
            SELECT sha256 FROM draft_attachments WHERE thread_id = $thread
            UNION
            SELECT turn_attachments.sha256 FROM turn_attachments
            JOIN turns ON turns.id = turn_attachments.turn_id
            WHERE turns.thread_id = $thread;
            """, null, ("$thread", threadId));
        using var reader = command.ExecuteReader();
        var hashes = new List<string>();
        while (reader.Read())
            hashes.Add(reader.GetString(0));
        return hashes;
    }

    private void CleanupOrphanedBlobs(IEnumerable<string> candidateHashes)
    {
        foreach (var sha256 in candidateHashes.Distinct(StringComparer.Ordinal))
        {
            using var command = Command("""
                SELECT EXISTS(SELECT 1 FROM draft_attachments WHERE sha256 = $sha)
                    OR EXISTS(SELECT 1 FROM turn_attachments WHERE sha256 = $sha);
                """, null, ("$sha", sha256));
            if ((long)command.ExecuteScalar()! != 0)
                continue;

            try
            {
                var path = Path.Combine(_attachmentsDirectory, sha256);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string FormatKind(ChatAttachmentKind kind) => kind switch
    {
        ChatAttachmentKind.Image => "image",
        ChatAttachmentKind.Pdf => "pdf",
        ChatAttachmentKind.Text => "text",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ChatAttachmentKind ParseKind(string kind) => kind switch
    {
        "image" => ChatAttachmentKind.Image,
        "pdf" => ChatAttachmentKind.Pdf,
        "text" => ChatAttachmentKind.Text,
        _ => throw new InvalidOperationException("Unsupported saved attachment kind.")
    };

    private SqliteTransaction BeginTransaction()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _connection.BeginTransaction(deferred: false);
    }

    private int Execute(string sql, SqliteTransaction? transaction, params (string Name, object Value)[] parameters)
    {
        using var command = Command(sql, transaction, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, SqliteTransaction? transaction, params (string Name, object Value)[] parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }

    private static string TitleFrom(string text)
    {
        const int maxLength = 48;
        var trimmed = text.AsSpan().Trim();
        var lineEnding = trimmed.IndexOfAny('\r', '\n');
        var firstLine = lineEnding < 0 ? trimmed : trimmed[..lineEnding].TrimEnd();
        var end = 0;
        for (var length = 0; length < maxLength && end < firstLine.Length; length++)
        {
            end += StringInfo.GetNextTextElementLength(firstLine[end..]);
        }

        return end == firstLine.Length ? firstLine.ToString() : firstLine[..end].TrimEnd().ToString() + "…";
    }
}
