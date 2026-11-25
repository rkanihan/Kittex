using System.Runtime.CompilerServices;

namespace Kittex.Core;

public sealed class ScriptedChatProvider : IChatProvider
{
    public const string DisconnectPrompt = "/disconnect";

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var latestUserTurn = history.LastOrDefault(turn => turn.Role == "user");
        var capabilities = ChatContextInspector.GetCapabilities("local", connection.Model);
        if (latestUserTurn is not null)
        {
            foreach (var attachment in latestUserTurn.Attachments)
            {
                if (ChatContextInspector.CheckAttachmentCompatibility(connection with { Provider = "local" }, capabilities, attachment) is { } issue)
                    throw new ProviderServiceException(ProviderErrorKind.UnsupportedContent, issue);
            }
        }

        var simulateDisconnect = string.Equals(
            latestUserTurn?.Text.Trim(),
            DisconnectPrompt,
            StringComparison.OrdinalIgnoreCase);

        string attachmentPrefix = latestUserTurn is { Attachments.Count: > 0 }
            ? $"Received {latestUserTurn.Attachments.Count} local text {(latestUserTurn.Attachments.Count == 1 ? "attachment" : "attachments")} ({string.Join(", ", latestUserTurn.Attachments.Select(item => item.FileName))}). "
            : "";

        string[] deltas = simulateDisconnect
            ? ["This is an offline demo. ", "I'm simulating a dropped connection, ", "so this is the last saved text."]
            :
            [
                attachmentPrefix + "This is a scripted reply from Kittex’s offline demo. ",
                "Your message stays on this device. ",
                "You can stop the reply as it appears, ",
                "then close and reopen Kittex to see the saved conversation.\n\n",
                "Send another message to continue the demo, ",
                "or enter /disconnect to simulate an interrupted reply."
            ];

        foreach (var delta in deltas)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(360), cancellationToken).ConfigureAwait(false);
            yield return new StreamEvent(delta);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (simulateDisconnect)
        {
            throw new IOException("The offline demo simulated a dropped connection.");
        }
    }
}
