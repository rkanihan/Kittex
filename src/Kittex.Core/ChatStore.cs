using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed class ChatStore : IDisposable
{
    public const string DefaultTitle = "New conversation";
    private const int SchemaVersion = 1;

    private readonly object _gate = new();
    private readonly FileStream _profileLock;
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public ChatStore(string databasePath)
    {
        var path = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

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

    public IReadOnlyList<ChatThread> ListThreads(string search = "")
    {
        lock (_gate)
        {
            using var command = Command("""
                SELECT id, title, draft FROM threads
                WHERE $search = '' OR chat_contains(title, $search) OR EXISTS (
                    SELECT 1 FROM turns WHERE turns.thread_id = threads.id AND chat_contains(turns.text, $search)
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
            SELECT id, role, text, connection_id, model, status FROM turns
            WHERE thread_id = $thread ORDER BY sequence;
            """);
    }

    // Call after preparing a reply or regeneration. The prompt includes user turns and earlier completed replies.
    public IReadOnlyList<ChatTurn> GetPromptHistory(string threadId)
    {
        return ReadTurns(threadId, """
            SELECT id, role, text, connection_id, model, status FROM turns
            WHERE thread_id = $thread AND status = 'complete'
                AND sequence <= (SELECT MAX(sequence) FROM turns WHERE thread_id = $thread AND role = 'user')
            ORDER BY sequence;
            """);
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
            Execute("DELETE FROM threads WHERE id = $id;", null, ("$id", threadId));
        }
    }

    public ChatTurn BeginReply(string threadId, string userText, ChatConnection connection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            Execute("""
                UPDATE threads SET draft = '', title = CASE auto_title WHEN 1 THEN $title ELSE title END,
                    auto_title = 0, touched_utc = $now
                WHERE id = $thread;
                """, transaction, ("$thread", threadId), ("$title", TitleFrom(userText)), ("$now", DateTime.UtcNow.Ticks));
            InsertTurn(threadId, "user", userText, connection, "complete", transaction);
            var reply = InsertTurn(threadId, "assistant", "", connection, "streaming", transaction);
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

            var reply = InsertTurn(threadId, "assistant", "", connection, "streaming", transaction);
            Execute("UPDATE threads SET touched_utc = $now WHERE id = $thread;",
                transaction, ("$thread", threadId), ("$now", DateTime.UtcNow.Ticks));
            transaction.Commit();
            return reply;
        }
    }

    public void UpdateReply(string turnId, string text, string status)
    {
        if (status is not ("streaming" or "complete" or "interrupted" or "failed"))
        {
            throw new ArgumentException("Unsupported reply status.", nameof(status));
        }

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var changed = Execute("""
                UPDATE turns SET text = $text, status = $status WHERE id = $id AND status = 'streaming';
                """, transaction, ("$id", turnId), ("$text", text), ("$status", status));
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

                PRAGMA user_version = 1;
                """, transaction);
        }

        Execute("UPDATE turns SET status = 'interrupted' WHERE status = 'streaming';", transaction);
        transaction.Commit();
    }

    private IReadOnlyList<ChatTurn> ReadTurns(string threadId, string sql)
    {
        lock (_gate)
        {
            using var command = Command(sql, null, ("$thread", threadId));
            using var reader = command.ExecuteReader();
            var turns = new List<ChatTurn>();
            while (reader.Read())
            {
                turns.Add(new ChatTurn(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5)));
            }

            return turns;
        }
    }

    private ChatTurn InsertTurn(string threadId, string role, string text, ChatConnection connection,
        string status, SqliteTransaction transaction)
    {
        var id = Guid.NewGuid().ToString("N");
        Execute("""
            INSERT INTO turns (id, thread_id, role, text, connection_id, model, status)
            VALUES ($id, $thread, $role, $text, $connection, $model, $status);
            """, transaction, ("$id", id), ("$thread", threadId), ("$role", role), ("$text", text),
            ("$connection", connection.Id), ("$model", connection.Model), ("$status", status));
        return new ChatTurn(id, role, text, connection.Id, connection.Model, status);
    }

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
