namespace Kittex.Core;

public sealed record ChatConnection(string Id, string DisplayName, string Model);

public sealed record ChatTurn(string Id, string Role, string Text, string ConnectionId, string Model, string Status);

public sealed record ChatThread(string Id, string Title, string Draft);

public sealed record StreamEvent(string Delta);

public interface IChatProvider
{
    IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        CancellationToken cancellationToken);
}
