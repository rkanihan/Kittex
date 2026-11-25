using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed class ChatStore : IDisposable
{
    public const string DefaultTitle = "New conversation";
    public const string LegacyOpenAiConnectionId = "openai-api";
    private const string LegacyOpenAiName = "OpenAI API";
    private const int SchemaVersion = 3;

    private readonly object _gate = new();
    private readonly FileStream _profileLock;
    private readonly SqliteConnection _connection;
    private readonly string _legacyModelPath;
    private readonly string _attachmentsDirectory;
    private bool _disposed;

    public ChatStore(string databasePath)
    {
        var path = Path.GetFullPath(databasePath);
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
            using var command = Command("""
                SELECT id, display_name, model, provider, credential_revision, workspace_id FROM connections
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

    public ChatConnection SaveConnection(ChatConnection connection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.DisplayName);
        ArgumentNullException.ThrowIfNull(connection.Model);
        if (connection.Provider is not ("openai" or "anthropic"))
        {
            throw new ArgumentException("Unsupported account provider.", nameof(connection));
        }

        if (connection.Provider != "anthropic" && connection.WorkspaceId is not null)
        {
            throw new ArgumentException("Workspace IDs are supported for Anthropic accounts.", nameof(connection));
        }

        lock (_gate)
        {
            using var command = Command("""
                INSERT INTO connections (id, display_name, model, provider, credential_revision, workspace_id)
                VALUES ($id, $name, $model, $provider, $revision, $workspace)
                ON CONFLICT (id) DO UPDATE SET display_name = excluded.display_name, model = excluded.model,
                    credential_revision = connections.credential_revision
                        + (connections.workspace_id IS NOT excluded.workspace_id),
                    workspace_id = excluded.workspace_id
                WHERE connections.provider = excluded.provider
                    AND connections.credential_revision = excluded.credential_revision
                RETURNING id, display_name, model, provider, credential_revision, workspace_id;
                """, null, ("$id", connection.Id), ("$name", connection.DisplayName), ("$model", connection.Model),
                ("$provider", connection.Provider), ("$revision", connection.CredentialRevision),
                ("$workspace", (object?)connection.WorkspaceId ?? DBNull.Value));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The account provider or saved credential has changed.");
            }

            return ReadConnection(reader);
        }
    }

    public ChatConnection AdvanceCredentialRevision(string connectionId)
    {
        lock (_gate)
        {
            using var command = Command("""
                UPDATE connections SET credential_revision = credential_revision + 1 WHERE id = $id
                RETURNING id, display_name, model, provider, credential_revision, workspace_id;
                """, null, ("$id", connectionId));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new InvalidOperationException("The account no longer exists.");
            }

            return ReadConnection(reader);
        }
    }

    public void DeleteConnection(string id)
    {
        lock (_gate)
        {
            Execute("DELETE FROM connections WHERE id = $id;", null, ("$id", id));
        }
    }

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
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4),
        reader.IsDBNull(5) ? null : reader.GetString(5));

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
        return _connection.BeginTransaction();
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
