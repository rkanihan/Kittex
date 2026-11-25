using Kittex.Core;
using Microsoft.Data.Sqlite;

var connection = new ChatConnection("test-offline", "Offline test", "scripted");
CheckHistory(connection);
AccountStorageChecks.Run();
await CheckScriptedProviderAsync(connection);
await OpenAiChecks.RunAsync();
await ProviderNetworkFixtures.RunAsync();
await MultiProviderChecks.RunAsync();
Console.WriteLine("Kittex chat core checks passed.");

static void CheckHistory(ChatConnection connection)
{
    var directory = Directory.CreateTempSubdirectory("kittex-core-checks-");
    var path = Path.Combine(directory.FullName, "history.db");
    try
    {
        ChatThread thread;
        ChatTurn reply;
        const string firstMessage = "  Café ideas\nA second line.  ";
        using (var store = new ChatStore(path))
        {
            thread = store.CreateThread();
            store.SaveDraft(thread.Id, firstMessage);
            reply = store.BeginReply(thread.Id, firstMessage, connection);
            Require(store.ListThreads().Single().Draft == "", "Sending did not clear the draft.");
            store.UpdateReply(reply.Id, "First saved words", "streaming");
            store.SaveDraft(thread.Id, "Next draft");

            try
            {
                using var competingStore = new ChatStore(path);
                throw new InvalidOperationException("A competing store opened the active profile.");
            }
            catch (IOException)
            {
                Require(store.GetTurns(thread.Id)[1].Status == "streaming", "A competing open interrupted an active reply.");
            }
        }

        using var reopened = new ChatStore(path);
        var restoredThread = reopened.ListThreads("CAFÉ").Single();
        Require(restoredThread == new ChatThread(thread.Id, "Café ideas", "Next draft"), "Thread title or draft did not recover.");
        var restoredTurns = reopened.GetTurns(thread.Id);
        Require(restoredTurns.Count == 2 && restoredTurns[0].Text == firstMessage, "The submitted message did not round-trip.");
        Require(restoredTurns[1] == reply with { Text = "First saved words", Status = "interrupted" },
            "The last saved text, reply identity or interrupted state did not recover.");

        WriteFixtureSql(path, """
            CREATE TRIGGER fail_reply_insert BEFORE INSERT ON turns WHEN NEW.role = 'assistant'
            BEGIN
                SELECT RAISE(ABORT, 'test write failure');
            END;
            """);
        try
        {
            reopened.BeginReply(thread.Id, "Next draft", connection);
            throw new InvalidOperationException("The injected write failure did not trigger.");
        }
        catch (SqliteException exception) when (exception.Message.Contains("test write failure", StringComparison.Ordinal))
        {
            Require(reopened.GetTurns(thread.Id).SequenceEqual(restoredTurns), "A failed send changed earlier history.");
            Require(reopened.ListThreads().Single() == restoredThread, "A failed send cleared the draft or changed the title.");
        }
        WriteFixtureSql(path, "DROP TRIGGER fail_reply_insert;");

        var retry = reopened.BeginRegeneration(thread.Id, connection);
        Require(reopened.GetPromptHistory(thread.Id).SequenceEqual(restoredTurns.Take(1)), "Regeneration included an old reply in its prompt.");
        reopened.UpdateReply(retry.Id, "Another partial", "failed");
        Require(reopened.GetTurns(thread.Id).Take(2).SequenceEqual(restoredTurns), "A failed regeneration changed earlier history.");

        var replacementConnection = new ChatConnection("replacement", "Replacement demo", "scripted-v2");
        var replacement = reopened.BeginRegeneration(thread.Id, replacementConnection);
        reopened.UpdateReply(replacement.Id, "Complete replacement", "complete");
        Require(reopened.GetTurns(thread.Id).SequenceEqual(
            [restoredTurns[0], replacement with { Text = "Complete replacement", Status = "complete" }]),
            "Successful regeneration did not replace the earlier attempts and retain its model attribution.");
        Require(reopened.ListThreads("COMPLETE replacement").Single().Id == thread.Id, "Message text did not match search.");
        Require(reopened.ListThreads().Single().Draft == "Next draft", "Regeneration changed the unsent draft.");
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}

static async Task CheckScriptedProviderAsync(ChatConnection connection)
{
    var provider = new ScriptedChatProvider();
    ChatTurn[] history = [new("1", "user", "Hello", connection.Id, connection.Model, "complete")];
    var deltas = new List<string>();
    await foreach (var item in provider.StreamAsync(connection, history, CancellationToken.None))
    {
        deltas.Add(item.Delta);
    }
    Require(deltas.Count > 1 && string.Concat(deltas).Contains("offline demo", StringComparison.Ordinal),
        "The scripted provider did not stream a clearly labeled demo reply.");

    using var stop = new CancellationTokenSource();
    var count = 0;
    try
    {
        await foreach (var item in provider.StreamAsync(connection, history, stop.Token))
        {
            count++;
            stop.Cancel();
        }
        throw new InvalidOperationException("The scripted provider did not cancel.");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
        Require(count == 1, "The scripted provider emitted a delta after cancellation.");
    }

    history[0] = history[0] with { Text = ScriptedChatProvider.DisconnectPrompt };
    deltas.Clear();
    try
    {
        await foreach (var item in provider.StreamAsync(connection, history, CancellationToken.None))
        {
            deltas.Add(item.Delta);
        }
        throw new InvalidOperationException("The scripted provider did not simulate connection loss.");
    }
    catch (IOException)
    {
        Require(deltas.Count == 3, "The simulated loss did not occur after its three partial deltas.");
    }
}

static void WriteFixtureSql(string path, string sql)
{
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
