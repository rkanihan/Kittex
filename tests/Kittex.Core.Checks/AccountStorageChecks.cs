using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class AccountStorageChecks
{
    public static void Run()
    {
        using var profile = new TemporaryProfile();
        CheckLegacyMigration(profile.Path);

        using var keyOnlyProfile = new TemporaryProfile();
        CheckKeyOnlyImport(keyOnlyProfile.Path);

        using var namedAccountsProfile = new TemporaryProfile();
        CheckNamedAccounts(namedAccountsProfile.Path);
    }

    private static void CheckLegacyMigration(string path)
    {
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = """
                CREATE TABLE threads (
                    id TEXT PRIMARY KEY NOT NULL, title TEXT NOT NULL, draft TEXT NOT NULL DEFAULT '',
                    auto_title INTEGER NOT NULL DEFAULT 1, touched_utc INTEGER NOT NULL
                );
                CREATE TABLE turns (
                    sequence INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE,
                    thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE, role TEXT NOT NULL,
                    text TEXT NOT NULL, connection_id TEXT NOT NULL, model TEXT NOT NULL, status TEXT NOT NULL
                );
                INSERT INTO threads VALUES ('legacy-thread', 'Saved conversation', 'Unsent', 0, 1);
                INSERT INTO turns VALUES
                    (1, 'demo-request', 'legacy-thread', 'user', 'Hello', 'local-demo', 'Scripted', 'complete'),
                    (2, 'demo-reply', 'legacy-thread', 'assistant', 'Offline reply', 'local-demo', 'Scripted', 'complete'),
                    (3, 'api-request', 'legacy-thread', 'user', 'Hello again', 'openai-api', 'historical-model', 'complete'),
                    (4, 'api-reply', 'legacy-thread', 'assistant', 'Partial reply', 'openai-api', 'historical-model', 'streaming');
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "openai-model.txt"), "saved-model\n");
        var legacy = new ChatConnection(ChatStore.LegacyOpenAiConnectionId, "OpenAI API", "saved-model", "openai");
        ChatTurn[] historical;
        using (var store = new ChatStore(path))
        {
            Require(store.ListConnections().SequenceEqual([legacy]), "The saved M1 account or model did not migrate.");
            Require(store.ListThreads().Single().Draft == "Unsent", "Migration changed the saved draft.");
            historical = store.GetTurns("legacy-thread").ToArray();
            Require(historical[0].ConnectionName == "Local demo" && historical[1].Provider == "local" &&
                historical[1].Model == "Scripted", "Historical demo attribution changed.");
            Require(historical[2].Provider == "openai" && historical[3].ConnectionName == "OpenAI API" &&
                historical[3].Model == "historical-model" && historical[3].Status == "interrupted" &&
                historical[3].Text == "Partial reply" && historical.All(turn => turn.Usage is null),
                "Historical API attribution, partial output or unknown usage did not migrate.");
            store.SaveConnection(legacy with { DisplayName = "Renamed", Model = "current-model" });
        }

        using (var store = new ChatStore(path))
        {
            Require(store.ListConnections().Single().Model == "current-model", "Reopening restored the obsolete model file.");
            store.DeleteConnection(legacy.Id);
        }

        using var reopened = new ChatStore(path);
        Require(reopened.ListConnections().Count == 0 && !reopened.CanImportLegacyOpenAiConnection(),
            "Reopening imported an account that had been removed.");
        Require(reopened.GetTurns("legacy-thread").SequenceEqual(historical), "Profile removal changed historical turns.");
    }

    private static void CheckKeyOnlyImport(string path)
    {
        using (var store = new ChatStore(path))
        {
            Require(store.CanImportLegacyOpenAiConnection() && store.ListConnections().Count == 0,
                "A fresh profile invented a legacy account or blocked explicit discovery.");
            store.ImportLegacyOpenAiConnection();
            store.ImportLegacyOpenAiConnection();
            Require(store.ListConnections().Single() == new ChatConnection(ChatStore.LegacyOpenAiConnectionId,
                "OpenAI API", "", "openai"), "The key-only account did not import idempotently.");
            store.DeleteConnection(ChatStore.LegacyOpenAiConnectionId);
        }

        using var reopened = new ChatStore(path);
        reopened.ImportLegacyOpenAiConnection();
        Require(reopened.ListConnections().Count == 0, "Explicit discovery restored a removed key-only account.");
    }

    private static void CheckNamedAccounts(string path)
    {
        var personal = new ChatConnection("personal", "Personal", "openai-model", "openai");
        var work = new ChatConnection("work", "Work", "claude-model", "anthropic", WorkspaceId: "fixture-workspace");
        ChatTurn[] original;
        string threadId;
        using (var store = new ChatStore(path))
        {
            Require(store.SaveConnection(personal) == personal && store.SaveConnection(work) == work,
                "Account creation changed the saved metadata.");
            threadId = store.CreateThread().Id;

            var first = store.BeginReply(threadId, "Personal request", personal);
            store.UpdateReply(first.Id, "Personal reply", "complete");
            var second = store.BeginReply(threadId, "Work request", work);
            store.UpdateReply(second.Id, "Partial reply", "streaming", new TokenUsage(18, null));
            store.UpdateReply(second.Id, "Work reply", "streaming", new TokenUsage(null, 0));
            store.UpdateReply(second.Id, "Work reply", "complete");
            original = store.GetTurns(threadId).ToArray();

            Require(original.Length == 4 && original.Take(2).All(turn => Matches(turn, personal)) &&
                original.Skip(2).All(turn => Matches(turn, work)), "Switching accounts changed per-turn attribution.");
            Require(original[3].Usage == new TokenUsage(18, 0) && original.Take(3).All(turn => turn.Usage is null),
                "Provider-reported counts did not accumulate without inventing usage.");

            work = store.SaveConnection(work with { DisplayName = "Renamed work", Model = "claude-model-v2" });
            Require(work.CredentialRevision == 0, "Rename or model change altered the credential revision.");
            work = store.SaveConnection(work with { WorkspaceId = "different-fixture-workspace" });
            Require(work.CredentialRevision == 1, "Changing the workspace did not advance the credential revision.");
            work = store.AdvanceCredentialRevision(work.Id);
            Require(work.CredentialRevision == 2, "Changing the credential did not advance the credential revision.");
            Require(store.GetTurns(threadId).SequenceEqual(original), "Editing account settings changed saved attribution.");

            var third = store.BeginReply(threadId, "Another work request", work);
            store.UpdateReply(third.Id, "Interrupted work reply", "streaming", new TokenUsage(null, 7));
            store.DeleteConnection(personal.Id);
        }

        using var reopened = new ChatStore(path);
        Require(reopened.ListConnections().SequenceEqual([work]), "Edited account metadata did not persist.");
        var turns = reopened.GetTurns(threadId);
        Require(turns.Take(4).SequenceEqual(original), "Account removal or reopening changed saved turns.");
        Require(turns.Count == 6 && turns.Skip(4).All(turn => Matches(turn, work)) &&
            turns[5].Status == "interrupted" && turns[5].Usage == new TokenUsage(null, 7),
            "Crash recovery lost the latest account attribution or reported output usage.");
    }

    private static bool Matches(ChatTurn turn, ChatConnection connection) => turn.ConnectionId == connection.Id &&
        turn.ConnectionName == connection.DisplayName && turn.Provider == connection.Provider &&
        turn.Model == connection.Model && turn.CredentialRevision == connection.CredentialRevision;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TemporaryProfile : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("kittex-account-checks-");
        public string Path => System.IO.Path.Combine(_directory.FullName, "conversations.db");
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
